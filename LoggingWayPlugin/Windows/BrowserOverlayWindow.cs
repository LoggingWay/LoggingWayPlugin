using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Windowing;
using LoggingWayPlugin.Overlay.Browser;

namespace LoggingWayPlugin.Windows;

// One browser overlay: draws the view's latest frame and forwards mouse and keyboard input to the page. Keys only go
// to the page while the window is focused and the page has an editable element focused, so game keybinds keep working
public sealed class BrowserOverlayWindow : Window, IDisposable
{
    private const ImGuiWindowFlags BaseFlags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse |
                                               ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoCollapse;
    // Pixels per wheel notch, about what browsers scroll
    private const float WheelStep = 100f;

    private static readonly (ImGuiMouseButton ImGui, BrowserMouseButton Page)[] Buttons =
    [
        (ImGuiMouseButton.Left, BrowserMouseButton.Primary),
        (ImGuiMouseButton.Right, BrowserMouseButton.Secondary),
        (ImGuiMouseButton.Middle, BrowserMouseButton.Middle),
    ];

    // W3C key and code values of the keys that don't type a character
    private static readonly (ImGuiKey Key, string Name, string Code)[] NamedKeys =
    [
        (ImGuiKey.Backspace, "Backspace", "Backspace"),
        (ImGuiKey.Delete, "Delete", "Delete"),
        (ImGuiKey.Enter, "Enter", "Enter"),
        (ImGuiKey.KeypadEnter, "Enter", "NumpadEnter"),
        (ImGuiKey.Tab, "Tab", "Tab"),
        (ImGuiKey.Escape, "Escape", "Escape"),
        (ImGuiKey.LeftArrow, "ArrowLeft", "ArrowLeft"),
        (ImGuiKey.RightArrow, "ArrowRight", "ArrowRight"),
        (ImGuiKey.UpArrow, "ArrowUp", "ArrowUp"),
        (ImGuiKey.DownArrow, "ArrowDown", "ArrowDown"),
        (ImGuiKey.Home, "Home", "Home"),
        (ImGuiKey.End, "End", "End"),
        (ImGuiKey.PageUp, "PageUp", "PageUp"),
        (ImGuiKey.PageDown, "PageDown", "PageDown"),
        (ImGuiKey.Insert, "Insert", "Insert"),
    ];

    // Ctrl shortcuts don't reach the character queue, so the editing ones are sent as keys
    private static readonly (ImGuiKey Key, string Name, string Code)[] ShortcutKeys =
    [
        (ImGuiKey.A, "a", "KeyA"),
        (ImGuiKey.C, "c", "KeyC"),
        (ImGuiKey.V, "v", "KeyV"),
        (ImGuiKey.X, "x", "KeyX"),
        (ImGuiKey.Y, "y", "KeyY"),
        (ImGuiKey.Z, "z", "KeyZ"),
    ];

    private readonly BrowserView view;
    private readonly FrameTexture texture;
    private readonly Action<BrowserOverlayConfig> onClosed;
    private readonly bool[] pressed = new bool[3];
    private int sentWidth;
    private int sentHeight;
    private string? sentUrl;
    private int sentZoom;
    private bool hovered;
    private bool focused;
    private (int X, int Y) lastMouse = (int.MinValue, int.MinValue);
    private bool stylePushed;

    public BrowserOverlayWindow(BrowserOverlayConfig config, BrowserView view, FrameTexture texture, Action<BrowserOverlayConfig> onClosed)
        : base(Title(config), BaseFlags)
    {
        Config = config;
        this.view = view;
        this.texture = texture;
        this.onClosed = onClosed;
        Size = new Vector2(400, 300);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(80, 40), MaximumSize = new Vector2(float.MaxValue, float.MaxValue) };
        RespectCloseHotkey = false;
        AllowPinning = false;
        AllowClickthrough = false;
        DisableWindowSounds = true;
        IsOpen = true;
        LastDrawTick = Environment.TickCount64;
    }

    public BrowserOverlayConfig Config { get; }
    public BrowserView View => view;
    // Environment.TickCount64 of the last Draw, the owner hides the page when the window stops being drawn
    public long LastDrawTick { get; private set; }

    private static string Title(BrowserOverlayConfig config) => $"{config.Name}###LoggingWayBrowser{config.Id:N}";

    public void ApplyConfig(int serverPort)
    {
        WindowName = Title(Config);
        var url = Config.ResolveUrl(serverPort);
        if (url != sentUrl)
        {
            sentUrl = url;
            view.Navigate(url.Length == 0 ? "about:blank" : url);
        }
        if (Config.ZoomPercent != sentZoom)
        {
            sentZoom = Config.ZoomPercent;
            view.SetScale(Math.Clamp(Config.ZoomPercent, 25, 500) / 100f);
        }
    }

    public override bool DrawConditions() => !Config.HideOutOfCombat || Service.Condition[ConditionFlag.InCombat];

    public override void PreDraw()
    {
        var flags = BaseFlags;
        if (Config.Locked)
            flags |= ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoBackground;
        if (Config.ClickThrough)
            flags |= ImGuiWindowFlags.NoInputs;
        Flags = flags;
        BgAlpha = Config.Locked ? null : 0.3f;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, Config.Locked ? 0f : 1f);
        stylePushed = true;
    }

    public override void PostDraw()
    {
        if (stylePushed)
            ImGui.PopStyleVar(2);
        stylePushed = false;
    }

    public override void OnClose() => onClosed(Config);

    public override void Draw()
    {
        LastDrawTick = Environment.TickCount64;

        var available = ImGui.GetContentRegionAvail();
        var width = Math.Max(1, (int)available.X);
        var height = Math.Max(1, (int)available.Y);
        if (width != sentWidth || height != sentHeight)
        {
            sentWidth = width;
            sentHeight = height;
            view.Resize(width, height);
        }

        var origin = ImGui.GetCursorScreenPos();
        var size = new Vector2(width, height);
        if (Config.ClickThrough)
        {
            ImGui.Dummy(size);
            LeaveIfHovered();
            SetFocused(false);
        }
        else
        {
            ImGui.InvisibleButton("##browser", size, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight | ImGuiButtonFlags.MouseButtonMiddle);
            ForwardMouse(origin);
            SetFocused(ImGui.IsWindowFocused());
            if (focused && view.WantsKeyboard)
                ForwardKeyboard();
        }

        var drawList = ImGui.GetWindowDrawList();
        if (view.UpdateTexture(texture))
        {
            var tint = ImGui.GetColorU32(new Vector4(1, 1, 1, Math.Clamp(Config.Opacity, 0.05f, 1f)));
            drawList.AddImage(texture.Handle, origin, origin + new Vector2(texture.Width, texture.Height), Vector2.Zero, Vector2.One, tint);
        }

        if (view.State != BrowserViewState.Running || !view.Loaded || !texture.HasContent)
        {
            var text = view.Status;
            var textSize = ImGui.CalcTextSize(text);
            drawList.AddText(origin + (size - textSize) / 2, ImGui.GetColorU32(ImGuiCol.Text), text);
        }
    }

    private void SetFocused(bool value)
    {
        if (value == focused)
            return;
        focused = value;
        view.SetFocus(value);
    }

    private void ForwardMouse(Vector2 origin)
    {
        var io = ImGui.GetIO();
        var isHovered = ImGui.IsItemHovered();
        var capturing = pressed[0] || pressed[1] || pressed[2];
        if (!isHovered && !capturing)
        {
            LeaveIfHovered();
            return;
        }

        hovered = true;
        var local = io.MousePos - origin;
        var x = (int)local.X;
        var y = (int)local.Y;
        if ((x, y) != lastMouse)
        {
            lastMouse = (x, y);
            view.MouseMove(x, y);
        }

        for (var i = 0; i < Buttons.Length; i++)
        {
            var (button, pageButton) = Buttons[i];
            if (isHovered && ImGui.IsMouseClicked(button))
            {
                pressed[i] = true;
                view.MouseButton(true, pageButton, x, y);
            }
            if (pressed[i] && ImGui.IsMouseReleased(button))
            {
                pressed[i] = false;
                view.MouseButton(false, pageButton, x, y);
            }
        }

        if (isHovered)
        {
            // ImGui's wheel is positive upwards, pages scroll down for a positive delta
            if (io.MouseWheel != 0 || io.MouseWheelH != 0)
                view.Wheel(-io.MouseWheelH * WheelStep, -io.MouseWheel * WheelStep, x, y);
            ImGui.SetMouseCursor(MapCursor(view.Cursor));
        }
    }

    private void ForwardKeyboard()
    {
        // Keeps the game from also acting on what is typed into the page
        ImGui.SetNextFrameWantCaptureKeyboard(true);
        var io = ImGui.GetIO();
        var modifiers = BrowserKeyModifiers.None;
        if (io.KeyAlt)
            modifiers |= BrowserKeyModifiers.Alt;
        if (io.KeyCtrl)
            modifiers |= BrowserKeyModifiers.Ctrl;
        if (io.KeyShift)
            modifiers |= BrowserKeyModifiers.Shift;

        foreach (var (key, name, code) in NamedKeys)
            SendKey(key, name, code, modifiers);
        if (io.KeyCtrl)
        {
            foreach (var (key, name, code) in ShortcutKeys)
                SendKey(key, name, code, modifiers);
        }

        var queue = io.InputQueueCharacters;
        for (var i = 0; i < queue.Size; i++)
        {
            var character = (char)queue[i];
            if (char.IsControl(character))
                continue;
            var text = character.ToString();
            view.Key(true, modifiers & BrowserKeyModifiers.Shift, false, text, string.Empty);
            view.Key(false, modifiers & BrowserKeyModifiers.Shift, false, text, string.Empty);
        }
    }

    private void SendKey(ImGuiKey key, string name, string code, BrowserKeyModifiers modifiers)
    {
        if (ImGui.IsKeyPressed(key, true))
            view.Key(true, modifiers, !ImGui.IsKeyPressed(key, false), name, code);
        if (ImGui.IsKeyReleased(key))
            view.Key(false, modifiers, false, name, code);
    }

    private void LeaveIfHovered()
    {
        if (!hovered)
            return;
        hovered = false;
        lastMouse = (int.MinValue, int.MinValue);
        Array.Clear(pressed);
        view.MouseLeave();
    }

    private static ImGuiMouseCursor MapCursor(string cursor) => cursor switch
    {
        "Pointer" => ImGuiMouseCursor.Hand,
        "Text" or "VerticalText" => ImGuiMouseCursor.TextInput,
        "Move" or "AllScroll" or "Grab" or "Grabbing" => ImGuiMouseCursor.ResizeAll,
        "EwResize" or "ColResize" or "EResize" or "WResize" => ImGuiMouseCursor.ResizeEw,
        "NsResize" or "RowResize" or "NResize" or "SResize" => ImGuiMouseCursor.ResizeNs,
        "NeswResize" or "NeResize" or "SwResize" => ImGuiMouseCursor.ResizeNesw,
        "NwseResize" or "NwResize" or "SeResize" => ImGuiMouseCursor.ResizeNwse,
        "NotAllowed" or "NoDrop" => ImGuiMouseCursor.NotAllowed,
        "None" => ImGuiMouseCursor.None,
        _ => ImGuiMouseCursor.Arrow,
    };

    public void Dispose()
    {
        view.Dispose();
        texture.Dispose();
    }
}
