using Dalamud.Interface.ImGuiNotification;
using LoggingWayPlugin.Api;
using LoggingWay.Contracts;
using LoggingWayPlugin.RPC;
using System;
using System.Net;

namespace LoggingWayPlugin.Windows
{
    public class UploadView : IDisposable
    {
        private static readonly TimeSpan PollTimeout = TimeSpan.FromMinutes(5);

        public UploadJobState State { get; } = new();
        // Replaced per job so a late reply for the previous one cannot land in it
        public OperationState<EncounterPlayerBreakdown> Breakdown { get; private set; } = new();

        private readonly LoggingwayManager manager;
        private readonly ResultWindow _resultWindow;
        private readonly Configuration _config;
        private readonly CancellationTokenSource _disposeCts = new();
        private CancellationTokenSource? _pollCts;

        public UploadView(LoggingwayManager manager,ResultWindow resultWindow,Configuration config)
        {
            this.manager = manager;
            this._resultWindow = resultWindow;
            this._config = config;
        }

        // Called on the framework thread, when a clear finished uploading or the user asked for a result
        public void BeginPolling(string jobId)
        {
            _pollCts?.Cancel();
            _pollCts?.Dispose();
            _pollCts = new CancellationTokenSource();
            var ct = _pollCts.Token;
            var breakdown = Breakdown = new();
            State.SetPolling(jobId);
            _ = Task.Run(() => PollLoop(jobId, State, breakdown, ct));
            if (_config.AutoOpenResultWindow)
                _resultWindow.IsOpen = true;
        }

        // A clear whose earlier upload failed only gets a toast, so a backlog being flushed does not take over the window.
        // It polls on its own so it neither replaces nor is replaced by the result on screen
        public void AnnounceWhenReady(string jobId)
        {
            var ct = _disposeCts.Token;
            _ = Task.Run(() => PollLoop(jobId, new UploadJobState(), null, ct));
        }

        public void Retry()
        {
            if (State.JobId is { } jobId)
                BeginPolling(jobId);
        }

        // breakdown is null for AnnounceWhenReady
        private async Task PollLoop(string jobId, UploadJobState state, OperationState<EncounterPlayerBreakdown>? breakdown, CancellationToken ct)
        {
            var background = breakdown == null;
            var pollInterval = TimeSpan.FromSeconds(1);
            var backoff = TimeSpan.FromMilliseconds(500);
            var maxBackoff = TimeSpan.FromSeconds(15);
            var deadline = DateTime.UtcNow + PollTimeout;

            while (!ct.IsCancellationRequested)
            {
                if (DateTime.UtcNow > deadline)
                {
                    state.SetFailed("The server is taking longer than usual to process this encounter. It will show up in your recent encounters once it is done.");
                    return;
                }
                try
                {
                    var result = await manager.PollJobResult(jobId, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();

                    if (result.Ready)
                    {
                        if (!string.IsNullOrEmpty(result.Error))
                        {
                            state.SetFailed(result.Error);
                            Announce(jobId, $"The server could not process your clear: {result.Error}", NotificationType.Error, background, always: true);
                            return;
                        }
                        state.SetDone(result);
                        var ranking = result.Rank == 0
                            ? "it could not be ranked"
                            : $"ranked #{result.Rank} / {result.TotalRanked}, pScore {result.Pscore:F1}";
                        Announce(jobId, background ? $"Retried clear uploaded, {ranking}" : $"Clear uploaded, {ranking}", NotificationType.Success, background);
                        if (breakdown != null)
                            await LoadBreakdown(result.EncounterId, breakdown).ConfigureAwait(false);
                        return;
                    }

                    backoff = TimeSpan.FromMilliseconds(500);
                    await Task.Delay(pollInterval, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    state.SetFailed("The upload job expired or could not be found. The encounter is still in your recent encounters if it was processed.");
                    return;
                }
                catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized
                                                             or HttpStatusCode.Forbidden)
                {
                    state.SetFailed(ex.Message);
                    return;
                }
                catch (ApiException ex) when (ex.IsTransient)
                {
                    try { await Task.Delay(backoff, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                    backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, maxBackoff.Ticks));
                }
                catch (Exception ex)
                {
                    state.SetFailed(ex.Message);
                    return;
                }
            }
        }

        private async Task LoadBreakdown(long encounterId, OperationState<EncounterPlayerBreakdown> breakdown)
        {
            if (encounterId == 0)
                return;
            try
            {
                breakdown.SetLoading();
                var reply = await manager.GetEncounterStats(encounterId).ConfigureAwait(false);
                breakdown.SetSuccess(reply.PlayerStats);
            }
            catch (Exception ex)
            {
                breakdown.SetError(ex);
            }
        }

        // The open window already shows its own result, the toast is for when it was closed or never opened.
        // A background result is never on screen, so it always gets one
        private void Announce(string jobId, string message, NotificationType type, bool background, bool always = false) =>
            _ = Service.Framework.RunOnFrameworkThread(() =>
            {
                if (!always && !_config.SendChatNotificationsOnUpload)
                    return;
                if (background)
                    Notifier.Show(message, type, () => ShowResult(jobId));
                else if (!_resultWindow.IsOpen)
                    Notifier.Show(message, type, () => _resultWindow.IsOpen = true);
            });

        private void ShowResult(string jobId)
        {
            BeginPolling(jobId);
            _resultWindow.IsOpen = true;
        }

        public void Dispose()
        {
            _disposeCts.Cancel();
            _pollCts?.Cancel();
            _pollCts?.Dispose();
        }
    }
}
