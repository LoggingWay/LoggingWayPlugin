using Google.Protobuf;
using LoggingWayPlugin.Proto;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace LoggingWayPlugin.Api;

public sealed class LoggingwayApiClient : IDisposable
{
    private static readonly TimeSpan DefaultAccessTokenLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan DefaultRefreshTokenLifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan AccessTokenRefreshMargin = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    // Response bodies follow the proto3 JSON mapping so the generated Proto types double as DTOs
    private static readonly JsonParser ProtoJson = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

    private readonly Configuration _config;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private volatile Uri _baseUri;
    private volatile TokenSet? _tokens;

    public event Action? SessionExpired;

    public LoggingwayApiClient(Configuration config)
    {
        _config = config;
        _baseUri = ParseBaseUri(config.ApiBaseUrl);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LoggingWayPlugin", typeof(LoggingwayApiClient).Assembly.GetName().Version?.ToString()));

        if (!string.IsNullOrEmpty(config.RefreshToken) && DateTime.UtcNow < config.RefreshTokenExpiresAt)
        {
            _tokens = new TokenSet(string.Empty, DateTime.MinValue, config.RefreshToken, config.RefreshTokenExpiresAt);
        }
    }

    public bool HasSession => _tokens is { } t && DateTime.UtcNow < t.RefreshExpiresAt;

    public bool ChangeBaseUrl(string baseUrl)
    {
        if (!Uri.TryCreate(NormalizeBaseUrl(baseUrl), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return false;
        _baseUri = uri;
        ClearSession(raiseExpired: false);
        Service.Log.Information($"LoggingWay API endpoint changed to {_baseUri}");
        return true;
    }

    public void Dispose()
    {
        _http.Dispose();
        _refreshLock.Dispose();
    }


    public Uri BuildAuthorizeUri(AuthPurpose purpose, string redirectUri, string state, string codeChallenge)
    {
        var query = string.Join('&',
            $"purpose={(purpose == AuthPurpose.Enroll ? "enroll" : "login")}",
            $"redirect_uri={Uri.EscapeDataString(redirectUri)}",
            $"state={Uri.EscapeDataString(state)}",
            $"code_challenge={Uri.EscapeDataString(codeChallenge)}",
            "code_challenge_method=S256");
        return new Uri(_baseUri, $"auth/xivauth/authorize?{query}");
    }

    public async Task LoginAsync(string code, string codeVerifier, string redirectUri, CancellationToken ct)
    {
        var body = new { GrantType = "authorization_code", Code = code, CodeVerifier = codeVerifier, RedirectUri = redirectUri };
        using var response = await SendAsync(() => JsonRequest(HttpMethod.Post, "auth/token", body), null, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        StoreTokens(await ReadTokenResponseAsync(response, ct).ConfigureAwait(false));
    }

    public async Task<bool> TryRestoreSessionAsync(CancellationToken ct)
    {
        if (!HasSession)
            return false;
        try
        {
            await GetAccessTokenAsync(null, ct).ConfigureAwait(false);
            return true;
        }
        catch (ApiException ex) when (ex.IsUnauthorized)
        {
            return false;
        }
    }

    public async Task LogoutAsync(CancellationToken ct)
    {
        var tokens = _tokens;
        ClearSession(raiseExpired: false);
        if (tokens is null)
            return;
        try
        {
            using var response = await SendAsync(() => JsonRequest(HttpMethod.Post, "auth/logout", new { tokens.RefreshToken }), null, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                Service.Log.Warning($"Server refused logout: {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Service.Log.Warning($"Could not revoke session on logout: {ex.Message}");
        }
    }

    public async Task EnrollCharactersAsync(string code, string codeVerifier, string redirectUri, CancellationToken ct)
    {
        var body = new { Code = code, CodeVerifier = codeVerifier, RedirectUri = redirectUri };
        using var response = await SendAuthorizedAsync(() => JsonRequest(HttpMethod.Post, "me/characters/enroll", body), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
    }


    public Task<GetMyCharactersReply> GetMyCharactersAsync(CancellationToken ct) =>
        GetProtoAsync<GetMyCharactersReply>("me/characters", ct);

    // cfcId 0 returns the latest encounters across all duties
    public Task<GetMyEncountersReply> GetMyEncountersAsync(uint cfcId, CancellationToken ct) =>
        GetProtoAsync<GetMyEncountersReply>(cfcId == 0 ? "me/encounters" : $"me/encounters?cfc_id={cfcId}", ct);

    public Task<GetEncountersStatsReply> GetEncounterStatsAsync(long encounterId, CancellationToken ct) =>
        GetProtoAsync<GetEncountersStatsReply>($"encounters/{encounterId}/stats", ct);

    // jobId 0 means all jobs
    public Task<GetLeaderBoardReply> GetLeaderBoardAsync(uint cfcId, uint jobId, CancellationToken ct) =>
        GetProtoAsync<GetLeaderBoardReply>(jobId == 0 ? $"leaderboards/{cfcId}" : $"leaderboards/{cfcId}?job_id={jobId}", ct);

    public Task<PollJobResultReply> PollJobResultAsync(string jobId, CancellationToken ct) =>
        GetProtoAsync<PollJobResultReply>($"jobs/{Uri.EscapeDataString(jobId)}", ct);

    // Encounters can hold tens of thousands of events, so they go up as binary protobuf rather than JSON
    public async Task<NewEncounterReply> SubmitEncounterAsync(IEnumerable<CombatEvent> events, uint cfcId, CancellationToken ct)
    {
        var payload = new NewEncounterRequest { Events = { events }, CfcId = cfcId }.ToByteArray();
        using var response = await SendAuthorizedAsync(() =>
        {
            var content = new ByteArrayContent(payload);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
            return new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, "encounters")) { Content = content };
        }, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        return ProtoJson.Parse<NewEncounterReply>(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }


    private async Task<T> GetProtoAsync<T>(string path, CancellationToken ct) where T : IMessage, new()
    {
        using var response = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, new Uri(_baseUri, path)), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        return ProtoJson.Parse<T>(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    private HttpRequestMessage JsonRequest(HttpMethod method, string path, object body) =>
        new(method, new Uri(_baseUri, path)) { Content = JsonContent.Create(body, options: JsonOptions) };

    private async Task<HttpResponseMessage> SendAuthorizedAsync(Func<HttpRequestMessage> requestFactory, CancellationToken ct)
    {
        var accessToken = await GetAccessTokenAsync(null, ct).ConfigureAwait(false);
        var response = await SendAsync(requestFactory, accessToken, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
            return response;

        // Token may have been revoked server side before its expiry, refresh once and retry
        response.Dispose();
        accessToken = await GetAccessTokenAsync(accessToken, ct).ConfigureAwait(false);
        return await SendAsync(requestFactory, accessToken, ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> requestFactory, string? accessToken, CancellationToken ct)
    {
        using var request = requestFactory();
        if (accessToken != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        try
        {
            return await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ApiException(null, "Unable to reach the LoggingWay server.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ApiException(null, "The LoggingWay server took too long to respond.", ex);
        }
    }

    // rejectedToken: a token the server just refused, forces a refresh unless another caller already replaced it
    private async Task<string> GetAccessTokenAsync(string? rejectedToken, CancellationToken ct)
    {
        var tokens = _tokens ?? throw ApiException.NotAuthenticated();
        if (rejectedToken is null && tokens.AccessTokenValid(AccessTokenRefreshMargin))
            return tokens.AccessToken;

        // Single flight, refresh tokens are rotated so two concurrent refreshes would invalidate each other
        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            tokens = _tokens ?? throw ApiException.NotAuthenticated();
            if (tokens.AccessToken != rejectedToken && tokens.AccessTokenValid(AccessTokenRefreshMargin))
                return tokens.AccessToken;

            if (DateTime.UtcNow >= tokens.RefreshExpiresAt)
            {
                ClearSession(raiseExpired: true);
                throw new ApiException(HttpStatusCode.Unauthorized, "Your session has expired, please log in again.");
            }

            using var response = await SendAsync(() => JsonRequest(HttpMethod.Post, "auth/refresh", new { tokens.RefreshToken }), null, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
            {
                ClearSession(raiseExpired: true);
                throw new ApiException(HttpStatusCode.Unauthorized, "Your session has expired, please log in again.");
            }
            await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
            return StoreTokens(await ReadTokenResponseAsync(response, ct).ConfigureAwait(false)).AccessToken;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private TokenSet StoreTokens(TokenResponse response)
    {
        var now = DateTime.UtcNow;
        var tokens = new TokenSet(
            response.AccessToken,
            now + (response.ExpiresIn > 0 ? TimeSpan.FromSeconds(response.ExpiresIn) : DefaultAccessTokenLifetime),
            response.RefreshToken,
            now + (response.RefreshExpiresIn > 0 ? TimeSpan.FromSeconds(response.RefreshExpiresIn) : DefaultRefreshTokenLifetime));
        _tokens = tokens;
        PersistRefreshToken(tokens.RefreshToken, tokens.RefreshExpiresAt);
        return tokens;
    }

    private void ClearSession(bool raiseExpired)
    {
        var hadSession = _tokens != null;
        _tokens = null;
        PersistRefreshToken(string.Empty, DateTime.MinValue);
        if (raiseExpired && hadSession)
            SessionExpired?.Invoke();
    }

    // The UI mutates and saves the config on the framework thread, so we save there too instead of racing it from the thread pool
    private void PersistRefreshToken(string refreshToken, DateTime expiresAt)
    {
        Service.Framework.RunOnFrameworkThread(() =>
        {
            _config.RefreshToken = refreshToken;
            _config.RefreshTokenExpiresAt = expiresAt;
            _config.Save();
        }).ContinueWith(t => Service.Log.Error($"Failed to persist session: {t.Exception}"), TaskContinuationOptions.OnlyOnFaulted);
    }

    private static async Task<TokenResponse> ReadTokenResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var tokens = await response.Content.ReadFromJsonAsync<TokenResponse>(JsonOptions, ct).ConfigureAwait(false);
        if (tokens is null || string.IsNullOrEmpty(tokens.AccessToken) || string.IsNullOrEmpty(tokens.RefreshToken))
            throw new ApiException(response.StatusCode, "Server returned an invalid token response.");
        return tokens;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

            string message = $"{(int)response.StatusCode} {response.ReasonPhrase}";
        try
        {
            var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(JsonOptions, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(error?.Message))
                message = error.Message;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
        }
        throw new ApiException(response.StatusCode, message);
    }

    private static Uri ParseBaseUri(string baseUrl) => new(NormalizeBaseUrl(baseUrl), UriKind.Absolute);

    // Trailing slash matters, without it relative paths replace the last segment
    private static string NormalizeBaseUrl(string baseUrl) => baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/";

    private sealed record TokenSet(string AccessToken, DateTime AccessExpiresAt, string RefreshToken, DateTime RefreshExpiresAt)
    {
        public bool AccessTokenValid(TimeSpan margin) =>
            !string.IsNullOrEmpty(AccessToken) && DateTime.UtcNow + margin < AccessExpiresAt;
    }

    private sealed class TokenResponse
    {
        public string AccessToken { get; set; } = string.Empty;
        public string RefreshToken { get; set; } = string.Empty;
        public long ExpiresIn { get; set; }
        public long RefreshExpiresIn { get; set; }
    }

    private sealed class ErrorResponse
    {
        public string? Message { get; set; }
    }
}

public enum AuthPurpose
{
    Login,
    Enroll
}
