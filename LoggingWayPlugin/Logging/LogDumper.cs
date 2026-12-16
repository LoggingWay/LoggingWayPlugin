using LoggingWayPlugin.Logging.Decoding;
using MessagePack;
using System.IO;
using System.Text;

namespace LoggingWayPlugin.Logging;

public static class LogDumper
{
    // Writes <log>.txt next to the log. Works on the active log too, it only reads what has been flushed so far.
    // overrides must be a copy, this runs off the framework thread
    public static async Task<string> DumpToTextAsync(string logPath, Dictionary<string, PacketKind> overrides, CancellationToken ct = default)
    {
        var outPath = logPath + ".txt";
        var counts = new Dictionary<(PacketDirection, ushort), (int Count, long Bytes, string? Name)>();
        // Names come from the log's own snapshots, the object table is neither safe here nor relevant to an old log
        var actorNames = new Dictionary<uint, string>();
        PacketDecoder? decoder = null;
        CombatNarrator? narrator = null;
        uint localPlayer = 0;
        var records = 0;

        await using var input = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        await using var output = new StreamWriter(outPath, false, Encoding.UTF8);
        var line = new StringBuilder();

        await foreach (var item in LogReader.ReadAsync(input, ct).ConfigureAwait(false))
        {
            line.Clear();
            switch (item)
            {
                case LogHeader header:
                    decoder = new PacketDecoder(header.GameVersion, overrides);
                    narrator = new CombatNarrator(decoder);
                    line.Append("# ").AppendLine(MessagePackSerializer.SerializeToJson(header));
                    break;
                case PacketRecord p:
                    var decoded = decoder?.Decode(p, id => actorNames.GetValueOrDefault(id));
                    var key = (p.Direction, p.Opcode);
                    counts[key] = counts.TryGetValue(key, out var c)
                        ? (c.Count + 1, c.Bytes + p.Data.Length, c.Name)
                        : (1, p.Data.Length, decoded?.Name);
                    AppendTime(line, p.TimestampMs)
                        .Append($"{p.Direction} 0x{p.Opcode:X4}")
                        .Append(decoded != null ? $" {decoded.Name}{(decoded.Source == KindSource.Inferred ? "?" : string.Empty)}" : string.Empty)
                        .Append($" {Actor(actorNames, p.SourceActor)} -> {Actor(actorNames, p.TargetActor)} len={p.Data.Length}")
                        .Append(p.Unscrambled ? " unscrambled" : string.Empty)
                        .AppendLine();
                    if (decoded is { Summary.Length: > 0 })
                        line.Append("    = ").AppendLine(decoded.Summary);
                    var scrambled = decoded?.Source == KindSource.Unscrambler && p.Direction == PacketDirection.Rx && !p.Unscrambled;
                    foreach (var narrative in narrator?.Process(p, decoded, scrambled, localPlayer) ?? [])
                        line.Append("    > ").Append(narrative.Category.ToString().ToUpperInvariant()).Append(": ").AppendLine(narrative.Text);
                    HexDump.Append(line, p.Data, "    ");
                    break;
                case ActorSnapshotRecord s:
                    localPlayer = s.LocalPlayerEntityId;
                    AppendTime(line, s.TimestampMs).AppendLine($"== ACTORS ({s.Reason}) {s.Actors.Length} objects, local player {s.LocalPlayerEntityId:X8}");
                    foreach (var a in s.Actors)
                    {
                        if (a.EntityId != 0xE0000000 && a.Name.Length > 0)
                            actorNames[a.EntityId] = a.Name;
                        line.AppendLine($"    #{a.ObjectIndex,-4} {a.EntityId:X8} {(Dalamud.Game.ClientState.Objects.Enums.ObjectKind)a.ObjectKind}/{a.SubKind} base={a.BaseId} "
                                        + $"\"{a.Name}\" job={a.ClassJob} lv={a.Level} hp={a.CurrentHp}/{a.MaxHp} owner={a.OwnerId:X8} "
                                        + $"pos=({a.X:0.0}, {a.Y:0.0}, {a.Z:0.0})");
                    }
                    break;
                case TerritoryRecord t:
                    AppendTime(line, t.TimestampMs).AppendLine($"== TERRITORY {t.TerritoryType} cfc={t.CfcId}");
                    break;
                case DutyRecord d:
                    AppendTime(line, d.TimestampMs).AppendLine($"== DUTY {d.Kind} territory={d.TerritoryType} cfc={d.CfcId}");
                    break;
                case MarkerRecord m:
                    AppendTime(line, m.TimestampMs).AppendLine($"== MARKER {m.Text}");
                    break;
                case EndRecord e:
                    AppendTime(line, e.TimestampMs).AppendLine("== END");
                    break;
            }
            records++;
            await output.WriteAsync(line, ct).ConfigureAwait(false);
        }

        line.Clear().AppendLine().AppendLine($"# {records} records, opcode summary (direction, opcode, count, bytes):");
        foreach (var ((direction, opcode), (count, bytes, name)) in counts.OrderBy(kv => kv.Key.Item1).ThenByDescending(kv => kv.Value.Count))
            line.AppendLine($"#   {direction} 0x{opcode:X4} {count,7} {bytes,10}{(name != null ? $"  {name}" : string.Empty)}");
        await output.WriteAsync(line, ct).ConfigureAwait(false);
        return outPath;
    }

    private static string Actor(Dictionary<uint, string> names, uint id) =>
        names.TryGetValue(id, out var name) ? $"{id:X8}({name})" : $"{id:X8}";

    private static StringBuilder AppendTime(StringBuilder sb, long unixMs) =>
        sb.Append('[').Append(DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime().ToString("HH:mm:ss.fff")).Append("] ");
}

public static class HexDump
{
    public static void Append(StringBuilder sb, ReadOnlySpan<byte> data, string indent = "")
    {
        for (var offset = 0; offset < data.Length; offset += 16)
        {
            var row = data.Slice(offset, Math.Min(16, data.Length - offset));
            sb.Append(indent).Append(offset.ToString("X4")).Append("  ");
            for (var i = 0; i < 16; i++)
            {
                if (i < row.Length)
                    sb.Append(row[i].ToString("X2")).Append(' ');
                else
                    sb.Append("   ");
                if (i == 7)
                    sb.Append(' ');
            }
            sb.Append(" |");
            foreach (var b in row)
                sb.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
            sb.AppendLine("|");
        }
    }

    public static string Format(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder();
        Append(sb, data);
        return sb.ToString();
    }
}
