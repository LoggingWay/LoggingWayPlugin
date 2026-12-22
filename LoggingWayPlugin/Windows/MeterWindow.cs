using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using LoggingWayPlugin.Meter;
using Lumina.Excel.Sheets;

namespace LoggingWayPlugin.Windows;

// Same layout and numbers as the overlay's default meter: duration and encounter, one job colored bar per combatant
// sized against the top dps, then deaths and raid dps. Details are in the row tooltips
public sealed class MeterWindow : Window
{
    private const uint JobIconBase = 62100;

    // From LMeter, the overlay's default job colors
    private static readonly Dictionary<uint, Vector4> JobColors = new()
    {
        [19] = Rgb(168, 210, 230), [21] = Rgb(207, 38, 33), [32] = Rgb(209, 38, 204), [37] = Rgb(121, 109, 48),
        [24] = Rgb(255, 240, 220), [28] = Rgb(134, 87, 255), [33] = Rgb(255, 231, 74), [40] = Rgb(144, 176, 255),
        [20] = Rgb(214, 156, 0), [22] = Rgb(65, 100, 205), [30] = Rgb(175, 25, 100), [34] = Rgb(228, 109, 4),
        [39] = Rgb(150, 90, 144), [41] = Rgb(16, 130, 16), [43] = Rgb(184, 154, 106),
        [23] = Rgb(145, 186, 94), [31] = Rgb(110, 225, 214), [38] = Rgb(226, 176, 175),
        [25] = Rgb(165, 121, 214), [27] = Rgb(45, 155, 120), [36] = Rgb(0, 185, 247), [35] = Rgb(232, 123, 123),
        [42] = Rgb(252, 146, 225),
        [0] = Rgb(218, 157, 46),
    };

    private readonly LiveMeter meter;
    private readonly Configuration config;
    private readonly Dictionary<uint, string> jobAbbreviations;

    public MeterWindow(LiveMeter meter, Configuration config)
        : base("LoggingWay Meter###LoggingWayMeter", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        this.meter = meter;
        this.config = config;
        jobAbbreviations = Service.DataManager.GetExcelSheet<ClassJob>().ToDictionary(j => j.RowId, j => j.Abbreviation.ExtractText());
        Size = new Vector2(300, 260);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(220, 120), MaximumSize = new Vector2(float.MaxValue, float.MaxValue) };
    }

    private static Vector4 Rgb(int r, int g, int b) => new(r / 255f, g / 255f, b / 255f, 1f);

    public override void Draw()
    {
        var snapshot = meter.Snapshot;
        var view = snapshot.View(config.MeterScope);

        DrawHeader(snapshot);
        ImGui.Separator();

        var footerHeight = ImGui.GetFrameHeightWithSpacing();
        using (var rows = ImRaii.Child("##meterrows", new Vector2(0, -footerHeight), false))
        {
            if (rows)
                DrawRows(view);
        }

        ImGui.Separator();
        DrawFooter(snapshot, view);
    }

    private void DrawHeader(MeterSnapshot snapshot)
    {
        DrawScopePicker();

        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(snapshot.Active ? UIHelpers.ColAccent : UIHelpers.ColMuted, snapshot.HasData ? FormatDuration(snapshot.Duration) : "--:--");

        if (!snapshot.HasData)
            return;
        var name = snapshot.EncounterName;
        ImGui.SameLine();
        var x = ImGui.GetWindowContentRegionMax().X - ImGui.CalcTextSize(name).X;
        if (x > ImGui.GetCursorPosX())
            ImGui.SetCursorPosX(x);
        ImGui.TextUnformatted(name);
        if (ImGui.IsItemHovered() && name != snapshot.ZoneName)
            ImGui.SetTooltip(snapshot.ZoneName);
    }

    public static readonly (MeterScope Scope, FontAwesomeIcon Icon, string Label)[] Scopes =
    [
        (MeterScope.Self, FontAwesomeIcon.User, "Only me"),
        (MeterScope.Party, FontAwesomeIcon.Users, "Party and alliance"),
        (MeterScope.All, FontAwesomeIcon.Globe, "All combatants"),
    ];

    private void DrawScopePicker()
    {
        var current = Array.Find(Scopes, s => s.Scope == config.MeterScope);
        if (current.Label == null)
            current = Scopes[1];
        if (ImGuiComponents.IconButton("##scope", current.Icon))
            ImGui.OpenPopup("##scopepicker");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"Showing: {current.Label}");

        using var popup = ImRaii.Popup("##scopepicker");
        if (!popup)
            return;
        foreach (var (scope, _, label) in Scopes)
        {
            if (ImGui.Selectable(label, scope == config.MeterScope) && scope != config.MeterScope)
            {
                config.MeterScope = scope;
                config.Save();
            }
        }
    }

    private void DrawRows(MeterView view)
    {
        if (view.Rows.Count == 0)
        {
            ImGui.TextDisabled("No combat yet");
            return;
        }

        var drawList = ImGui.GetWindowDrawList();
        var scale = ImGuiHelpers.GlobalScale;
        var rowHeight = ImGui.GetTextLineHeight() + 6 * scale;
        var topDps = view.Rows[0].Dps;
        using var spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, 2 * scale));

        foreach (var row in view.Rows)
        {
            var c = row.Combatant;
            var pos = ImGui.GetCursorScreenPos();
            var width = ImGui.GetContentRegionAvail().X;
            var end = pos + new Vector2(width, rowHeight);
            var color = JobColors.GetValueOrDefault(c.IsLimitBreak ? 0 : c.JobId, JobColors[0]);

            drawList.AddRectFilled(pos, end, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.38f)), 3 * scale);
            var fill = topDps > 0 ? (float)(row.Dps / topDps) : 0;
            if (fill > 0)
                drawList.AddRectFilled(pos, pos + new Vector2(width * fill, rowHeight), ImGui.GetColorU32(color with { W = 0.55f }), 3 * scale);

            var textX = pos.X + 4 * scale;
            if (!c.IsLimitBreak && c.JobId != 0)
            {
                var icon = Service.TextureProvider.GetFromGameIcon(new GameIconLookup(JobIconBase + c.JobId)).GetWrapOrEmpty();
                var iconSize = rowHeight - 2 * scale;
                var iconPos = pos + new Vector2(2 * scale, scale);
                drawList.AddImage(icon.Handle, iconPos, iconPos + new Vector2(iconSize));
                textX = iconPos.X + iconSize + 4 * scale;
            }

            var textY = pos.Y + (rowHeight - ImGui.GetTextLineHeight()) / 2;
            var value = row.Dps.ToString("N0");
            var valueX = end.X - ImGui.CalcTextSize(value).X - 4 * scale;
            var nameColor = c.IsLocalPlayer ? UIHelpers.ColAccent : c.InScope ? UIHelpers.ColWhite : UIHelpers.ColMuted;
            drawList.PushClipRect(new Vector2(textX, pos.Y), new Vector2(valueX - 4 * scale, end.Y), true);
            drawList.AddText(new Vector2(textX, textY), ImGui.GetColorU32(nameColor), c.Name);
            drawList.PopClipRect();
            drawList.AddText(new Vector2(valueX, textY), ImGui.GetColorU32(UIHelpers.ColWhite), value);

            ImGui.Dummy(new Vector2(width, rowHeight));
            if (ImGui.IsItemHovered())
                DrawTooltip(row);
        }
    }

    private void DrawTooltip(MeterRow row)
    {
        var c = row.Combatant;
        using var tooltip = ImRaii.Tooltip();
        ImGui.TextUnformatted(c.IsLimitBreak ? c.Name : $"{c.Name} ({jobAbbreviations.GetValueOrDefault(c.JobId, "?")})");
        ImGui.Separator();
        using var table = ImRaii.Table("##metertip", 2);
        if (!table)
            return;

        Stat("DPS", $"{row.Dps:N1}");
        Stat("Damage", $"{c.Damage:N0} ({row.DamageShare:P0})");
        Stat("Hits", c.Misses > 0 ? $"{c.Hits:N0} ({c.Misses:N0} missed)" : $"{c.Hits:N0}");
        Stat("Critical", Rate(c.CritHits, c.Swings));
        Stat("Direct hit", Rate(c.DirectHits, c.Hits));
        Stat("Critical direct hit", Rate(c.CritDirectHits, c.Hits));
        if (c.MaxHit > 0)
            Stat("Max hit", c.MaxHitSkill.Length > 0 ? $"{c.MaxHit:N0} ({c.MaxHitSkill})" : $"{c.MaxHit:N0}");
        if (c.Healed > 0)
        {
            Stat("HPS", $"{row.Hps:N1}");
            Stat("Healed", $"{c.Healed:N0} ({row.HealShare:P0})");
            Stat("Overheal", Rate(c.OverHeal, c.Healed));
            Stat("Critical heals", Rate(c.CritHeals, c.Heals));
        }
        if (c.DamageTaken > 0)
            Stat("Damage taken", $"{c.DamageTaken:N0}");
        Stat("Deaths", c.Deaths.ToString());
    }

    private static void Stat(string label, string value)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextColored(UIHelpers.ColMuted, label);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(value);
    }

    private static string Rate(double part, double whole) => whole > 0 ? $"{part / whole:P1}" : "-";

    private static void DrawFooter(MeterSnapshot snapshot, MeterView view)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(UIHelpers.ColMuted, $"Deaths: {view.Deaths}");

        var raid = $"Raid DPS: {view.Dps:N0}";
        ImGui.SameLine();
        var x = ImGui.GetWindowContentRegionMax().X - ImGui.CalcTextSize(raid).X;
        if (x > ImGui.GetCursorPosX())
            ImGui.SetCursorPosX(x);
        ImGui.TextUnformatted(raid);
        if (ImGui.IsItemHovered() && snapshot.HasData)
        {
            ImGui.SetTooltip(snapshot.UnattributedDotDamage > 0
                ? $"Total damage: {view.Damage:N0}\nDoT damage with no known source: {snapshot.UnattributedDotDamage:N0}"
                : $"Total damage: {view.Damage:N0}");
        }
    }

    private static string FormatDuration(TimeSpan d) =>
        d.TotalHours >= 1 ? $"{(int)d.TotalHours}:{d.Minutes:00}:{d.Seconds:00}" : $"{(int)d.TotalMinutes:00}:{d.Seconds:00}";
}
