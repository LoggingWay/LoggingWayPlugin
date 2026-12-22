using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using LoggingWay.Contracts;
using LoggingWayPlugin.Api;
using LoggingWayPlugin.Recording;
using LoggingWayPlugin.RPC;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Action = System.Action;

namespace LoggingWayPlugin.Windows;

public class MainWindow : Window, IDisposable
{
    private readonly Plugin plugin;
    private readonly Configuration configuration;
    private readonly LoggingwayManager loggingwayManager;
    private readonly UploadQueue uploadQueue;
    private readonly MainView mainView;
    private readonly ExcelSheet<ContentFinderCondition> contents = Service.DataManager.GetExcelSheet<ContentFinderCondition>();
    private readonly List<ClassJob> combatJobs;

    private bool _wasLoggedIn;
    private long _selectedEncounterId;
    private ContentFinderCondition _leaderboardCfc;
    private ClassJob _leaderboardJob;
    private string _dutyFilter = string.Empty;

    public MainWindow(Plugin plugin)
        : base("LoggingWay###LGMAIN1293488I", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(520, 360),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
        Size = new Vector2(620, 420);
        SizeCondition = ImGuiCond.FirstUseEver;
        this.configuration = plugin.Configuration;
        this.plugin = plugin;
        this.loggingwayManager = plugin.loggingwayManager;
        this.uploadQueue = plugin.uploadQueue;
        mainView = new MainView(plugin.loggingwayManager, plugin.Configuration);
        // Categories 30 and 31 are Disciples of War and Magic
        combatJobs = Service.DataManager.GetExcelSheet<ClassJob>()
            .Where(c => c.RowId != 0 && (c.ClassJobCategory.RowId == 30 || c.ClassJobCategory.RowId == 31))
            .ToList();
    }

    public void Dispose() { mainView.Dispose(); }

    public override void Draw()
    {
        var loggedIn = loggingwayManager.LoginState == LoggingwayLoginState.LoggedIn;
        if (loggedIn && !_wasLoggedIn)
        {
            mainView.RefreshCharacters();
            mainView.RefreshEncounters(0);
        }
        if (!loggedIn)
            _selectedEncounterId = 0;
        _wasLoggedIn = loggedIn;

        DrawHeader(loggedIn);
        ImGui.Separator();

        if (!configuration.EnableLoggingwayIntegration || !loggedIn)
        {
            DrawSignIn();
            return;
        }

        var avail = ImGui.GetContentRegionAvail();
        var spacing = ImGui.GetStyle().ItemSpacing;
        using (var left = ImRaii.Child("##dashleft", new Vector2(MathF.Floor(avail.X * 0.4f), avail.Y), false))
        {
            if (left)
            {
                var rankingsH = MathF.Floor(avail.Y * 0.3f);
                Card("##characters", "Characters", new Vector2(0, 80), DrawCharacters, DrawCharactersActions);
                Card("##encounters", "Recent encounters", new Vector2(0, -rankingsH - spacing.Y), DrawEncounters, DrawEncountersActions);
                Card("##rankings", "My rankings", new Vector2(0, 0), DrawRankings, DrawRankingsActions);
            }
        }
        ImGui.SameLine();
        using (var right = ImRaii.Child("##dashright", new Vector2(0, avail.Y), false))
        {
            if (right)
            {
                Card("##details", "Encounter details", new Vector2(0, MathF.Floor(avail.Y * 0.42f)), DrawEncounterDetails, DrawEncounterDetailsActions);
                Card("##leaderboard", "Leaderboard", new Vector2(0, 0), DrawLeaderboard, DrawLeaderboardActions);
            }
        }
    }

    private void DrawHeader(bool loggedIn)
    {
        ImGui.AlignTextToFramePadding();
        if (!configuration.EnableLoggingwayIntegration)
            ImGui.TextDisabled("Integration disabled");
        else if (loggedIn)
            ImGui.TextUnformatted("Logged in");
        else
            ImGui.TextDisabled("Not logged in");
        DrawUploadQueueHint();

        string[] buttons = loggedIn ? ["Logout", "Plate", "Saved", "Meter", "Settings"] : ["Plate", "Saved", "Meter", "Settings"];
        var style = ImGui.GetStyle();
        var rightW = buttons.Sum(b => ImGui.CalcTextSize(b).X + style.FramePadding.X * 2) + style.ItemSpacing.X * (buttons.Length - 1);
        ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - rightW);
        if (loggedIn)
        {
            if (ImGui.Button("Logout"))
                _ = loggingwayManager.Logout();
            ImGui.SameLine();
        }
        if (ImGui.Button("Plate"))
            plugin.TogglePlateUi();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Share your adventurer plate on your LoggingWay profile");
        ImGui.SameLine();
        if (ImGui.Button("Saved"))
            plugin.ToggleLocalEncountersUi();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Encounters saved on this computer and their upload status");
        ImGui.SameLine();
        if (ImGui.Button("Meter"))
            plugin.ToggleMeterUi();
        ImGui.SameLine();
        if (ImGui.Button("Settings"))
            plugin.ToggleConfigUi();
    }

    private void DrawUploadQueueHint()
    {
        var entries = uploadQueue.Entries;
        var failed = entries.Count(e => e.Status == StoredEncounterStatus.Failed);
        var pending = entries.Count(e => e.Status == StoredEncounterStatus.Pending);
        if (failed == 0 && pending == 0)
            return;
        ImGui.SameLine();
        if (failed > 0)
            ImGui.TextColored(UIHelpers.ColRed, $"{failed} upload(s) failed");
        else
            ImGui.TextColored(UIHelpers.ColYellow, $"{pending} upload(s) pending");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Click to open the saved encounters");
        if (ImGui.IsItemClicked())
            plugin.ToggleLocalEncountersUi();
    }

    private void DrawSignIn()
    {
        ImGui.Spacing();
        if (!configuration.EnableLoggingwayIntegration)
        {
            ImGui.TextWrapped("LoggingWay integration is disabled. Enable it in the settings to upload reports automatically and browse rankings and leaderboards.");
            return;
        }

        switch (loggingwayManager.LoginState)
        {
            case LoggingwayLoginState.RestoringSession:
                ImGui.TextDisabled("Restoring session...");
                break;
            case LoggingwayLoginState.LoggingIn:
                ImGui.TextWrapped("Waiting for you to log in through your browser...");
                if (ImGui.Button("Cancel"))
                    loggingwayManager.CancelPendingFlow();
                break;
            default:
                ImGui.TextWrapped("Log in to upload your encounters automatically and see your rankings. The meter works without an account.");
                if (ImGui.Button("Login to LoggingWay"))
                    _ = loggingwayManager.StartLoginProcedureAsync();
                if (loggingwayManager.LoginState == LoggingwayLoginState.LoggingError)
                {
                    ImGui.Spacing();
                    ImGui.TextUnformatted("Error while trying to log in");
                    ImGui.TextWrapped(loggingwayManager.LoginException);
                }
                break;
        }
    }

    private void DrawCharactersActions()
    {
        StatusInline(mainView.Characters);
        var style = ImGui.GetStyle();
        RightAlign(ImGui.CalcTextSize("Refresh").X + ImGui.CalcTextSize("Add").X + style.FramePadding.X * 4 + style.ItemSpacing.X);
        using (ImRaii.Disabled(mainView.Characters.IsLoading))
        {
            if (ImGui.SmallButton("Refresh##chars"))
                mainView.RefreshCharacters();
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Add"))
            _ = loggingwayManager.StartCharacterEnrollAsync();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Add characters via XIVAuth");
    }

    private void DrawCharacters()
    {
        var data = mainView.Characters.Data;
        if (data == null || data.Count == 0)
        {
            ImGui.TextDisabled("No characters linked yet");
            return;
        }
        foreach (var character in data)
        {
            ImGui.TextUnformatted(character.Name);
            ImGui.SameLine();
            ImGui.TextDisabled($"{character.Homeworld} ({character.Datacenter})");
        }
    }

    private void DrawEncountersActions()
    {
        StatusInline(mainView.Encounters);
        RightAlign(ImGui.CalcTextSize("Refresh").X + ImGui.GetStyle().FramePadding.X * 2);
        using (ImRaii.Disabled(mainView.Encounters.IsLoading))
        {
            // cfcId 0 means all duties
            if (ImGui.SmallButton("Refresh##encs"))
                mainView.RefreshEncounters(0);
        }
    }

    private void DrawEncounters()
    {
        var data = mainView.Encounters.Data;
        if (data == null || data.Count == 0)
        {
            ImGui.TextDisabled("No uploaded encounters yet");
            return;
        }

        using var table = ImRaii.Table("##enctable", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingFixedFit, ImGui.GetContentRegionAvail());
        if (!table)
            return;
        ImGui.TableSetupColumn("Duty", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Result");
        ImGui.TableSetupColumn("Uploaded");
        foreach (var enc in data)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (ImGui.Selectable($"{UIHelpers.CfcIdToCfcName(enc.CfcId)}##{enc.EncounterId}", enc.EncounterId == _selectedEncounterId, ImGuiSelectableFlags.SpanAllColumns))
                _selectedEncounterId = enc.EncounterId;
            ImGui.TableNextColumn();
            if (enc.Outcome == EncounterOutcome.Clear)
                ImGui.TextColored(UIHelpers.ColGreen, "Clear");
            else
                ImGui.TextDisabled("Wipe");
            ImGui.TableNextColumn();
            ImGui.TextDisabled(UIHelpers.FormatUnixTime(enc.UploadedAt));
        }
    }

    private void DrawEncounterDetailsActions()
    {
        if (_selectedEncounterId == 0)
            return;
        RightAlign(ImGui.CalcTextSize("Open on site").X + ImGui.GetStyle().FramePadding.X * 2);
        if (ImGui.SmallButton("Open on site"))
            loggingwayManager.OpenEncounterPage(_selectedEncounterId);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Open this encounter on the LoggingWay website");
    }

    private void DrawEncounterDetails()
    {
        var encounter = mainView.Encounters.Data?.FirstOrDefault(e => e.EncounterId == _selectedEncounterId);
        if (encounter == null)
        {
            ImGui.TextDisabled("Select an encounter");
            return;
        }

        mainView.EnsureBreakdown(_selectedEncounterId);
        var breakdown = mainView.Breakdown;
        ImGui.TextUnformatted(UIHelpers.CfcIdToCfcName(encounter.CfcId));
        ImGui.SameLine();
        if (mainView.BreakdownEncounterId != _selectedEncounterId)
            ImGui.TextDisabled("Loading...");
        else
            StatusInline(breakdown);

        if (breakdown.Data is not { } data || breakdown.IsLoading || mainView.BreakdownEncounterId != _selectedEncounterId)
            return;

        ImGui.TextDisabled($"{data.Name}, {UIHelpers.JobIdToClassJob(data.JobId)}");

        using var table = ImRaii.Table("##detailstats", 4, ImGuiTableFlags.SizingStretchProp);
        if (!table)
            return;
        var hits = Math.Max(data.TotalHits, 1);
        // rank 0 means the encounter failed to process or was deleted
        StatPair("pScore", data.Pscore.ToString("F1"));
        StatPair("Rank", data.Rank == 0 ? "Unranked" : $"#{data.Rank} / {data.TotalRanked}");
        StatPair("DPS", data.Dps.ToString("N0"));
        StatPair("Global", data.GlobalRank == 0 ? "-" : $"#{data.GlobalRank} / {data.GlobalTotalRank}");
        StatPair("HPS", data.Hps.ToString("N0"));
        StatPair("Duration", UIHelpers.FormatDuration(data.Duration));
        StatPair("Damage", UIHelpers.FormatLargeNumber(data.TotalDamage));
        StatPair("Healing", UIHelpers.FormatLargeNumber(data.TotalHealing));
        StatPair("Crit", $"{data.TotalCrits * 100f / hits:F1}%");
        StatPair("DH", $"{data.TotalDirectHits * 100f / hits:F1}%");
    }

    private void DrawRankingsActions()
    {
        StatusInline(mainView.Rankings);
    }

    private void DrawRankings()
    {
        mainView.EnsureRankings();
        var data = mainView.Rankings.Data;
        if (data == null || data.Count == 0)
        {
            ImGui.TextDisabled(mainView.Rankings.IsLoading ? "Loading..." : "Upload encounters to see rankings");
            return;
        }

        using var table = ImRaii.Table("##rankingtable", 3, ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp, ImGui.GetContentRegionAvail());
        if (!table)
            return;
        ImGui.TableSetupColumn("Duty", ImGuiTableColumnFlags.WidthStretch, 1.3f);
        ImGui.TableSetupColumn("Job", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("Best", ImGuiTableColumnFlags.WidthFixed);
        foreach (var ranking in data)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(UIHelpers.CfcIdToCfcName(ranking.CfcId));
            ImGui.TableNextColumn();
            ImGui.TextDisabled(JobAbbreviation(ranking.JobId));
            ImGui.TableNextColumn();
            ImGui.TextColored(UIHelpers.ParseColor(ranking.Percentile), ranking.Percentile.ToString());
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"{ranking.CharacterName}\npScore {ranking.Pscore:F1}\n#{ranking.Rank} / {ranking.TotalRanked} {JobAbbreviation(ranking.JobId)}, #{ranking.GlobalRank} / {ranking.GlobalTotalRank} overall");
        }
    }

    private void DrawLeaderboardActions()
    {
        StatusInline(mainView.Leaderboard);
        RightAlign(ImGui.CalcTextSize("Refresh").X + ImGui.GetStyle().FramePadding.X * 2);
        using (ImRaii.Disabled(mainView.Leaderboard.IsLoading || _leaderboardCfc.RowId == 0))
        {
            if (ImGui.SmallButton("Refresh##leader"))
                mainView.RefreshLeaderBoard();
        }
    }

    private void DrawLeaderboard()
    {
        if (_leaderboardCfc.RowId == 0 && mainView.Encounters.Data?.FirstOrDefault() is { } latest
            && contents.GetRowOrDefault(latest.CfcId) is { } latestCfc)
            _leaderboardCfc = latestCfc;

        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
        DrawDutyPicker();
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        DrawJobPicker();

        if (_leaderboardCfc.RowId == 0)
        {
            ImGui.TextDisabled("Pick a duty");
            return;
        }

        mainView.EnsureLeaderBoard(_leaderboardCfc.RowId, _leaderboardJob.RowId);
        var leaderboard = mainView.Leaderboard;
        if (mainView.LeaderboardKey != (_leaderboardCfc.RowId, _leaderboardJob.RowId) || leaderboard.Data is not { } data)
        {
            ImGui.TextDisabled(leaderboard.IsError ? "Could not load the leaderboard" : "Loading...");
            return;
        }
        if (data.Entries.Count == 0)
        {
            ImGui.TextDisabled("No ranked parses yet");
            return;
        }

        ImGui.TextDisabled(data.TotalRanked > data.Entries.Count ? $"Top {data.Entries.Count} of {data.TotalRanked}" : $"{data.TotalRanked} ranked");

        var ownKeys = mainView.Characters.Data?.Select(c => c.PersistentKey).Where(k => k.Length > 0).ToHashSet() ?? [];
        using var table = ImRaii.Table("##leadertable", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingFixedFit, ImGui.GetContentRegionAvail());
        if (!table)
            return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("#");
        ImGui.TableSetupColumn("Player", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Job");
        ImGui.TableSetupColumn("pScore");
        ImGui.TableHeadersRow();
        foreach (var entry in data.Entries)
        {
            ImGui.TableNextRow();
            if (entry.Character != null && ownKeys.Contains(entry.Character.PersistentKey))
                ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, ImGui.ColorConvertFloat4ToU32(UIHelpers.ColRowHovered));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.Rank.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.Character == null ? "Unknown" : $"{entry.Character.Name}@{entry.Character.Homeworld}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(JobAbbreviation(entry.JobId));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.Pscore.ToString("F1"));
        }
    }

    private void DrawDutyPicker()
    {
        var preview = _leaderboardCfc.RowId != 0 ? _leaderboardCfc.Name.ToString() : "Duty";
        using var combo = ImRaii.Combo("##dutypicker", preview, ImGuiComboFlags.HeightLarge);
        if (!combo)
            return;
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##dutyfilter", "Search duties...", ref _dutyFilter, 300);
        ImGui.Separator();
        var any = false;
        foreach (var cfc in contents)
        {
            var name = cfc.Name.ToString();
            if (name.Length == 0 || name.IndexOf(_dutyFilter, StringComparison.OrdinalIgnoreCase) == -1)
                continue;
            any = true;
            if (ImGui.Selectable($"{name}##{cfc.RowId}", cfc.RowId == _leaderboardCfc.RowId))
                _leaderboardCfc = cfc;
        }
        if (!any)
            ImGui.TextDisabled("No matches found");
    }

    private void DrawJobPicker()
    {
        var preview = _leaderboardJob.RowId != 0 ? _leaderboardJob.Abbreviation.ToString() : "All jobs";
        using var combo = ImRaii.Combo("##jobpicker", preview, ImGuiComboFlags.HeightLarge);
        if (!combo)
            return;
        if (ImGui.Selectable("All jobs", _leaderboardJob.RowId == 0))
            _leaderboardJob = default;
        foreach (var job in combatJobs)
        {
            if (ImGui.Selectable($"{job.Name}##{job.RowId}", job.RowId == _leaderboardJob.RowId))
                _leaderboardJob = job;
        }
    }

    private string JobAbbreviation(uint jobId) =>
        combatJobs.FirstOrDefault(j => j.RowId == jobId) is { RowId: not 0 } job ? job.Abbreviation.ToString() : jobId.ToString();

    private static void Card(string id, string title, Vector2 size, Action body, Action? actions = null)
    {
        using var child = ImRaii.Child(id, size, true);
        if (!child)
            return;
        ImGui.TextUnformatted(title);
        if (actions != null)
        {
            ImGui.SameLine();
            actions();
        }
        ImGui.Separator();
        body();
    }

    private static void StatPair(string label, string value)
    {
        ImGui.TableNextColumn();
        ImGui.TextDisabled(label);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(value);
    }

    private static void StatusInline<T>(OperationState<T> state)
    {
        switch (state.Status)
        {
            case OperationStatus.Loading:
                ImGui.TextDisabled("Loading...");
                break;
            case OperationStatus.Error:
                ImGui.TextUnformatted("Error");
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(state.Error?.Message ?? "Unknown error");
                break;
        }
    }

    private static void RightAlign(float width)
    {
        ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - width);
    }
}
