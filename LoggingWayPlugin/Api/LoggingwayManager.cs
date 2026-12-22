using Dalamud.Interface.ImGuiNotification;
using Dalamud.Utility;
using LoggingWay.Contracts;

namespace LoggingWayPlugin.Api;

public sealed class LoggingwayManager : IDisposable
{
    private static readonly TimeSpan BrowserFlowTimeout = TimeSpan.FromMinutes(5);

    private readonly LoggingwayApiClient _client;
    private readonly CancellationTokenSource _disposeCts = new();
    private CancellationTokenSource? _flowCts;
    private int _flowActive;

    private volatile LoggingwayLoginState _loginState;
    private volatile string _loginException = string.Empty;

    public LoggingwayLoginState LoginState => _loginState;
    public string LoginException => _loginException;
    public bool IsBrowserFlowActive => Volatile.Read(ref _flowActive) == 1;

    public LoggingwayManager(LoggingwayApiClient client)
    {
        _client = client;
        _client.SessionExpired += OnSessionExpired;

        if (_client.HasSession)
        {
            _loginState = LoggingwayLoginState.RestoringSession;
            _ = Task.Run(() => RestoreSessionAsync(_disposeCts.Token));
        }
        else
        {
            _loginState = LoggingwayLoginState.NotLoggedIn;
        }
    }

    public void Dispose()
    {
        _client.SessionExpired -= OnSessionExpired;
        // _disposeCts is cancelled but not disposed, in-flight tasks may still link to its token while unwinding
        _disposeCts.Cancel();
        _client.Dispose();
    }


    public Task StartLoginProcedureAsync() => RunBrowserFlow(AuthPurpose.Login);

    // Re-runs xivauth for an already logged in account to pull in newly verified characters
    public Task StartCharacterEnrollAsync() => RunBrowserFlow(AuthPurpose.Enroll);

    public void CancelPendingFlow()
    {
        try
        {
            _flowCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public Task Logout() => Task.Run(async () =>
    {
        CancelPendingFlow();
        await _client.LogoutAsync(_disposeCts.Token).ConfigureAwait(false);
        _loginState = LoggingwayLoginState.NotLoggedIn;
    });

    public bool UpdateClient(string newEndpoint)
    {
        CancelPendingFlow();
        if (!_client.ChangeBaseUrl(newEndpoint))
            return false;
        _loginState = LoggingwayLoginState.NotLoggedIn;
        return true;
    }

    private async Task RestoreSessionAsync(CancellationToken ct)
    {
        try
        {
            if (await _client.TryRestoreSessionAsync(ct).ConfigureAwait(false))
            {
                _loginState = LoggingwayLoginState.LoggedIn;
                Service.Log.Debug("LoggingWay session restored.");
            }
            else
            {
                _loginState = LoggingwayLoginState.NotLoggedIn;
                Notifier.Show("Your session has expired, please log in again", NotificationType.Warning);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ApiException ex) when (ex.IsTransient)
        {
            // Refresh token is still valid, requests will refresh lazily once the server is reachable again
            _loginState = LoggingwayLoginState.LoggedIn;
            Service.Log.Warning($"Could not reach LoggingWay on startup: {ex.Message}");
            Notifier.Show("Unable to connect to LoggingWay server, uploads will resume once it is reachable", NotificationType.Warning);
        }
        catch (Exception ex)
        {
            _loginState = LoggingwayLoginState.NotLoggedIn;
            Service.Log.Error($"Error while restoring session: {ex}");
            Notifier.Show("Unknown error restoring your LoggingWay session, please log in again", NotificationType.Error);
        }
    }

    private Task RunBrowserFlow(AuthPurpose purpose)
    {
        // One flow at a time, the loopback port is shared
        if (Interlocked.CompareExchange(ref _flowActive, 1, 0) != 0)
        {
            Service.Log.Warning("A LoggingWay browser login is already in progress.");
            return Task.CompletedTask;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        cts.CancelAfter(BrowserFlowTimeout);
        _flowCts = cts;
        _loginException = string.Empty;
        if (purpose == AuthPurpose.Login)
            _loginState = LoggingwayLoginState.LoggingIn;

            return Task.Run(async () =>
        {
            try
            {
                var pkce = Pkce.Create();
                var state = Pkce.RandomToken();
                var redirectUri = LocalCallbackServer.RedirectUri;

                var codeTask = LocalCallbackServer.ListenForCodeAsync(state, cts.Token);
                Util.OpenLink(_client.BuildAuthorizeUri(purpose, redirectUri, state, pkce.Challenge).ToString());
                var code = await codeTask.ConfigureAwait(false);

                if (purpose == AuthPurpose.Login)
                    await CompleteLoginAsync(code, pkce.Verifier, redirectUri, cts.Token).ConfigureAwait(false);
                else
                    await CompleteEnrollAsync(code, pkce.Verifier, redirectUri, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Service.Log.Warning($"{purpose} procedure was cancelled or timed out.");
                FailFlow(purpose, "Login was cancelled or timed out.");
            }
            catch (Exception ex)
            {
                Service.Log.Error($"{purpose} error: {ex}");
                FailFlow(purpose, ex.Message);
            }
            finally
            {
                Interlocked.CompareExchange(ref _flowCts, null, cts);
                cts.Dispose();
                Volatile.Write(ref _flowActive, 0);
            }
        });
    }

    private async Task CompleteLoginAsync(string code, string verifier, string redirectUri, CancellationToken ct)
    {
        await _client.LoginAsync(code, verifier, redirectUri, ct).ConfigureAwait(false);
        _loginState = LoggingwayLoginState.LoggedIn;
        Service.Log.Debug("Login successful!");

        var characters = await _client.GetMyCharactersAsync(ct).ConfigureAwait(false);
        if (characters.Characters.Count == 0)
        {
            Service.Log.Warning("No characters found while checking XivAuth");
            Notifier.Show("No Characters were found associated with your XivAuth account, do not forget to add characters via the associated characters tab", NotificationType.Warning);
        }
    }

    private async Task CompleteEnrollAsync(string code, string verifier, string redirectUri, CancellationToken ct)
    {
        await _client.EnrollCharactersAsync(code, verifier, redirectUri, ct).ConfigureAwait(false);
        Notifier.Show("Character enrollment success, press the refresh button to confirm changes", NotificationType.Success);
    }

    private void FailFlow(AuthPurpose purpose, string message)
    {
        _loginException = message;
        if (purpose == AuthPurpose.Login && _loginState == LoggingwayLoginState.LoggingIn)
            _loginState = LoggingwayLoginState.LoggingError;
        else if (purpose == AuthPurpose.Enroll)
            Notifier.Show($"Character enrollment failed: {message}", NotificationType.Error);
    }

    private void OnSessionExpired()
    {
        _loginState = LoggingwayLoginState.NotLoggedIn;
        Notifier.Show("Your session has expired, please log in again", NotificationType.Warning);
    }


    // compressedUpload: see EncounterRecorder
    public Task<NewEncounterReply> SubmitEncounter(byte[] compressedUpload) =>
        Run(ct => _client.SubmitEncounterAsync(compressedUpload, ct));

    // plate: a MessagePack AdventurePlateUpload, see PlateSharer
    public Task UploadAdventurePlate(byte[] plate, byte[] portrait) =>
        Run(async ct =>
        {
            await _client.UploadAdventurePlateAsync(plate, portrait, ct).ConfigureAwait(false);
            return true;
        });

    public Task<PollJobResultReply> PollJobResult(string jobId, CancellationToken ct = default) =>
        Run(linked => _client.PollJobResultAsync(jobId, linked), ct);

    public Task<GetMyCharactersReply> GetCharacters() =>
        Run(ct => _client.GetMyCharactersAsync(ct));

    public void OpenEncounterPage(long encounterId) => Util.OpenLink(_client.BuildEncounterPageUri(encounterId).ToString());

    public Task<GetEncountersStatsReply> GetEncounterStats(long encounterId) =>
        Run(ct => _client.GetEncounterStatsAsync(encounterId, ct));

    public Task<GetMyRankingsReply> GetMyRankings() =>
        Run(ct => _client.GetMyRankingsAsync(ct));

    public Task<GetMyEncountersReply> GetMyEncounters(uint cfcId) =>
        Run(ct => _client.GetMyEncountersAsync(cfcId, ct));

    // jobId 0 means all jobs
    public Task<GetLeaderBoardReply> GetLeaderBoard(uint cfcId, uint jobId = 0) =>
        Run(ct => _client.GetLeaderBoardAsync(cfcId, jobId, ct));

    private Task<T> Run<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct = default)
    {
        if (_loginState != LoggingwayLoginState.LoggedIn)
            return Task.FromException<T>(ApiException.NotAuthenticated());

        return Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            try
            {
                return await call(linked.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Service.Log.Error($"LoggingWay API call failed: {ex.Message}");
                throw;
            }
        });
    }
}

public enum LoggingwayLoginState
{
    NotLoggedIn,
    RestoringSession,
    LoggingIn,
    LoggingError,
    LoggedIn
}
