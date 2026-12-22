using LoggingWay.Contracts;
using System;

namespace LoggingWayPlugin.RPC
{
    public enum UploadPhase { Idle, Polling, Done, Failed }

    // Written by the poll loop and read by the UI, the phase is published last so the other fields are visible once it changes
    public class UploadJobState
    {
        private volatile UploadPhase _phase = UploadPhase.Idle;
        public UploadPhase Phase => _phase;
        public string? JobId { get; private set; }
        public DateTime StartedAt { get; private set; }
        public PollJobResultReply? Result { get; private set; }
        public string? ErrorMessage { get; private set; }

        internal void SetPolling(string jobId)
        {
            JobId = jobId;
            StartedAt = DateTime.UtcNow;
            Result = null;
            ErrorMessage = null;
            _phase = UploadPhase.Polling;
        }

        internal void SetDone(PollJobResultReply result)
        {
            Result = result;
            _phase = UploadPhase.Done;
        }

        internal void SetFailed(string error)
        {
            ErrorMessage = error;
            _phase = UploadPhase.Failed;
        }
    }
}
