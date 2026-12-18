using LoggingWay.Contracts;
using LoggingWayPlugin.Api;
using MessagePack;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LoggingWayPlugin.Recording;

public enum StoredEncounterStatus
{
    Pending,
    Uploaded,
    Failed,
}

// Sidecar of a saved upload, the payload itself sits next to it in <Id>.lwenc exactly as it is sent
public sealed record StoredEncounter
{
    public string Id { get; init; } = string.Empty;
    public long StartedAtMs { get; init; }
    public uint DurationMs { get; init; }
    public uint TerritoryType { get; init; }
    public uint CfcId { get; init; }
    public EncounterOutcome Outcome { get; init; }
    public string PlayerName { get; init; } = string.Empty;
    public byte ClassJob { get; init; }
    public byte Level { get; init; }
    public int EventCount { get; init; }
    public long PayloadSize { get; init; }
    public StoredEncounterStatus Status { get; init; }
    public int Attempts { get; init; }
    public string? LastError { get; init; }
    // Null means due now
    public DateTime? NextAttemptAt { get; init; }
    public DateTime? UploadedAt { get; init; }
    public string? JobId { get; init; }
}

// Every pull is saved to disk before it is uploaded, so nothing is lost to a server outage or a game restart.
// A single background worker uploads pending entries oldest first: transient errors back off and retry on their own,
// rejections (4xx) are marked failed and only retried from the UI. All file I/O happens on the worker or the thread pool
public sealed class UploadQueue : IDisposable
{
    public const string PayloadExtension = ".lwenc";
    private const string MetadataExtension = ".json";

    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(15);
    // The login state has no change event, so a signed out or disabled queue checks back this often
    private static readonly TimeSpan IdleCheck = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Configuration _config;
    private readonly LoggingwayManager _manager;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly object _lock = new();
    private readonly Dictionary<string, StoredEncounter> _entries = new();
    private readonly Task _loaded;
    private volatile IReadOnlyList<StoredEncounter> _snapshot = [];
    private volatile string? _uploadingId;
    private volatile string? _loadError;

    // Job id of an uploaded clear, raised on the framework thread. Wipes are not ranked so there is nothing to poll for them
    public event Action<string>? ClearUploaded;

    public string Directory { get; }
    // Newest first
    public IReadOnlyList<StoredEncounter> Entries => _snapshot;
    public string? UploadingId => _uploadingId;
    public bool IsLoaded => _loaded.IsCompleted;
    public string? LoadError => _loadError;

    public UploadQueue(Configuration config, LoggingwayManager manager)
    {
        _config = config;
        _manager = manager;
        Directory = Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "encounters");
        _loaded = Task.Run(Load);
        _ = Task.Run(() => RunAsync(_cts.Token));
    }

    // _wake is not disposed, the worker may still be unwinding
    public void Dispose() => _cts.Cancel();

    public void Enqueue(EncounterUpload upload) => _ = Task.Run(async () =>
    {
        try
        {
            await _loaded.ConfigureAwait(false);
            var started = DateTimeOffset.FromUnixTimeMilliseconds(upload.Info.StartedAtMs).LocalDateTime;
            var id = $"{started:yyyyMMdd-HHmmss}_{Guid.NewGuid().ToString("N")[..8]}";

            var payload = Compress(MessagePackSerializer.Serialize(upload, EncounterUpload.SerializerOptions));
            System.IO.Directory.CreateDirectory(Directory);
            await File.WriteAllBytesAsync(PayloadPath(id), payload).ConfigureAwait(false);
            Service.Log.Debug($"Saved {upload.Info.Outcome} {id}: {upload.Events.Length} events, {upload.Actors.Length} actors, {payload.Length} bytes");

            Store(new StoredEncounter
            {
                Id = id,
                StartedAtMs = upload.Info.StartedAtMs,
                DurationMs = upload.Info.DurationMs,
                TerritoryType = upload.Info.TerritoryType,
                CfcId = upload.Info.CfcId,
                Outcome = upload.Info.Outcome,
                PlayerName = upload.Player.Name,
                ClassJob = upload.Player.ClassJob,
                Level = upload.Player.Level,
                EventCount = upload.Events.Length,
                PayloadSize = payload.Length,
                Status = StoredEncounterStatus.Pending,
            }, isNew: true);
            _wake.Release();
        }
        catch (Exception ex)
        {
            Service.Log.Error(ex, "Could not save the encounter");
            PrintError($"The encounter could not be saved: {ex.Message}");
        }
    });

    // Uploaded entries are not retried, the server would only answer with the job of the first upload.
    // An upload whose reply was lost is safe to resend for the same reason: the server deduplicates identical payloads
    public void Retry(string id) => RetryWhere(e => e.Id == id);

    public void RetryAllFailed() => RetryWhere(e => e.Status == StoredEncounterStatus.Failed);

    private void RetryWhere(Func<StoredEncounter, bool> predicate) => _ = Task.Run(() =>
    {
        try
        {
            List<StoredEncounter> targets;
            lock (_lock)
                targets = _entries.Values.Where(e => e.Status != StoredEncounterStatus.Uploaded && predicate(e)).ToList();
            foreach (var entry in targets)
                Store(entry with { Status = StoredEncounterStatus.Pending, NextAttemptAt = null });
            _wake.Release();
        }
        catch (Exception ex)
        {
            Service.Log.Error(ex, "Could not requeue the encounter");
        }
    });

    public void Delete(string id) => _ = Task.Run(() =>
    {
        if (id == _uploadingId)
            return;
        lock (_lock)
        {
            if (!_entries.Remove(id))
                return;
            PublishSnapshot();
        }
        DeleteFiles(id);
    });

    private void Load()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            var keepUploaded = _config.KeepUploadedEncountersDays > 0 ? TimeSpan.FromDays(_config.KeepUploadedEncountersDays) : (TimeSpan?)null;
            foreach (var path in System.IO.Directory.EnumerateFiles(Directory, "*" + MetadataExtension))
            {
                var id = Path.GetFileNameWithoutExtension(path);
                try
                {
                    var entry = JsonSerializer.Deserialize<StoredEncounter>(File.ReadAllText(path), JsonOptions);
                    if (entry == null || !File.Exists(PayloadPath(id)))
                    {
                        Service.Log.Warning($"Skipping saved encounter {id}, its payload is missing");
                        continue;
                    }
                    if (entry.Status == StoredEncounterStatus.Uploaded && DateTime.UtcNow - entry.UploadedAt > keepUploaded)
                    {
                        DeleteFiles(id);
                        continue;
                    }
                    // Pending entries left over from the last session are due right away
                    lock (_lock)
                        _entries[id] = entry with { Id = id, NextAttemptAt = null };
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                {
                    Service.Log.Warning($"Skipping saved encounter {id}: {ex.Message}");
                }
            }
            lock (_lock)
                PublishSnapshot();
        }
        catch (Exception ex)
        {
            _loadError = ex.Message;
            Service.Log.Error(ex, "Could not load saved encounters");
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await _loaded.ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                TimeSpan wait;
                try
                {
                    wait = await UploadDueAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Sidecar writes can fail (disk full, file locked), the queue keeps going and tries again later
                    Service.Log.Error(ex, "Upload queue iteration failed");
                    wait = MinBackoff;
                }
                await _wake.WaitAsync(wait, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Service.Log.Error(ex, "Upload queue stopped");
        }
    }

    // Uploads everything that is due, then returns how long to sleep before something else is
    private async Task<TimeSpan> UploadDueAsync(CancellationToken ct)
    {
        while (true)
        {
            if (!_config.EnableLoggingwayIntegration || _manager.LoginState != LoggingwayLoginState.LoggedIn)
                return IdleCheck;

            StoredEncounter? next;
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                var pending = _entries.Values.Where(e => e.Status == StoredEncounterStatus.Pending).ToList();
                if (pending.Count == 0)
                    return Timeout.InfiniteTimeSpan;
                next = pending.Where(e => e.NextAttemptAt is null || e.NextAttemptAt <= now).MinBy(e => e.StartedAtMs);
                if (next == null)
                    return pending.Min(e => e.NextAttemptAt!.Value) - now;
            }
            await UploadAsync(next, ct).ConfigureAwait(false);
        }
    }

    private async Task UploadAsync(StoredEncounter entry, CancellationToken ct)
    {
        _uploadingId = entry.Id;
        var attempts = entry.Attempts + 1;
        try
        {
            var payload = await File.ReadAllBytesAsync(PayloadPath(entry.Id), ct).ConfigureAwait(false);
            var reply = await _manager.SubmitEncounter(payload).ConfigureAwait(false);
            Store(entry with
            {
                Status = StoredEncounterStatus.Uploaded,
                Attempts = attempts,
                LastError = null,
                NextAttemptAt = null,
                UploadedAt = DateTime.UtcNow,
                JobId = reply.JobId,
            });

            if (_config.SendChatNotificationsOnUpload)
            {
                Print(entry.Outcome == EncounterOutcome.Clear
                    ? $"Encounter uploaded for ranking, Job ID: {reply.JobId}"
                    : "Wipe uploaded, wipes are not ranked");
            }
            if (entry.Outcome == EncounterOutcome.Clear)
                _ = Service.Framework.RunOnFrameworkThread(() => ClearUploaded?.Invoke(reply.JobId));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        // Unauthorized backs off too: a 401 that survived a token refresh would otherwise retry in a tight loop
        catch (ApiException ex) when (ex.IsTransient || ex.IsUnauthorized)
        {
            var backoff = ex.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero
                ? TimeSpan.FromTicks(Math.Min(retryAfter.Ticks, MaxBackoff.Ticks))
                : TimeSpan.FromTicks(Math.Min(MinBackoff.Ticks << Math.Min(attempts - 1, 10), MaxBackoff.Ticks));
            Store(entry with { Attempts = attempts, LastError = ex.Message, NextAttemptAt = DateTime.UtcNow + backoff });
            Service.Log.Warning($"Upload of {entry.Id} failed, retrying in {backoff.TotalSeconds:N0}s: {ex.Message}");
            // Being rate limited is expected while flushing a backlog, it only delays the upload
            if (attempts == 1 && !ex.IsRateLimited)
                PrintError($"Encounter upload failed, it will be retried automatically: {ex.Message}");
        }
        catch (Exception ex)
        {
            Store(entry with { Status = StoredEncounterStatus.Failed, Attempts = attempts, LastError = ex.Message, NextAttemptAt = null });
            Service.Log.Error($"Upload of {entry.Id} was rejected: {ex.Message}");
            PrintError(ex switch
            {
                ApiException { StatusCode: HttpStatusCode.UnprocessableEntity } =>
                    $"Encounter upload rejected: {ex.Message}. Retry it from /loggingway encounters once that is fixed",
                ApiException { StatusCode: HttpStatusCode.RequestEntityTooLarge } =>
                    $"Encounter upload rejected: {ex.Message}. It is kept in /loggingway encounters but cannot be uploaded",
                _ => $"Encounter upload rejected: {ex.Message}",
            });
        }
        finally
        {
            _uploadingId = null;
        }
    }

    // Updates are dropped once the entry was deleted, an upload may still be finishing for it.
    // The sidecar is written under the lock so the worker and the UI cannot land their writes out of order
    private void Store(StoredEncounter entry, bool isNew = false)
    {
        lock (_lock)
        {
            if (!isNew && !_entries.ContainsKey(entry.Id))
                return;
            var path = MetadataPath(entry.Id);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entry, JsonOptions));
            File.Move(temp, path, overwrite: true);
            _entries[entry.Id] = entry;
            PublishSnapshot();
        }
    }

    private void PublishSnapshot() => _snapshot = _entries.Values.OrderByDescending(e => e.StartedAtMs).ToList();

    private void DeleteFiles(string id)
    {
        try
        {
            File.Delete(MetadataPath(id));
            File.Delete(PayloadPath(id));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Service.Log.Warning($"Could not delete saved encounter {id}: {ex.Message}");
        }
    }

    private static byte[] Compress(byte[] data)
    {
        using var compressed = new MemoryStream();
        using (var brotli = new BrotliStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            brotli.Write(data);
        return compressed.ToArray();
    }

    private string PayloadPath(string id) => Path.Combine(Directory, id + PayloadExtension);
    private string MetadataPath(string id) => Path.Combine(Directory, id + MetadataExtension);

    private static void Print(string message) =>
        _ = Service.Framework.RunOnFrameworkThread(() => Service.ChatGui.Print($"[LoggingWay]{message}"));

    private static void PrintError(string message) =>
        _ = Service.Framework.RunOnFrameworkThread(() => Service.ChatGui.PrintError($"[LoggingWay]{message}"));
}
