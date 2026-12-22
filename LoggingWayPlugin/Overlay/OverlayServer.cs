using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LoggingWayPlugin.Overlay;

// Speaks the subset of the OverlayPlugin WebSocket protocol that ACT-style meters (NativeMeters, browser overlays) need:
// clients send {"call":"subscribe","events":["CombatData"]} and then receive CombatData broadcasts.
// Legacy ACTWebSocket clients (HOST_PORT overlays) connect to /MiniParse, never subscribe, and expect a broadcast envelope
public sealed class OverlayServer : IDisposable
{
    private const string HandshakeGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int MaxHeaderBytes = 8192;
    private const int MaxMessageBytes = 64 * 1024;

    private const string LegacyPath = "/MiniParse";
    private static readonly byte[] LegacyPrefix = Encoding.UTF8.GetBytes("{\"type\":\"broadcast\",\"msgtype\":\"CombatData\",\"msg\":");

    private sealed class Client(WebSocket socket, bool legacy)
    {
        public WebSocket Socket { get; } = socket;
        public bool Legacy { get; } = legacy;
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public volatile bool SubscribedToCombatData = legacy;
    }

    private readonly ConcurrentDictionary<Client, byte> clients = new();
    private TcpListener? listener;
    private CancellationTokenSource? cts;
    private volatile byte[]? lastCombatData;
    private volatile byte[]? lastLegacyCombatData;

    public volatile string Status = "Stopped";
    public int Port { get; private set; }
    public bool IsRunning => listener != null;
    public int ClientCount => clients.Count;

    public void Start(int port)
    {
        Stop();
        var newListener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            newListener.Start();
        }
        catch (SocketException ex)
        {
            Status = $"Could not listen on port {port}, is IINACT or another overlay server using it? ({ex.Message})";
            Service.Log.Warning(Status);
            return;
        }

        listener = newListener;
        cts = new CancellationTokenSource();
        Port = port;
        Status = $"Listening on ws://127.0.0.1:{port}/ws";
        Service.Log.Info($"Overlay server {Status}");
        var token = cts.Token;
        _ = Task.Run(() => AcceptLoop(newListener, token));
    }

    public void Stop()
    {
        if (listener == null)
            return;
        cts?.Cancel();
        cts?.Dispose();
        cts = null;
        listener.Stop();
        listener = null;
        foreach (var client in clients.Keys)
            client.Socket.Abort();
        clients.Clear();
        lastCombatData = null;
        lastLegacyCombatData = null;
        Status = "Stopped";
    }

    public void Dispose() => Stop();

    public void BroadcastCombatData(byte[] message)
    {
        var legacyMessage = WrapLegacy(message);
        lastCombatData = message;
        lastLegacyCombatData = legacyMessage;
        foreach (var client in clients.Keys)
        {
            if (client.SubscribedToCombatData)
                _ = SendAsync(client, client.Legacy ? legacyMessage : message, skipIfBusy: true);
        }
    }

    private static byte[] WrapLegacy(byte[] message)
    {
        var wrapped = new byte[LegacyPrefix.Length + message.Length + 1];
        LegacyPrefix.CopyTo(wrapped, 0);
        message.CopyTo(wrapped, LegacyPrefix.Length);
        wrapped[^1] = (byte)'}';
        return wrapped;
    }

    private async Task AcceptLoop(TcpListener tcpListener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await tcpListener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Service.Log.Warning(ex, "Overlay server accept failed");
                continue;
            }
            _ = Task.Run(() => HandleConnection(tcp, token), token);
        }
    }

    private async Task HandleConnection(TcpClient tcp, CancellationToken token)
    {
        using var connection = tcp;
        Client? client = null;
        try
        {
            tcp.NoDelay = true;
            var stream = tcp.GetStream();
            var path = await TryHandshake(stream, token).ConfigureAwait(false);
            if (path == null)
                return;

            var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
            {
                IsServer = true,
                KeepAliveInterval = TimeSpan.FromSeconds(30),
            });
            client = new Client(socket, path.StartsWith(LegacyPath, StringComparison.OrdinalIgnoreCase));
            clients.TryAdd(client, 0);
            Service.Log.Debug($"Overlay client connected from {tcp.Client.RemoteEndPoint} on {path}");
            if (client.Legacy && lastLegacyCombatData is { } snapshot)
                await SendAsync(client, snapshot, skipIfBusy: false).ConfigureAwait(false);
            await ReceiveLoop(client, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
        }
        catch (Exception ex)
        {
            Service.Log.Warning(ex, "Overlay client error");
        }
        finally
        {
            if (client != null)
            {
                clients.TryRemove(client, out _);
                client.Socket.Dispose();
                Service.Log.Debug("Overlay client disconnected");
            }
        }
    }

    // Returns the request path, or null when the handshake failed
    private static async Task<string?> TryHandshake(NetworkStream stream, CancellationToken token)
    {
        // Clients wait for the 101 before sending frames, so reading past the header can't eat websocket data
        var buffer = new byte[MaxHeaderBytes];
        var length = 0;
        int headerEnd;
        while ((headerEnd = IndexOfHeaderEnd(buffer, length)) < 0)
        {
            if (length == buffer.Length)
                return null;
            var read = await stream.ReadAsync(buffer.AsMemory(length), token).ConfigureAwait(false);
            if (read == 0)
                return null;
            length += read;
        }

        var lines = Encoding.ASCII.GetString(buffer, 0, headerEnd).Split("\r\n");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        if (!lines[0].StartsWith("GET ", StringComparison.Ordinal)
            || !headers.TryGetValue("Upgrade", out var upgrade) || !upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase)
            || !headers.TryGetValue("Sec-WebSocket-Key", out var key))
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 426 Upgrade Required\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"), token).ConfigureAwait(false);
            return null;
        }

        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + HandshakeGuid)));
        var response = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                       $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token).ConfigureAwait(false);
        var requestLine = lines[0].Split(' ');
        return requestLine.Length > 1 ? requestLine[1] : "/";
    }

    private static int IndexOfHeaderEnd(byte[] buffer, int length)
    {
        for (var i = 3; i < length; i++)
        {
            if (buffer[i - 3] == '\r' && buffer[i - 2] == '\n' && buffer[i - 1] == '\r' && buffer[i] == '\n')
                return i - 3;
        }
        return -1;
    }

    private async Task ReceiveLoop(Client client, CancellationToken token)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        while (client.Socket.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            var result = await client.Socket.ReceiveAsync(buffer, token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await client.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, token).ConfigureAwait(false);
                return;
            }
            message.Write(buffer, 0, result.Count);
            if (message.Length > MaxMessageBytes)
            {
                await client.Socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, null, token).ConfigureAwait(false);
                return;
            }
            if (!result.EndOfMessage)
                continue;

            if (result.MessageType == WebSocketMessageType.Text)
                await HandleMessage(client, message.GetBuffer().AsMemory(0, (int)message.Length)).ConfigureAwait(false);
            message.SetLength(0);
        }
    }

    private async Task HandleMessage(Client client, ReadOnlyMemory<byte> payload)
    {
        string? call;
        bool mentionsCombatData;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            call = root.TryGetProperty("call", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            mentionsCombatData = root.TryGetProperty("events", out var events) && events.ValueKind == JsonValueKind.Array
                && events.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.String && e.GetString() == "CombatData");
        }
        catch (JsonException)
        {
            return;
        }

        if (!mentionsCombatData)
            return;
        if (call == "subscribe")
        {
            client.SubscribedToCombatData = true;
            if (lastCombatData is { } snapshot)
                await SendAsync(client, snapshot, skipIfBusy: false).ConfigureAwait(false);
        }
        else if (call == "unsubscribe")
        {
            client.SubscribedToCombatData = false;
        }
    }

    private static async Task SendAsync(Client client, byte[] message, bool skipIfBusy)
    {
        // Meters only care about the latest state, so a slow client just misses intermediate updates
        if (!await client.SendLock.WaitAsync(skipIfBusy ? 0 : Timeout.Infinite).ConfigureAwait(false))
            return;
        try
        {
            if (client.Socket.State == WebSocketState.Open)
                await client.Socket.SendAsync(message, WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            client.Socket.Abort();
        }
        finally
        {
            client.SendLock.Release();
        }
    }
}
