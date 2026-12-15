using LoggingWayPlugin.Api;
using LoggingWayPlugin.Proto;
using LoggingWayPlugin.RPC;
using System;
using System.Net;
using System.Collections.Generic;
using System.Text;

namespace LoggingWayPlugin.Windows
{
    public class UploadView : IDisposable
    {
        public UploadJobState State { get; } = new();

        private readonly LoggingwayManager manager;
        private readonly ResultWindow _resultWindow;
        private readonly Configuration _config;
        private CancellationTokenSource? _pollCts;

        public UploadView(LoggingwayManager manager,ResultWindow resultWindow,Configuration config)
        {
            this.manager = manager;
            this._resultWindow = resultWindow;
            this._config = config;
        }

        public void BeginPolling(string jobId)
        {
            _pollCts?.Cancel();
            _pollCts = new CancellationTokenSource();
            _ = PollLoop(jobId, _pollCts.Token);
            if (_config.AutoOpenResultWindow)
            {
                _resultWindow.IsOpen = true;
            }

        }

        private async Task PollLoop(string jobId, CancellationToken ct)
        {
            State.SetPolling();
            var pollInterval = TimeSpan.FromSeconds(1);
            var backoff = TimeSpan.FromMilliseconds(500);
            var maxBackoff = TimeSpan.FromSeconds(15);

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var result = await manager.PollJobResult(jobId, ct);

                    if (result.Ready)
                    {
                        State.SetDone(result);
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
                    State.SetFailed("Job expired or not found.");
                    return;
                }
                catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized
                                                             or HttpStatusCode.Forbidden)
                {
                    State.SetFailed(ex.Message);
                    return;
                }
                catch (ApiException ex) when (ex.IsTransient)
                {
                    try { await Task.Delay(backoff, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                    backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, maxBackoff.Ticks));
                }
                catch (Exception ex)
                {
                    State.SetFailed(ex.Message);
                    return;
                }
            }
        }

        public void Dispose()
        {
            _pollCts?.Cancel();
            _pollCts?.Dispose();
        }
    }
}
