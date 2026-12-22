using MessagePack;

namespace LoggingWayPlugin.Logging;

// A log file is a plain concatenation of MessagePack values: one LogHeader followed by LogRecords until EOF.
// Records are unions, encoded as [tag, [fields...]], so any MessagePack reader can consume them without this assembly.

public static class LogFormat
{
    public const int Version = 1;
    public const string Extension = ".lwlog";
}

public enum PacketProtocol : byte
{
    None = 0,
    Zone = 1,
    Chat = 2,
    Lobby = 3,
}

public enum PacketDirection : byte
{
    // Server to client
    Rx = 0,
    // Client to server
    Tx = 1,
}

public enum DutyEventKind : byte
{
    Started = 0,
    Recommenced = 1,
    Wiped = 2,
    Completed = 3,
}

[MessagePackObject]
public sealed class LogHeader
{
    [Key("format_version")] public int FormatVersion { get; set; } = LogFormat.Version;
    [Key("capture_id")] public string CaptureId { get; set; } = string.Empty;
    [Key("started_at_ms")] public long StartedAtMs { get; set; }
    [Key("plugin_version")] public string PluginVersion { get; set; } = string.Empty;
    [Key("game_version")] public string GameVersion { get; set; } = string.Empty;
    // Indexed by expansion id, 0 is the base game
    [Key("expansion_versions")] public string[] ExpansionVersions { get; set; } = [];
    [Key("client_language")] public string ClientLanguage { get; set; } = string.Empty;
    // False when Unscrambler has no tables for this game version, obfuscated opcodes are then stored as received
    [Key("deobfuscated")] public bool Deobfuscated { get; set; }
}

[Union(0, typeof(PacketRecord))]
[Union(1, typeof(TerritoryRecord))]
[Union(2, typeof(DutyRecord))]
[Union(3, typeof(EndRecord))]
[Union(4, typeof(MarkerRecord))]
[Union(5, typeof(ActorSnapshotRecord))]
public abstract class LogRecord
{
    // Local clock, unix ms
    [Key(0)] public long TimestampMs { get; set; }
}

[MessagePackObject]
public sealed class PacketRecord : LogRecord
{
    [Key(1)] public PacketProtocol Protocol { get; set; }
    [Key(2)] public PacketDirection Direction { get; set; }
    // Frame timestamp set by the sender, unix ms
    [Key(3)] public ulong FrameTimeMs { get; set; }
    [Key(4)] public uint SourceActor { get; set; }
    [Key(5)] public uint TargetActor { get; set; }
    [Key(6)] public ushort Opcode { get; set; }
    // Starts at the 16 byte IPC header so it can be fed straight to Unscrambler/OpcodeUtility "AtIpcStart" helpers
    [Key(7)] public byte[] Data { get; set; } = [];
    // True when Data was deobfuscated by the plugin, false for clear opcodes or when keys were unavailable
    [Key(8)] public bool Unscrambled { get; set; }
}

[MessagePackObject]
public sealed class TerritoryRecord : LogRecord
{
    [Key(1)] public uint TerritoryType { get; set; }
    // 0 outside of duties
    [Key(2)] public uint CfcId { get; set; }
}

[MessagePackObject]
public sealed class DutyRecord : LogRecord
{
    [Key(1)] public DutyEventKind Kind { get; set; }
    [Key(2)] public uint TerritoryType { get; set; }
    [Key(3)] public uint CfcId { get; set; }
}

[MessagePackObject]
public sealed class EndRecord : LogRecord
{
}

// Free text inserted by hand while debugging, e.g. "pulled boss"
[MessagePackObject]
public sealed class MarkerRecord : LogRecord
{
    [Key(1)] public string Text { get; set; } = string.Empty;
}

// Actors that already existed when the snapshot was taken, their spawn packets predate the session
[MessagePackObject]
public sealed class ActorSnapshotRecord : LogRecord
{
    [Key(1)] public string Reason { get; set; } = string.Empty;
    [Key(2)] public uint LocalPlayerEntityId { get; set; }
    [Key(3)] public ActorSnapshot[] Actors { get; set; } = [];
}

[MessagePackObject]
public sealed class ActorSnapshot
{
    // 0xE0000000 for objects without an entity id (event objects, some housing objects)
    [Key(0)] public uint EntityId { get; set; }
    [Key(1)] public uint BaseId { get; set; }
    [Key(2)] public byte ObjectKind { get; set; }
    [Key(3)] public byte SubKind { get; set; }
    [Key(4)] public string Name { get; set; } = string.Empty;
    [Key(5)] public uint OwnerId { get; set; }
    [Key(6)] public byte ClassJob { get; set; }
    [Key(7)] public byte Level { get; set; }
    [Key(8)] public uint CurrentHp { get; set; }
    [Key(9)] public uint MaxHp { get; set; }
    [Key(10)] public float X { get; set; }
    [Key(11)] public float Y { get; set; }
    [Key(12)] public float Z { get; set; }
    [Key(13)] public float Rotation { get; set; }
    // Players only, 0 otherwise
    [Key(14)] public ushort HomeWorld { get; set; }
    [Key(15)] public ushort ObjectIndex { get; set; }
}
