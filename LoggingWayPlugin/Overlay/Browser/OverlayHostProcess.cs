using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading.Channels;
using TerraFX.Interop.Windows;
using static LoggingWayPlugin.Overlay.Browser.OverlayProtocol;
using static TerraFX.Interop.Windows.Windows;

namespace LoggingWayPlugin.Overlay.Browser;

// Runs OverlayHost (LoggingWayOverlay.exe), the Servo helper every overlay renders in. Servo can only be created once
// per process, so it can't live in the game, where a plugin reload would need a second one. The helper is in a job
// object that kills it with the game, and is restarted when it exits. Views are recreated from their last state
public sealed class OverlayHostProcess : IDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(3);
    private const int MaxRestarts = 3;
    private static readonly TimeSpan RestartPeriod = TimeSpan.FromMinutes(5);

    private readonly string executable;
    private readonly string storageDirectory;
    private readonly Action<Exception?, string> log;
    private readonly ConcurrentDictionary<uint, BrowserView> views = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly Queue<DateTime> restarts = new();
    private readonly HANDLE job;
    private readonly Task loop;
    private volatile Channel<byte[]>? outgoing;
    private volatile Process? process;
    private uint nextViewId;

    public OverlayHostProcess(string executable, string storageDirectory, Action<Exception?, string> log)
    {
        this.executable = executable;
        this.storageDirectory = storageDirectory;
        this.log = log;
        job = CreateKillOnCloseJob();
        loop = Task.Run(RunAsync);
    }

    public volatile string Status = "Starting";
    // Set once the helper keeps failing, overlays stay stopped until the plugin is reloaded
    public volatile string? Error;
    public volatile string? ServoVersion;

    public BrowserView CreateView(string url, int width, int height, float scale, bool visible)
    {
        var view = new BrowserView(this, Interlocked.Increment(ref nextViewId), url, width, height, scale, visible);
        views[view.Id] = view;
        Send(view.CreateMessage());
        return view;
    }

    internal void Remove(BrowserView view)
    {
        if (views.TryRemove(view.Id, out _))
            Send(new Writer(CommandType.DestroyView).U32(view.Id).ToArray());
    }

    // Dropped while the helper is down, CreateView messages bring every view back up to date after a restart
    internal void Send(byte[] message) => outgoing?.Writer.TryWrite(message);

    internal void Log(Exception? ex, string message) => log(ex, message);

    // Runs on plugin unload, so it waits a bounded time and then kills the helper
    public void Dispose()
    {
        Send(new Writer(CommandType.Shutdown).ToArray());
        outgoing?.Writer.TryComplete();
        var helper = process;
        if (helper != null && !helper.WaitForExit(ShutdownTimeout))
        {
            try
            {
                helper.Kill();
            }
            catch (InvalidOperationException)
            {
            }
        }
        stopping.Cancel();
        if (!loop.Wait(ShutdownTimeout))
            log(null, "Overlay helper loop did not stop in time");
        stopping.Dispose();
        if (job != HANDLE.NULL)
            CloseHandle(job);
    }

    private async Task RunAsync()
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await RunHelperAsync(stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log(ex, "Overlay helper failed");
            }
            if (stopping.IsCancellationRequested)
                return;

            foreach (var view in views.Values)
                view.OnHelperLost();

            var now = DateTime.UtcNow;
            while (restarts.Count > 0 && now - restarts.Peek() > RestartPeriod)
                restarts.Dequeue();
            if (restarts.Count >= MaxRestarts)
            {
                Error = "The overlay helper keeps exiting, reload the plugin to try again. See /xllog";
                Status = Error;
                foreach (var view in views.Values)
                    view.OnHelperFailed(Error);
                return;
            }
            restarts.Enqueue(now);
            Status = "Restarting";
            try
            {
                await Task.Delay(RestartDelay, stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task RunHelperAsync(CancellationToken token)
    {
        if (!File.Exists(executable))
            throw new FileNotFoundException("The overlay helper is missing from the plugin folder", executable);
        Directory.CreateDirectory(storageDirectory);

        var name = $"LoggingWayOverlay-{Environment.ProcessId}-{Guid.NewGuid():N}";
        await using var toHelper = new NamedPipeServerStream(name + "-in", PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var fromHelper = new NamedPipeServerStream(name + "-out", PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
        };
        info.ArgumentList.Add("--pipe-in");
        info.ArgumentList.Add(name + "-in");
        info.ArgumentList.Add("--pipe-out");
        info.ArgumentList.Add(name + "-out");
        info.ArgumentList.Add("--storage");
        info.ArgumentList.Add(storageDirectory);

        using var helper = Process.Start(info) ?? throw new InvalidOperationException("The overlay helper did not start");
        process = helper;
        try
        {
            AssignToJob(helper);
            helper.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    log(null, $"Overlay helper: {e.Data}");
            };
            helper.BeginErrorReadLine();

            using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
            connect.CancelAfter(ConnectTimeout);
            await Task.WhenAll(toHelper.WaitForConnectionAsync(connect.Token), fromHelper.WaitForConnectionAsync(connect.Token)).ConfigureAwait(false);

            var hello = await ReadMessageAsync(fromHelper, connect.Token).ConfigureAwait(false)
                        ?? throw new EndOfStreamException("The overlay helper closed before saying hello");
            var reader = new Reader(hello.AsSpan(1));
            if ((EventType)hello[0] != EventType.Hello || reader.U32() is var version && version != ProtocolVersion)
                throw new InvalidDataException("The overlay helper speaks another protocol version, reinstall the plugin");
            ServoVersion = reader.String();

            var channel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
            foreach (var view in views.Values)
                channel.Writer.TryWrite(view.CreateMessage());
            outgoing = channel;
            Status = "Running";
            log(null, $"Overlay helper started (Servo {ServoVersion}, pid {helper.Id})");

            var writing = WriteAsync(channel, toHelper, token);
            while (await ReadMessageAsync(fromHelper, token).ConfigureAwait(false) is { } message)
                Dispatch(message);
            channel.Writer.TryComplete();
            await writing.ConfigureAwait(false);
            log(null, helper.WaitForExit(1000) ? $"Overlay helper exited with code {helper.ExitCode}" : "Overlay helper closed its pipe");
        }
        finally
        {
            outgoing = null;
            process = null;
            if (!helper.HasExited)
            {
                try
                {
                    helper.Kill();
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }

    private static async Task WriteAsync(Channel<byte[]> channel, Stream pipe, CancellationToken token)
    {
        try
        {
            await foreach (var message in channel.Reader.ReadAllAsync(token).ConfigureAwait(false))
                await pipe.WriteAsync(message, token).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The helper is gone, the read loop notices too
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Dispatch(byte[] message)
    {
        var type = (EventType)message[0];
        var reader = new Reader(message.AsSpan(1));
        if (type == EventType.Log)
        {
            var level = reader.U8();
            log(level >= 2 ? new InvalidOperationException() : null, $"Overlay helper: {reader.String()}");
            return;
        }
        if (!views.TryGetValue(reader.U32(), out var view))
            return;
        switch (type)
        {
            case EventType.FrameBuffer:
                view.OnFrameBuffer(reader.String(), (int)reader.U32());
                break;
            case EventType.LoadStatus:
                view.OnLoadStatus(reader.U8(), reader.String());
                break;
            case EventType.Cursor:
                view.Cursor = reader.String();
                break;
            case EventType.Console:
                var consoleLevel = reader.U8();
                if (consoleLevel >= 2)
                    log(null, $"Overlay {view.Id} console: {reader.String()}");
                break;
            case EventType.Crashed:
                log(null, $"Overlay {view.Id} crashed: {reader.String()}");
                break;
            case EventType.Keyboard:
                view.WantsKeyboard = reader.Bool();
                break;
        }
    }

    private static unsafe HANDLE CreateKillOnCloseJob()
    {
        var handle = CreateJobObjectW(null, null);
        if (handle == HANDLE.NULL)
            return handle;
        var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        limits.BasicLimitInformation.LimitFlags = JOB.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        SetInformationJobObject(handle, JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation, &limits, (uint)sizeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
        return handle;
    }

    // Without the job the helper would outlive a game crash, so failing to join it is logged
    private void AssignToJob(Process helper)
    {
        if (job == HANDLE.NULL || !AssignProcessToJobObject(job, (HANDLE)helper.Handle))
            log(null, "Overlay helper could not be tied to the game process and may outlive a crash");
    }
}
