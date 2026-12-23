using System.IO;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using LoggingWayPlugin.Overlay.Browser;
using LoggingWayPlugin.Windows;

namespace LoggingWayPlugin.Overlay;

// Keeps one BrowserOverlayWindow per enabled overlay in the config. The helper process is only started once an
// overlay is enabled, so nothing runs for users who never add one
public sealed class BrowserOverlays : IDisposable
{
    public const string HelperFolder = "overlay";
    public const string HelperExecutable = "LoggingWayOverlay.exe";
    private static readonly TimeSpan HiddenAfter = TimeSpan.FromMilliseconds(500);

    private readonly Configuration config;
    private readonly WindowSystem windowSystem;
    private readonly Dictionary<Guid, BrowserOverlayWindow> windows = [];
    private readonly Dictionary<Guid, bool> shown = [];
    private OverlayHostProcess? host;
    private bool visible = true;
    private bool applyPending;

    public BrowserOverlays(Configuration config, WindowSystem windowSystem)
    {
        this.config = config;
        this.windowSystem = windowSystem;
        HelperPath = Path.Combine(Service.Interface.AssemblyLocation.DirectoryName!, HelperFolder, HelperExecutable);
        Service.Framework.Update += OnUpdate;
        applyPending = true;
    }

    public string HelperPath { get; }
    public bool HelperInstalled => File.Exists(HelperPath);
    public bool Visible => visible;
    // Null until an overlay was enabled once
    public string? HelperStatus => host?.Error ?? host?.Status;
    public string? ServoVersion => host?.ServoVersion;

    public BrowserView? FindView(Guid id) => windows.TryGetValue(id, out var window) ? window.View : null;

    public void Dispose()
    {
        Service.Framework.Update -= OnUpdate;
        foreach (var id in windows.Keys.ToArray())
            RemoveWindow(id);
        host?.Dispose();
        host = null;
    }

    // Not saved, every overlay is back on the next login
    public void ToggleVisible()
    {
        visible = !visible;
        applyPending = true;
    }

    // Call after any change to the overlay list, an overlay's settings, or the overlay server port. Applied on the next
    // framework tick: windows can't be removed while the WindowSystem draws, and a removed window's texture may already
    // be queued in this frame's draw data
    public void Apply() => applyPending = true;

    private void ApplyNow()
    {
        applyPending = false;
        var wanted = visible ? config.BrowserOverlays.Where(o => o.Enabled).ToDictionary(o => o.Id) : [];
        foreach (var id in windows.Keys.Where(id => !wanted.ContainsKey(id)).ToArray())
            RemoveWindow(id);
        if (wanted.Count == 0)
            return;

        host ??= new OverlayHostProcess(HelperPath, Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "overlay-storage"), Log);
        foreach (var overlay in wanted.Values)
        {
            if (!windows.TryGetValue(overlay.Id, out var window))
            {
                var url = overlay.ResolveUrl(config.OverlayServerPort);
                var view = host.CreateView(url.Length == 0 ? "about:blank" : url, 400, 300, Math.Clamp(overlay.ZoomPercent, 25, 500) / 100f, true);
                window = new BrowserOverlayWindow(overlay, view, new FrameTexture(Service.Interface.UiBuilder.DeviceHandle), OnWindowClosed);
                windows[overlay.Id] = window;
                windowSystem.AddWindow(window);
            }
            window.ApplyConfig(config.OverlayServerPort);
        }
    }

    private void RemoveWindow(Guid id)
    {
        if (!windows.Remove(id, out var window))
            return;
        shown.Remove(id);
        windowSystem.RemoveWindow(window);
        window.Dispose();
    }

    private void OnWindowClosed(BrowserOverlayConfig overlay)
    {
        overlay.Enabled = false;
        config.Save();
        applyPending = true;
    }

    private void OnUpdate(IFramework framework)
    {
        if (applyPending)
        {
            try
            {
                ApplyNow();
            }
            catch (Exception ex)
            {
                Service.Log.Error(ex, "Browser overlays could not be updated");
            }
        }

        // A window that stops being drawn (hidden UI, cutscene, out of combat) stops its page from painting
        var now = Environment.TickCount64;
        foreach (var (id, window) in windows)
        {
            var drawn = now - window.LastDrawTick < HiddenAfter.TotalMilliseconds;
            if (shown.TryGetValue(id, out var was) && was == drawn)
                continue;
            shown[id] = drawn;
            window.View.SetVisible(drawn);
        }
    }

    private static void Log(Exception? ex, string message)
    {
        if (ex == null)
            Service.Log.Information($"[Overlay] {message}");
        else
            Service.Log.Error(ex, $"[Overlay] {message}");
    }
}
