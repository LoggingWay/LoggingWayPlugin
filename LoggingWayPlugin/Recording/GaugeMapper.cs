using Dalamud.Game.ClientState.JobGauge.Types;
using LoggingWay.Contracts;
using LoggingWayPlugin.Game;

namespace LoggingWayPlugin.Recording;

internal static class GaugeMapper
{
    // Null for jobs without a gauge
    public static JobGaugeBase? Read(byte classJob) => (JobId)classJob switch
    {
        JobId.PLD => Service.Gauges.Get<PLDGauge>(),
        JobId.MNK => Service.Gauges.Get<MNKGauge>(),
        JobId.WAR => Service.Gauges.Get<WARGauge>(),
        JobId.DRG => Service.Gauges.Get<DRGGauge>(),
        JobId.BRD => Service.Gauges.Get<BRDGauge>(),
        JobId.WHM => Service.Gauges.Get<WHMGauge>(),
        JobId.BLM => Service.Gauges.Get<BLMGauge>(),
        JobId.SMN => Service.Gauges.Get<SMNGauge>(),
        JobId.SCH => Service.Gauges.Get<SCHGauge>(),
        JobId.NIN => Service.Gauges.Get<NINGauge>(),
        JobId.MCH => Service.Gauges.Get<MCHGauge>(),
        JobId.DRK => Service.Gauges.Get<DRKGauge>(),
        JobId.AST => Service.Gauges.Get<ASTGauge>(),
        JobId.SAM => Service.Gauges.Get<SAMGauge>(),
        JobId.RDM => Service.Gauges.Get<RDMGauge>(),
        JobId.GNB => Service.Gauges.Get<GNBGauge>(),
        JobId.DNC => Service.Gauges.Get<DNCGauge>(),
        JobId.RPR => Service.Gauges.Get<RPRGauge>(),
        JobId.SGE => Service.Gauges.Get<SGEGauge>(),
        JobId.VPR => Service.Gauges.Get<VPRGauge>(),
        JobId.PCT => Service.Gauges.Get<PCTGauge>(),
        _ => null,
    };

    // timers: false zeroes the countdowns, which tick every frame, so gauges can be compared on what actually changed
    public static JobGauge Map(JobGaugeBase gauge, bool timers)
    {
        int T(int ms) => timers ? ms : 0;
        return gauge switch
        {
            PLDGauge g => new PaladinGauge { OathGauge = g.OathGauge },
            MNKGauge g => new MonkGauge
            {
                Chakra = g.Chakra,
                BeastChakra = [(byte)g.BeastChakra1, (byte)g.BeastChakra2, (byte)g.BeastChakra3],
                Nadi = (byte)g.Nadi,
                OpoOpoFury = (byte)g.OpoOpoFury,
                RaptorFury = (byte)g.RaptorFury,
                CoeurlFury = (byte)g.CoeurlFury,
                BlitzTimeRemaining = T(g.BlitzTimeRemaining),
            },
            WARGauge g => new WarriorGauge { BeastGauge = g.BeastGauge },
            DRGGauge g => new DragoonGauge
            {
                LifeOfTheDragonTimer = T(g.LOTDTimer),
                IsLifeOfTheDragonActive = g.IsLOTDActive,
                EyeCount = g.EyeCount,
                FirstmindsFocusCount = g.FirstmindsFocusCount,
            },
            BRDGauge g => new BardGauge
            {
                SongTimer = T(g.SongTimer),
                Repertoire = g.Repertoire,
                SoulVoice = g.SoulVoice,
                Song = (byte)g.Song,
                LastSong = (byte)g.LastSong,
                Coda = [.. g.Coda.Select(c => (byte)c)],
            },
            WHMGauge g => new WhiteMageGauge { LilyTimer = T(g.LilyTimer), Lily = g.Lily, BloodLily = g.BloodLily },
            BLMGauge g => new BlackMageGauge
            {
                EnochianTimer = T(g.EnochianTimer),
                PolyglotStacks = g.PolyglotStacks,
                UmbralHearts = g.UmbralHearts,
                UmbralIceStacks = g.UmbralIceStacks,
                AstralFireStacks = g.AstralFireStacks,
                AstralSoulStacks = (byte)g.AstralSoulStacks,
                IsEnochianActive = g.IsEnochianActive,
                IsParadoxActive = g.IsParadoxActive,
            },
            SMNGauge g => new SummonerGauge
            {
                SummonTimerRemaining = T(g.SummonTimerRemaining),
                AttunementTimerRemaining = T(g.AttunementTimerRemaining),
                ReturnSummon = (byte)g.ReturnSummon,
                ReturnSummonGlam = (byte)g.ReturnSummonGlam,
                AttunementCount = g.AttunementCount,
                AttunementType = (byte)g.AttunementType,
                AetherFlags = (byte)g.AetherFlags,
                AetherflowStacks = g.AetherflowStacks,
            },
            SCHGauge g => new ScholarGauge
            {
                Aetherflow = g.Aetherflow,
                FairyGauge = g.FairyGauge,
                SeraphTimer = T(g.SeraphTimer),
                DismissedFairy = (byte)g.DismissedFairy,
            },
            NINGauge g => new NinjaGauge { Ninki = g.Ninki, Kazematoi = g.Kazematoi },
            MCHGauge g => new MachinistGauge
            {
                OverheatTimeRemaining = T(g.OverheatTimeRemaining),
                SummonTimeRemaining = T(g.SummonTimeRemaining),
                Heat = g.Heat,
                Battery = g.Battery,
                LastSummonBatteryPower = g.LastSummonBatteryPower,
                IsOverheated = g.IsOverheated,
                IsRobotActive = g.IsRobotActive,
            },
            DRKGauge g => new DarkKnightGauge
            {
                Blood = g.Blood,
                DarksideTimeRemaining = T(g.DarksideTimeRemaining),
                ShadowTimeRemaining = T(g.ShadowTimeRemaining),
                HasDarkArts = g.HasDarkArts,
                DeliriumComboStep = (byte)g.DeliriumComboStep,
            },
            ASTGauge g => new AstrologianGauge
            {
                DrawnCards = [(byte)g.Card1, (byte)g.Card2, (byte)g.Card3],
                DrawnCrownCard = (byte)g.DrawnCrownCard,
                ActiveDraw = (byte)g.ActiveDraw,
            },
            SAMGauge g => new SamuraiGauge { Kaeshi = (byte)g.Kaeshi, Kenki = g.Kenki, MeditationStacks = g.MeditationStacks, Sen = (byte)g.Sen },
            RDMGauge g => new RedMageGauge { WhiteMana = g.WhiteMana, BlackMana = g.BlackMana, ManaStacks = g.ManaStacks },
            GNBGauge g => new GunbreakerGauge { Ammo = g.Ammo, MaxTimerDuration = g.MaxTimerDuration, AmmoComboStep = g.AmmoComboStep },
            DNCGauge g => new DancerGauge
            {
                Feathers = g.Feathers,
                Esprit = g.Esprit,
                CompletedSteps = g.CompletedSteps,
                Steps = [.. g.Steps],
                NextStep = g.NextStep,
                IsDancing = g.IsDancing,
            },
            RPRGauge g => new ReaperGauge
            {
                Soul = g.Soul,
                Shroud = g.Shroud,
                EnshroudedTimeRemaining = T(g.EnshroudedTimeRemaining),
                LemureShroud = g.LemureShroud,
                VoidShroud = g.VoidShroud,
            },
            SGEGauge g => new SageGauge { AddersgallTimer = T(g.AddersgallTimer), Addersgall = g.Addersgall, Addersting = g.Addersting, Eukrasia = g.Eukrasia },
            VPRGauge g => new ViperGauge
            {
                RattlingCoilStacks = g.RattlingCoilStacks,
                SerpentOffering = g.SerpentOffering,
                AnguineTribute = g.AnguineTribute,
                DreadCombo = (byte)g.DreadCombo,
                SerpentCombo = (byte)g.SerpentCombo,
            },
            PCTGauge g => new PictomancerGauge
            {
                PaletteGauge = g.PalleteGauge,
                Paint = g.Paint,
                CreatureMotifDrawn = g.CreatureMotifDrawn,
                WeaponMotifDrawn = g.WeaponMotifDrawn,
                LandscapeMotifDrawn = g.LandscapeMotifDrawn,
                MooglePortraitReady = g.MooglePortraitReady,
                MadeenPortraitReady = g.MadeenPortraitReady,
                CreatureFlags = (byte)g.CreatureFlags,
                CanvasFlags = (byte)g.CanvasFlags,
            },
            _ => throw new ArgumentOutOfRangeException(nameof(gauge), gauge.GetType().Name, "Unhandled job gauge type"),
        };
    }
}
