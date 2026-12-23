using static LoggingWayPlugin.Overlay.Browser.OverlayProtocol;

namespace LoggingWayPlugin.Overlay.Browser;

public enum BrowserViewState
{
    Starting,
    Running,
    Failed,
    Disposed,
}

public enum BrowserMouseButton : byte
{
    Primary = 0,
    Middle = 1,
    Secondary = 2,
    Back = 3,
    Forward = 4,
}

[Flags]
public enum BrowserKeyModifiers : uint
{
    None = 0,
    Alt = 1,
    Ctrl = 2,
    Shift = 4,
    Meta = 8,
}

// One page in the helper. Setters can be called from any thread, they keep the state needed to recreate the page
// after a helper restart and forward it. UpdateTexture runs on the render thread
public sealed class BrowserView : IDisposable
{
    private readonly OverlayHostProcess host;
    private readonly object stateLock = new();
    private string url;
    private int width;
    private int height;
    private float scale;
    private bool visible;
    private SharedFrameReader? reader;
    private SharedFrameReader? pendingReader;

    internal BrowserView(OverlayHostProcess host, uint id, string url, int width, int height, float scale, bool visible)
    {
        this.host = host;
        Id = id;
        this.url = url;
        this.width = Math.Max(1, width);
        this.height = Math.Max(1, height);
        this.scale = scale;
        this.visible = visible;
    }

    internal uint Id { get; }

    public volatile BrowserViewState State = BrowserViewState.Starting;
    public volatile string Status = "Starting";
    // The page finished loading
    public volatile bool Loaded;
    // Servo cursor name, such as Default, Pointer or Text
    public volatile string Cursor = "Default";
    // An editable element has focus, so typed keys belong to the page
    public volatile bool WantsKeyboard;

    public void Navigate(string newUrl)
    {
        lock (stateLock)
            url = newUrl;
        Loaded = false;
        Send(new Writer(CommandType.Navigate).U32(Id).String(newUrl));
    }

    public void Resize(int newWidth, int newHeight)
    {
        lock (stateLock)
        {
            width = Math.Max(1, newWidth);
            height = Math.Max(1, newHeight);
        }
        Send(new Writer(CommandType.Resize).U32(Id).U32((uint)Math.Max(1, newWidth)).U32((uint)Math.Max(1, newHeight)));
    }

    // Device pixels per CSS pixel, so a zoomed page lays out in fewer CSS pixels instead of being stretched
    public void SetScale(float newScale)
    {
        lock (stateLock)
            scale = newScale;
        Send(new Writer(CommandType.SetScale).U32(Id).F32(newScale));
    }

    public void SetVisible(bool value)
    {
        lock (stateLock)
            visible = value;
        Send(new Writer(CommandType.SetVisible).U32(Id).Bool(value));
    }

    public void Reload() => Send(new Writer(CommandType.Reload).U32(Id));

    public void SetFocus(bool focused) => Send(new Writer(CommandType.SetFocus).U32(Id).Bool(focused));

    // Coordinates are device pixels from the view's top-left corner
    public void MouseMove(float x, float y) => Send(new Writer(CommandType.MouseMove).U32(Id).F32(x).F32(y));

    public void MouseButton(bool down, BrowserMouseButton button, float x, float y) =>
        Send(new Writer(CommandType.MouseButton).U32(Id).U8(down ? (byte)0 : (byte)1).U8((byte)button).F32(x).F32(y));

    public void MouseLeave() => Send(new Writer(CommandType.MouseLeave).U32(Id));

    // Pixels, positive y scrolls down
    public void Wheel(float dx, float dy, float x, float y) => Send(new Writer(CommandType.Wheel).U32(Id).F32(dx).F32(dy).F32(x).F32(y));

    // key and code are W3C KeyboardEvent.key and .code values, such as "a" and "KeyA" or "Enter" and "Enter"
    public void Key(bool down, BrowserKeyModifiers modifiers, bool repeat, string key, string code) =>
        Send(new Writer(CommandType.Key).U32(Id).U8(down ? (byte)0 : (byte)1).U32((uint)modifiers).Bool(repeat).String(key).String(code));

    // Render thread. Takes over a new frame section if the helper made one, then copies a new frame if there is one
    public bool UpdateTexture(FrameTexture texture)
    {
        var pending = Interlocked.Exchange(ref pendingReader, null);
        if (pending != null)
        {
            reader?.Dispose();
            reader = pending;
        }
        if (reader != null)
        {
            try
            {
                texture.Update(reader);
            }
            catch (Exception ex)
            {
                host.Log(ex, "Overlay frame could not be uploaded");
            }
        }
        return texture.HasContent;
    }

    // Render thread, like UpdateTexture
    public void Dispose()
    {
        if (State == BrowserViewState.Disposed)
            return;
        State = BrowserViewState.Disposed;
        host.Remove(this);
        Interlocked.Exchange(ref pendingReader, null)?.Dispose();
        reader?.Dispose();
        reader = null;
    }

    internal byte[] CreateMessage()
    {
        lock (stateLock)
            return new Writer(CommandType.CreateView).U32(Id).U32((uint)width).U32((uint)height).F32(scale).Bool(visible).String(url).ToArray();
    }

    internal void OnFrameBuffer(string name, int capacity)
    {
        try
        {
            var opened = SharedFrameReader.Open(name, capacity);
            // A section the render thread never took can go right away
            Interlocked.Exchange(ref pendingReader, opened)?.Dispose();
        }
        catch (Exception ex)
        {
            host.Log(ex, $"Overlay frame section {name} could not be opened");
        }
    }

    internal void OnLoadStatus(byte status, string text)
    {
        if (State is BrowserViewState.Disposed or BrowserViewState.Failed)
            return;
        State = BrowserViewState.Running;
        Loaded = status == 1;
        Status = text;
    }

    internal void OnHelperLost()
    {
        if (State == BrowserViewState.Disposed)
            return;
        State = BrowserViewState.Starting;
        Loaded = false;
        WantsKeyboard = false;
        Status = "Restarting";
    }

    internal void OnHelperFailed(string error)
    {
        if (State == BrowserViewState.Disposed)
            return;
        State = BrowserViewState.Failed;
        Status = error;
    }

    private void Send(Writer message)
    {
        if (State != BrowserViewState.Disposed)
            host.Send(message.ToArray());
    }
}
