namespace LoggingWayPlugin.Overlay.Browser;

public enum BrowserOverlayConnection
{
    None,
    // ?OVERLAY_WS=, read by OverlayPlugin's common.js and most current overlays
    OverlayWs,
    // ?HOST_PORT=, legacy ACTWebSocket overlays that connect to /MiniParse
    HostPort,
}

[Serializable]
public class BrowserOverlayConfig
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Overlay";
    public string Url { get; set; } = string.Empty;
    public BrowserOverlayConnection Connection { get; set; } = BrowserOverlayConnection.OverlayWs;
    public bool Enabled { get; set; } = true;
    public bool Locked { get; set; } = false;
    public bool ClickThrough { get; set; } = false;
    public bool HideOutOfCombat { get; set; } = false;
    public int ZoomPercent { get; set; } = 100;
    public float Opacity { get; set; } = 1f;

    // The parameter goes before any #fragment, and a URL that already names the parameter is left alone
    public string ResolveUrl(int serverPort)
    {
        var url = Url.Trim();
        var (key, value) = Connection switch
        {
            BrowserOverlayConnection.OverlayWs => ("OVERLAY_WS", $"ws://127.0.0.1:{serverPort}/ws"),
            BrowserOverlayConnection.HostPort => ("HOST_PORT", $"ws://127.0.0.1:{serverPort}/"),
            _ => (null, null),
        };
        if (key == null || url.Length == 0 || url.Contains(key + "=", StringComparison.OrdinalIgnoreCase))
            return url;

        var hash = url.IndexOf('#');
        var fragment = hash >= 0 ? url[hash..] : string.Empty;
        var path = hash >= 0 ? url[..hash] : url;
        var separator = path.Contains('?') ? (path.EndsWith('?') || path.EndsWith('&') ? string.Empty : "&") : "?";
        return $"{path}{separator}{key}={value}{fragment}";
    }
}
