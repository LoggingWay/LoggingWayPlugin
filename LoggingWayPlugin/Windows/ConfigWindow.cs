using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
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

    // We give this window a constant ID using ###.
    // This allows for labels to be dynamic, like "{FPS Counter}fps###XYZ counter window",
    // and the window ID will always be "###XYZ counter window" for ImGui
    public ConfigWindow(Plugin plugin) : base("Configuration Window###LogggingWayPluginConfig1234")
    {
        Flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;

        configuration = plugin.Configuration;
        loggingwayManager = plugin.loggingwayManager;
        logManager = plugin.logManager;
        overlayBridge = plugin.overlayBridge;
        toggleDebug = plugin.ToggleDebugUi;
    }

    public void Dispose() { }

    public override void PreDraw()
    {
        // Flags must be added or removed before Draw() is being called, or they won't apply
        if (configuration.IsConfigWindowMovable)
        {
            Flags &= ~ImGuiWindowFlags.NoMove;
        }
        else
        {
            Flags |= ImGuiWindowFlags.NoMove;
        }
    }

    public override void Draw()
    {

        if (ImGui.BeginTabBar("SettingsTabs###loggingwayconfigtab12334"))
        {
            DrawMainSettings();
            DrawHeaderSettings();
            DrawDpsSettings();
            DrawHpsSettings();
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
        if (ImGui.Checkbox("Send a chat reminder if loggingway is recording on duty zone in?",ref enableChatReminderOnZone)){
            configuration.SendReminderOnZoningIntoDuty = enableChatReminderOnZone;
            configuration.Save();
        }
        var enableNotifyChatOnUpload = configuration.SendChatNotificationsOnUpload;
        if (ImGui.Checkbox("Send a chat message on successfull upload", ref enableNotifyChatOnUpload)) {
            configuration.EnableLoggingwayIntegration = enableNotifyChatOnUpload;
            configuration.Save();
        }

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
        ImGui.EndTabItem();
    }

    private void DrawMainSettings()
    {
        if (!ImGui.BeginTabItem("Main###Settings"))
            return;
        ImGui.Text("Main Settings");
        ImGui.Separator();
        ImGui.EndTabItem();
    }
    private void DrawHeaderSettings()
    {
        if (!ImGui.BeginTabItem("Header"))
            return;

        ImGui.Text("Header Elements");
        ImGui.Separator();

        var showHeader = configuration.ShowHeader;
        if (ImGui.Checkbox("Show Header", ref showHeader))
        {
            configuration.ShowHeader = showHeader;
            configuration.Save();
        }

        ImGui.Indent();

        var showTimer = configuration.ShowTimer;
        if (ImGui.Checkbox("Timer", ref showTimer))
        {
            configuration.ShowTimer = showTimer;
            configuration.Save();
        }

        var showZoneName = configuration.ShowZoneName;
        if (ImGui.Checkbox("Player Name", ref showZoneName))
        {
            configuration.ShowZoneName = showZoneName;
            configuration.Save();
        }

        var showShowTotalDamage = configuration.ShowTotalDamage;
        if (ImGui.Checkbox("Total Damage", ref showShowTotalDamage))
        {
            configuration.ShowTotalDamage = showShowTotalDamage;
            configuration.Save();
        }

        var showTotalHealed = configuration.ShowTotalHealed;
        if (ImGui.Checkbox("Totals (DPS / HPS)", ref showTotalHealed))
        {
            configuration.ShowTotalHealed = showTotalHealed;
            configuration.Save();
        }

        var showRank = configuration.ShowRank;
        if (ImGui.Checkbox("Rank", ref showRank))
        {
            configuration.ShowRank = showRank;
            configuration.Save();
        }

        var showMaxHit = configuration.ShowMaxHit;
        if (ImGui.Checkbox("Max Hit", ref showMaxHit))
        {
            configuration.ShowMaxHit = showMaxHit;
            configuration.Save();
        }

        ImGui.Unindent();
        ImGui.EndTabItem();
    }

    private void DrawDpsSettings()
    {
        if (!ImGui.BeginTabItem("DPS Table"))
            return;

        ImGui.Text("DPS Table Columns");
        ImGui.Separator();

        var showDpsTable = configuration.ShowDpsTable;
        if (ImGui.Checkbox("Show DPS Table", ref showDpsTable))
        {
            configuration.ShowDpsTable = showDpsTable;
            configuration.Save();
        }

        ImGui.Indent();

        var showName = configuration.ShowDpsName;
        if (ImGui.Checkbox("Name", ref showName))
        {
            configuration.ShowDpsName = showName;
            configuration.Save();
        }

        var showDpsValue = configuration.ShowDpsValue;
        if (ImGui.Checkbox("DPS Value", ref showDpsValue))
        {
            configuration.ShowDpsValue = showDpsValue;
            configuration.Save();
        }

        var showPercent = configuration.ShowDpsPercent;
        if (ImGui.Checkbox("Percent Bar", ref showPercent))
        {
            configuration.ShowDpsPercent = showPercent;
            configuration.Save();
        }

        var showDamage = configuration.ShowDamage;
        if (ImGui.Checkbox("Damage", ref showDamage))
        {
            configuration.ShowDamage = showDamage;
            configuration.Save();
        }

        var showSwings = configuration.ShowSwings;
        if (ImGui.Checkbox("Swings", ref showSwings))
        {
            configuration.ShowSwings = showSwings;
            configuration.Save();
        }

        var showDirectHit = configuration.ShowDirectHit;
        if (ImGui.Checkbox("Direct Hit %", ref showDirectHit))
        {
            configuration.ShowDirectHit = showDirectHit;
            configuration.Save();
        }

        var showCritHit = configuration.ShowCritHit;
        if (ImGui.Checkbox("Critical Hit %", ref showCritHit))
        {
            configuration.ShowCritHit = showCritHit;
            configuration.Save();
        }

        var showCritDirectHit = configuration.ShowCritDirectHit;
        if (ImGui.Checkbox("Crit + Direct %", ref showCritDirectHit))
        {
            configuration.ShowCritDirectHit = showCritDirectHit;
            configuration.Save();
        }

        var showMaxHitColumn = configuration.ShowMaxHitColumn;
        if (ImGui.Checkbox("Max Hit", ref showMaxHitColumn))
        {
            configuration.ShowMaxHitColumn = showMaxHitColumn;
            configuration.Save();
        }

        var showDeaths = configuration.ShowDeaths;
        if (ImGui.Checkbox("Deaths", ref showDeaths))
        {
            configuration.ShowDeaths = showDeaths;
            configuration.Save();
        }

        ImGui.Unindent();
        ImGui.EndTabItem();
    }

    private void DrawHpsSettings()
    {
        if (!ImGui.BeginTabItem("HPS Table"))
            return;

        ImGui.Text("HPS Table Columns");
        ImGui.Separator();

        var showHpsTable = configuration.ShowHpsTable;
        if (ImGui.Checkbox("Show HPS Table", ref showHpsTable))
        {
            configuration.ShowHpsTable = showHpsTable;
            configuration.Save();
        }

        ImGui.Indent();

        var showHpsValue = configuration.ShowHpsValue;
        if (ImGui.Checkbox("HPS Value", ref showHpsValue))
        {
            configuration.ShowHpsValue = showHpsValue;
            configuration.Save();
        }

        var showHpsPercent = configuration.ShowHpsPercent;
        if (ImGui.Checkbox("Percent Bar", ref showHpsPercent))
        {
            configuration.ShowHpsPercent = showHpsPercent;
            configuration.Save();
        }

        var showHealed = configuration.ShowHealed;
        if (ImGui.Checkbox("Total Healed", ref showHealed))
        {
            configuration.ShowHealed = showHealed;
            configuration.Save();
        }

        var showEffectiveHeal = configuration.ShowEffectiveHeal;
        if (ImGui.Checkbox("Effective Heal", ref showEffectiveHeal))
        {
            configuration.ShowEffectiveHeal = showEffectiveHeal;
            configuration.Save();
        }

        var showShield = configuration.ShowShield;
        if (ImGui.Checkbox("Shield", ref showShield))
        {
            configuration.ShowShield = showShield;
            configuration.Save();
        }

        var showOverheal = configuration.ShowOverheal;
        if (ImGui.Checkbox("Overheal %", ref showOverheal))
        {
            configuration.ShowOverheal = showOverheal;
            configuration.Save();
        }

        ImGui.Unindent();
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
        var outputevents = configuration.OutputEventsToLog;
        if (ImGui.Checkbox("Output all combat event to /xllog", ref outputevents))
        {
            configuration.OutputEventsToLog = outputevents;
            configuration.Save();
        }
        if (ImGui.Button("Clear saved session"))
        {
            _ = loggingwayManager.Logout();
            Service.ChatGui.Print("[Loggingway]Session cleared");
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
                Service.ChatGui.PrintError("[Loggingway]Invalid API endpoint");
            }
        }
        ImGui.SameLine();
        ImGui.Text("Press Enter to apply, this will clear your session");
        ImGui.EndTabItem();
    }
}
