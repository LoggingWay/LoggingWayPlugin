using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using LoggingWay.Contracts;
using LoggingWayPlugin.Api;
using LoggingWayPlugin.Recording;
using Lumina.Excel.Sheets;
using System.Diagnostics;
using System.IO;
using System.Numerics;

namespace LoggingWayPlugin.Windows;

// Every pull saved by the UploadQueue, with its upload status. Failed and pending ones can be retried or deleted from here
public class LocalEncountersWindow : Window
{
    private readonly UploadQueue queue;
    private readonly LoggingwayManager loggingwayManager;
    private readonly Configuration configuration;
    private readonly Action<string> showResult;
    private readonly Dictionary<(uint CfcId, uint Territory), string> dutyNames = new();
    private bool showUploaded = true;
    private string? status;

    public LocalEncountersWindow(UploadQueue queue, LoggingwayManager loggingwayManager, Configuration configuration, Action<string> showResult)
        : base("LoggingWay saved encounters###LGLOCALENCOUNTERS")
    {
        this.queue = queue;
        this.loggingwayManager = loggingwayManager;
        this.configuration = configuration;
        this.showResult = showResult;
        Size = new Vector2(720, 380);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        var entries = queue.Entries;
        var pending = entries.Count(e => e.Status == StoredEncounterStatus.Pending);
        var failed = entries.Count(e => e.Status == StoredEncounterStatus.Failed);
        var uploaded = entries.Count - pending - failed;

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted($"{pending} pending, {failed} failed, {uploaded} uploaded");
        var style = ImGui.GetStyle();
        var buttonsW = ImGui.CalcTextSize("Retry failed").X + ImGui.CalcTextSize("Open folder").X + style.FramePadding.X * 4 + style.ItemSpacing.X;
        ImGui.SameLine(ImGui.GetWindowContentRegionMax().X - buttonsW);
        using (ImRaii.Disabled(failed == 0))
        {
            if (ImGui.Button("Retry failed"))
                queue.RetryAllFailed();
        }
        ImGui.SameLine();
        if (ImGui.Button("Open folder"))
            OpenFolder();

        ImGui.Checkbox("Show uploaded", ref showUploaded);
        ImGui.SameLine();
        if (!configuration.EnableLoggingwayIntegration)
            ImGui.TextColored(UIHelpers.ColYellow, "Integration is disabled, nothing is recorded or uploaded");
        else if (loggingwayManager.LoginState != LoggingwayLoginState.LoggedIn)
            ImGui.TextColored(UIHelpers.ColYellow, "Not logged in, uploads resume once you are");
        if (queue.LoadError is { } loadError)
            ImGui.TextColored(UIHelpers.ColRed, $"Could not read {queue.Directory}: {loadError}");
        if (status != null)
            ImGui.TextColored(UIHelpers.ColRed, status);
        ImGui.Separator();

        var rows = showUploaded ? entries : entries.Where(e => e.Status != StoredEncounterStatus.Uploaded).ToList();
        if (rows.Count == 0)
        {
            ImGui.TextDisabled(queue.IsLoaded ? "No saved encounters" : "Loading...");
            return;
        }

        using var table = ImRaii.Table("##localencounters", 7,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.BordersInnerV,
            ImGui.GetContentRegionAvail());
        if (!table)
            return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Date");
        ImGui.TableSetupColumn("Duty", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Job");
        ImGui.TableSetupColumn("Result");
        ImGui.TableSetupColumn("Length");
        ImGui.TableSetupColumn("Status");
        ImGui.TableSetupColumn("##actions");
        ImGui.TableHeadersRow();

        var ctrlHeld = ImGui.GetIO().KeyCtrl;
        var uploadingId = queue.UploadingId;
        foreach (var entry in rows)
        {
            using var id = ImRaii.PushId(entry.Id);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(DateTimeOffset.FromUnixTimeMilliseconds(entry.StartedAtMs).LocalDateTime.ToString("yyyy-MM-dd HH:mm"));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(DutyName(entry));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(JobAbbreviation(entry.ClassJob));
            ImGui.TableNextColumn();
            if (entry.Outcome == EncounterOutcome.Clear)
                ImGui.TextColored(UIHelpers.ColGreen, "Clear");
            else
                ImGui.TextDisabled("Wipe");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(UIHelpers.FormatDuration(entry.DurationMs / 1000f));
            ImGui.TableNextColumn();
            DrawStatus(entry, entry.Id == uploadingId);

            ImGui.TableNextColumn();
            var busy = entry.Id == uploadingId;
            if (entry.Status == StoredEncounterStatus.Uploaded)
            {
                if (entry.Outcome == EncounterOutcome.Clear && entry.JobId is { } jobId && ImGui.SmallButton("Result"))
                    showResult(jobId);
            }
            else
            {
                using (ImRaii.Disabled(busy || entry is { Status: StoredEncounterStatus.Pending, NextAttemptAt: null }))
                {
                    if (ImGui.SmallButton("Retry"))
                        queue.Retry(entry.Id);
                }
            }
            ImGui.SameLine();
            using (ImRaii.Disabled(busy || !ctrlHeld))
            {
                if (ImGui.SmallButton("Delete"))
                    queue.Delete(entry.Id);
            }
            if (!ctrlHeld && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Hold Ctrl to delete");
        }
    }

    private static void DrawStatus(StoredEncounter entry, bool uploading)
    {
        switch (entry.Status)
        {
            case StoredEncounterStatus.Uploaded:
                ImGui.TextColored(UIHelpers.ColGreen, "Uploaded");
                break;
            case StoredEncounterStatus.Failed:
                ImGui.TextColored(UIHelpers.ColRed, "Failed");
                break;
            case StoredEncounterStatus.Pending when uploading:
                ImGui.TextColored(UIHelpers.ColAccent, "Uploading...");
                break;
            case StoredEncounterStatus.Pending when entry.NextAttemptAt is { } next:
                var wait = next - DateTime.UtcNow;
                ImGui.TextColored(UIHelpers.ColYellow, wait > TimeSpan.Zero ? $"Retry in {UIHelpers.FormatDuration((float)wait.TotalSeconds)}" : "Retrying");
                break;
            default:
                ImGui.TextColored(UIHelpers.ColYellow, "Queued");
                break;
        }
        if (!ImGui.IsItemHovered())
            return;

        var lines = new List<string>();
        if (entry.LastError != null)
            lines.Add(entry.LastError);
        if (entry.Attempts > 0)
            lines.Add($"{entry.Attempts} attempt(s)");
        if (entry.UploadedAt is { } uploadedAt)
            lines.Add($"Uploaded {uploadedAt.ToLocalTime():yyyy-MM-dd HH:mm}, job {entry.JobId}");
        lines.Add($"{entry.PlayerName} lv{entry.Level}, {entry.EventCount:N0} events, {entry.PayloadSize / 1024.0:N0} KiB");
        lines.Add(entry.Id + UploadQueue.PayloadExtension);
        ImGui.SetTooltip(string.Join('\n', lines));
    }

    // cfcId 0 means the plugin could not tell the duty, the server resolves it from the territory and so do we
    private string DutyName(StoredEncounter entry)
    {
        var key = (entry.CfcId, entry.TerritoryType);
        if (dutyNames.TryGetValue(key, out var name))
            return name;
        var cfc = Service.DataManager.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(entry.CfcId);
        name = entry.CfcId != 0 && cfc is { } c ? c.Name.ToString() : string.Empty;
        if (name.Length == 0)
            name = Service.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(entry.TerritoryType)?.PlaceName.ValueNullable?.Name.ToString() ?? string.Empty;
        if (name.Length == 0)
            name = $"Territory {entry.TerritoryType}";
        dutyNames[key] = name;
        return name;
    }

    private static string JobAbbreviation(byte classJob) =>
        Service.DataManager.GetExcelSheet<ClassJob>().GetRowOrDefault(classJob)?.Abbreviation.ToString() is { Length: > 0 } abbreviation
            ? abbreviation
            : classJob.ToString();

    private void OpenFolder() => Task.Run(() =>
    {
        try
        {
            Directory.CreateDirectory(queue.Directory);
            Process.Start(new ProcessStartInfo { FileName = queue.Directory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            status = $"Opening folder failed: {ex.Message}";
        }
    });
}
