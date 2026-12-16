using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Dalamud.Game;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using LoggingWayPlugin.Parsers;

namespace LoggingWayPlugin.Overlay;

// Publishes DamageParser state as ACT CombatData: every value is a string and the local player is named "YOU"
public sealed class OverlayBridge : IDisposable
{
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromSeconds(1);
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly record struct Stats(long Damage, long Healed, int Hits, int Crits, int DirectHits, int CritDirectHits, uint MaxHit, int Deaths)
    {
        public static Stats From(DamageParser.CombattantInfo c) =>
            new(c.TotalDamage, c.TotalHealing, c.HitCount, c.CritCount + c.CritDirectHitCount,
                c.DirectHitCount + c.CritDirectHitCount, c.CritDirectHitCount, c.MaxHit, c.Deaths);

        public static Stats operator +(Stats a, Stats b) =>
            new(a.Damage + b.Damage, a.Healed + b.Healed, a.Hits + b.Hits, a.Crits + b.Crits, a.DirectHits + b.DirectHits,
                a.CritDirectHits + b.CritDirectHits, Math.Max(a.MaxHit, b.MaxHit), a.Deaths + b.Deaths);
    }

    private readonly DamageParser parser;
    private readonly Configuration config;
    // Consumers resolve jobs by English abbreviation regardless of client language
    private readonly Dictionary<uint, string> jobAbbreviations;
    private DateTime lastUpdate = DateTime.MinValue;
    private DateTime lastSentEncounterStart;
    private bool lastSentActive;

    public OverlayServer Server { get; } = new();

    public OverlayBridge(DamageParser parser, Configuration config)
    {
        this.parser = parser;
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

        var active = parser.encounterActive;
        var start = parser.encounterStartTime;
        if (start == default)
            return;
        // Once an encounter ends its final state is sent once, then nothing until the next pull
        if (!active && !lastSentActive && start == lastSentEncounterStart)
            return;

        var message = BuildCombatData(active, start, now);
        if (message == null)
            return;
        if (start != lastSentEncounterStart)
            Service.Log.Debug($"Overlay: publishing encounter started {start:HH:mm:ss} to {Server.ClientCount} client(s)");
        Server.BroadcastCombatData(message);
        lastSentActive = active;
        lastSentEncounterStart = start;
    }

    private byte[]? BuildCombatData(bool active, DateTime start, DateTime now)
    {
        var combatants = parser.damageCounts.ToArray();
        if (combatants.Length == 0)
            return null;

        var end = active ? now : parser.encounterEndTime;
        var duration = TimeSpan.FromSeconds(Math.Max(1, Math.Floor((end - start).TotalSeconds)));
        var total = combatants.Aggregate(default(Stats), (sum, c) => sum + Stats.From(c.Value));
        var localName = Service.ObjectTable.LocalPlayer?.Name.TextValue;
        var zone = Utils.GetCurrentZoneName();

        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("type", "CombatData");

            w.WriteStartObject("Encounter");
            w.WriteString("title", zone);
            w.WriteString("CurrentZoneName", zone);
            WriteStats(w, total, total, duration);
            w.WriteEndObject();

            w.WriteStartObject("Combatant");
            foreach (var (key, info) in combatants)
            {
                var name = key == localName ? "YOU" : key;
                w.WriteStartObject(name);
                w.WriteString("name", name);
                w.WriteString("Job", jobAbbreviations.GetValueOrDefault(info.JobId, ""));
                WriteStats(w, Stats.From(info), total, duration);
                w.WriteEndObject();
            }
            w.WriteEndObject();

            w.WriteString("isActive", active ? "true" : "false");
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteStats(Utf8JsonWriter w, Stats s, Stats total, TimeSpan duration)
    {
        var seconds = duration.TotalSeconds;
        var dps = s.Damage / seconds;
        var hps = s.Healed / seconds;

        w.WriteString("duration", FormatDuration(duration));
        w.WriteString("DURATION", ((long)seconds).ToString(Inv));
        w.WriteString("damage", s.Damage.ToString(Inv));
        w.WriteString("damage%", Percent(s.Damage, total.Damage, 0));
        // We don't track per-combatant active time, so ACT's dps and encdps are the same value here
        foreach (var key in new[] { "dps", "encdps" })
            w.WriteString(key, dps.ToString("F2", Inv));
        foreach (var key in new[] { "DPS", "ENCDPS" })
            w.WriteString(key, Math.Round(dps).ToString("F0", Inv));
        w.WriteString("hits", s.Hits.ToString(Inv));
        w.WriteString("swings", s.Hits.ToString(Inv));
        w.WriteString("crithits", s.Crits.ToString(Inv));
        w.WriteString("crithit%", Percent(s.Crits, s.Hits, 1));
        w.WriteString("DirectHitCount", s.DirectHits.ToString(Inv));
        w.WriteString("DirectHitPct", Percent(s.DirectHits, s.Hits, 1));
        w.WriteString("CritDirectHitCount", s.CritDirectHits.ToString(Inv));
        w.WriteString("CritDirectHitPct", Percent(s.CritDirectHits, s.Hits, 1));
        w.WriteString("maxhit", s.MaxHit.ToString(Inv));
        w.WriteString("MAXHIT", s.MaxHit.ToString(Inv));
        w.WriteString("healed", s.Healed.ToString(Inv));
        w.WriteString("healed%", Percent(s.Healed, total.Healed, 0));
        w.WriteString("enchps", hps.ToString("F2", Inv));
        w.WriteString("ENCHPS", Math.Round(hps).ToString("F0", Inv));
        w.WriteString("deaths", s.Deaths.ToString(Inv));
    }

    private static string Percent(double part, double whole, int decimals) =>
        whole > 0 ? (part * 100 / whole).ToString("F" + decimals, Inv) + "%" : "0%";

    private static string FormatDuration(TimeSpan d) =>
        d.TotalHours >= 1
            ? $"{(int)d.TotalHours:00}:{d.Minutes:00}:{d.Seconds:00}"
            : $"{(int)d.TotalMinutes:00}:{d.Seconds:00}";
}
