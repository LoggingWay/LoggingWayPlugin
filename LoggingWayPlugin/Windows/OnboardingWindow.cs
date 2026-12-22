using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using LoggingWayPlugin.Api;
using System;
using System.Numerics;

namespace LoggingWayPlugin.Windows;

// Opened once on a fresh install, closing it in any way counts as seen. Reopen with /loggingway welcome
public class OnboardingWindow : Window, IDisposable
{
    private readonly Plugin plugin;
    private readonly Configuration configuration;
    private readonly LoggingwayManager loggingwayManager;

    public OnboardingWindow(Plugin plugin)
        : base("Welcome to LoggingWay###LoggingWayOnboarding", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        this.plugin = plugin;
        configuration = plugin.Configuration;
        loggingwayManager = plugin.loggingwayManager;
        Size = new Vector2(540, 500);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(420, 360), MaximumSize = new Vector2(float.MaxValue, float.MaxValue) };
    }

    public void Dispose() { }

    public override void OnClose()
    {
        if (configuration.OnboardingCompleted)
            return;
        configuration.OnboardingCompleted = true;
        configuration.Save();
    }

    public override void Draw()
    {
        using (var body = ImRaii.Child("##onboardingbody", new Vector2(0, -ImGui.GetFrameHeightWithSpacing()), false))
        {
            if (body)
                DrawBody();
        }

        if (ImGui.Button("Get started"))
            IsOpen = false;
        ImGui.SameLine();
        if (ImGui.Button("Open dashboard"))
            plugin.ToggleMainUi();
        ImGui.SameLine();
        if (ImGui.Button("Settings"))
            plugin.ToggleConfigUi();
    }

    private void DrawBody()
    {
        ImGui.TextWrapped("LoggingWay parses your fights in game, shows a live damage meter, and ranks your clears against other players.");
        ImGui.TextColored(UIHelpers.ColYellow, "LoggingWay is in early alpha, expect rough edges.");

        Section("Damage meter");
        ImGui.TextWrapped("A live meter for you, your party and your alliance. It works without an account. Open it with /loggingwaymeter.");
        if (ImGui.Button("Open the meter"))
            plugin.ToggleMeterUi();

        Section("Rankings");
        ImGui.TextWrapped("Log in with XIVAuth to upload your pulls and rank your clears. Only characters linked to your XIVAuth account are uploaded and ranked, wipes are uploaded but never ranked.");
        var integration = configuration.EnableLoggingwayIntegration;
        if (ImGui.Checkbox("Upload my encounters to LoggingWay", ref integration))
        {
            configuration.EnableLoggingwayIntegration = integration;
            configuration.Save();
        }
        if (integration)
            DrawLogin();

        Section("Your data");
        ImGui.TextWrapped("Every pull is saved on this computer before it is uploaded, so a server outage or a game restart loses nothing. Saved pulls and their upload status are in /loggingway encounters.");
        ImGui.TextWrapped("Raw packet logs of your duties are also written to disk to help debugging. They are never uploaded, and you can turn them off in the settings.");

        Section("Commands");
        Command("/loggingway", "Dashboard: your characters, encounters, rankings and leaderboards");
        Command("/loggingwaymeter", "Damage meter");
        Command("/loggingway encounters", "Pulls saved on this computer");
        Command("/loggingway plate", "Share your adventurer plate on your profile");
        Command("/loggingway welcome", "Show this window again");
    }

    private void DrawLogin()
    {
        switch (loggingwayManager.LoginState)
        {
            case LoggingwayLoginState.LoggedIn:
                ImGui.TextColored(UIHelpers.ColGreen, "Logged in");
                ImGui.SameLine();
                if (ImGui.SmallButton("Link characters"))
                    _ = loggingwayManager.StartCharacterEnrollAsync();
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Add characters to your XIVAuth account");
                break;
            case LoggingwayLoginState.RestoringSession:
                ImGui.TextDisabled("Restoring session...");
                break;
            case LoggingwayLoginState.LoggingIn:
                ImGui.TextDisabled("Waiting for you to log in through your browser...");
                ImGui.SameLine();
                if (ImGui.SmallButton("Cancel"))
                    loggingwayManager.CancelPendingFlow();
                break;
            default:
                if (ImGui.Button("Log in with XIVAuth"))
                    _ = loggingwayManager.StartLoginProcedureAsync();
                if (loggingwayManager.LoginState == LoggingwayLoginState.LoggingError)
                    ImGui.TextColored(UIHelpers.ColRed, loggingwayManager.LoginException);
                break;
        }
    }

    private static void Section(string title)
    {
        ImGui.Spacing();
        ImGui.TextColored(UIHelpers.ColAccent, title);
        ImGui.Separator();
    }

    private static void Command(string command, string description)
    {
        ImGui.TextUnformatted(command);
        ImGui.SameLine(ImGui.CalcTextSize("/loggingway encounters").X + ImGui.GetStyle().ItemSpacing.X * 3);
        ImGui.TextDisabled(description);
    }
}
