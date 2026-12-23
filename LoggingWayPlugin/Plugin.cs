using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using LoggingWayPlugin.Api;
using LoggingWayPlugin.Logging;
using LoggingWayPlugin.Logging.Decoding;
using LoggingWayPlugin.Meter;
using LoggingWayPlugin.Overlay;
using LoggingWayPlugin.Profile;
using LoggingWayPlugin.Providers;
using LoggingWayPlugin.Recording;
using LoggingWayPlugin.Windows;
using System.IO;

namespace LoggingWayPlugin;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;

    private const string CommandName = "/loggingway";
    private const string MeterCommandName = "/loggingwaymeter";
    public Configuration Configuration { get; init; }

    public readonly WindowSystem WindowSystem = new("LoggingWayPlugin");
    private readonly ConfigWindow ConfigWindow = null!;
    private readonly MainWindow MainWindow = null!;
    private readonly ResultWindow ResultWindow = null!;
    private readonly MeterWindow MeterWindow = null!;
    private readonly DebugWindow DebugWindow = null!;
    private readonly LocalEncountersWindow LocalEncountersWindow = null!;
    private readonly PlateWindow PlateWindow = null!;
    private readonly OnboardingWindow OnboardingWindow = null!;

    public readonly PacketHandlersHooks packetHandlersHooks = null!;
    public readonly LiveMeter liveMeter = null!;
    public readonly EncounterRecorder encounterRecorder = null!;
    public readonly UploadQueue uploadQueue = null!;
    public readonly LoggingwayManager loggingwayManager = null!;
    public readonly PacketCapture packetCapture = null!;
    public readonly LogManager logManager = null!;
    public readonly PlateSharer plateSharer = null!;
    // Null when the overlay server could not be set up, everything else works without it
    public readonly OverlayBridge? overlayBridge;
    public readonly BrowserOverlays browserOverlays = null!;

    public Plugin()
    {
        Service.Initialize(PluginInterface);
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        try
        {
            loggingwayManager = new LoggingwayManager(new LoggingwayApiClient(Configuration));
            uploadQueue = new UploadQueue(Configuration, loggingwayManager);
            encounterRecorder = new EncounterRecorder(Configuration, uploadQueue);
            liveMeter = new LiveMeter();
            packetHandlersHooks = new PacketHandlersHooks(encounterRecorder, liveMeter);
            packetCapture = new PacketCapture();
            logManager = new LogManager(Configuration, packetCapture);
            plateSharer = new PlateSharer(loggingwayManager);
            try
            {
                overlayBridge = new OverlayBridge(liveMeter, Configuration);
            }
            catch (Exception ex)
            {
                Service.Log.Error(ex, "Overlay server failed to initialize");
            }

            browserOverlays = new BrowserOverlays(Configuration, WindowSystem);

            MainWindow = new MainWindow(this);
            MeterWindow = new MeterWindow(liveMeter, Configuration);
            ConfigWindow = new ConfigWindow(this);
            ResultWindow = new ResultWindow(loggingwayManager, Configuration, uploadQueue, () => MainWindow.IsOpen = true, () => LocalEncountersWindow.IsOpen = true);
            DebugWindow = new DebugWindow(packetCapture, logManager,
                new PacketDecoder(packetCapture.GameVersion, Configuration.OpcodeOverrides, Configuration.Save), Configuration);
            LocalEncountersWindow = new LocalEncountersWindow(uploadQueue, loggingwayManager, Configuration, ShowUploadResult);
            PlateWindow = new PlateWindow(plateSharer, loggingwayManager);
            OnboardingWindow = new OnboardingWindow(this) { IsOpen = !Configuration.OnboardingCompleted };
            uploadQueue.ClearUploaded += OnClearUploaded;

            WindowSystem.AddWindow(ConfigWindow);
            WindowSystem.AddWindow(MainWindow);
            WindowSystem.AddWindow(MeterWindow);
            WindowSystem.AddWindow(ResultWindow);
            WindowSystem.AddWindow(DebugWindow);
            WindowSystem.AddWindow(LocalEncountersWindow);
            WindowSystem.AddWindow(PlateWindow);
            WindowSystem.AddWindow(OnboardingWindow);
            Service.CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
            {
                HelpMessage = "Display the main UI of LoggingWay. Saved encounters: /loggingway encounters. Adventurer plate: /loggingway plate. Show/hide in-game overlays: /loggingway overlays. Welcome: /loggingway welcome. Debug: /loggingway debug | log start|stop|split|dump|snapshot|marker <text>"
            });
            Service.CommandManager.AddHandler(MeterCommandName, new CommandInfo(OnMeterCommand)
            {
                HelpMessage = "Display a damage meter from LoggingWay"
            });

            PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
            PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
            PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
            Service.ClientState.CfPop += OnCfPop;
        }
        catch (Exception ex)
        {
            // Dalamud does not dispose a plugin whose constructor threw, so whatever got hooked is released here
            Service.Log.Error(ex, "LoggingWay failed to initialize");
            Dispose();
            throw;
        }
    }

    // Also called on a partially constructed plugin, so everything may be null
    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        Service.ClientState.CfPop -= OnCfPop;
        Service.CommandManager.RemoveHandler(CommandName);
        Service.CommandManager.RemoveHandler(MeterCommandName);

        browserOverlays?.Dispose();
        WindowSystem.RemoveAllWindows();

        ConfigWindow?.Dispose();
        MainWindow?.Dispose();
        overlayBridge?.Dispose();
        packetHandlersHooks?.Dispose();
        liveMeter?.Dispose();
        encounterRecorder?.Dispose();
        uploadQueue?.Dispose();
        ResultWindow?.Dispose();
        OnboardingWindow?.Dispose();
        DebugWindow?.Dispose();
        plateSharer?.Dispose();
        loggingwayManager?.Dispose();
        logManager?.Dispose();
        packetCapture?.Dispose();
    }

    private void OnCommand(string command, string args)
    {
        var parts = args.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        switch (parts.FirstOrDefault()?.ToLowerInvariant())
        {
            case null:
                MainWindow.Toggle();
                break;
            case "encounters":
            case "uploads":
                LocalEncountersWindow.Toggle();
                break;
            case "plate":
                PlateWindow.Toggle();
                break;
            case "welcome":
                OpenOnboardingUi();
                break;
            case "overlays":
                browserOverlays.ToggleVisible();
                break;
            case "packets":
            case "debug":
                DebugWindow.Toggle();
                break;
            case "log":
                OnLogCommand(parts.Skip(1).ToArray());
                break;
            default:
                Service.ChatGui.PrintError($"[LoggingWay]Unknown subcommand '{parts[0]}'");
                break;
        }
    }

    private void OnLogCommand(string[] parts)
    {
        switch (parts.FirstOrDefault()?.ToLowerInvariant())
        {
            case "start":
                Service.ChatGui.Print($"[LoggingWay]Manual log started: {Path.GetFileName(logManager.StartManual())}");
                break;
            case "stop":
                logManager.Stop();
                Service.ChatGui.Print("[LoggingWay]Log stopped");
                break;
            case "split":
                var next = logManager.Split();
                Service.ChatGui.Print(next == null ? "[LoggingWay]No active log" : $"[LoggingWay]Continuing in {Path.GetFileName(next)}");
                break;
            case "snapshot":
                var actors = logManager.WriteActorSnapshot("command");
                Service.ChatGui.Print(actors == null ? "[LoggingWay]No active log" : $"[LoggingWay]Wrote {actors} actors to the log");
                break;
            case "marker":
                var text = parts.Length > 1 ? parts[1] : DateTime.Now.ToString("HH:mm:ss");
                if (parts.Length > 2)
                    text += " " + parts[2];
                Service.ChatGui.Print(logManager.AddMarker(text) ? $"[LoggingWay]Marker added: {text}" : "[LoggingWay]No active log");
                break;
            case "dump":
                if (logManager.CurrentLogPath is not { } path)
                {
                    Service.ChatGui.PrintError("[LoggingWay]No active log");
                    break;
                }
                var overrides = new Dictionary<string, PacketKind>(Configuration.OpcodeOverrides);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var output = await LogDumper.DumpToTextAsync(path, overrides).ConfigureAwait(false);
                        await Service.Framework.RunOnFrameworkThread(() => Service.ChatGui.Print($"[LoggingWay]Dumped to {output}")).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Service.Log.Error(ex, "Log dump failed");
                    }
                });
                break;
            default:
                var session = logManager.CurrentSession;
                Service.ChatGui.Print(session == null
                    ? "[LoggingWay]Not logging. Usage: /loggingway log start|stop|split|dump|snapshot|marker <text>"
                    : $"[LoggingWay]{(logManager.IsManualSession ? "Manual" : "Auto")} log {Path.GetFileName(session.FilePath)}, {session.RecordsWritten:N0} records");
                break;
        }
    }
    private void OnMeterCommand(string command, string args) => MeterWindow.Toggle();

    private void OnCfPop(Lumina.Excel.Sheets.ContentFinderCondition condition)
    {
        if (!Configuration.SendReminderOnZoningIntoDuty)
            return;
        var duty = condition.Name.ToString();
        if (!Configuration.EnableLoggingwayIntegration)
            Notifier.Show($"{duty}: LoggingWay uploads are turned off, this duty will not be ranked");
        else if (loggingwayManager.LoginState != LoggingwayLoginState.LoggedIn)
            Notifier.Show($"{duty}: you are not logged in to LoggingWay. Pulls are saved and uploaded once you log in", Dalamud.Interface.ImGuiNotification.NotificationType.Warning, ToggleMainUi);
        else
            Notifier.Show($"{duty}: your pulls will be uploaded to LoggingWay, clears are ranked");
    }

    private void OnClearUploaded(string jobId, bool retried)
    {
        if (retried)
            ResultWindow.view.AnnounceWhenReady(jobId);
        else
            ResultWindow.view.BeginPolling(jobId);
    }

    private void ShowUploadResult(string jobId)
    {
        ResultWindow.view.BeginPolling(jobId);
        ResultWindow.IsOpen = true;
    }

    public void ToggleConfigUi() => ConfigWindow.Toggle();
    public void ToggleMainUi() => MainWindow.Toggle();
    public void ToggleDebugUi() => DebugWindow.Toggle();
    public void ToggleMeterUi() => MeterWindow.Toggle();
    public void ToggleLocalEncountersUi() => LocalEncountersWindow.Toggle();
    public void TogglePlateUi() => PlateWindow.Toggle();
    public void OpenOnboardingUi() => OnboardingWindow.IsOpen = true;
}
