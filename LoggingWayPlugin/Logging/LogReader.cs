using MessagePack;
using System.IO;
using System.Runtime.CompilerServices;

namespace LoggingWayPlugin.Logging;

public static class LogReader
{
    // Yields the LogHeader first, then every LogRecord. A truncated trailing record (crash mid-write) ends the stream
    public static async IAsyncEnumerable<object> ReadAsync(Stream stream, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var reader = new MessagePackStreamReader(stream, leaveOpen: true);
        var first = true;
        while (await reader.ReadAsync(ct).ConfigureAwait(false) is { } sequence)
        {
            if (first)
            {
                first = false;
                yield return MessagePackSerializer.Deserialize<LogHeader>(sequence, cancellationToken: ct);
            }
            else
            {
                yield return MessagePackSerializer.Deserialize<LogRecord>(sequence, cancellationToken: ct);
            }
        }
    }
}
