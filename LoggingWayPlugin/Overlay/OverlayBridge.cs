using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Dalamud.Game;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using LoggingWayPlugin.Meter;

namespace LoggingWayPlugin.Overlay;

// Publishes the live meter's default view as ACT CombatData: every value is a string and the local player is named "YOU"
public sealed class OverlayBridge : IDisposable
{
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromSeconds(1);
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly LiveMeter meter;
    private readonly Configuration config;
    // Consumers resolve jobs by English abbreviation regardless of client language
    private readonly Dictionary<uint, string> jobAbbreviations;
    private DateTime lastUpdate = DateTime.MinValue;
    private DateTime lastSentEncounterStart;
    private bool lastSentActive;

    public OverlayServer Server { get; } = new();

    public OverlayBridge(LiveMeter meter, Configuration config)
    {
        this.meter = meter;
        this.config = config;
        jobAbbreviations = Service.DataManager.GetExcelSheet<ClassJob>(ClientLanguage.English)
            .ToDictionary(j => j.RowId, j => j.Abbreviation.ToString());
        Service.Framework.Update += OnUpdate;
        ApplyConfig();
    }

    public void Dispose()
    {
        Service.Framework.Update -= OnUpdate;
        Server.Dispose();
    }

    public void ApplyConfig()
    {
        if (!config.EnableOverlayServer)
            Server.Stop();
        else if (!Server.IsRunning || Server.Port != config.OverlayServerPort)
            Server.Start(config.OverlayServerPort);
    }

    private void OnUpdate(IFramework framework)
    {
        if (!Server.IsRunning)
            return;
        var now = DateTime.Now;
        if (now - lastUpdate < UpdateInterval)
            return;
        lastUpdate = now;

        var snapshot = meter.Snapshot;
        if (!snapshot.HasData)
            return;
        // Once an encounter ends its final state is sent once, then nothing until the next pull
        if (!snapshot.Active && !lastSentActive && snapshot.StartedAt == lastSentEncounterStart)
            return;

        var message = BuildCombatData(snapshot);
        if (message == null)
            return;
        if (snapshot.StartedAt != lastSentEncounterStart)
            Service.Log.Debug($"Overlay: publishing encounter started {snapshot.StartedAt.ToLocalTime():HH:mm:ss} to {Server.ClientCount} client(s)");
        Server.BroadcastCombatData(message);
        lastSentActive = snapshot.Active;
        lastSentEncounterStart = snapshot.StartedAt;
    }

    private byte[]? BuildCombatData(MeterSnapshot snapshot)
    {
        var view = snapshot.View(MeterScope.Party);
        if (view.Rows.Count == 0)
            return null;

        var duration = snapshot.Duration;
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("type", "CombatData");

            w.WriteStartObject("Encounter");
            w.WriteString("title", snapshot.EncounterName);
            w.WriteString("name", snapshot.EncounterName);
            w.WriteString("CurrentZoneName", snapshot.ZoneName);
            WriteDuration(w, duration);
            WriteDamage(w, view.Damage, view.Dps, 100);
            WriteHealing(w, view.Healed, view.Hps, 100);
            w.WriteString("deaths", view.Deaths.ToString(Inv));
            var top = view.Rows.Select(r => r.Combatant).MaxBy(c => c.MaxHit);
            var topName = top is { IsLocalPlayer: true } ? "YOU" : top?.Name;
            w.WriteString("maxhit", top is { MaxHit: > 0 } ? $"{topName}-{top.MaxHitSkill}-{top.MaxHit.ToString(Inv)}" : "");
            w.WriteString("MAXHIT", top is { MaxHit: > 0 } ? top.MaxHit.ToString(Inv) : "");
            w.WriteEndObject();

            w.WriteStartObject("Combatant");
            foreach (var row in view.Rows)
            {
                var c = row.Combatant;
                var name = c.IsLocalPlayer ? "YOU" : c.Name;
                w.WriteStartObject(name);
                w.WriteString("name", name);
                w.WriteString("Job", jobAbbreviations.GetValueOrDefault(c.JobId, ""));
                WriteDuration(w, duration);
                WriteDamage(w, c.Damage, row.Dps, row.DamageShare * 100);
                WriteHealing(w, c.Healed, row.Hps, row.HealShare * 100);
                w.WriteString("hits", c.Hits.ToString(Inv));
                w.WriteString("misses", c.Misses.ToString(Inv));
                w.WriteString("swings", c.Swings.ToString(Inv));
                w.WriteString("crithits", c.CritHits.ToString(Inv));
                w.WriteString("crithit%", Percent(c.CritHits, c.Swings, 1));
                w.WriteString("DirectHitCount", c.DirectHits.ToString(Inv));
                w.WriteString("DirectHitPct", Percent(c.DirectHits, c.Hits, 1));
                w.WriteString("CritDirectHitCount", c.CritDirectHits.ToString(Inv));
                w.WriteString("CritDirectHitPct", Percent(c.CritDirectHits, c.Hits, 1));
                w.WriteString("maxhit", c.MaxHit > 0 ? $"{c.MaxHitSkill}-{c.MaxHit.ToString(Inv)}" : "");
                w.WriteString("MAXHIT", c.MaxHit > 0 ? c.MaxHit.ToString(Inv) : "");
                w.WriteString("heals", c.Heals.ToString(Inv));
                w.WriteString("critheals", c.CritHeals.ToString(Inv));
                w.WriteString("critheal%", Percent(c.CritHeals, c.Heals, 1));
                w.WriteString("maxheal", c.MaxHeal > 0 ? $"{c.MaxHealSkill}-{c.MaxHeal.ToString(Inv)}" : "");
                w.WriteString("MAXHEAL", c.MaxHeal > 0 ? c.MaxHeal.ToString(Inv) : "");
                w.WriteString("overHeal", c.OverHeal.ToString(Inv));
                w.WriteString("OverHealPct", Percent(c.OverHeal, c.Healed, 1));
                w.WriteString("damagetaken", c.DamageTaken.ToString(Inv));
                w.WriteString("healstaken", c.HealsTaken.ToString(Inv));
                w.WriteString("deaths", c.Deaths.ToString(Inv));
                w.WriteEndObject();
            }
            w.WriteEndObject();

            w.WriteString("isActive", snapshot.Active ? "true" : "false");
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteDuration(Utf8JsonWriter w, TimeSpan duration)
    {
        w.WriteString("duration", FormatDuration(duration));
        w.WriteString("DURATION", ((long)duration.TotalSeconds).ToString(Inv));
    }

    // Every combatant's dps is over the whole encounter, so ACT's dps and encdps are the same value here
    private static void WriteDamage(Utf8JsonWriter w, long damage, double dps, double share)
    {
        w.WriteString("damage", damage.ToString(Inv));
        w.WriteString("damage%", share.ToString("F0", Inv) + "%");
        foreach (var key in new[] { "dps", "encdps" })
            w.WriteString(key, dps.ToString("F2", Inv));
        foreach (var key in new[] { "DPS", "ENCDPS" })
            w.WriteString(key, Math.Round(dps).ToString("F0", Inv));
    }

    private static void WriteHealing(Utf8JsonWriter w, long healed, double hps, double share)
    {
        w.WriteString("healed", healed.ToString(Inv));
        w.WriteString("healed%", share.ToString("F0", Inv) + "%");
        w.WriteString("enchps", hps.ToString("F2", Inv));
        w.WriteString("ENCHPS", Math.Round(hps).ToString("F0", Inv));
    }

    private static string Percent(double part, double whole, int decimals) =>
        whole > 0 ? (part * 100 / whole).ToString("F" + decimals, Inv) + "%" : "0%";

    private static string FormatDuration(TimeSpan d) =>
        d.TotalHours >= 1
            ? $"{(int)d.TotalHours:00}:{d.Minutes:00}:{d.Seconds:00}"
            : $"{(int)d.TotalMinutes:00}:{d.Seconds:00}";
}
