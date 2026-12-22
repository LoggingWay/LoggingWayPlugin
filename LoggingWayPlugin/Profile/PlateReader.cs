using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Common.Math;
using LoggingWay.Contracts;
using Lumina.Text.ReadOnly;
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace LoggingWayPlugin.Profile;

// Reads the adventure plate the game is currently showing. Framework thread only, the agent's storage is freed when the plate closes
internal static unsafe class PlateReader
{
    private const uint CharaViewReady = 6;

    // The local player's plate, once the game has finished rendering its portrait
    public static AgentCharaCard.Storage* GetOwnRenderedPlate()
    {
        var agent = AgentCharaCard.Instance();
        if (agent == null || !agent->IsAgentActive() || agent->Data == null)
            return null;
        var storage = agent->Data;
        var contentId = Service.PlayerState.ContentId;
        if (contentId == 0 || storage->ContentId != contentId || storage->IsNotCreated)
            return null;
        if (storage->CharaView.State != CharaViewReady || !storage->CharaView.CharaViewPortraitCharacterLoaded)
            return null;
        var texture = storage->PortraitTexture;
        if (texture == null || texture->D3D11ShaderResourceView == null || texture->ActualWidth == 0 || texture->ActualHeight == 0)
            return null;
        return storage;
    }

    public static AdventurePlateUpload Read(AgentCharaCard.Storage* s)
    {
        var portrait = s->PortraitData;
        return new AdventurePlateUpload
        {
            PluginVersion = typeof(PlateReader).Assembly.GetName().Version?.ToString() ?? string.Empty,
            GameVersion = GameFramework.Instance()->GameVersionString,
            ClientLanguage = Service.ClientState.ClientLanguage.ToString(),
            CapturedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Character = new PlateCharacter
            {
                ContentId = s->ContentId,
                Name = Text(s->Name.AsSpan()),
                HomeWorld = s->WorldId,
                ClassJob = s->ClassJobId,
                Level = s->Level,
                Sex = s->Sex,
            },
            Profile = new PlateProfile
            {
                Title = s->TitleId,
                GrandCompany = s->GrandCompany,
                GrandCompanyRank = s->GcRank,
                FreeCompany = Text(s->FreeCompany.AsSpan()),
                FreeCompanyCrest = *(ulong*)&s->FreeCompanyCrestData,
                PreferredClassJob = s->PreferredClassJobId,
                SearchComment = Text(s->SearchComment.AsSpan()),
                PlayStyles = s->PlayStyles[..Math.Min((int)s->NumPlayStyles, s->PlayStyles.Length)].ToArray(),
                ActiveHoursWeekdays = s->ActiveHoursWeekdays,
                ActiveHoursWeekends = s->ActiveHoursWeekends,
            },
            Design = new PlateDesign
            {
                BasePlate = s->PlateDesign.BasePlate,
                TopBorder = s->PlateDesign.TopBorder,
                BottomBorder = s->PlateDesign.BottomBorder,
                Decorations = s->PlateDesign.Decorations[..Math.Min((int)s->PlateDesign.NumDecorations, s->PlateDesign.Decorations.Length)]
                    .ToArray().Where(d => d != 0).ToArray(),
                InvertPortraitPlacement = s->InvertPortraitPlacement,
                BannerBg = s->BannerBg,
                BannerFrame = s->BannerFrame,
                BannerDecoration = s->BannerDecoration,
            },
            Portrait = new PortraitSettings
            {
                CameraPosition = Floats(portrait.CameraPosition),
                CameraTarget = Floats(portrait.CameraTarget),
                ImageRotation = portrait.ImageRotation,
                CameraZoom = portrait.CameraZoom,
                Pose = portrait.BannerTimeline,
                AnimationProgress = portrait.AnimationProgress,
                Expression = portrait.Expression,
                HeadDirection = Floats(portrait.HeadDirection),
                EyeDirection = Floats(portrait.EyeDirection),
                DirectionalLighting = [portrait.DirectionalLightingColorRed, portrait.DirectionalLightingColorGreen, portrait.DirectionalLightingColorBlue, portrait.DirectionalLightingBrightness],
                DirectionalLightingVerticalAngle = portrait.DirectionalLightingVerticalAngle,
                DirectionalLightingHorizontalAngle = portrait.DirectionalLightingHorizontalAngle,
                AmbientLighting = [portrait.AmbientLightingColorRed, portrait.AmbientLightingColorGreen, portrait.AmbientLightingColorBlue, portrait.AmbientLightingBrightness],
            },
        };
    }

    private static string Text(ReadOnlySpan<byte> seString) => new ReadOnlySeStringSpan(seString).ExtractText();

    private static float[] Floats(HalfVector4 v) => [(float)v.X, (float)v.Y, (float)v.Z, (float)v.W];

    private static float[] Floats(HalfVector2 v) => [(float)v.X, (float)v.Y];
}
