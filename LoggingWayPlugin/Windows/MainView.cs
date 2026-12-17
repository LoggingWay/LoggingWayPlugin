using LoggingWay.Contracts;
using LoggingWayPlugin.Api;
using LoggingWayPlugin.RPC;
using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace LoggingWayPlugin.Windows
{
    internal sealed record DutyRanking(uint CfcId, uint JobId, float Pscore, long Rank, long TotalRanked)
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

        // There is no per duty rankings endpoint, so each recent encounter's stats are fetched and the best pscore per duty kept.
        // The stats rank is against everyone else's best, which makes it the character's rank when it is their best parse.
        public void EnsureRankings()
        {
            if (Rankings.IsLoading || Encounters.Status != OperationStatus.Success || Encounters.LastUpdated == RankingsSource)
                return;
            RankingsSource = Encounters.LastUpdated;
            var encounters = Encounters.Data ?? [];
            _ = RunOperation(Rankings, async () =>
            {
                var best = new Dictionary<uint, DutyRanking>();
                foreach (var encounter in encounters)
                {
                    EncounterPlayerBreakdown stats;
                    try
                    {
                        stats = (await loggingwayManager.GetEncounterStats(encounter.EncounterId)).PlayerStats;
                    }
                    catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                    {
                        continue;
                    }
                    if (stats == null || stats.Rank == 0)
                        continue;
                    if (!best.TryGetValue(encounter.CfcId, out var current) || stats.Pscore > current.Pscore)
                        best[encounter.CfcId] = new DutyRanking(encounter.CfcId, stats.JobId, stats.Pscore, stats.Rank, stats.TotalRanked);
                }
                return (IReadOnlyList<DutyRanking>)best.Values.OrderByDescending(r => r.Percentile).ToList();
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
