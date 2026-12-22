using System.Net;
using System.Text;
using System.Web;

namespace LoggingWayPlugin.Api;

internal static class LocalCallbackServer
{
    private const int Port = 6767;
    private const string CallbackPath = "/callback";

    public static string RedirectUri => $"http://localhost:{Port}{CallbackPath}";

    public static Task<string> ListenForCodeAsync(string expectedState, CancellationToken ct)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{Port}/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            listener.Close();
            throw new InvalidOperationException($"Could not listen on port {Port}, is another login already in progress? ({ex.Message})", ex);
        }
        Service.Log.Debug($"Listening for login callback on {RedirectUri}");
        return AcceptCodeAsync(listener, expectedState, ct);
    }

    private static async Task<string> AcceptCodeAsync(HttpListener listener, string expectedState, CancellationToken ct)
    {
        // GetContextAsync has no cancellation support, stopping the listener makes it throw
        await using var registration = ct.Register(listener.Stop);
        try
        {
            while (true)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }

                // Browsers also ask for /favicon.ico and such, ignore anything that isn't our callback
                if (context.Request.Url?.AbsolutePath != CallbackPath)
                {
                    context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                    context.Response.Close();
                    continue;
                }

                var query = HttpUtility.ParseQueryString(context.Request.Url.Query);
                var error = query["error"];
                var code = query["code"];
                var state = query["state"];

                // Not ours (stale tab from an earlier attempt, or another page), keep waiting for the real one
                if (state != expectedState)
                {
                    await RespondAsync(context, "This login link has expired, please use the most recent one.").ConfigureAwait(false);
                    continue;
                }
                if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code))
                {
                    await RespondAsync(context, "Login failed, you can close this window and try again from the plugin.").ConfigureAwait(false);
                    throw new InvalidOperationException($"Login was rejected: {query["error_description"] ?? error ?? "no code returned"}");
                }

                await RespondAsync(context, "Login successful. You can close this window.").ConfigureAwait(false);
                return code;
            }
        }
        finally
        {
            listener.Close();
        }
    }

    private static async Task RespondAsync(HttpListenerContext context, string message)
    {
        var buffer = Encoding.UTF8.GetBytes(message);
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.ContentLength64 = buffer.Length;
        await context.Response.OutputStream.WriteAsync(buffer).ConfigureAwait(false);
        context.Response.Close();
    }
}
