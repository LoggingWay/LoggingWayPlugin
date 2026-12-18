using LoggingWay.Contracts;
using LoggingWayPlugin.Api;
using LoggingWayPlugin.RPC;
using System;
using System.Collections.Generic;
using System.Text;

namespace LoggingWayPlugin.Windows
{
    // Rank is among the same job, global rank among every job on the duty
    internal sealed record DutyRanking(uint CfcId, uint JobId, string CharacterName, float Pscore, long Rank, long TotalRanked, long GlobalRank, long GlobalTotalRank)
    {
        // Rank 1 is 100, last place out of many tends to 0
        public int Percentile => TotalRanked > 0 ? (int)Math.Floor(100.0 * (TotalRanked - Rank + 1) / TotalRanked) : 0;
    }

    internal class MainView : IDisposable
    {
        public OperationState<IReadOnlyList<CharacterInfo>> Characters { get; } = new();
        public OperationState<IReadOnlyList<EncounterSummary>> Encounters { get; } = new();
        public OperationState<EncounterPlayerBreakdown> Breakdown { get; } = new();

        public OperationState<GetLeaderBoardReply> Leaderboard { get; } = new();
        public OperationState<IReadOnlyList<DutyRanking>> Rankings { get; } = new();

        private readonly LoggingwayManager loggingwayManager;
        private Configuration configuration;
        public MainView(LoggingwayManager manager,Configuration config)
        {
            loggingwayManager = manager;
            configuration = config;//only preserve successfull results
            if (configuration.CachedCharacters != null && configuration.CachedCharacters.Status == OperationStatus.Success)
            {
                Characters = configuration.CachedCharacters;
            }
            if (configuration.CachedEncounters != null && configuration.CachedEncounters.Status == OperationStatus.Success)
            {
                Encounters = configuration.CachedEncounters;
            }
        }

        public async void RefreshCharacters()
        {
            await RunOperation(Characters, async () =>
            {
                var reply = await loggingwayManager.GetCharacters();
                return (IReadOnlyList<CharacterInfo>)reply.Characters;
            });
        }

        public async void RefreshEncounters(uint zoneId)
        {
            await RunOperation(Encounters, async () =>
            {
                var reply = await loggingwayManager.GetMyEncounters(zoneId);
                return (IReadOnlyList<EncounterSummary>)reply.Encounters;
            });
        }

        // Selection can change while a request is in flight, so callers ask every frame and we refetch once it lands
        public long BreakdownEncounterId { get; private set; }

        public void EnsureBreakdown(long encounterId)
        {
            if (encounterId == BreakdownEncounterId || Breakdown.IsLoading)
                return;
            BreakdownEncounterId = encounterId;
            _ = RunOperation(Breakdown, async () =>
            {
                var reply = await loggingwayManager.GetEncounterStats(encounterId);
                return reply.PlayerStats;
            });
        }

        // jobId 0 means all jobs
        public (uint CfcId, uint JobId) LeaderboardKey { get; private set; }

        public void EnsureLeaderBoard(uint cfcId, uint jobId)
        {
            if ((cfcId, jobId) == LeaderboardKey || Leaderboard.IsLoading)
                return;
            LeaderboardKey = (cfcId, jobId);
            _ = RunOperation(Leaderboard, () => loggingwayManager.GetLeaderBoard(cfcId, jobId));
        }

        public void RefreshLeaderBoard()
        {
            if (LeaderboardKey.CfcId == 0)
                return;
            _ = RunOperation(Leaderboard, () => loggingwayManager.GetLeaderBoard(LeaderboardKey.CfcId, LeaderboardKey.JobId));
        }

        public DateTime? RankingsSource { get; private set; }

        // Refetched whenever the encounter list is, a new upload can change a best parse
        public void EnsureRankings()
        {
            if (Rankings.IsLoading || Encounters.Status != OperationStatus.Success || Encounters.LastUpdated == RankingsSource)
                return;
            RankingsSource = Encounters.LastUpdated;
            _ = RunOperation(Rankings, async () =>
            {
                var reply = await loggingwayManager.GetMyRankings();
                return (IReadOnlyList<DutyRanking>)reply.Rankings
                    .Select(r => new DutyRanking(r.CfcId, r.JobId, r.Character?.Name ?? string.Empty, r.Pscore, r.Rank, r.TotalRanked, r.GlobalRank, r.GlobalTotalRank))
                    .OrderByDescending(r => r.Percentile)
                    .ToList();
            });
        }

        private static async Task RunOperation<T>(
            OperationState<T> state,
            Func<Task<T>> operation)
        {
            if (state.IsLoading) return;

            try
            {
                state.SetLoading();
                var result = await operation();
                state.SetSuccess(result);
            }
            catch (Exception ex)
            {
                state.SetError(ex);
            }
        }

        public void Dispose()
        {
            configuration.CachedCharacters = Characters;
            configuration.CachedEncounters = Encounters;
            configuration.Save();
        }
    }
}
