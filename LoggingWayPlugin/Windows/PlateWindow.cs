using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using LoggingWay.Contracts;
using LoggingWayPlugin.Api;
using LoggingWayPlugin.Profile;
using LoggingWayPlugin.RPC;
using Lumina.Excel.Sheets;
using System.Numerics;

namespace LoggingWayPlugin.Windows;

// Shows the copy of the adventure plate exactly as it would be uploaded, and uploads it on request
public class PlateWindow : Window
{
    private const float PortraitHeight = 300;

    private readonly PlateSharer sharer;
    private readonly LoggingwayManager loggingwayManager;
    private readonly OperationState<IReadOnlyList<CharacterInfo>> characters = new();

    public PlateWindow(PlateSharer sharer, LoggingwayManager manager) : base("Adventurer Plate###LGPLATE")
    {
        this.sharer = sharer;
        loggingwayManager = manager;
        Size = new Vector2(560, 420);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void OnOpen() => RefreshCharacters();

    public override void Draw()
    {
        ImGui.TextWrapped("Open your adventurer plate in game, then press the Read Plate button");
        using (ImRaii.Disabled(!sharer.IsOwnPlateShown || sharer.IsReading))
        {
            if (ImGui.Button("Read Plate"))
                sharer.RequestCapture();
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && !sharer.IsReading)
            ImGui.SetTooltip("Your adventurer plate must be open in game");
        if (sharer.IsReading)
        {
            ImGui.SameLine();
            ImGui.TextColored(UIHelpers.ColYellow, "This can take a minute, leave the plate open");
        }
        ImGui.Separator();

        var captured = sharer.Captured;
        if (captured == null)
        {
            ImGui.TextDisabled("No plate read yet.");
            return;
        }

        var preview = captured.Portrait.Preview;
        var size = new Vector2(PortraitHeight * preview.Width / preview.Height, PortraitHeight);
        using (var left = ImRaii.Child("##portrait", size with { X = size.X + ImGui.GetStyle().WindowPadding.X * 2 }, false))
        {
            if (left)
                ImGui.Image(preview.Handle, size);
        }
        ImGui.SameLine();
        using (var right = ImRaii.Child("##fields", new Vector2(0, size.Y), false))
        {
            if (right)
                DrawFields(captured);
        }

        ImGui.Separator();
        DrawActions(captured);
    }

    private void DrawFields(CapturedPlate captured)
    {
        var plate = captured.Plate;
        using var table = ImRaii.Table("##platefields", 2, ImGuiTableFlags.SizingStretchProp);
        if (!table)
            return;
        var character = plate.Character;
        var profile = plate.Profile;
        Field("Name", character.Name);
        Field("World", WorldName(character.HomeWorld));
        Field("Title", TitleName(profile.Title, character.Sex));
        Field("Job", $"{UIHelpers.JobIdToClassJob(character.ClassJob)} {character.Level}");
        Field("Preferred job", profile.PreferredClassJob == 0 ? "-" : UIHelpers.JobIdToClassJob(profile.PreferredClassJob));
        Field("Grand Company", profile.GrandCompany == 0 ? "-" : $"{Row<GrandCompany>(profile.GrandCompany)?.Name.ExtractText()} (rank {profile.GrandCompanyRank})");
        Field("Free Company", profile.FreeCompany.Length == 0 ? "-" : profile.FreeCompany);
        Field("Play styles", profile.PlayStyles.Length == 0 ? "-" : string.Join(", ", profile.PlayStyles.Select(p => Row<CharaCardPlayStyle>(p)?.Name.ExtractText() ?? p.ToString())));
        Field("Active hours", $"Weekdays {Hours(profile.ActiveHoursWeekdays)}, weekends {Hours(profile.ActiveHoursWeekends)}");
        Field("Search comment", profile.SearchComment.Length == 0 ? "-" : profile.SearchComment);
        var design = plate.Design;
        Field("Design", $"Base {design.BasePlate}, borders {design.TopBorder}/{design.BottomBorder}, decorations {string.Join(" ", design.Decorations)}");
        Field("Portrait", $"Background {design.BannerBg}, frame {design.BannerFrame}, accent {design.BannerDecoration}");
        Field("Portrait image", PortraitSummary(captured.Portrait));
        Field("Read at", DateTimeOffset.FromUnixTimeMilliseconds(plate.CapturedAtMs).ToLocalTime().ToString("g"));
    }

    private void DrawActions(CapturedPlate captured)
    {
        var loggedIn = loggingwayManager.LoginState == LoggingwayLoginState.LoggedIn;
        var registered = IsRegistered(captured.Plate.Character);
        using (ImRaii.Disabled(!loggedIn || registered == false || sharer.Upload.IsLoading))
        {
            if (ImGui.Button("Upload to LoggingWay"))
                sharer.UploadCaptured();
        }
        ImGui.SameLine();

        if (!loggedIn)
            ImGui.TextDisabled("Log in to upload");
        else if (registered == false)
            ImGui.TextColored(UIHelpers.ColYellow, "This character is not registered on LoggingWay");
        else
            DrawUploadStatus(captured);
    }

    private void DrawUploadStatus(CapturedPlate captured)
    {
        var upload = sharer.Upload;
        switch (upload.Status)
        {
            case OperationStatus.Loading:
                ImGui.TextDisabled("Uploading...");
                break;
            case OperationStatus.Error:
                ImGui.TextColored(UIHelpers.ColRed, "Upload failed");
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(upload.Error?.Message ?? "Unknown error");
                break;
            case OperationStatus.Success when upload.Data == captured.Plate.CapturedAtMs:
                ImGui.TextColored(UIHelpers.ColGreen, "Uploaded");
                break;
        }
    }

    // Null while the character list is unknown, the server checks it anyway
    private bool? IsRegistered(PlateCharacter character)
    {
        if (characters.Data == null)
            return null;
        var world = WorldName(character.HomeWorld);
        return characters.Data.Any(c => c.Name == character.Name && string.Equals(c.Homeworld, world, StringComparison.OrdinalIgnoreCase));
    }

    private async void RefreshCharacters()
    {
        if (loggingwayManager.LoginState != LoggingwayLoginState.LoggedIn || characters.IsLoading)
            return;
        characters.SetLoading();
        try
        {
            var reply = await loggingwayManager.GetCharacters();
            characters.SetSuccess(reply.Characters);
        }
        catch (Exception ex)
        {
            characters.SetError(ex);
        }
    }

    private static string PortraitSummary(PortraitImage portrait)
    {
        var size = $"{portrait.Preview.Width}x{portrait.Preview.Height}, {portrait.Webp.Length / 1024.0:N0} KB";
        return portrait.FrameCount == 1 ? $"Still, {size}" : $"Animated, {portrait.FrameCount} frames over {portrait.DurationMs / 1000.0:N1} s, {size}";
    }

    private static void Field(string label, string value)
    {
        ImGui.TableNextColumn();
        ImGui.TextDisabled(label);
        ImGui.TableNextColumn();
        ImGui.TextWrapped(value);
    }

    // Assumes bit n is hour n
    private static string Hours(uint mask)
    {
        var ranges = new List<string>();
        for (var hour = 0; hour < 24; hour++)
        {
            if ((mask & (1u << hour)) == 0)
                continue;
            var start = hour;
            while (hour + 1 < 24 && (mask & (1u << (hour + 1))) != 0)
                hour++;
            ranges.Add($"{start}-{hour + 1}h");
        }
        return ranges.Count == 0 ? "-" : string.Join(" ", ranges);
    }

    private static string WorldName(ushort world) => Row<World>(world)?.Name.ExtractText() ?? world.ToString();

    private static string TitleName(ushort title, byte sex)
    {
        if (title == 0 || Row<Title>(title) is not { } row)
            return "-";
        return (sex == 1 ? row.Feminine : row.Masculine).ExtractText();
    }

    private static T? Row<T>(uint rowId) where T : struct, Lumina.Excel.IExcelRow<T> =>
        Service.DataManager.GetExcelSheet<T>().GetRowOrDefault(rowId);
}
