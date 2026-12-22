namespace LoggingWayPlugin.Logging.Decoding;

public enum EventCategory
{
    Action,
    Damage,
    Heal,
    Status,
    Resource,
    Combat,
    Target,
    Cast,
    Enmity,
    Other,
    // Raised by CombatNarrator when something looks wrong with capture or decoding
    Warning,
}

// One human readable statement extracted from a packet, e.g. "X hits Y for 123 damage with Z"
public sealed class NarrativeEvent
{
    public required EventCategory Category { get; init; }
    public required string Text { get; init; }
    public uint Source { get; init; }
    public uint Target { get; init; }
    public uint ActionId { get; init; }
    // Client sequence echoed by the server, 0 when the event was not requested by the local player
    public ushort SourceSequence { get; init; }
    public uint GlobalSequence { get; init; }
}
