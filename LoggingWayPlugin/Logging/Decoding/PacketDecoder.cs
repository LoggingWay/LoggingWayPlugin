using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using LoggingWayPlugin.Events;
using LoggingWayPlugin.Game;
using Unscrambler.Constants;
using Action = Lumina.Excel.Sheets.Action;
using Status = Lumina.Excel.Sheets.Status;

namespace LoggingWayPlugin.Logging.Decoding;

// Values are persisted in Configuration.OpcodeOverrides, never renumber. Names follow the community opcode tables
public enum PacketKind
{
    None = 0,
    ActionEffect = 1,
    ActorControl = 2,
    ActorControlTarget = 3,
    StatusEffectList = 4,
    EffectResult = 5,
    ActionRequest = 6,
    UpdateHpMpTp = 7,
    ActorGauge = 8,
    HaterList = 9,
    HateList = 10,
    Ping = 11,
    Pong = 12,
    UpdatePositionHandler = 13,
    ActorControlSelf = 14,
    UpdateClassInfo = 15,
    FirstAttack = 16,
    ClientTrigger = 17,
    ActorCast = 18,
}

public enum KindSource
{
    // Set by hand in the debug window
    Override,
    // Opcode name shipped by Unscrambler for this game version
    Unscrambler,
    // Vendored community opcode table, see OpcodeTable
    OpcodeTable,
    // Identified from our own captures, see InferredOpcodes
    Inferred,
}

public sealed class DecodedPacket
{
    public required string Name { get; init; }
    public required PacketKind Kind { get; init; }
    public required KindSource Source { get; init; }
    public string Summary { get; set; } = string.Empty;
    public List<(string Field, string Value)> Fields { get; } = [];
    public List<NarrativeEvent> Events { get; } = [];
    // Payload shorter than the layout expects, usually a stale opcode after a patch
    public bool SizeMismatch { get; set; }
}

// Layouts were checked against a 2026.11.25 capture and cross-referenced with FFXIV-Packet-Dissector (Sapphire derived).
// Where the two disagree the capture wins, those spots are commented
public sealed class PacketDecoder
{
    private const int IpcHeaderSize = 16;

    // Our own findings that the opcode table lacks or gets wrong. Checked before the table
    private static readonly Dictionary<string, Dictionary<(PacketDirection, ushort), PacketKind>> InferredOpcodes = new()
    {
        ["2026.11.25.0000.0000"] = new()
        {
            // The table calls this Init, but it echoes the Ping client tick ~200ms later, every time
            [(PacketDirection.Rx, 0x031E)] = PacketKind.Pong,
        },
    };

    // Not in Game.ActorControlCategory, names from Sapphire's ActorControlType via FFXIV-Packet-Dissector
    private static readonly Dictionary<uint, string> ExtraActorControlCategories = new()
    {
        [0x0] = "ToggleWeapon",
        // From Sapphire, matches captures: 1 on the first swing, 0 when combat ends
        [0x1] = "AutoAttack?",
        [0x2] = "SetStatus",
        [0x3] = "CastStart",
        [0x4] = "ToggleAggro",
        [0xD] = "HpSetStat",
        [0xE] = "DeathAnimation",
        [0x11] = "ActionStart",
        [0x17] = "HPFloatingText",
        [0x32] = "SetTarget",
        [0x64] = "DirectorInit",
        [0x65] = "DirectorClear",
        [0x6A] = "DirectorEObjMod",
        [0x150] = "WeeklyIntervalUpdateTime",
        [0x1F4] = "SetTitle",
        [0x1F8] = "SetStatusIcon",
    };

    private static readonly Dictionary<uint, string> ClientTriggerCommands = new()
    {
        [505] = "PoseChange",
        [506] = "PoseReapply",
        [507] = "PoseCancel",
    };

    private static readonly ConcurrentDictionary<uint, string> ActionNameCache = new();
    private static readonly ConcurrentDictionary<uint, string> StatusNameCache = new();

    private readonly Dictionary<string, PacketKind> _overrides;
    private readonly System.Action? _overridesChanged;
    private readonly Dictionary<ushort, string> _unscramblerNames = [];
    private readonly IReadOnlyDictionary<(PacketDirection, ushort), string> _opcodeTable;
    private readonly Dictionary<(PacketDirection, ushort), PacketKind> _inferred;
    private readonly Func<uint, string?> _actionLookup;
    private readonly Func<uint, string?> _statusLookup;

    public string GameVersion { get; }
    public bool HasOpcodeTable => _opcodeTable.Count > 0;

    // Background users (dumps) must pass a copy of the overrides, the live dictionary is edited from the UI.
    // Sheet lookups default to Dalamud's data manager, pass Lumina-backed ones to decode outside the game
    public PacketDecoder(string gameVersion, Dictionary<string, PacketKind> overrides, System.Action? overridesChanged = null,
                         Func<uint, string?>? actionLookup = null, Func<uint, string?>? statusLookup = null)
    {
        GameVersion = gameVersion;
        _overrides = overrides;
        _overridesChanged = overridesChanged;
        _actionLookup = actionLookup ?? (id => Service.DataManager.GetExcelSheet<Action>().GetRowOrDefault(id)?.Name.ToString());
        _statusLookup = statusLookup ?? (id => Service.DataManager.GetExcelSheet<Status>().GetRowOrDefault(id)?.Name.ToString());
        _inferred = InferredOpcodes.GetValueOrDefault(gameVersion) ?? [];
        _opcodeTable = OpcodeTable.ForGameVersion(gameVersion);
        try
        {
            foreach (var (name, opcode) in VersionConstants.ForGameVersion(gameVersion).ObfuscatedOpcodes)
                _unscramblerNames[(ushort)opcode] = name;
        }
        catch (Exception)
        {
            // Unsupported version, the other sources still apply
        }
    }

    public static IReadOnlyList<PacketKind> AllKinds { get; } = Enum.GetValues<PacketKind>();

    public (PacketKind Kind, KindSource Source, string? Name) Resolve(PacketDirection direction, ushort opcode)
    {
        if (_overrides.TryGetValue(OverrideKey(direction, opcode), out var overridden))
            return (overridden, KindSource.Override, overridden == PacketKind.None ? null : overridden.ToString());

        // Unscrambler names only cover server packets, Tx opcodes are a separate space
        if (direction == PacketDirection.Rx && _unscramblerNames.TryGetValue(opcode, out var name))
            return (KindFromName(name), KindSource.Unscrambler, name);

        if (_inferred.TryGetValue((direction, opcode), out var kind))
            return (kind, KindSource.Inferred, kind.ToString());

        if (_opcodeTable.TryGetValue((direction, opcode), out name))
            return (KindFromName(name), KindSource.OpcodeTable, name);

        return (PacketKind.None, KindSource.Inferred, null);
    }

    public void SetOverride(PacketDirection direction, ushort opcode, PacketKind? kind)
    {
        var key = OverrideKey(direction, opcode);
        if (kind == null)
            _overrides.Remove(key);
        else
            _overrides[key] = kind.Value;
        _overridesChanged?.Invoke();
    }

    public int ClearOverrides()
    {
        var keys = _overrides.Keys.Where(k => k.StartsWith(GameVersion + "|", StringComparison.Ordinal)).ToList();
        foreach (var key in keys)
            _overrides.Remove(key);
        _overridesChanged?.Invoke();
        return keys.Count;
    }

    public int OverrideCount => _overrides.Keys.Count(k => k.StartsWith(GameVersion + "|", StringComparison.Ordinal));

    private string OverrideKey(PacketDirection direction, ushort opcode) => $"{GameVersion}|{direction}|{opcode:X4}";

    // Unscrambler says ActionEffect01..32, the opcode table says Effect and AoeEffect8..32
    private static PacketKind KindFromName(string name) =>
        name.StartsWith("ActionEffect", StringComparison.Ordinal) || name == "Effect" || name.StartsWith("AoeEffect", StringComparison.Ordinal)
            ? PacketKind.ActionEffect
            : Enum.TryParse<PacketKind>(name, out var kind) ? kind : PacketKind.None;

    // Returns null for opcodes nothing is known about. Known names without a decoder come back with only Name set.
    // actorName resolves entity ids, it may return null
    public DecodedPacket? Decode(PacketRecord packet, Func<uint, string?> actorName)
    {
        var (kind, source, name) = Resolve(packet.Direction, packet.Opcode);
        if (name == null)
            return null;

        var decoded = new DecodedPacket { Name = name, Kind = kind, Source = source };
        var payload = packet.Data.Length > IpcHeaderSize ? packet.Data.AsSpan(IpcHeaderSize) : [];
        var ctx = new Context(decoded, payload, actorName, packet.SourceActor);
        try
        {
            switch (kind)
            {
                case PacketKind.ActionEffect: DecodeActionEffect(ctx, name); break;
                case PacketKind.ActorControl: DecodeActorControl(ctx); break;
                case PacketKind.ActorControlSelf: DecodeActorControlSelf(ctx); break;
                case PacketKind.ActorControlTarget: DecodeActorControlTarget(ctx); break;
                case PacketKind.StatusEffectList: DecodeStatusEffectList(ctx); break;
                case PacketKind.EffectResult: DecodeEffectResult(ctx); break;
                case PacketKind.ActionRequest: DecodeActionRequest(ctx); break;
                case PacketKind.UpdateHpMpTp: DecodeUpdateHpMpTp(ctx); break;
                case PacketKind.ActorGauge: DecodeActorGauge(ctx); break;
                case PacketKind.HaterList: DecodeEnmityList(ctx, 32); break;
                case PacketKind.HateList: DecodeEnmityList(ctx, 8); break;
                case PacketKind.Ping: DecodePing(ctx); break;
                case PacketKind.Pong: DecodePong(ctx); break;
                case PacketKind.UpdatePositionHandler: DecodeUpdatePositionHandler(ctx); break;
                case PacketKind.UpdateClassInfo: DecodeUpdateClassInfo(ctx); break;
                case PacketKind.FirstAttack: DecodeFirstAttack(ctx); break;
                case PacketKind.ClientTrigger: DecodeClientTrigger(ctx); break;
                case PacketKind.ActorCast: DecodeActorCast(ctx); break;
            }
        }
        catch (Exception ex)
        {
            decoded.Summary = $"decode error: {ex.Message}";
        }
        return decoded;
    }

    private readonly ref struct Context(DecodedPacket decoded, ReadOnlySpan<byte> payload, Func<uint, string?> actorName, uint source)
    {
        public readonly DecodedPacket Decoded = decoded;
        public readonly ReadOnlySpan<byte> P = payload;
        public readonly Func<uint, string?> ActorName = actorName;
        // Actor the packet is about, from the element header
        public readonly uint Source = source;

        public void Event(EventCategory category, string text, uint target = 0, uint actionId = 0, ushort sourceSequence = 0, uint globalSequence = 0) =>
            Decoded.Events.Add(new NarrativeEvent
            {
                Category = category,
                Text = text,
                Source = Source,
                Target = target,
                ActionId = actionId,
                SourceSequence = sourceSequence,
                GlobalSequence = globalSequence,
            });

        public bool Require(int size)
        {
            if (P.Length >= size)
                return true;
            Decoded.SizeMismatch = true;
            Decoded.Summary = $"payload is {P.Length} bytes, layout needs {size}. Stale opcode?";
            return false;
        }

        public byte U8(int o) => P[o];
        public ushort U16(int o) => BinaryPrimitives.ReadUInt16LittleEndian(P[o..]);
        public uint U32(int o) => BinaryPrimitives.ReadUInt32LittleEndian(P[o..]);
        public float F32(int o) => BinaryPrimitives.ReadSingleLittleEndian(P[o..]);

        public string Actor(uint id)
        {
            if (id is 0 or 0xE0000000)
                return "none";
            var name = ActorName(id);
            return string.IsNullOrEmpty(name) ? $"{id:X8}" : $"{name} ({id:X8})";
        }

        public void Field(string field, object value) => Decoded.Fields.Add((field, value.ToString() ?? string.Empty));
    }

    public string ActionLabel(uint id) => ActionName(id);

    private string ActionName(uint id) => ActionNameCache.GetOrAdd(id, i => Label(_actionLookup(i), i));
    private string StatusName(uint id) => StatusNameCache.GetOrAdd(id, i => Label(_statusLookup(i), i));
    private static string Label(string? name, uint id) => string.IsNullOrEmpty(name) ? $"#{id}" : $"{name} #{id}";

    // Network rotation is a u16 spread over -pi..pi
    private static float Rotation(ushort raw) => raw / 65535f * MathF.Tau - MathF.PI;

    private void DecodeActionEffect(Context c, string name)
    {
        const int effectsOffset = 0x2A;
        if (!c.Require(0x78))
            return;
        // Target capacity is the trailing number of the name (ActionEffect08, AoeEffect8), plain Effect is single target
        var digits = name.AsSpan(name.TrimEnd("0123456789".ToCharArray()).Length);
        var capacity = int.TryParse(digits, out var n) && n > 0 ? n : 1;
        // Ids sit in 8 byte slots after the effects. For single target the upper half holds flags
        var targetIdsOffset = (effectsOffset + capacity * 64 + 7) & ~7;
        var actionId = c.U32(0x08);
        var targets = Math.Min(c.U8(0x21), capacity);
        if (!c.Require(targetIdsOffset + capacity * 8))
            return;

        c.Field("Action", ActionName(actionId));
        c.Field("Animation target", c.Actor(c.U32(0x00)));
        c.Field("Global sequence", c.U32(0x0C));
        c.Field("Source sequence", c.U16(0x18));
        c.Field("Animation lock", $"{c.F32(0x10):0.00}s");
        c.Field("Ballista/other target", c.Actor(c.U32(0x14)));
        c.Field("Rotation", $"{Rotation(c.U16(0x1A)):0.000} rad");
        c.Field("Animation id", c.U16(0x1C));
        c.Field("Variation", c.U8(0x1E));
        c.Field("Display type", c.U8(0x1F) switch { 0 => "HideActionName", 1 => "ShowActionName", 2 => "ShowItemName", var v => v.ToString() });
        c.Field("Targets", $"{targets} (capacity {capacity})");
        if (capacity == 1)
            c.Field("Effect flags", $"0x{c.U32(targetIdsOffset + 4):X}");

        var caster = c.Actor(c.Source);
        var action = ActionName(actionId);
        c.Event(EventCategory.Action, $"{caster} uses {action} on {targets} target(s)", c.U32(0x00), actionId, c.U16(0x18), c.U32(0x0C));

        var summary = new StringBuilder(action);
        for (var t = 0; t < targets; t++)
        {
            var targetId = c.U32(targetIdsOffset + t * 8);
            var target = c.Actor(targetId);
            var effects = new List<string>();
            for (var e = 0; e < 8; e++)
            {
                var o = effectsOffset + t * 64 + e * 8;
                var type = c.U8(o);
                if (type == 0)
                    continue;
                effects.Add(DescribeEffect(type, c.U8(o + 1), c.U8(o + 2), c.U8(o + 3), c.U8(o + 4), c.U8(o + 5), c.U16(o + 6)));
                NarrateEffect(c, caster, target, targetId, action, actionId, type, c.U8(o + 1), c.U8(o + 2), c.U8(o + 4), c.U8(o + 5), c.U16(o + 6));
            }
            if (effects.Count == 0)
                c.Event(EventCategory.Other, $"{caster}'s {action} has no effect on {target}", targetId, actionId);
            c.Field($"Target {t}", $"{target}: {string.Join(", ", effects)}");
            summary.Append(t == 0 ? " -> " : " | ").Append(target).Append(": ").Append(string.Join(", ", effects));
        }
        c.Decoded.Summary = summary.ToString();
    }

    // Entry bytes: type, severity, param, bonusPercent, extendValue, flags, value u16
    private string DescribeEffect(byte type, byte severity, byte param, byte bonusPercent, byte extendValue, byte flags, ushort raw) =>
        DescribeEffectValue(type, severity, param, bonusPercent, extendValue, flags, raw) + ((flags & EffectOnSourceFlag) != 0 ? " [on caster]" : string.Empty);

    private string DescribeEffectValue(byte type, byte severity, byte param, byte bonusPercent, byte extendValue, byte flags, ushort raw)
    {
        // Values over 65535 spill their high byte into extendValue
        var value = raw + ((flags & 0x40) != 0 ? (uint)extendValue << 16 : 0u);
        var kind = Enum.IsDefined(typeof(ActionEffectType), type) ? ((ActionEffectType)type).ToString() : $"Type{type}";
        return (ActionEffectType)type switch
        {
            ActionEffectType.Damage or ActionEffectType.BlockedDamage or ActionEffectType.ParriedDamage =>
                $"{kind} {value}{((severity & 0x20) != 0 ? " crit" : string.Empty)}{((severity & 0x40) != 0 ? " DH" : string.Empty)} ({(DamageType)(param & 0xF)})"
                + (bonusPercent != 0 ? $" +{bonusPercent}%" : string.Empty),
            // Heal crit sits in param, unlike damage (matches EncounterRecorder and LiveMeter, unverified against a capture)
            ActionEffectType.Heal => $"Heal {value}{((param & 0x20) != 0 ? " crit" : string.Empty)}",
            ActionEffectType.ApplyStatusEffectTarget or ActionEffectType.ApplyStatusEffectSource
                or ActionEffectType.LoseStatusEffectTarget or ActionEffectType.LoseStatusEffectSource => $"{kind} {StatusName(value)}",
            // Sapphire/the dissector put StartActionCombo at 28, captures show 27 carrying the combo action id
            ActionEffectType.StartActionCombo => $"Combo {ActionName(value)}",
            _ => $"{kind} {value}",
        };
    }

    // Effects listed under a target can apply to the caster instead, flagged with 0x80 (Blood Weapon MP, Souleater's heal)
    private const byte EffectOnSourceFlag = 0x80;

    private void NarrateEffect(Context c, string caster, string target, uint targetId, string action, uint actionId,
                               byte type, byte severity, byte param, byte extendValue, byte flags, ushort raw)
    {
        var value = raw + ((flags & 0x40) != 0 ? (uint)extendValue << 16 : 0u);
        if ((flags & EffectOnSourceFlag) != 0)
        {
            target = caster;
            targetId = c.Source;
        }
        var recipient = target == caster ? "themselves" : target;
        switch ((ActionEffectType)type)
        {
            case ActionEffectType.Damage or ActionEffectType.BlockedDamage or ActionEffectType.ParriedDamage:
                var hit = ((severity & 0x20) != 0, (severity & 0x40) != 0) switch
                {
                    (true, true) => " (crit, direct hit)",
                    (true, false) => " (crit)",
                    (false, true) => " (direct hit)",
                    _ => string.Empty,
                };
                var mitigated = (ActionEffectType)type switch
                {
                    ActionEffectType.BlockedDamage => " [blocked]",
                    ActionEffectType.ParriedDamage => " [parried]",
                    _ => string.Empty,
                };
                c.Event(EventCategory.Damage, $"{caster} hits {target} for {value:N0} {((DamageType)(param & 0xF)).ToString().ToLowerInvariant()} damage{hit}{mitigated} with {action}", targetId, actionId);
                break;
            case ActionEffectType.Miss:
                c.Event(EventCategory.Damage, $"{caster} misses {target} with {action}", targetId, actionId);
                break;
            case ActionEffectType.FullResist:
                c.Event(EventCategory.Damage, $"{target} fully resists {caster}'s {action}", targetId, actionId);
                break;
            case ActionEffectType.Invulnerable:
                c.Event(EventCategory.Damage, $"{target} is invulnerable to {caster}'s {action}", targetId, actionId);
                break;
            case ActionEffectType.Heal:
                c.Event(EventCategory.Heal, $"{caster} heals {recipient} for {value:N0}{((param & 0x20) != 0 ? " (crit)" : string.Empty)} with {action}", targetId, actionId);
                break;
            case ActionEffectType.ApplyStatusEffectTarget:
                c.Event(EventCategory.Status, $"{target} gains {StatusName(value)} from {caster}'s {action}", targetId, actionId);
                break;
            case ActionEffectType.ApplyStatusEffectSource:
                c.Event(EventCategory.Status, $"{caster} gains {StatusName(value)} from {action}", c.Source, actionId);
                break;
            case ActionEffectType.LoseStatusEffectTarget:
                c.Event(EventCategory.Status, $"{target} loses {StatusName(value)} to {caster}'s {action}", targetId, actionId);
                break;
            case ActionEffectType.LoseStatusEffectSource:
                c.Event(EventCategory.Status, $"{caster} loses {StatusName(value)} using {action}", c.Source, actionId);
                break;
            case ActionEffectType.MpGain or ActionEffectType.MpLoss or ActionEffectType.TpGain or ActionEffectType.TpLoss:
                var resource = (ActionEffectType)type switch
                {
                    ActionEffectType.MpGain => $"gains {value:N0} MP",
                    ActionEffectType.MpLoss => $"loses {value:N0} MP",
                    ActionEffectType.TpGain => $"gains {value:N0} TP",
                    _ => $"loses {value:N0} TP",
                };
                c.Event(EventCategory.Resource, target == caster ? $"{caster} {resource} from {action}" : $"{target} {resource} from {caster}'s {action}", targetId, actionId);
                break;
            case ActionEffectType.StartActionCombo:
                c.Event(EventCategory.Other, $"{caster}'s combo continues after {ActionName(value)}", targetId, actionId);
                break;
            default:
                var kind = Enum.IsDefined(typeof(ActionEffectType), type) ? ((ActionEffectType)type).ToString() : $"effect type {type}";
                c.Event(EventCategory.Other, $"{caster}'s {action} applies {kind} ({value}) to {recipient}", targetId, actionId);
                break;
        }
    }

    private void NarrateActorControl(Context c, uint category, uint p1, uint p2, uint p3, uint p4)
    {
        var actor = c.Actor(c.Source);
        switch ((ActorControlCategory)category)
        {
            case ActorControlCategory.GainEffect:
                c.Event(EventCategory.Status, $"{actor} gains {StatusName(p1)} (param {p2}){From(c, p3)}", c.Source);
                return;
            case ActorControlCategory.LoseEffect:
                c.Event(EventCategory.Status, $"{actor} loses {StatusName(p1)}{From(c, p3)}", c.Source);
                return;
            case ActorControlCategory.UpdateEffect:
                c.Event(EventCategory.Status, $"{actor}'s {StatusName(p1)} updates (param {p2}){From(c, p3)}", c.Source);
                return;
            case ActorControlCategory.DoT:
                c.Event(EventCategory.Damage, $"{actor} takes {p2:N0} damage over time", c.Source);
                return;
            case ActorControlCategory.HoT:
                c.Event(EventCategory.Heal, p1 != 0
                    ? $"{actor} recovers {p2:N0} HP from {StatusName(p1)}{(p4 == 1 ? " (crit)" : string.Empty)}"
                    : $"{actor} recovers {p2:N0} HP over time", c.Source);
                return;
            case ActorControlCategory.Death:
                c.Event(EventCategory.Combat, $"{actor} is defeated{(p1 is not (0 or 0xE0000000) ? $" by {c.Actor(p1)}" : string.Empty)}", c.Source);
                return;
            case ActorControlCategory.CancelAbility:
                c.Event(EventCategory.Cast, $"{actor}'s cast is interrupted", c.Source);
                return;
        }
        switch (category)
        {
            case 0x0:
                c.Event(EventCategory.Combat, $"{actor} {(p1 != 0 ? "draws" : "sheathes")} their weapon", c.Source);
                break;
            case 0x1:
                c.Event(EventCategory.Combat, $"{actor} {(p1 != 0 ? "starts" : "stops")} auto-attacking", c.Source);
                break;
            case 0x4:
                c.Event(EventCategory.Combat, $"{actor} {(p1 != 0 ? "enters" : "leaves")} combat", c.Source);
                break;
            case 0x11:
                c.Event(EventCategory.Action, $"{actor} puts {ActionName(p2)} on a {p3 / 100f:0.00}s recast (group {p1})", c.Source, p2);
                break;
            case 0x32:
                c.Event(EventCategory.Target, p1 is 0 or 0xE0000000 ? $"{actor} clears their target" : $"{actor} targets {c.Actor(p1)}", p1);
                break;
            default:
                c.Event(EventCategory.Other, $"{actor}: {DescribeActorControl(category, p1, p2, p3, p4, c)}", c.Source);
                break;
        }
    }

    private static string From(Context c, uint source) => source is 0 or 0xE0000000 ? string.Empty : $" from {c.Actor(source)}";

    private static string CategoryName(uint category) =>
        Enum.IsDefined(typeof(ActorControlCategory), category) ? ((ActorControlCategory)category).ToString()
        : ExtraActorControlCategories.TryGetValue(category, out var name) ? name
        : $"0x{category:X}";

    private string DescribeActorControl(uint category, uint p1, uint p2, uint p3, uint p4, Context c) => (ActorControlCategory)category switch
    {
        ActorControlCategory.GainEffect or ActorControlCategory.LoseEffect or ActorControlCategory.UpdateEffect =>
            $"{CategoryName(category)} {StatusName(p1)} param={p2} source={c.Actor(p3)}",
        ActorControlCategory.DoT => $"DoT {p2}",
        ActorControlCategory.HoT => p1 != 0 ? $"HoT {StatusName(p1)} {p2}{(p4 == 1 ? " crit" : string.Empty)}" : $"HoT {p2}",
        ActorControlCategory.Death => $"Death, killer {c.Actor(p1)}",
        _ => category switch
        {
            0x0 => p1 != 0 ? "ToggleWeapon drawn" : "ToggleWeapon sheathed",
            0x4 => p1 != 0 ? "ToggleAggro in combat" : "ToggleAggro out of combat",
            // Captures show the action in p2 and its recast in centiseconds in p3
            0x11 => $"ActionStart {ActionName(p2)} recast {p3 / 100f:0.00}s group {p1}",
            0x32 => $"SetTarget {c.Actor(p1)}",
            _ => $"{CategoryName(category)} {p1:X} {p2:X} {p3:X} {p4:X}",
        },
    };

    private static void ParamFields(Context c, int count)
    {
        for (var i = 0; i < count; i++)
            c.Field($"Param {i + 1}", $"0x{c.U32(4 + i * 4):X} ({c.U32(4 + i * 4)})");
    }

    private void DecodeActorControl(Context c)
    {
        if (!c.Require(24))
            return;
        var category = c.U16(0);
        c.Field("Category", $"{CategoryName(category)} (0x{category:X})");
        ParamFields(c, 5);
        c.Decoded.Summary = DescribeActorControl(category, c.U32(4), c.U32(8), c.U32(12), c.U32(16), c);
        NarrateActorControl(c, category, c.U32(4), c.U32(8), c.U32(12), c.U32(16));
    }

    private void DecodeActorControlSelf(Context c)
    {
        if (!c.Require(32))
            return;
        var category = c.U16(0);
        c.Field("Category", $"{CategoryName(category)} (0x{category:X})");
        ParamFields(c, 7);
        c.Decoded.Summary = DescribeActorControl(category, c.U32(4), c.U32(8), c.U32(12), c.U32(16), c);
        NarrateActorControl(c, category, c.U32(4), c.U32(8), c.U32(12), c.U32(16));
    }

    private void DecodeActorControlTarget(Context c)
    {
        if (!c.Require(32))
            return;
        var category = c.U16(0);
        var target = c.Actor(c.U32(24));
        c.Field("Category", $"{CategoryName(category)} (0x{category:X})");
        ParamFields(c, 5);
        c.Field("Target", target);
        c.Decoded.Summary = category == 0x32
            ? $"SetTarget {target}"
            : $"{DescribeActorControl(category, c.U32(4), c.U32(8), c.U32(12), c.U32(16), c)} -> {target}";
        if (category == 0x32)
            c.Event(EventCategory.Target, c.U32(24) is 0 or 0xE0000000 ? $"{c.Actor(c.Source)} clears their target" : $"{c.Actor(c.Source)} targets {target}", c.U32(24));
        else
            c.Event(EventCategory.Other, $"{c.Actor(c.Source)}: {c.Decoded.Summary}", c.U32(24));
    }

    private void DecodeStatusEffectList(Context c)
    {
        if (!c.Require(20 + 30 * 12))
            return;
        c.Field("Job / level", $"{c.U8(0)} / {c.U8(2)} (synced {c.U8(1)})");
        c.Field("HP", $"{c.U32(4)}/{c.U32(8)}");
        c.Field("MP", $"{c.U16(12)}/{c.U16(14)}");
        c.Field("Shield", $"{c.U8(18)}%");
        var statuses = new List<string>();
        for (var i = 0; i < 30; i++)
        {
            var o = 20 + i * 12;
            var id = c.U16(o);
            if (id == 0)
                continue;
            // Negative until the matching EffectResult arrives
            var text = $"{StatusName(id)} param={c.U16(o + 2)} {c.F32(o + 4):0.0}s from {c.Actor(c.U32(o + 8))}";
            c.Field($"Slot {i}", text);
            statuses.Add($"{StatusName(id)} {c.F32(o + 4):0.0}s");
        }
        c.Decoded.Summary = $"HP {c.U32(4)}/{c.U32(8)}, {statuses.Count} statuses: {string.Join(", ", statuses)}";
    }

    private void DecodeEffectResult(Context c)
    {
        if (!c.Require(28))
            return;
        var count = Math.Min(c.U8(25), (byte)4);
        if (!c.Require(28 + count * 16))
            return;
        c.Field("Results", c.U8(0));
        c.Field("Global sequence", c.U32(4));
        c.Field("Actor", c.Actor(c.U32(8)));
        c.Field("HP", $"{c.U32(12)}/{c.U32(16)}");
        c.Field("MP", c.U16(20));
        c.Field("Target index", c.U8(22));
        c.Field("Job", c.U8(23));
        c.Field("Shield", $"{c.U8(24)}%");
        var entries = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var o = 28 + i * 16;
            var text = $"{StatusName(c.U16(o + 2))} param={c.U16(o + 4)} {c.F32(o + 8):0.0}s from {c.Actor(c.U32(o + 12))}";
            c.Field($"Entry {i} (slot {c.U8(o)})", text);
            entries.Add($"{StatusName(c.U16(o + 2))} {c.F32(o + 8):0.0}s");
        }
        c.Decoded.Summary = $"gseq {c.U32(4)} {c.Actor(c.U32(8))} HP {c.U32(12)}/{c.U32(16)}"
                            + (entries.Count > 0 ? $": {string.Join(", ", entries)}" : string.Empty);
        c.Event(EventCategory.Status, $"{c.Actor(c.U32(8))} is at {c.U32(12):N0}/{c.U32(16):N0} HP"
                                      + (entries.Count > 0 ? $" with {string.Join(", ", entries)}" : string.Empty),
            c.U32(8), globalSequence: c.U32(4));
    }

    // The dissector's layout (action id at 4, sequence at 8) does not match 2026.11.25 captures, the request
    // now starts with the action id. From the target id on both agree
    private void DecodeActionRequest(Context c)
    {
        if (!c.Require(28))
            return;
        var target = c.Actor(c.U32(16));
        c.Field("Action", ActionName(c.U32(0)));
        c.Field("Proc state?", c.U8(4));
        c.Field("Action type", c.U8(5));
        c.Field("Sequence", c.U16(6));
        c.Field("Rotation", $"{Rotation(c.U16(8)):0.000} rad");
        c.Field("Direction to target", $"{Rotation(c.U16(10)):0.000} rad");
        c.Field("Target", target);
        c.Field("Item source", $"slot {c.U16(24)}, container {c.U16(26)}");
        c.Decoded.Summary = $"{ActionName(c.U32(0))} seq {c.U16(6)} -> {target}";
        c.Event(EventCategory.Action, $"You request {ActionName(c.U32(0))} on {target} (seq {c.U16(6)})", c.U32(16), c.U32(0), c.U16(6));
    }

    private static void DecodeUpdateHpMpTp(Context c)
    {
        if (!c.Require(8))
            return;
        c.Field("HP", c.U32(0));
        c.Field("MP", c.U16(4));
        c.Field("TP", c.U16(6));
        c.Decoded.Summary = $"HP {c.U32(0)} MP {c.U16(4)}";
        c.Event(EventCategory.Resource, $"{c.Actor(c.Source)} is at {c.U32(0):N0} HP, {c.U16(4):N0} MP", c.Source);
    }

    private static void DecodeActorGauge(Context c)
    {
        if (!c.Require(16))
            return;
        var job = c.U8(0);
        c.Field("Job", job);
        c.Field("Raw", Convert.ToHexString(c.P[1..16]));
        // Gauge bytes are job specific, only DRK has been checked against gameplay so far
        if (job == 32)
        {
            c.Field("Blood", c.U8(2));
            c.Field("Darkside", $"{c.U16(4) / 1000f:0.0}s");
            c.Decoded.Summary = $"DRK blood {c.U8(2)}, darkside {c.U16(4) / 1000f:0.0}s";
        }
        else
        {
            c.Decoded.Summary = $"job {job}: {Convert.ToHexString(c.P[1..16])}";
        }
        c.Event(EventCategory.Resource, $"Job gauge: {c.Decoded.Summary}");
    }

    private static void DecodeEnmityList(Context c, int capacity)
    {
        if (!c.Require(4 + capacity * 8))
            return;
        var count = Math.Min((int)c.U8(0), capacity);
        var entries = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var text = $"{c.Actor(c.U32(4 + i * 8))} {c.U8(8 + i * 8)}%";
            c.Field($"#{i + 1}", text);
            entries.Add(text);
        }
        c.Decoded.Summary = count == 0 ? "empty" : string.Join(", ", entries);
        // HaterList is everything with enmity on you, HateList is the enmity table of your target
        c.Event(EventCategory.Enmity, capacity == 32
            ? $"Enemies with enmity on you: {(count == 0 ? "none" : c.Decoded.Summary)}"
            : $"Enmity table of your target: {(count == 0 ? "empty" : c.Decoded.Summary)}");
    }

    // The dissector leaves 12..28 unknown, captures show the client position and rotation there
    private static void DecodePing(Context c)
    {
        if (!c.Require(28))
            return;
        c.Field("Client tick", c.U32(0));
        c.Field("Round trip", $"{c.U32(4)} ms");
        c.Field("Position", $"{c.F32(12):0.00}, {c.F32(16):0.00}, {c.F32(20):0.00}");
        c.Field("Rotation", $"{c.F32(24):0.000} rad");
        c.Decoded.Summary = $"tick {c.U32(0)}, rtt {c.U32(4)} ms";
    }

    private static void DecodePong(Context c)
    {
        if (!c.Require(8))
            return;
        c.Field("Echoed tick", c.U32(0));
        c.Field("Unknown", c.U32(4));
        c.Decoded.Summary = $"tick {c.U32(0)}";
    }

    private static void DecodeUpdatePositionHandler(Context c)
    {
        if (!c.Require(20))
            return;
        c.Field("Rotation", $"{c.F32(0):0.000} rad");
        c.Field("Animation type / state", $"{c.U8(4)} / {c.U8(5)}");
        c.Field("Client animation / head", $"{c.U8(6)} / {c.U8(7)}");
        c.Field("Position", $"{c.F32(8):0.00}, {c.F32(12):0.00}, {c.F32(16):0.00}");
        c.Decoded.Summary = $"{c.F32(8):0.00}, {c.F32(12):0.00}, {c.F32(16):0.00} rot {c.F32(0):0.00}";
    }

    private static void DecodeUpdateClassInfo(Context c)
    {
        if (!c.Require(16))
            return;
        c.Field("Job", c.U8(0));
        c.Field("Level", $"{c.U16(2)} (synced {c.U8(1)})");
        c.Field("Next level index", c.U32(4));
        c.Field("Current exp", c.U32(8));
        c.Field("Rested exp", c.U32(12));
        c.Decoded.Summary = $"job {c.U8(0)} lv {c.U16(2)}, exp {c.U32(8)}, rested {c.U32(12)}";
        c.Event(EventCategory.Other, $"Class info: {c.Decoded.Summary}");
    }

    private static void DecodeFirstAttack(Context c)
    {
        if (!c.Require(12))
            return;
        c.Field("Type", c.U8(0));
        c.Field("Actor", c.Actor(c.U32(8)));
        c.Decoded.Summary = $"claimed by {c.Actor(c.U32(8))}";
        c.Event(EventCategory.Combat, $"{c.Actor(c.Source)} is claimed by {c.Actor(c.U32(8))}", c.U32(8));
    }

    private static void DecodeClientTrigger(Context c)
    {
        if (!c.Require(32))
            return;
        var command = c.U16(0);
        var name = ClientTriggerCommands.GetValueOrDefault(command) ?? $"command {command}";
        c.Field("Command", $"{name} ({command}, 0x{command:X})");
        for (var i = 0; i < 5; i++)
            c.Field($"Param {i + 1}", c.U32(4 + i * 4));
        c.Field("Param 6", $"0x{BinaryPrimitives.ReadUInt64LittleEndian(c.P[24..]):X}");
        c.Decoded.Summary = $"{name} {c.U32(4)} {c.U32(8)} {c.U32(12)}";
    }

    // Layout from the dissector, not seen in a capture yet
    private void DecodeActorCast(Context c)
    {
        if (!c.Require(30))
            return;
        var target = c.Actor(c.U32(12));
        c.Field("Action", ActionName(c.U16(0)));
        c.Field("Skill type", c.U8(2) switch { 1 => "Normal", 2 => "ItemAction", 13 => "MountSkill", var v => v.ToString() });
        c.Field("Item id", c.U32(4));
        c.Field("Cast time", $"{c.F32(8):0.00}s");
        c.Field("Target", target);
        c.Field("Rotation", $"{c.F32(16):0.000} rad");
        c.Field("Position (packed)", $"{c.U16(24)}, {c.U16(26)}, {c.U16(28)}");
        c.Decoded.Summary = $"casting {ActionName(c.U16(0))} {c.F32(8):0.00}s -> {target}";
        c.Event(EventCategory.Cast, $"{c.Actor(c.Source)} begins casting {ActionName(c.U16(0))} on {target} ({c.F32(8):0.00}s)", c.U32(12), c.U16(0));
    }
}
