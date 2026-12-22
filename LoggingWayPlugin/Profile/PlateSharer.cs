using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;
using LoggingWay.Contracts;
using LoggingWayPlugin.Api;
using LoggingWayPlugin.RPC;
using MessagePack;

namespace LoggingWayPlugin.Profile;

internal sealed class CapturedPlate(AdventurePlateUpload plate, byte[] body, PortraitImage portrait) : IDisposable
{
    public AdventurePlateUpload Plate { get; } = plate;
    public byte[] Body { get; } = body;
    public PortraitImage Portrait { get; } = portrait;

    public void Dispose() => Portrait.Dispose();
}

// Reads the player's own adventure plate into a local copy when they ask, while it is open in game, and uploads it only when they ask.
// It never opens or requests a plate itself, so the game server sees nothing the player did not do
public sealed class PlateSharer : IDisposable
{
    private const string PlateAddon = "CharaCard";
    // The portrait is ready before its pose has settled
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(1);

    private readonly LoggingwayManager _manager;
    private readonly CancellationTokenSource _disposeCts = new();
    private bool _pending;
    private DateTime? _readySince;
    private volatile bool _capturing;
    private CapturedPlate? _captured;

    internal CapturedPlate? Captured => _captured;
    // Waiting for the portrait to settle, or sampling it
    public bool IsReading => _pending || _capturing;
    public OperationState<long> Upload { get; } = new();

    public PlateSharer(LoggingwayManager manager)
    {
        _manager = manager;
        Service.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, PlateAddon, OnPlateClosed);
        Service.Framework.Update += OnFrameworkUpdate;
    }

    public void Dispose()
    {
        Service.Framework.Update -= OnFrameworkUpdate;
        Service.AddonLifecycle.UnregisterListener(OnPlateClosed);
        _disposeCts.Cancel();
        _captured?.Dispose();
        _captured = null;
    }

    // Framework thread. Whether the player's own plate is open and rendered, so it can be read
    public unsafe bool IsOwnPlateShown => PlateReader.GetOwnRenderedPlate() != null;

    public void RequestCapture()
    {
        _pending = true;
        _readySince = null;
    }

    public void UploadCaptured()
    {
        var captured = _captured;
        if (captured == null || Upload.IsLoading)
            return;
        Upload.SetLoading();
        _ = Task.Run(async () =>
        {
            try
            {
                await _manager.UploadAdventurePlate(captured.Body, captured.Portrait.Webp).ConfigureAwait(false);
                Upload.SetSuccess(captured.Plate.CapturedAtMs);
            }
            catch (Exception ex)
            {
                Upload.SetError(ex);
            }
        });
    }

    private void OnPlateClosed(AddonEvent type, AddonArgs args)
    {
        _pending = false;
        _readySince = null;
    }

    private unsafe void OnFrameworkUpdate(IFramework framework)
    {
        if (!_pending || _capturing)
            return;
        var storage = PlateReader.GetOwnRenderedPlate();
        if (storage == null)
        {
            _readySince = null;
            return;
        }
        var now = DateTime.UtcNow;
        _readySince ??= now;
        if (now - _readySince < SettleTime)
            return;
        _pending = false;
        _readySince = null;

        AdventurePlateUpload plate;
        Task<PortraitImage> portrait;
        try
        {
            plate = PlateReader.Read(storage);
            portrait = PortraitCapture.CaptureAsync(storage->PortraitTexture, _disposeCts.Token);
        }
        catch (Exception ex)
        {
            Service.Log.Error(ex, "Could not read the adventure plate");
            return;
        }
        _capturing = true;
        _ = Task.Run(() => FinishCaptureAsync(plate, portrait));
    }

    private async Task FinishCaptureAsync(AdventurePlateUpload plate, Task<PortraitImage> portraitTask)
    {
        try
        {
            var portrait = await portraitTask.ConfigureAwait(false);
            var body = MessagePackSerializer.Serialize(plate, AdventurePlateUpload.SerializerOptions);
            await Service.Framework.RunOnFrameworkThread(() =>
            {
                if (_disposeCts.IsCancellationRequested)
                {
                    portrait.Dispose();
                    return;
                }
                // Swapped on the framework thread so the window never draws a disposed preview
                var previous = _captured;
                _captured = new CapturedPlate(plate, body, portrait);
                previous?.Dispose();
            }).ConfigureAwait(false);
            Service.Log.Debug($"Adventure plate captured, portrait {portrait.Preview.Width}x{portrait.Preview.Height}, {portrait.FrameCount} frame(s) over {portrait.DurationMs} ms, {portrait.Webp.Length:N0} bytes");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Service.Log.Error(ex, "Could not capture the adventure plate portrait");
        }
        finally
        {
            _capturing = false;
        }
    }
}
