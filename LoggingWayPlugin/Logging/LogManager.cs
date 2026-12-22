using Dalamud.Game.DutyState;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using System.IO;

namespace LoggingWayPlugin.Logging;

// Owns the raw log session: one file per duty instance (or per zone with LogAllZones), rotated on territory change
public sealed class LogManager : IDisposable
{
    private readonly Configuration _config;
    private readonly PacketCapture _capture;
    private readonly string _defaultDirectory;
    private LogWriter? _writer;
    private uint _territoryType;
    private uint _cfcId;

    public LogWriter? CurrentSession => _writer;
    public string? CurrentLogPath => _writer?.FilePath;
    public bool IsCaptureAvailable => _capture.IsHooked;
    // Manual sessions survive zone changes and config refreshes until stopped by hand
    public bool IsManualSession { get; private set; }

    public string LogDirectory => string.IsNullOrWhiteSpace(_config.LogDirectory) ? _defaultDirectory : _config.LogDirectory;

    public LogManager(Configuration config, PacketCapture capture)
    {
        _config = config;
        _capture = capture;
        _defaultDirectory = Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "logs");

        Service.ClientState.TerritoryChanged += OnTerritoryChanged;
        Service.DutyState.DutyStarted += OnDutyStarted;
        Service.DutyState.DutyRecommenced += OnDutyRecommenced;
        Service.DutyState.DutyWiped += OnDutyWiped;
        Service.DutyState.DutyCompleted += OnDutyCompleted;

        if (config.KeepRawLogsDays > 0)
        {
            var directory = LogDirectory;
            var cutoff = DateTime.UtcNow - TimeSpan.FromDays(config.KeepRawLogsDays);
            _ = Task.Run(() => Prune(directory, cutoff));
        }

        // Plugin loaded while already inside a duty
        _ = Service.Framework.RunOnFrameworkThread(() => OnTerritoryChanged(Service.ClientState.TerritoryType));
    }

    // Only our own extensions, the log folder can be one the user shares with other files. Dumps go with their log
    private static void Prune(string directory, DateTime cutoff)
    {
        try
        {
            if (!Directory.Exists(directory))
                return;
            var deleted = 0;
            foreach (var pattern in new[] { "*" + LogFormat.Extension, "*" + LogFormat.Extension + ".txt" })
            {
                foreach (var path in Directory.EnumerateFiles(directory, pattern))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(path) >= cutoff)
                            continue;
                        File.Delete(path);
                        deleted++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Service.Log.Warning($"Could not delete old raw log {path}: {ex.Message}");
                    }
                }
            }
            if (deleted > 0)
                Service.Log.Information($"Deleted {deleted} raw log file(s) older than {cutoff.ToLocalTime():yyyy-MM-dd}");
        }
        catch (Exception ex)
        {
            Service.Log.Warning(ex, "Could not prune old raw logs");
        }
    }

    public void Dispose()
    {
        Service.ClientState.TerritoryChanged -= OnTerritoryChanged;
        Service.DutyState.DutyStarted -= OnDutyStarted;
        Service.DutyState.DutyRecommenced -= OnDutyRecommenced;
        Service.DutyState.DutyWiped -= OnDutyWiped;
        Service.DutyState.DutyCompleted -= OnDutyCompleted;
        CloseSession();
    }

    // Applies config changes without waiting for the next zone change
    public void Refresh()
    {
        if (!IsManualSession)
            OnTerritoryChanged(Service.ClientState.TerritoryType);
    }

    public string StartManual()
    {
        CloseSession();
        OpenSession(manual: true);
        WriteTerritory();
        return _writer!.FilePath;
    }

    public void Stop() => CloseSession();

    // Closes the current file and continues in a new one with the same mode
    public string? Split()
    {
        if (_writer == null)
            return null;
        var manual = IsManualSession;
        CloseSession();
        OpenSession(manual);
        WriteTerritory();
        return _writer!.FilePath;
    }

    public int? WriteActorSnapshot(string reason)
    {
        if (_writer == null)
            return null;
        var snapshot = ActorSnapshots.Capture(reason);
        _writer.Write(snapshot);
        return snapshot.Actors.Length;
    }

    public bool AddMarker(string text)
    {
        if (_writer == null)
            return false;
        _writer.Write(new MarkerRecord { TimestampMs = DateTime.UtcNow.ToUnixTimeMilliseconds(), Text = text });
        return true;
    }

    private static unsafe uint CurrentCfcId()
    {
        var gameMain = GameMain.Instance();
        return gameMain == null ? 0u : gameMain->CurrentContentFinderConditionId;
    }

    private void OnTerritoryChanged(uint territoryType)
    {
        _territoryType = territoryType;
        // GameMain may not have the CFC yet when the territory event fires, the sheet is the fallback
        _cfcId = CurrentCfcId();
        if (_cfcId == 0)
            _cfcId = Service.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(territoryType)?.ContentFinderCondition.RowId ?? 0;

        if (IsManualSession)
        {
            WriteTerritory();
            return;
        }

        CloseSession();
        if (territoryType == 0 || !_config.EnableRawLogging || !_capture.IsHooked)
            return;
        if (_cfcId == 0 && !_config.LogAllZones)
            return;

        OpenSession(manual: false);
        WriteTerritory();
    }

    private void WriteTerritory() => _writer?.Write(new TerritoryRecord
    {
        TimestampMs = DateTime.UtcNow.ToUnixTimeMilliseconds(),
        TerritoryType = _territoryType,
        CfcId = _cfcId,
    });

    private void OpenSession(bool manual)
    {
        var now = DateTime.UtcNow;
        var captureId = Guid.NewGuid();
        var header = new LogHeader
        {
            CaptureId = captureId.ToString(),
            StartedAtMs = now.ToUnixTimeMilliseconds(),
            PluginVersion = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? string.Empty,
            GameVersion = _capture.GameVersion,
            ExpansionVersions = Service.DataManager.GameData.Repositories.Values
                .OrderBy(r => r.ExpansionId)
                .Select(r => r.Version)
                .ToArray(),
            ClientLanguage = Service.ClientState.ClientLanguage.ToString(),
            Deobfuscated = _capture.CanDeobfuscate,
        };

        var path = Path.Combine(LogDirectory, $"{now:yyyyMMdd-HHmmss}_{captureId:N}{LogFormat.Extension}");
        _writer = new LogWriter(path, header);
        IsManualSession = manual;
        _capture.PacketCaptured += _writer.Write;
        _writer.Write(ActorSnapshots.Capture("session start"));
        Service.Log.Debug($"Raw log session started ({(manual ? "manual" : "auto")}): {path}");
    }

    private void CloseSession()
    {
        if (_writer == null)
            return;
        _capture.PacketCaptured -= _writer.Write;
        _writer.Dispose();
        Service.Log.Debug($"Raw log session closed: {_writer.FilePath}, {_writer.RecordsWritten} records");
        _writer = null;
        IsManualSession = false;
    }

    private void WriteDuty(DutyEventKind kind, IDutyStateEventArgs args) => _writer?.Write(new DutyRecord
    {
        TimestampMs = DateTime.UtcNow.ToUnixTimeMilliseconds(),
        Kind = kind,
        TerritoryType = args.TerritoryType.RowId,
        CfcId = CurrentCfcId(),
    });

    private void OnDutyStarted(IDutyStateEventArgs args) => WriteDuty(DutyEventKind.Started, args);
    private void OnDutyRecommenced(IDutyStateEventArgs args) => WriteDuty(DutyEventKind.Recommenced, args);
    private void OnDutyWiped(IDutyStateEventArgs args) => WriteDuty(DutyEventKind.Wiped, args);
    private void OnDutyCompleted(IDutyStateEventArgs args) => WriteDuty(DutyEventKind.Completed, args);
}
