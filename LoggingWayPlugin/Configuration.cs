using Dalamud.Configuration;
using LoggingWay.Contracts;
using LoggingWayPlugin.RPC;
using LoggingWayPlugin.Logging.Decoding;
using System;
using System.Text.Json.Serialization;

namespace LoggingWayPlugin;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;
    public string GameVersion { get; set; } = "";


    // Plugin settings
    public bool EnableRawLogging { get; set; } = true;
    // Outside of duties only when enabled, open world logs get large quickly
    public bool LogAllZones { get; set; } = false;
    // Empty means <plugin config dir>/logs
    public string LogDirectory { get; set; } = string.Empty;
    // "<game version>|<Rx/Tx>|<opcode hex>" -> decoder, set from the debug window
    public Dictionary<string, PacketKind> OpcodeOverrides { get; set; } = new();

    public int EncounterEndDelayMs { get; set; } = 5000;

    // OverlayPlugin-compatible feed for NativeMeters and ACT overlays. Off by default because IINACT uses the same port
    public bool EnableOverlayServer { get; set; } = false;
    public int OverlayServerPort { get; set; } = 10501;

    //UI Settings
    // Header
    public bool ShowHeader = true;
    public bool ShowTimer = true;
    public bool ShowZoneName = true;
    public bool ShowTotalDamage= true;
    public bool ShowTotalHealed = true;
    public bool ShowRank = true;
    public bool ShowMaxHit = true;

    // DPS Table
    public bool ShowDpsTable = true;
    public bool ShowDpsName = true;
    public bool ShowDpsValue = true;
    public bool ShowDpsPercent = true;
    public bool ShowDamage = true;
    public bool ShowSwings = true;
    public bool ShowDirectHit = true;
    public bool ShowCritHit = true;
    public bool ShowCritDirectHit = true;
    public bool ShowMaxHitColumn = true;
    public bool ShowDeaths = true;

    // HPS Table
    public bool ShowHpsTable = true;
    public bool ShowHpsValue = true;
    public bool ShowHpsPercent = true;
    public bool ShowHealed = true;
    public bool ShowEffectiveHeal = true;
    public bool ShowShield = true;
    public bool ShowOverheal = true;


    // Loggingway related settings
    public bool EnableLoggingwayIntegration { get; set; } = true;
    public bool SendReminderOnZoningIntoDuty { get; set; } = true;
    public bool SendChatNotificationsOnUpload { get; set; } = true;

    public string ApiBaseUrl { get; set; } = "https://loggingway.nl/api/v1/";
    public bool AutoOpenResultWindow { get; set; } = true;

    // Not user facing stuff
    public string RefreshToken { get; set; } = string.Empty;
    public DateTime RefreshTokenExpiresAt { get; set; } = DateTime.MinValue;

    // Renamed when the DTOs moved out of Proto, so configs saved with the old $type names skip the stale caches instead of failing to load
    public OperationState<IReadOnlyList<CharacterInfo>> CachedCharacters { get; set; } = new();
    public OperationState<IReadOnlyList<EncounterSummary>> CachedEncounters { get; set; } = new();
    //Debug values
    public bool OutputEventsToLog { get; set; } = false;
    public bool IsConfigWindowMovable { get; set; } = true;

    
    // add one per T you actually use
    // The below exists just to make saving less cumbersome
    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
