using MessagePack;
using System.IO;
using System.Threading.Channels;

namespace LoggingWayPlugin.Logging;

public sealed class LogWriter : IDisposable
{
    private readonly Channel<LogRecord> _records = Channel.CreateUnbounded<LogRecord>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _pump;
    private long _recordsWritten;
    private long _bytesWritten;

    public string FilePath { get; }
    public DateTime StartedAt { get; } = DateTime.Now;
    public long RecordsWritten => Interlocked.Read(ref _recordsWritten);
    public long BytesWritten => Interlocked.Read(ref _bytesWritten);
    public bool Faulted { get; private set; }

    public LogWriter(string filePath, LogHeader header)
    {
        FilePath = filePath;
        _pump = Task.Run(() => PumpAsync(header));
    }

    public void Write(LogRecord record) => _records.Writer.TryWrite(record);

    // Never blocks, the pump drains what is queued, appends an EndRecord and closes the file on its own
    public void Dispose()
    {
        if (_records.Writer.TryWrite(new EndRecord { TimestampMs = DateTime.UtcNow.ToUnixTimeMilliseconds() }))
            _records.Writer.TryComplete();
    }

    private async Task PumpAsync(LogHeader header)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            using var file = new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16);
            MessagePackSerializer.Serialize(file, header);

            var reader = _records.Reader;
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out var record))
                {
                    MessagePackSerializer.Serialize(file, record);
                    Interlocked.Increment(ref _recordsWritten);
                }
                // Flush whenever the queue runs dry so a game crash loses at most the current burst
                file.Flush();
                Interlocked.Exchange(ref _bytesWritten, file.Position);
            }
        }
        catch (Exception ex)
        {
            Faulted = true;
            _records.Writer.TryComplete();
            Service.Log.Error(ex, $"Log writer for {FilePath} failed");
        }
    }
}
