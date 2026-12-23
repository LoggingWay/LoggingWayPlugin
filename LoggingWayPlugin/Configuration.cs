using Dalamud.Configuration;
using LoggingWay.Contracts;
using LoggingWayPlugin.RPC;
using LoggingWayPlugin.Logging.Decoding;
using LoggingWayPlugin.Meter;
using LoggingWayPlugin.Overlay.Browser;
using System;
using System.Text.Json.Serialization;

namespace LoggingWayPlugin;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;


    // Plugin settings
    public bool EnableRawLogging { get; set; } = false;
    // Raw logs and their dumps are pruned on startup after this many days, 0 keeps them forever
    public int KeepRawLogsDays { get; set; } = 14;
    // Outside of duties only when enabled, open world logs get large quickly
    public bool LogAllZones { get; set; } = false;
    // Empty means <plugin config dir>/logs
    public string LogDirectory { get; set; } = string.Empty;
    // "<game version>|<Rx/Tx>|<opcode hex>" -> decoder, set from the debug window
    public Dictionary<string, PacketKind> OpcodeOverrides { get; set; } = new();

    // OverlayPlugin-compatible feed for NativeMeters and ACT overlays. Off by default because IINACT uses the same port
    public bool EnableOverlayServer { get; set; } = false;
    public int OverlayServerPort { get; set; } = 10501;
    // Web overlays drawn in game, each with its own window. Rendered by Servo in the overlay helper process
    public List<BrowserOverlayConfig> BrowserOverlays { get; set; } = new();

    public MeterScope MeterScope { get; set; } = MeterScope.Party;

    // Loggingway related settings
    public bool EnableLoggingwayIntegration { get; set; } = true;
    // Both are notifications now, the names are kept so saved settings still apply
    public bool SendReminderOnZoningIntoDuty { get; set; } = true;
    public bool SendChatNotificationsOnUpload { get; set; } = true;

    public string ApiBaseUrl { get; set; } = "https://loggingway.nl/api/v1/";
    public bool AutoOpenResultWindow { get; set; } = true;
    // Saved encounters that made it to the server are pruned on startup after this many days, 0 keeps them forever.
    // Pending and failed ones are never pruned
    public int KeepUploadedEncountersDays { get; set; } = 30;

    // Not user facing stuff
    public bool OnboardingCompleted { get; set; } = false;
    public string RefreshToken { get; set; } = string.Empty;
    public DateTime RefreshTokenExpiresAt { get; set; } = DateTime.MinValue;

    // Renamed when the DTOs moved out of Proto, so configs saved with the old $type names skip the stale caches instead of failing to load
    public OperationState<IReadOnlyList<CharacterInfo>> CachedCharacters { get; set; } = new();
    public OperationState<IReadOnlyList<EncounterSummary>> CachedEncounters { get; set; } = new();


    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
