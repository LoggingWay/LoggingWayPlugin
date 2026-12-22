namespace LoggingWayPlugin.Logging.Decoding;

public sealed class NarrativeLine
{
    public required long TimestampMs { get; init; }
    public required EventCategory Category { get; init; }
    public required string Text { get; init; }
    public required PacketRecord Packet { get; init; }
    public bool InvolvesLocalPlayer { get; init; }
}

// Turns decoded packets into a readable combat log and cross-checks them, so a broken capture or decoder shows up
// as warnings: requests without results, results that do not match their request, scrambled or misdecoded packets
public sealed class CombatNarrator(PacketDecoder decoder)
{
    private const long RequestTimeoutMs = 10_000;
    private const int RememberedSequences = 512;

    private readonly Dictionary<ushort, (long TimestampMs, uint ActionId)> _pendingRequests = [];
    private readonly Dictionary<uint, string> _actionByGlobalSequence = [];
    private readonly Queue<uint> _globalSequenceOrder = new();
    private readonly HashSet<(PacketDirection, ushort)> _reportedOpcodes = [];

    public void Reset()
    {
        _pendingRequests.Clear();
        _actionByGlobalSequence.Clear();
        _globalSequenceOrder.Clear();
        _reportedOpcodes.Clear();
    }

    // scrambled: the opcode is obfuscated and the capture could not unscramble it. localPlayer may be 0 when unknown
    public List<NarrativeLine> Process(PacketRecord packet, DecodedPacket? decoded, bool scrambled, uint localPlayer)
    {
        var lines = new List<NarrativeLine>();
        ExpireRequests(packet, lines);

        if (decoded == null)
        {
            if (_reportedOpcodes.Add((packet.Direction, packet.Opcode)))
                Add(lines, packet, EventCategory.Other, $"First {packet.Direction} packet with unknown opcode 0x{packet.Opcode:X4} ({packet.Data.Length} bytes)");
            return lines;
        }

        if (scrambled && _reportedOpcodes.Add((packet.Direction, packet.Opcode)))
            Add(lines, packet, EventCategory.Warning, $"{decoded.Name} (0x{packet.Opcode:X4}) arrived still obfuscated, its contents cannot be trusted. Are the keys loaded?");
        if (decoded.SizeMismatch && _reportedOpcodes.Add((packet.Direction, packet.Opcode)))
            Add(lines, packet, EventCategory.Warning, $"{decoded.Name} (0x{packet.Opcode:X4}): {decoded.Summary}");
        if (decoded.Summary.StartsWith("decode error", StringComparison.Ordinal))
            Add(lines, packet, EventCategory.Warning, $"{decoded.Name} (0x{packet.Opcode:X4}): {decoded.Summary}");

        foreach (var e in decoded.Events)
        {
            var text = e.Text;
            if (decoded.Kind == PacketKind.ActionRequest && e.Category == EventCategory.Action)
            {
                _pendingRequests[e.SourceSequence] = (packet.TimestampMs, e.ActionId);
            }
            else if (decoded.Kind == PacketKind.ActionEffect && e.Category == EventCategory.Action)
            {
                RememberGlobalSequence(e.GlobalSequence, decoder.ActionLabel(e.ActionId));
                // Other actors' results carry their own client sequences, only ours can be paired
                if (e.SourceSequence != 0 && localPlayer != 0 && packet.SourceActor == localPlayer)
                    text += PairWithRequest(packet, e, lines);
            }
            else if (decoded.Kind == PacketKind.EffectResult && e.GlobalSequence != 0)
            {
                text += _actionByGlobalSequence.TryGetValue(e.GlobalSequence, out var action)
                    ? $", confirming {action} (gseq {e.GlobalSequence})"
                    : $" (gseq {e.GlobalSequence}, its action was not captured)";
            }

            lines.Add(new NarrativeLine
            {
                TimestampMs = packet.TimestampMs,
                Category = e.Category,
                Text = text,
                Packet = packet,
                InvolvesLocalPlayer = localPlayer != 0 && (e.Source == localPlayer || e.Target == localPlayer || packet.Direction == PacketDirection.Tx),
            });
        }
        return lines;
    }

    private string PairWithRequest(PacketRecord packet, NarrativeEvent e, List<NarrativeLine> lines)
    {
        if (!_pendingRequests.Remove(e.SourceSequence, out var request))
            return $" (seq {e.SourceSequence}, request not captured)";
        if (request.ActionId != e.ActionId)
        {
            Add(lines, packet, EventCategory.Warning,
                $"Request seq {e.SourceSequence} was for {decoder.ActionLabel(request.ActionId)} but the server resolved {decoder.ActionLabel(e.ActionId)}");
        }
        return $" (answers seq {e.SourceSequence} after {packet.TimestampMs - request.TimestampMs} ms)";
    }

    private void ExpireRequests(PacketRecord packet, List<NarrativeLine> lines)
    {
        if (_pendingRequests.Count == 0)
            return;
        foreach (var (sequence, request) in _pendingRequests.Where(r => packet.TimestampMs - r.Value.TimestampMs > RequestTimeoutMs).ToList())
        {
            _pendingRequests.Remove(sequence);
            Add(lines, packet, EventCategory.Warning,
                $"No result for your {decoder.ActionLabel(request.ActionId)} request (seq {sequence}) after {RequestTimeoutMs / 1000}s. Rejected by the server, or a missed packet");
        }
    }

    private void RememberGlobalSequence(uint globalSequence, string action)
    {
        if (globalSequence == 0 || !_actionByGlobalSequence.TryAdd(globalSequence, action))
            return;
        _globalSequenceOrder.Enqueue(globalSequence);
        if (_globalSequenceOrder.Count > RememberedSequences)
            _actionByGlobalSequence.Remove(_globalSequenceOrder.Dequeue());
    }

    private static void Add(List<NarrativeLine> lines, PacketRecord packet, EventCategory category, string text) =>
        lines.Add(new NarrativeLine
        {
            TimestampMs = packet.TimestampMs,
            Category = category,
            Text = text,
            Packet = packet,
            InvolvesLocalPlayer = true,
        });
}
