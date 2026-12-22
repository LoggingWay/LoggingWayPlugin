using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using LoggingWayPlugin.Logging;
using LoggingWayPlugin.Logging.Decoding;

namespace LoggingWayPlugin.Windows;

public sealed class DebugWindow : Window, IDisposable
{
    private const int MaxPackets = 5000;
    private const int MaxQueued = 20000;
    private const int MaxListedLogs = 50;
    private const int IpcHeaderSize = 16;

    private static readonly Vector4 Red = new(1f, 0.4f, 0.4f, 1f);
    private static readonly Vector4 Orange = new(1f, 0.75f, 0.4f, 1f);
    private static readonly Vector4 Blue = new(0.5f, 0.8f, 1f, 1f);
    private static readonly Vector4 Yellow = new(1f, 0.95f, 0.55f, 1f);
    private static readonly Vector4 Cyan = new(0.45f, 1f, 0.9f, 1f);

    private static readonly HashSet<PacketKind> NoisyKinds =
        [PacketKind.Ping, PacketKind.Pong, PacketKind.UpdatePositionHandler, PacketKind.HaterList, PacketKind.HateList, PacketKind.ClientTrigger];

    private sealed class Entry(PacketRecord packet)
    {
        public readonly PacketRecord Packet = packet;
        public DecodedPacket? Decoded;
        public string Source = string.Empty;
    }

    private sealed record LogLine(NarrativeLine Line, Entry Entry);

    private static readonly Dictionary<EventCategory, Vector4> CategoryColors = new()
    {
        [EventCategory.Action] = new(1f, 1f, 1f, 1f),
        [EventCategory.Damage] = new(1f, 0.55f, 0.5f, 1f),
        [EventCategory.Heal] = new(0.55f, 1f, 0.55f, 1f),
        [EventCategory.Status] = new(0.45f, 1f, 0.9f, 1f),
        [EventCategory.Resource] = new(0.5f, 0.8f, 1f, 1f),
        [EventCategory.Combat] = new(1f, 0.75f, 0.4f, 1f),
        [EventCategory.Target] = new(0.75f, 0.75f, 0.75f, 1f),
        [EventCategory.Cast] = new(0.8f, 0.6f, 1f, 1f),
        [EventCategory.Enmity] = new(0.6f, 0.6f, 0.6f, 1f),
        [EventCategory.Other] = new(0.6f, 0.6f, 0.6f, 1f),
        [EventCategory.Warning] = new(1f, 0.3f, 0.3f, 1f),
    };

    private readonly PacketCapture _capture;
    private readonly LogManager _logManager;
    private readonly PacketDecoder _decoder;
    private readonly Configuration _config;

    private readonly CombatNarrator _narrator;
    private readonly List<LogLine> _logLines = [];
    private readonly List<LogLine> _logFiltered = [];
    private readonly HashSet<EventCategory> _hiddenCategories = [EventCategory.Enmity];
    private bool _logDirty = true;
    private bool _logPaused;
    private bool _logAutoScroll = true;
    private bool _logMineOnly;
    private string _logSearch = string.Empty;
    private int _warningCount;
    private bool _focusLiveTab;

    private readonly ConcurrentQueue<PacketRecord> _incoming = new();
    private readonly List<Entry> _entries = [];
    private readonly List<Entry> _filtered = [];
    // Names are remembered so packets keep their labels after the actor despawns
    private readonly Dictionary<uint, string> _actorNames = [];
    private bool _filterDirty = true;
    private bool _subscribed;
    private long _dropped;

    private bool _monitor = true;
    private volatile bool _paused;
    private bool _autoScroll = true;
    private int _directionFilter;
    private string _opcodeFilterText = string.Empty;
    private HashSet<ushort> _opcodeFilter = [];
    private bool _excludeFilter;
    private bool _knownOnly;
    private bool _hideNoise;
    private string _search = string.Empty;
    private Entry? _selected;

    private string _marker = string.Empty;
    private volatile string _status = string.Empty;
    private volatile FileInfo[] _logFiles = [];
    private ActorSnapshotRecord? _snapshot;
    private string _actorSearch = string.Empty;

    private readonly Stopwatch _rateTimer = Stopwatch.StartNew();
    private long _lastRx, _lastTx;
    private double _rateRx, _rateTx;

    private static readonly string[] DirectionLabels = ["Both", "Rx (server)", "Tx (client)"];

    // The ### id predates the rename, keeping it preserves saved window positions
    public DebugWindow(PacketCapture capture, LogManager logManager, PacketDecoder decoder, Configuration config)
        : base("LoggingWay Debug###LoggingWayPacketDebug")
    {
        _capture = capture;
        _logManager = logManager;
        _decoder = decoder;
        _config = config;
        _narrator = new CombatNarrator(decoder);
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(800, 450),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public void Dispose() => Unsubscribe();

    public override void OnOpen()
    {
        if (_monitor)
            Subscribe();
        RefreshLogFiles();
    }

    // The monitor only costs anything while the window is open
    public override void OnClose() => Unsubscribe();

    private void Subscribe()
    {
        if (_subscribed)
            return;
        _capture.PacketCaptured += OnPacket;
        _subscribed = true;
    }

    private void Unsubscribe()
    {
        if (!_subscribed)
            return;
        _capture.PacketCaptured -= OnPacket;
        _subscribed = false;
    }

    // Runs on the network hook, keep it to a queue push. Decoding happens on draw
    private void OnPacket(PacketRecord packet)
    {
        if (_paused)
            return;
        if (_incoming.Count >= MaxQueued)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }
        _incoming.Enqueue(packet);
    }

    public override void Draw()
    {
        DrainIncoming();
        UpdateRates();

        using var tabs = ImRaii.TabBar("##packetdebugtabs");
        if (!tabs)
            return;
        // Set by "Show packet" in the combat log to bring the packet view forward
        var liveFlags = _focusLiveTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        _focusLiveTab = false;
        if (ImGui.BeginTabItem("Live packets", liveFlags))
        {
            DrawLiveTab();
            ImGui.EndTabItem();
        }
        using (var tab = ImRaii.TabItem("Combat log"))
        {
            if (tab)
                DrawCombatLogTab();
        }
        using (var tab = ImRaii.TabItem("Actors"))
        {
            if (tab)
                DrawActorsTab();
        }
        using (var tab = ImRaii.TabItem("Session"))
        {
            if (tab)
                DrawSessionTab();
        }
    }

    private string? ActorName(uint entityId)
    {
        if (_actorNames.TryGetValue(entityId, out var cached))
            return cached;
        var name = Service.ObjectTable.SearchById(entityId)?.Name.TextValue;
        if (string.IsNullOrEmpty(name))
            return null;
        _actorNames[entityId] = name;
        return name;
    }

    private string DescribeActor(uint entityId)
    {
        if (entityId is 0 or 0xE0000000)
            return "-";
        return ActorName(entityId) is { } name ? $"{name} ({entityId:X8})" : $"{entityId:X8}";
    }

    private void Decode(Entry entry)
    {
        entry.Decoded = _decoder.Decode(entry.Packet, ActorName);
        entry.Source = DescribeActor(entry.Packet.SourceActor);
    }

    private void DrainIncoming()
    {
        var added = false;
        var localPlayer = Service.ObjectTable.LocalPlayer?.EntityId ?? 0;
        while (_incoming.TryDequeue(out var packet))
        {
            var entry = new Entry(packet);
            Decode(entry);
            _entries.Add(entry);
            added = true;

            // The narrator always runs so request pairing stays correct while the log view is paused
            var scrambled = _capture.IsObfuscatedOpcode(packet.Direction, packet.Opcode) && !packet.Unscrambled;
            foreach (var line in _narrator.Process(packet, entry.Decoded, scrambled, localPlayer))
            {
                if (line.Category == EventCategory.Warning)
                    _warningCount++;
                if (!_logPaused)
                    _logLines.Add(new LogLine(line, entry));
            }
        }
        if (!added)
            return;
        if (_entries.Count > MaxPackets)
            _entries.RemoveRange(0, _entries.Count - MaxPackets);
        if (_logLines.Count > MaxPackets)
            _logLines.RemoveRange(0, _logLines.Count - MaxPackets);
        _filterDirty = true;
        _logDirty = true;
    }

    private void UpdateRates()
    {
        var elapsed = _rateTimer.Elapsed.TotalSeconds;
        if (elapsed < 1)
            return;
        var rx = Interlocked.Read(ref _capture.Stats.PacketsRx);
        var tx = Interlocked.Read(ref _capture.Stats.PacketsTx);
        _rateRx = (rx - _lastRx) / elapsed;
        _rateTx = (tx - _lastTx) / elapsed;
        _lastRx = rx;
        _lastTx = tx;
        _rateTimer.Restart();
    }

    private void DrawLiveTab()
    {
        if (ImGui.Checkbox("Capture", ref _monitor))
        {
            if (_monitor)
                Subscribe();
            else
                Unsubscribe();
        }
        ImGui.SameLine();
        var paused = _paused;
        if (ImGui.Checkbox("Pause", ref paused))
            _paused = paused;
        ImGui.SameLine();
        ImGui.Checkbox("Auto-scroll", ref _autoScroll);
        ImGui.SameLine();
        if (ImGui.Button("Clear"))
        {
            _entries.Clear();
            _selected = null;
            _filterDirty = true;
            Interlocked.Exchange(ref _dropped, 0);
        }
        ImGui.SameLine();
        if (ImGui.Button("Save shown"))
            SaveShown();

        ImGui.SetNextItemWidth(120);
        using (var combo = ImRaii.Combo("##direction", DirectionLabels[_directionFilter]))
        {
            if (combo)
            {
                for (var i = 0; i < DirectionLabels.Length; i++)
                {
                    if (ImGui.Selectable(DirectionLabels[i], i == _directionFilter))
                    {
                        _directionFilter = i;
                        _filterDirty = true;
                    }
                }
            }
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(200);
        if (ImGui.InputTextWithHint("##opcodes", "Opcodes (hex), e.g. 1A2, 0x3F", ref _opcodeFilterText, 256))
        {
            _opcodeFilter = ParseOpcodes(_opcodeFilterText);
            _filterDirty = true;
        }
        ImGui.SameLine();
        if (ImGui.Checkbox("Exclude", ref _excludeFilter))
            _filterDirty = true;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(200);
        if (ImGui.InputTextWithHint("##search", "Search name, actor, info", ref _search, 128))
            _filterDirty = true;

        if (ImGui.Checkbox("Known packets only", ref _knownOnly))
            _filterDirty = true;
        ImGui.SameLine();
        if (ImGui.Checkbox("Hide ping, movement, enmity and client triggers", ref _hideNoise))
            _filterDirty = true;
        ImGui.SameLine();
        ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("Packet column colours:\n"
                             + "white: name from Unscrambler or the vendored opcode table for this game version\n"
                             + "yellow: opcode identified from our own captures, may be wrong\n"
                             + "cyan: set by hand with Decode as\n"
                             + "orange: payload too small for the layout, likely a stale opcode\n"
                             + "red: obfuscated packet that was not unscrambled");
        }

        if (_filterDirty)
            RebuildFilter();

        var dropped = Interlocked.Read(ref _dropped);
        ImGui.TextDisabled($"Showing {_filtered.Count} / {_entries.Count} buffered (max {MaxPackets})"
            + (dropped > 0 ? $", {dropped} dropped while UI lagged" : string.Empty)
            + $"  |  {_rateRx:0} rx/s  {_rateTx:0} tx/s"
            + (_capture.IsEnabled ? string.Empty : "  |  HOOKS DISABLED"));

        var avail = ImGui.GetContentRegionAvail();
        var tableHeight = _selected == null ? avail.Y : avail.Y * 0.5f;
        DrawPacketTable(new Vector2(avail.X, tableHeight));
        if (_selected != null)
            DrawPacketDetail(_selected);
    }

    private void RebuildFilter()
    {
        _filtered.Clear();
        foreach (var entry in _entries)
        {
            if (Matches(entry))
                _filtered.Add(entry);
        }
        _filterDirty = false;
    }

    private bool Matches(Entry entry)
    {
        var packet = entry.Packet;
        if (_directionFilter == 1 && packet.Direction != PacketDirection.Rx)
            return false;
        if (_directionFilter == 2 && packet.Direction != PacketDirection.Tx)
            return false;
        if (_knownOnly && entry.Decoded == null)
            return false;
        if (_hideNoise && entry.Decoded != null && NoisyKinds.Contains(entry.Decoded.Kind))
            return false;
        if (_opcodeFilter.Count > 0 && _opcodeFilter.Contains(packet.Opcode) == _excludeFilter)
            return false;
        if (_search.Length > 0)
        {
            var hit = entry.Source.Contains(_search, StringComparison.OrdinalIgnoreCase)
                      || (entry.Decoded?.Name.Contains(_search, StringComparison.OrdinalIgnoreCase) ?? false)
                      || (entry.Decoded?.Summary.Contains(_search, StringComparison.OrdinalIgnoreCase) ?? false);
            if (!hit)
                return false;
        }
        return true;
    }

    private static HashSet<ushort> ParseOpcodes(string text)
    {
        var result = new HashSet<ushort>();
        foreach (var token in text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var hex = token.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? token[2..] : token;
            if (ushort.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var opcode))
                result.Add(opcode);
        }
        return result;
    }

    private void DrawPacketTable(Vector2 size)
    {
        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.ScrollY
                                      | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingFixedFit;
        using var table = ImRaii.Table("##packets", 7, flags, size);
        if (!table)
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Time");
        ImGui.TableSetupColumn("Dir");
        ImGui.TableSetupColumn("Opcode");
        ImGui.TableSetupColumn("Packet");
        ImGui.TableSetupColumn("Source");
        ImGui.TableSetupColumn("Len");
        ImGui.TableSetupColumn("Info", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();

        var clipper = ImGui.ImGuiListClipper();
        clipper.Begin(_filtered.Count);
        while (clipper.Step())
        {
            for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
            {
                var entry = _filtered[i];
                var packet = entry.Packet;
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                if (ImGui.Selectable($"{FormatTime(packet.TimestampMs)}##{i}", ReferenceEquals(entry, _selected), ImGuiSelectableFlags.SpanAllColumns))
                    _selected = ReferenceEquals(entry, _selected) ? null : entry;
                ImGui.TableNextColumn();
                if (packet.Direction == PacketDirection.Rx)
                    ImGui.TextColored(Blue, "Rx");
                else
                    ImGui.TextColored(Orange, "Tx");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"0x{packet.Opcode:X4}");
                ImGui.TableNextColumn();
                DrawPacketName(entry);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(entry.Source);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(packet.Data.Length.ToString());
                ImGui.TableNextColumn();
                if (entry.Decoded is { Summary.Length: > 0 } decoded)
                    ImGui.TextUnformatted(decoded.Summary);
                else if (packet.Data.Length > IpcHeaderSize)
                    ImGui.TextDisabled(Convert.ToHexString(packet.Data.AsSpan(IpcHeaderSize, Math.Min(24, packet.Data.Length - IpcHeaderSize))));
            }
        }
        clipper.End();
        clipper.Destroy();

        if (_autoScroll && !_paused && _selected == null)
            ImGui.SetScrollY(ImGui.GetScrollMaxY());
    }

    private void DrawPacketName(Entry entry)
    {
        var decoded = entry.Decoded;
        if (decoded == null)
            return;
        var packet = entry.Packet;
        if (_capture.IsObfuscatedOpcode(packet.Direction, packet.Opcode) && !packet.Unscrambled)
            ImGui.TextColored(Red, decoded.Name);
        else if (decoded.SizeMismatch)
            ImGui.TextColored(Orange, decoded.Name);
        else if (decoded.Source == KindSource.Override)
            ImGui.TextColored(Cyan, decoded.Name);
        else if (decoded.Source == KindSource.Inferred)
            ImGui.TextColored(Yellow, decoded.Name);
        else
            ImGui.TextUnformatted(decoded.Name);
    }

    private void DrawPacketDetail(Entry entry)
    {
        var packet = entry.Packet;
        var decoded = entry.Decoded;
        ImGui.Separator();
        ImGui.TextUnformatted($"{packet.Direction} 0x{packet.Opcode:X4} {decoded?.Name ?? "unknown"}"
                              + (decoded != null ? $" [{decoded.Source}]" : string.Empty)
                              + $"  {DescribeActor(packet.SourceActor)} -> {DescribeActor(packet.TargetActor)}"
                              + $"  {packet.Data.Length} bytes, frame time {packet.FrameTimeMs}"
                              + (packet.Unscrambled ? ", unscrambled" : string.Empty));

        DrawDecodeAs(packet);
        ImGui.SameLine();
        if (ImGui.Button("Copy hex"))
            ImGui.SetClipboardText(Convert.ToHexString(packet.Data));
        ImGui.SameLine();
        if (ImGui.Button("Copy dump"))
            ImGui.SetClipboardText(HexDump.Format(packet.Data));
        ImGui.SameLine();
        if (ImGui.Button("Filter this opcode"))
        {
            _opcodeFilterText = $"{packet.Opcode:X}";
            _opcodeFilter = [packet.Opcode];
            _excludeFilter = false;
            _filterDirty = true;
        }
        ImGui.SameLine();
        if (ImGui.Button("Hide this opcode"))
        {
            _opcodeFilter = _excludeFilter ? [.. _opcodeFilter, packet.Opcode] : [packet.Opcode];
            _opcodeFilterText = string.Join(", ", _opcodeFilter.Select(o => o.ToString("X")));
            _excludeFilter = true;
            _filterDirty = true;
        }
        ImGui.SameLine();
        if (ImGui.Button("Close"))
            _selected = null;

        var avail = ImGui.GetContentRegionAvail();
        if (decoded is { Fields.Count: > 0 } || decoded?.SizeMismatch == true)
        {
            using (var fields = ImRaii.Child("##fields", new Vector2(avail.X * 0.45f, avail.Y), true))
            {
                if (decoded!.SizeMismatch)
                    ImGui.TextColored(Orange, decoded.Summary);
                using var table = ImRaii.Table("##fieldtable", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit);
                if (table)
                {
                    ImGui.TableSetupColumn("Field");
                    ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch);
                    foreach (var (field, value) in decoded.Fields)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.TextDisabled(field);
                        ImGui.TableNextColumn();
                        ImGui.TextWrapped(value);
                    }
                }
            }
            ImGui.SameLine();
        }

        using var child = ImRaii.Child("##hex", ImGui.GetContentRegionAvail(), true);
        ImGui.TextDisabled("IPC header: opcode at 0x02, server id at 0x08, server unix seconds at 0x0C. Payload starts at 0x10");
        using var font = Plugin.PluginInterface.UiBuilder.MonoFontHandle.Push();
        ImGui.TextUnformatted(HexDump.Format(packet.Data));
    }

    private void DrawDecodeAs(PacketRecord packet)
    {
        var (kind, source, _) = _decoder.Resolve(packet.Direction, packet.Opcode);
        ImGui.SetNextItemWidth(180);
        using (var combo = ImRaii.Combo("##decodeas", $"Decode as: {kind}"))
        {
            if (combo)
            {
                foreach (var candidate in PacketDecoder.AllKinds)
                {
                    if (ImGui.Selectable(candidate.ToString(), candidate == kind))
                        ApplyOverride(packet, candidate);
                }
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"Saved for game version {_decoder.GameVersion}. None hides a wrong inferred name");
        if (source == KindSource.Override)
        {
            ImGui.SameLine();
            if (ImGui.Button("Reset"))
                ApplyOverride(packet, null);
        }
    }

    private void ApplyOverride(PacketRecord packet, PacketKind? kind)
    {
        _decoder.SetOverride(packet.Direction, packet.Opcode, kind);
        foreach (var entry in _entries)
        {
            if (entry.Packet.Direction == packet.Direction && entry.Packet.Opcode == packet.Opcode)
                Decode(entry);
        }
        _filterDirty = true;
    }

    private static string FormatTime(long unixMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime().ToString("HH:mm:ss.fff");

    private void SaveShown()
    {
        var snapshot = _filtered.ToArray();
        var directory = _logManager.LogDirectory;
        _ = Task.Run(async () =>
        {
            try
            {
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, $"monitor-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
                var sb = new System.Text.StringBuilder();
                foreach (var e in snapshot)
                {
                    var p = e.Packet;
                    sb.AppendLine($"[{FormatTime(p.TimestampMs)}] {p.Direction} 0x{p.Opcode:X4} {e.Decoded?.Name} {p.SourceActor:X8} -> {p.TargetActor:X8} len={p.Data.Length}{(p.Unscrambled ? " unscrambled" : string.Empty)}");
                    if (e.Decoded is { Summary.Length: > 0 } decoded)
                        sb.Append("    = ").AppendLine(decoded.Summary);
                    HexDump.Append(sb, p.Data, "    ");
                }
                await File.WriteAllTextAsync(path, sb.ToString()).ConfigureAwait(false);
                _status = $"Saved {snapshot.Length} packets to {path}";
            }
            catch (Exception ex)
            {
                _status = $"Save failed: {ex.Message}";
                Service.Log.Error(ex, "Saving monitor buffer failed");
            }
        });
    }

    private void DrawCombatLogTab()
    {
        ImGui.Checkbox("Pause", ref _logPaused);
        ImGui.SameLine();
        ImGui.Checkbox("Auto-scroll", ref _logAutoScroll);
        ImGui.SameLine();
        if (ImGui.Checkbox("Only lines involving me", ref _logMineOnly))
            _logDirty = true;
        ImGui.SameLine();
        if (ImGui.Button("Clear##log"))
        {
            _logLines.Clear();
            _narrator.Reset();
            _warningCount = 0;
            _logDirty = true;
        }
        ImGui.SameLine();
        if (ImGui.Button("Save shown##log"))
            SaveLog();
        ImGui.SameLine();
        ImGui.SetNextItemWidth(220);
        if (ImGui.InputTextWithHint("##logsearch", "Search, e.g. an actor or action", ref _logSearch, 128))
            _logDirty = true;

        foreach (var category in Enum.GetValues<EventCategory>())
        {
            var shown = !_hiddenCategories.Contains(category);
            using (ImRaii.PushColor(ImGuiCol.Text, CategoryColors[category]))
            {
                if (ImGui.Checkbox($"{category}##cat", ref shown))
                {
                    if (shown)
                        _hiddenCategories.Remove(category);
                    else
                        _hiddenCategories.Add(category);
                    _logDirty = true;
                }
            }
            ImGui.SameLine();
        }
        ImGui.NewLine();

        if (_logDirty)
            RebuildLogFilter();

        if (!string.IsNullOrEmpty(_status))
            ImGui.TextDisabled(_status);
        ImGui.TextDisabled($"Showing {_logFiltered.Count} / {_logLines.Count} lines. Built from the same capture as Live packets, it only fills while this window is open");
        if (_warningCount > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(CategoryColors[EventCategory.Warning], $"{_warningCount} warning(s)");
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.ScrollY
                                      | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingFixedFit;
        using var table = ImRaii.Table("##combatlog", 3, flags, ImGui.GetContentRegionAvail());
        if (!table)
            return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Time");
        ImGui.TableSetupColumn("Category");
        ImGui.TableSetupColumn("Event (right click for the packet)", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();

        var clipper = ImGui.ImGuiListClipper();
        clipper.Begin(_logFiltered.Count);
        while (clipper.Step())
        {
            for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
            {
                var (line, entry) = _logFiltered[i];
                var color = CategoryColors[line.Category];
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(FormatTime(line.TimestampMs));
                ImGui.TableNextColumn();
                ImGui.TextColored(color, line.Category.ToString());
                ImGui.TableNextColumn();
                ImGui.TextColored(color, line.Text);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip($"{line.Packet.Direction} 0x{line.Packet.Opcode:X4} {entry.Decoded?.Name}, {line.Packet.Data.Length} bytes. Right click to open the packet");
                if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
                    ShowPacket(entry);
            }
        }
        clipper.End();
        clipper.Destroy();

        if (_logAutoScroll && !_logPaused)
            ImGui.SetScrollY(ImGui.GetScrollMaxY());
    }

    private void RebuildLogFilter()
    {
        _logFiltered.Clear();
        foreach (var logLine in _logLines)
        {
            var line = logLine.Line;
            if (_hiddenCategories.Contains(line.Category))
                continue;
            if (_logMineOnly && !line.InvolvesLocalPlayer)
                continue;
            if (_logSearch.Length > 0 && !line.Text.Contains(_logSearch, StringComparison.OrdinalIgnoreCase))
                continue;
            _logFiltered.Add(logLine);
        }
        _logDirty = false;
    }

    // Opens the packet in the live view; it stays selected even if the live filters would hide it
    private void ShowPacket(Entry entry)
    {
        if (!_entries.Contains(entry))
        {
            _status = "That packet has already left the live buffer";
            return;
        }
        _selected = entry;
        _autoScroll = false;
        _focusLiveTab = true;
    }

    private void SaveLog()
    {
        var snapshot = _logFiltered.Select(l => $"[{FormatTime(l.Line.TimestampMs)}] {l.Line.Category,-8} {l.Line.Text}").ToArray();
        var directory = _logManager.LogDirectory;
        _ = Task.Run(async () =>
        {
            try
            {
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, $"combatlog-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
                await File.WriteAllLinesAsync(path, snapshot).ConfigureAwait(false);
                _status = $"Saved {snapshot.Length} log lines to {path}";
            }
            catch (Exception ex)
            {
                _status = $"Save failed: {ex.Message}";
                Service.Log.Error(ex, "Saving combat log failed");
            }
        });
    }

    private void DrawActorsTab()
    {
        if (ImGui.Button("Take snapshot"))
        {
            _snapshot = ActorSnapshots.Capture("manual preview");
            foreach (var actor in _snapshot.Actors)
            {
                if (actor.EntityId != 0xE0000000 && actor.Name.Length > 0)
                    _actorNames[actor.EntityId] = actor.Name;
            }
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(_logManager.CurrentSession == null))
        {
            if (ImGui.Button("Write snapshot to log"))
                _status = $"Wrote {_logManager.WriteActorSnapshot("manual")} actors to the log";
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(200);
        ImGui.InputTextWithHint("##actorsearch", "Filter name or id", ref _actorSearch, 64);
        ImGui.SameLine();
        ImGui.TextDisabled("Sessions write one automatically when they start");

        if (_snapshot == null)
        {
            ImGui.TextDisabled("No snapshot taken yet");
            return;
        }
        ImGui.TextDisabled($"{_snapshot.Actors.Length} objects at {FormatTime(_snapshot.TimestampMs)}, local player {_snapshot.LocalPlayerEntityId:X8}");

        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable
                                      | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.BordersInnerV;
        using var table = ImRaii.Table("##actors", 9, flags, ImGui.GetContentRegionAvail());
        if (!table)
            return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Idx");
        ImGui.TableSetupColumn("Entity");
        ImGui.TableSetupColumn("Name");
        ImGui.TableSetupColumn("Kind");
        ImGui.TableSetupColumn("Base id");
        ImGui.TableSetupColumn("Job/Lv");
        ImGui.TableSetupColumn("HP");
        ImGui.TableSetupColumn("Owner");
        ImGui.TableSetupColumn("Position", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();
        foreach (var actor in _snapshot.Actors)
        {
            if (_actorSearch.Length > 0
                && !actor.Name.Contains(_actorSearch, StringComparison.OrdinalIgnoreCase)
                && !actor.EntityId.ToString("X8").Contains(_actorSearch, StringComparison.OrdinalIgnoreCase))
                continue;
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(actor.ObjectIndex.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{actor.EntityId:X8}");
            ImGui.TableNextColumn();
            if (actor.EntityId == _snapshot.LocalPlayerEntityId)
                ImGui.TextColored(Cyan, actor.Name);
            else
                ImGui.TextUnformatted(actor.Name);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{(Dalamud.Game.ClientState.Objects.Enums.ObjectKind)actor.ObjectKind}/{actor.SubKind}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(actor.BaseId.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(actor.MaxHp > 0 ? $"{actor.ClassJob}/{actor.Level}" : string.Empty);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(actor.MaxHp > 0 ? $"{actor.CurrentHp}/{actor.MaxHp}" : string.Empty);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(actor.OwnerId is 0 or 0xE0000000 ? string.Empty : $"{actor.OwnerId:X8}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{actor.X:0.0}, {actor.Y:0.0}, {actor.Z:0.0}");
        }
    }

    private void DrawSessionTab()
    {
        if (!string.IsNullOrEmpty(_status))
        {
            ImGui.TextWrapped(_status);
            ImGui.Separator();
        }

        DrawCaptureStatus();
        ImGui.Spacing();
        DrawSessionControls();
        ImGui.Spacing();
        DrawLogFiles();
    }

    private void DrawCaptureStatus()
    {
        ImGui.TextUnformatted("Capture");
        ImGui.Separator();
        if (!_capture.IsHooked)
        {
            ImGui.TextColored(Red, "Hooks failed to initialize, see /xllog");
            return;
        }

        var enabled = _capture.IsEnabled;
        if (ImGui.Checkbox("Hooks enabled", ref enabled))
            _capture.SetEnabled(enabled);
        ImGui.SameLine();
        ImGui.TextDisabled("(disabling stops all capture, useful to rule the hooks out)");

        ImGui.TextUnformatted($"Game version: {_capture.GameVersion}");
        if (_capture.CanDeobfuscate)
            ImGui.TextUnformatted($"Obfuscation: {(_capture.ObfuscationActive ? "active" : "inactive")}, keys from {_capture.KeySource}: {Convert.ToHexString(_capture.CurrentKeys)}");
        else
            ImGui.TextColored(Orange, "Unscrambler has no tables for this version, obfuscated packets are logged as received");
        var overrides = _decoder.OverrideCount;
        ImGui.TextUnformatted($"Opcode overrides for this version: {overrides}");
        if (overrides > 0)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Clear overrides"))
            {
                _decoder.ClearOverrides();
                _entries.ForEach(Decode);
                _filterDirty = true;
            }
        }
        if (ImGui.Button("Reload keys from dispatcher"))
        {
            _capture.ReloadKeysFromDispatcher();
            _status = $"Keys reloaded from dispatcher: {_capture.KeySource} {Convert.ToHexString(_capture.CurrentKeys)}";
        }

        var s = _capture.Stats;
        using var table = ImRaii.Table("##stats", 4, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.BordersInnerV);
        if (!table)
            return;
        StatRow("Frames rx", Interlocked.Read(ref s.FramesRx), "Frames tx", Interlocked.Read(ref s.FramesTx));
        StatRow("Packets rx", Interlocked.Read(ref s.PacketsRx), "Packets tx", Interlocked.Read(ref s.PacketsTx));
        StatRow("Unscrambled", Interlocked.Read(ref s.PacketsUnscrambled), "Key inits", Interlocked.Read(ref s.KeyInitializations));
        StatRow("Compressed skipped", Interlocked.Read(ref s.CompressedFramesSkipped), "Errors", Interlocked.Read(ref s.Errors));
    }

    private static void StatRow(string labelA, long valueA, string labelB, long valueB)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(labelA);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(valueA.ToString("N0"));
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(labelB);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(valueB.ToString("N0"));
    }

    private void DrawSessionControls()
    {
        ImGui.TextUnformatted("Log session");
        ImGui.Separator();
        var session = _logManager.CurrentSession;
        if (session == null)
        {
            ImGui.TextDisabled("No active session");
        }
        else
        {
            var duration = DateTime.Now - session.StartedAt;
            ImGui.TextUnformatted($"{(_logManager.IsManualSession ? "Manual" : "Auto")} session, {duration:hh\\:mm\\:ss}, "
                                  + $"{session.RecordsWritten:N0} records, {session.BytesWritten / 1024.0:N1} KiB flushed");
            if (session.Faulted)
                ImGui.TextColored(Red, "Writer faulted, see /xllog");
            ImGui.TextDisabled(session.FilePath);
        }

        if (ImGui.Button("Start manual session"))
            _status = $"Manual session started: {_logManager.StartManual()}";
        ImGui.SameLine();
        using (ImRaii.Disabled(session == null))
        {
            if (ImGui.Button("Split file"))
                _status = $"Continuing in {_logManager.Split()}";
            ImGui.SameLine();
            if (ImGui.Button("Stop"))
            {
                _logManager.Stop();
                _status = "Session stopped, auto logging resumes on the next zone change";
            }
            ImGui.SameLine();
            if (ImGui.Button("Dump current to text") && session != null)
                Dump(session.FilePath);
        }

        ImGui.SetNextItemWidth(300);
        var submit = ImGui.InputTextWithHint("##marker", "Marker text, e.g. pulled boss", ref _marker, 200, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        using (ImRaii.Disabled(session == null))
        {
            if ((ImGui.Button("Add marker") || submit) && _logManager.AddMarker(_marker))
            {
                _status = $"Marker added: {_marker}";
                _marker = string.Empty;
            }
        }
    }

    private void DrawLogFiles()
    {
        ImGui.TextUnformatted("Log files");
        ImGui.Separator();
        if (ImGui.Button("Refresh"))
            RefreshLogFiles();
        ImGui.SameLine();
        if (ImGui.Button("Open folder"))
            OpenInExplorer(_logManager.LogDirectory);
        ImGui.SameLine();
        ImGui.TextDisabled(_logManager.LogDirectory);

        var files = _logFiles;
        using var table = ImRaii.Table("##logfiles", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp, ImGui.GetContentRegionAvail());
        if (!table)
            return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("File");
        ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("Modified", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("##actions", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableHeadersRow();
        foreach (var file in files)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            var active = file.FullName == _logManager.CurrentLogPath;
            ImGui.TextUnformatted(active ? $"{file.Name} (active)" : file.Name);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{file.Length / 1024.0:N1} KiB");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(file.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"));
            ImGui.TableNextColumn();
            if (ImGui.SmallButton($"Dump##{file.Name}"))
                Dump(file.FullName);
        }
    }

    private void RefreshLogFiles()
    {
        var directory = _logManager.LogDirectory;
        _ = Task.Run(() =>
        {
            try
            {
                var info = new DirectoryInfo(directory);
                _logFiles = info.Exists
                    ? info.GetFiles($"*{LogFormat.Extension}").OrderByDescending(f => f.LastWriteTimeUtc).Take(MaxListedLogs).ToArray()
                    : [];
            }
            catch (Exception ex)
            {
                _status = $"Listing logs failed: {ex.Message}";
            }
        });
    }

    private void Dump(string path)
    {
        _status = $"Dumping {Path.GetFileName(path)}...";
        var overrides = new Dictionary<string, PacketKind>(_config.OpcodeOverrides);
        _ = Task.Run(async () =>
        {
            try
            {
                var output = await LogDumper.DumpToTextAsync(path, overrides).ConfigureAwait(false);
                _status = $"Dumped to {output}";
            }
            catch (Exception ex)
            {
                _status = $"Dump failed: {ex.Message}";
                Service.Log.Error(ex, $"Dumping {path} failed");
            }
        });
    }

    private void OpenInExplorer(string directory) => Task.Run(() =>
    {
        try
        {
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _status = $"Opening folder failed: {ex.Message}";
        }
    });
}
