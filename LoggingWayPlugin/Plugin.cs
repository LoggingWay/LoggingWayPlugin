using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LoggingWayPlugin.Parser;
using LoggingWayPlugin.Parsers;
using LoggingWayPlugin.Api;
using LoggingWayPlugin.Logging;
using LoggingWayPlugin.Logging.Decoding;
using LoggingWayPlugin.Overlay;
using LoggingWayPlugin.Providers;
using LoggingWayPlugin.Recording;
using LoggingWayPlugin.Windows;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using static FFXIVClientStructs.ThisAssembly.Git;

namespace LoggingWayPlugin;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;

    private const string CommandName = "/loggingway";
    private const string DpsCommandName = "/loggingwaymeter";
    public Configuration Configuration { get; init; }

    public readonly WindowSystem WindowSystem = new("LoggingWayPlugin");
    private ConfigWindow ConfigWindow { get; init; }
    private MainWindow MainWindow { get; init; }
    private ResultWindow ResultWindow { get; init; }
    private ParsingWindow ParsingWindow { get; init; }
    private DebugWindow DebugWindow { get; init; }

    public readonly PacketHandlersHooks packetHandlersHooks;
    public readonly DamageParser parser = null!;
    public readonly EncounterRecorder encounterRecorder = null!;
    public readonly DebugParser debugParser = null!;
    public readonly LoggingwayManager loggingwayManager = null!;
    public readonly PacketCapture packetCapture = null!;
    public readonly LogManager logManager = null!;
    public readonly OverlayBridge overlayBridge = null!;
    //public ZoneDownHookManager ZoneDownHooks { get; }
    public Plugin()
    {
        Service.Initialize(PluginInterface);
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        try
        {
            Service.Log.Verbose("Initializing Loggingway client...");
            loggingwayManager = new LoggingwayManager(new LoggingwayApiClient(Configuration));
            Service.Log.Verbose("Initializing Packet Handlers hooks...");
            encounterRecorder = new EncounterRecorder(Configuration, loggingwayManager);
            packetHandlersHooks = new PacketHandlersHooks(Configuration, encounterRecorder);
            Service.Log.Verbose("Initializing Parsing module...");
            parser = new DamageParser(packetHandlersHooks, Configuration);
            Service.Log.Verbose("Initializing Logging module...");

            debugParser = new DebugParser(packetHandlersHooks, Configuration);
            Service.Log.Verbose("Initializing raw packet logging...");
            packetCapture = new PacketCapture();
            logManager = new LogManager(Configuration, packetCapture);
            Service.Log.Verbose("Initializing overlay server...");
            overlayBridge = new OverlayBridge(parser, Configuration);
        }
        catch (Exception ex)
        {
                        Service.Log.Error($"Error during initialization: {ex}");
        }
        MainWindow = new MainWindow(this);
        ParsingWindow = new ParsingWindow(parser, Configuration);

        ConfigWindow = new ConfigWindow(this);
        ResultWindow = new ResultWindow(loggingwayManager,Configuration);
        DebugWindow = new DebugWindow(packetCapture, logManager,
            new PacketDecoder(packetCapture.GameVersion, Configuration.OpcodeOverrides, Configuration.Save), Configuration);
        if (encounterRecorder != null)
            encounterRecorder.ClearUploaded += ResultWindow.view.BeginPolling;
        WindowSystem.AddWindow(ConfigWindow);
        WindowSystem.AddWindow(MainWindow);
        WindowSystem.AddWindow(ParsingWindow);
        WindowSystem.AddWindow(ResultWindow);
        WindowSystem.AddWindow(DebugWindow);
        Service.CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Display the main UI of LoggingWay. Debug: /loggingway debug | log start|stop|split|dump|snapshot|marker <text>"
        });
        Service.CommandManager.AddHandler(DpsCommandName, new CommandInfo(OnDpsCommand)
            {
            HelpMessage = "Display a damage meter from LoggingWay"
        });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;


        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;


        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;



    }
    public void Dispose()
    {
        // Unregister all actions to not leak anything during disposal of plugin
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        


        WindowSystem.RemoveAllWindows();

        ConfigWindow.Dispose();
        MainWindow.Dispose();
        debugParser.Dispose();
        ParsingWindow.Dispose();
        overlayBridge?.Dispose();
        parser.Dispose();
        packetHandlersHooks.Dispose();
        encounterRecorder?.Dispose();
        ResultWindow.Dispose();
        DebugWindow.Dispose();
        loggingwayManager.Dispose();
        logManager?.Dispose();
        packetCapture?.Dispose();

        Service.CommandManager.RemoveHandler(CommandName);
        Service.CommandManager.RemoveHandler(DpsCommandName);
    }

    private void OnCommand(string command, string args)
    {
        var parts = args.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        switch (parts.FirstOrDefault()?.ToLowerInvariant())
        {
            case null:
                MainWindow.Toggle();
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
    private void OnDpsCommand(string commnad,string args)
    {
        ParsingWindow.Toggle();
    }
    
    public void ToggleConfigUi() => ConfigWindow.Toggle();
    public void ToggleMainUi() => MainWindow.Toggle();
    public void ToggleDebugUi() => DebugWindow.Toggle();
    public void ToggleMeterUi() => ParsingWindow.Toggle();
}
