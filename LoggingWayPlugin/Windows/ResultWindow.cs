using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using LoggingWay.Contracts;
using LoggingWayPlugin.Api;
using LoggingWayPlugin.Recording;
using LoggingWayPlugin.RPC;
using Lumina.Excel.Sheets;
using System;
using System.Linq;
using System.Numerics;
using Action = System.Action;

namespace LoggingWayPlugin.Windows
{
    public class ResultWindow : Window, IDisposable
    {
        private const float TileHeight = 56;

        public readonly UploadView view;
        private readonly LoggingwayManager manager;
        private readonly UploadQueue uploadQueue;
        private readonly Action openDashboard;
        private readonly Action openSavedEncounters;

        public ResultWindow(LoggingwayManager manager, Configuration config, UploadQueue uploadQueue, Action openDashboard, Action openSavedEncounters)
            : base("LoggingWay Result###LoggingWayResult", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
        {
            view = new UploadView(manager, this, config);
            this.manager = manager;
            this.uploadQueue = uploadQueue;
            this.openDashboard = openDashboard;
            this.openSavedEncounters = openSavedEncounters;
            Size = new Vector2(400, 300);
            SizeCondition = ImGuiCond.FirstUseEver;
            SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(360, 240), MaximumSize = new Vector2(float.MaxValue, float.MaxValue) };
        }

        public override void Draw()
        {
            var state = view.State;
            if (state.Phase == UploadPhase.Idle)
            {
                ImGui.TextWrapped("Nothing to show yet. Once a clear is uploaded, its ranking shows up here.");
                return;
            }

            DrawEncounterHeader(state.JobId);
            ImGui.Separator();
            ImGui.Spacing();

            using (var body = ImRaii.Child("##resultbody", new Vector2(0, -ImGui.GetFrameHeightWithSpacing()), false))
            {
                if (body)
                {
                    switch (state.Phase)
                    {
                        case UploadPhase.Polling:
                            DrawProcessing(state);
                            break;
                        case UploadPhase.Done:
                            DrawResult(state.Result!, view.Breakdown);
                            break;
                        case UploadPhase.Failed:
                            ImGui.TextColored(UIHelpers.ColRed, "Could not get the result");
                            ImGui.Spacing();
                            ImGui.TextWrapped(state.ErrorMessage ?? "Unknown error");
                            break;
                    }
                }
            }
            DrawFooter(state.Phase);
        }

        private void DrawEncounterHeader(string? jobId)
        {
            var entry = jobId == null ? null : uploadQueue.Entries.FirstOrDefault(e => e.JobId == jobId);
            if (entry == null)
            {
                ImGui.TextUnformatted("Uploaded clear");
                return;
            }

            var duty = Service.DataManager.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(entry.CfcId)?.Name.ToString();
            ImGui.TextUnformatted(string.IsNullOrEmpty(duty) ? $"Territory {entry.TerritoryType}" : duty);
            var job = Service.DataManager.GetExcelSheet<ClassJob>().GetRowOrDefault(entry.ClassJob)?.Abbreviation.ToString();
            var startedAt = DateTimeOffset.FromUnixTimeMilliseconds(entry.StartedAtMs).LocalDateTime;
            ImGui.TextDisabled($"{entry.PlayerName}, {job} Lv{entry.Level}  |  {UIHelpers.FormatDuration(entry.DurationMs / 1000f)}  |  {startedAt:HH:mm}");
        }

        private static void DrawProcessing(UploadJobState state)
        {
            var elapsed = DateTime.UtcNow - state.StartedAt;
            ImGui.TextUnformatted($"Ranking your clear  {SpinnerFrame((float)(ImGui.GetTime() % 1.0))}");
            ImGui.TextDisabled($"Waiting on the server for {elapsed.TotalSeconds:N0}s");
        }

        private static void DrawResult(PollJobResultReply result, OperationState<EncounterPlayerBreakdown> breakdown)
        {
            var ranked = result.Rank != 0;
            var percentile = UIHelpers.Percentile(result.Rank, result.TotalRanked);
            var color = ranked ? UIHelpers.ParseColor(percentile) : UIHelpers.ColMuted;

            var start = ImGui.GetCursorScreenPos();
            var tileW = MathF.Floor((ImGui.GetContentRegionAvail().X - 16) / 3);
            UIHelpers.BigMetric("pScore", result.Pscore.ToString("F1"), color, tileW);
            UIHelpers.BigMetric("Job rank", ranked ? $"#{result.Rank} / {result.TotalRanked}" : "Unranked", color, tileW);
            UIHelpers.BigMetric("Percentile", ranked ? percentile.ToString() : "-", color, tileW);
            ImGui.SetCursorScreenPos(start + new Vector2(0, TileHeight));
            ImGui.Dummy(new Vector2(0, 4));

            if (!ranked)
                ImGui.TextWrapped("This clear was uploaded but could not be ranked.");

            switch (breakdown.Status)
            {
                case OperationStatus.Loading:
                    ImGui.TextDisabled("Loading the breakdown...");
                    return;
                case OperationStatus.Error:
                    ImGui.TextDisabled("Could not load the breakdown");
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(breakdown.Error?.Message ?? "Unknown error");
                    return;
            }
            if (breakdown.Data is not { } data)
                return;

            using var table = ImRaii.Table("##resultstats", 4, ImGuiTableFlags.SizingStretchProp);
            if (!table)
                return;
            var hits = Math.Max(data.TotalHits, 1);
            StatPair("DPS", data.Dps.ToString("N0"));
            StatPair("Global", data.GlobalRank == 0 ? "-" : $"#{data.GlobalRank} / {data.GlobalTotalRank}");
            StatPair("HPS", data.Hps.ToString("N0"));
            StatPair("Duration", UIHelpers.FormatDuration(data.Duration));
            StatPair("Damage", UIHelpers.FormatLargeNumber(data.TotalDamage));
            StatPair("Healing", UIHelpers.FormatLargeNumber(data.TotalHealing));
            StatPair("Crit", $"{data.TotalCrits * 100f / hits:F1}%");
            StatPair("DH", $"{data.TotalDirectHits * 100f / hits:F1}%");
        }

        private void DrawFooter(UploadPhase phase)
        {
            if (phase == UploadPhase.Failed)
            {
                if (ImGui.Button("Retry"))
                    view.Retry();
                ImGui.SameLine();
                if (ImGui.Button("Saved encounters"))
                    openSavedEncounters();
            }
            else
            {
                if (phase == UploadPhase.Done && view.State.Result is { EncounterId: not 0 } result)
                {
                    if (ImGui.Button("View on LoggingWay"))
                        manager.OpenEncounterPage(result.EncounterId);
                    ImGui.SameLine();
                }
                if (ImGui.Button("Open dashboard"))
                    openDashboard();
            }

            var closeW = ImGui.CalcTextSize("Close").X + ImGui.GetStyle().FramePadding.X * 2;
            ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - closeW);
            if (ImGui.Button("Close"))
                IsOpen = false;
        }

        private static void StatPair(string label, string value)
        {
            ImGui.TableNextColumn();
            ImGui.TextDisabled(label);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(value);
        }

        private static char SpinnerFrame(float t) => "|/-\\"[(int)(t * 4) % 4];

        public void Dispose()
        {
            view.Dispose();
        }
    }
}
