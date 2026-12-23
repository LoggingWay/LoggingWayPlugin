using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using LoggingWayPlugin.Api;
using LoggingWayPlugin.Logging;
using LoggingWayPlugin.Overlay;

namespace LoggingWayPlugin.Windows;

public class ConfigWindow : Window, IDisposable
{
    private readonly Configuration configuration;
    private readonly LoggingwayManager loggingwayManager;
    private readonly LogManager logManager;
    private readonly OverlayBridge? overlayBridge;
    private readonly Action toggleDebug;
    private readonly Action toggleLocalEncounters;
    private readonly Action openOnboarding;

    public ConfigWindow(Plugin plugin) : base("Configuration Window###LogggingWayPluginConfig1234")
    {
        configuration = plugin.Configuration;
        loggingwayManager = plugin.loggingwayManager;
        logManager = plugin.logManager;
        overlayBridge = plugin.overlayBridge;
        toggleDebug = plugin.ToggleDebugUi;
        toggleLocalEncounters = plugin.ToggleLocalEncountersUi;
        openOnboarding = plugin.OpenOnboardingUi;
    }

    public void Dispose() { }

    public override void Draw()
    {

        if (ImGui.BeginTabBar("SettingsTabs###loggingwayconfigtab12334"))
        {
            DrawMainSettings();
            DrawLoggingwaySettings();
            DrawExternalMeterSettings();
            DrawDebugSettings();
            ImGui.EndTabBar();
        }

    }

    private void DrawLoggingwaySettings()
    {
        if (!ImGui.BeginTabItem("Loggingway"))
            return;
        ImGui.Text("Loggingway Integration Settings");
        ImGui.Separator();
        var enableLoggingway = configuration.EnableLoggingwayIntegration;
        if (ImGui.Checkbox("Enable Loggingway Integration", ref enableLoggingway))
        {
            configuration.EnableLoggingwayIntegration = enableLoggingway;
            configuration.Save();
        }
        var enableChatReminderOnZone = configuration.SendReminderOnZoningIntoDuty;
        if (ImGui.Checkbox("Notify me whether pulls will be uploaded when a duty pops",ref enableChatReminderOnZone)){
            configuration.SendReminderOnZoningIntoDuty = enableChatReminderOnZone;
            configuration.Save();
        }
        var enableNotifyChatOnUpload = configuration.SendChatNotificationsOnUpload;
        if (ImGui.Checkbox("Notify me when an upload is done or a clear is ranked", ref enableNotifyChatOnUpload))
        {
            configuration.SendChatNotificationsOnUpload = enableNotifyChatOnUpload;
            configuration.Save();
        }
        var autoOpenResult = configuration.AutoOpenResultWindow;
        if (ImGui.Checkbox("Open the result window after uploading a clear", ref autoOpenResult))
        {
            configuration.AutoOpenResultWindow = autoOpenResult;
            configuration.Save();
        }

        ImGui.Spacing();
        ImGui.Text("Saved Encounters");
        ImGui.Separator();
        ImGui.TextWrapped("Every pull is saved before it is uploaded, failed uploads are retried automatically and can be retried by hand from the saved encounters window.");
        var keepDays = configuration.KeepUploadedEncountersDays;
        ImGui.SetNextItemWidth(120);
        if (ImGui.InputInt("Keep uploaded encounters (days)", ref keepDays) && keepDays >= 0)
        {
            configuration.KeepUploadedEncountersDays = keepDays;
            configuration.Save();
        }
        ImGui.TextDisabled("0 keeps them forever. Applied on the next startup, pending and failed ones are always kept");
        if (ImGui.Button("Open saved encounters"))
            toggleLocalEncounters();

        ImGui.Spacing();
        ImGui.Text("Local Logs");
        ImGui.Separator();
        if (!logManager.IsCaptureAvailable)
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), "Packet capture failed to initialize, see /xllog");
        var enableRawLogging = configuration.EnableRawLogging;
        if (ImGui.Checkbox("Write raw packet logs", ref enableRawLogging))
        {
            configuration.EnableRawLogging = enableRawLogging;
            configuration.Save();
            logManager.Refresh();
        }
        var logAllZones = configuration.LogAllZones;
        if (ImGui.Checkbox("Log outside of duties", ref logAllZones))
        {
            configuration.LogAllZones = logAllZones;
            configuration.Save();
            logManager.Refresh();
        }
        var logDirectory = configuration.LogDirectory;
        if (ImGui.InputTextWithHint("Log folder", logManager.LogDirectory, ref logDirectory, 260))
        {
            configuration.LogDirectory = logDirectory;
            configuration.Save();
        }
        var keepLogDays = configuration.KeepRawLogsDays;
        ImGui.SetNextItemWidth(120);
        if (ImGui.InputInt("Keep raw logs (days)", ref keepLogDays) && keepLogDays >= 0)
        {
            configuration.KeepRawLogsDays = keepLogDays;
            configuration.Save();
        }
        ImGui.TextDisabled("0 keeps them forever. Applied on the next startup, dumps are deleted with their log");
        ImGui.TextDisabled(logManager.CurrentLogPath is { } path ? $"Writing to {path}" : "Not currently logging");
        ImGui.EndTabItem();
    }
    private void DrawExternalMeterSettings()
    {
        if (!ImGui.BeginTabItem("External Meters"))
            return;
        ImGui.Text("Overlay Server");
        ImGui.Separator();
        ImGui.TextWrapped("Serves the live parse over an OverlayPlugin-compatible WebSocket, so NativeMeters and ACT overlays can display it. " +
                          "In NativeMeters, pick the WebSocket connection and point it at the address below.");
        if (overlayBridge == null)
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), "Overlay server failed to initialize, see /xllog");
            ImGui.EndTabItem();
            return;
        }

        var enabled = configuration.EnableOverlayServer;
        if (ImGui.Checkbox("Enable overlay server", ref enabled))
        {
            configuration.EnableOverlayServer = enabled;
            configuration.Save();
            overlayBridge.ApplyConfig();
        }
        var port = configuration.OverlayServerPort;
        ImGui.SetNextItemWidth(120);
        if (ImGui.InputInt("Port", ref port, 0, 0, flags: ImGuiInputTextFlags.EnterReturnsTrue) && port is > 0 and <= 65535)
        {
            configuration.OverlayServerPort = port;
            configuration.Save();
            overlayBridge.ApplyConfig();
        }
        ImGui.SameLine();
        ImGui.TextDisabled("Press Enter to apply. IINACT also defaults to 10501");

        var server = overlayBridge.Server;
        if (server.IsRunning)
            ImGui.Text($"{server.Status}, {server.ClientCount} client(s) connected");
        else if (configuration.EnableOverlayServer)
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), server.Status);
            if (ImGui.Button("Retry"))
                overlayBridge.ApplyConfig();
        }
        else
            ImGui.TextDisabled(server.Status);

        ImGui.Spacing();
        ImGui.TextWrapped("For browser overlays (in game with Browsingway, or in OBS), add one of these to the overlay's URL:");
        DrawCopyableParameter("Most overlays", $"?OVERLAY_WS=ws://127.0.0.1:{configuration.OverlayServerPort}/ws");
        DrawCopyableParameter("Older overlays (e.g. Horizoverlay)", $"?HOST_PORT=ws://127.0.0.1:{configuration.OverlayServerPort}/");
        ImGui.TextDisabled("Only damage meters work. Trigger and timer overlays such as cactbot need IINACT");

        ImGui.Spacing();
        DrawOverlayTutorial();
        ImGui.EndTabItem();
    }

    private static void DrawOverlayTutorial()
    {
        if (ImGui.CollapsingHeader("How to: in game with Browsingway"))
        {
            DrawStep(1, "Enable the overlay server above and check that it says it is running.");
            DrawStep(2, "Install Browsingway from the Dalamud plugin installer, open its settings and add a new overlay.");
            DrawStep(3, "Paste the URL of the overlay you want to use, then add the parameter from above at the end of it. " +
                        "If the URL already contains a '?', replace the '?' of the parameter with '&'.");
            DrawStep(4, "Save, then lock the overlay and make it click-through once it is where you want it. " +
                        "It fills in as soon as a fight starts.");
        }

        if (ImGui.CollapsingHeader("How to: in ACT with OverlayPlugin"))
        {
            ImGui.TextColored(new Vector4(1f, 0.8f, 0.3f, 1f), "Disable the FFXIV_ACT_Plugin first.");
            ImGui.TextWrapped("ACT only displays the overlays here, LoggingWay does the parsing. If the FFXIV plugin stays enabled, " +
                              "ACT keeps parsing too and its data competes with ours.");
            DrawStep(1, "In ACT, open Plugins > Plugin Listing and uncheck FFXIV_ACT_Plugin.dll.");
            DrawStep(2, "Enable the overlay server above and check that it says it is running.");
            DrawStep(3, "Go to Plugins > OverlayPlugin.dll, select your overlay, and in its General tab add the parameter from above at the end of the URL. " +
                        "If the URL already contains a '?', replace the '?' of the parameter with '&'.");
            DrawStep(4, "Reload the overlay. It fills in as soon as a fight starts.");
        }
    }

    private static void DrawStep(int number, string text)
    {
        ImGui.TextUnformatted($"{number}.");
        ImGui.SameLine();
        ImGui.TextWrapped(text);
    }

    private static void DrawCopyableParameter(string label, string parameter)
    {
        ImGui.PushID(label);
        if (ImGui.SmallButton("Copy"))
            ImGui.SetClipboardText(parameter);
        ImGui.PopID();
        ImGui.SameLine();
        ImGui.Text($"{label}: {parameter}");
    }

    private void DrawMainSettings()
    {
        if (!ImGui.BeginTabItem("Main###Settings"))
            return;
        ImGui.Text("Meter");
        ImGui.Separator();
        ImGui.TextUnformatted("Show");
        foreach (var (scope, _, label) in MeterWindow.Scopes)
        {
            ImGui.SameLine();
            if (ImGui.RadioButton(label, configuration.MeterScope == scope))
            {
                configuration.MeterScope = scope;
                configuration.Save();
            }
        }
        ImGui.TextDisabled("Also changed from the button in the meter's header. The overlay server always sends the party view");

        ImGui.Spacing();
        ImGui.Text("Windows");
        ImGui.Separator();
        if (ImGui.Button("Show the welcome window"))
            openOnboarding();
        ImGui.EndTabItem();
    }

    private void DrawDebugSettings()
    {
        if (!ImGui.BeginTabItem("Debug"))
            return;
        ImGui.Text("Debug Settings");
        ImGui.Separator();
        ImGui.TextWrapped("All settings below are intended for debugging/developement purposes, do not press those unless you know what you are doing or have been told to do so");
        ImGui.Separator();
        if (ImGui.Button("Open LoggingWay debug window"))
            toggleDebug();
        if (ImGui.Button("Clear saved session"))
        {
            _ = loggingwayManager.Logout();
            Notifier.Show("Session cleared");
        }
        var apiBaseUrl = configuration.ApiBaseUrl;
        if (ImGui.InputText("API Endpoint", ref apiBaseUrl, 200, ImGuiInputTextFlags.EnterReturnsTrue))
        {
            if (loggingwayManager.UpdateClient(apiBaseUrl))
            {
                configuration.ApiBaseUrl = apiBaseUrl;
                configuration.Save();
            }
            else
            {
                Notifier.Show("Invalid API endpoint", NotificationType.Error);
            }
        }
        ImGui.SameLine();
        ImGui.Text("Press Enter to apply, this will clear your session");
        ImGui.EndTabItem();
    }
}
