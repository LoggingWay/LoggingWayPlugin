using Dalamud.Game.DutyState;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using LoggingWay.Contracts;
using LoggingWayPlugin.Api;
using LoggingWayPlugin.Game;
using LoggingWayPlugin.Windows;
using MessagePack;
using System.IO;
using System.IO.Compression;
using ContentFinderCondition = Lumina.Excel.Sheets.ContentFinderCondition;
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace LoggingWayPlugin.Recording;

// Records each duty pull, from barrier drop to wipe or clear, and uploads it. Only the local player's side of the fight is kept:
// what they and their pets do, what is done to them, and the enemies (casts, statuses, HP, targetability) for the fight timeline.
// Packet hooks call in for actions and ticks, everything else is polled each frame. All of it runs on the framework thread
public sealed class EncounterRecorder : IDisposable
{
    private readonly Configuration _config;
    private readonly LoggingwayManager _manager;
    private EncounterLog? _log;
    private StatePoller? _poller;
    private bool _pollFailed;
    private uint _poppedCfcId;

    // Job id of an uploaded clear, wipes are not ranked so there is nothing to poll for them
    public event Action<string>? ClearUploaded;

    public EncounterRecorder(Configuration config, LoggingwayManager manager)
    {
        _config = config;
        _manager = manager;
        Service.DutyState.DutyStarted += OnDutyStarted;
        Service.DutyState.DutyRecommenced += OnDutyStarted;
        Service.DutyState.DutyWiped += OnDutyWiped;
        Service.DutyState.DutyCompleted += OnDutyCompleted;
        Service.ClientState.TerritoryChanged += OnTerritoryChanged;
        Service.ClientState.CfPop += OnCfPop;
        Service.Framework.Update += OnFrameworkUpdate;
    }

    public void Dispose()
    {
        Service.DutyState.DutyStarted -= OnDutyStarted;
        Service.DutyState.DutyRecommenced -= OnDutyStarted;
        Service.DutyState.DutyWiped -= OnDutyWiped;
        Service.DutyState.DutyCompleted -= OnDutyCompleted;
        Service.ClientState.TerritoryChanged -= OnTerritoryChanged;
        Service.ClientState.CfPop -= OnCfPop;
        Service.Framework.Update -= OnFrameworkUpdate;
    }

    private void OnCfPop(ContentFinderCondition condition) => _poppedCfcId = condition.RowId;

    private unsafe void OnDutyStarted(IDutyStateEventArgs args)
    {
        if (!_config.EnableLoggingwayIntegration || Service.ObjectTable.LocalPlayer is not { } local)
            return;
        if (_log != null)
            Service.Log.Warning("Duty started while an encounter was still recording, dropping it");

        var territory = args.TerritoryType.Value.RowId;
        // The last pop is only trusted when it leads here, the server resolves 0 from the territory
        var cfcId = Service.DataManager.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(_poppedCfcId)?.TerritoryType.RowId == territory
            ? _poppedCfcId
            : 0;
        var stats = StatePoller.ReadStats();
        _log = new EncounterLog(
            new EncounterInfo
            {
                PluginVersion = typeof(EncounterRecorder).Assembly.GetName().Version?.ToString() ?? string.Empty,
                GameVersion = GameFramework.Instance()->GameVersionString,
                ClientLanguage = Service.ClientState.ClientLanguage.ToString(),
                StartedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                TerritoryType = territory,
                CfcId = cfcId,
            },
            new LocalPlayer
            {
                EntityId = local.EntityId,
                ContentId = ((BattleChara*)local.Address)->ContentId,
                Name = local.Name.TextValue,
                HomeWorld = (ushort)local.HomeWorld.RowId,
                ClassJob = (byte)local.ClassJob.RowId,
                Level = local.Level,
                Stats = stats,
            });
        _poller = new StatePoller(stats);
        _pollFailed = false;
        Service.Log.Verbose($"Recording encounter in territory {territory}, cfc {cfcId}");
    }

    private void OnDutyWiped(IDutyStateEventArgs args) => End(EncounterOutcome.Wipe);

    private void OnDutyCompleted(IDutyStateEventArgs args) => End(EncounterOutcome.Clear);

    private void OnTerritoryChanged(uint territory)
    {
        if (_log == null)
            return;
        Service.Log.Information("Left the duty mid-pull, the encounter is dropped");
        _log = null;
        _poller = null;
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (_log == null || _poller == null)
            return;
        try
        {
            _poller.Poll(_log);
        }
        catch (Exception ex) when (!_pollFailed)
        {
            // Once per encounter, this runs every frame
            _pollFailed = true;
            Service.Log.Error(ex, "Encounter state polling failed");
        }
        catch (Exception)
        {
        }
    }

    public unsafe void OnActionEffect(uint casterId, ActionEffectHandler.Header* header, ActionEffectHandler.TargetEffects* effects, GameObjectId* targetIds)
    {
        if (_log is not { } log)
            return;
        try
        {
            RecordActionEffect(log, casterId, header, effects, targetIds);
        }
        catch (Exception ex)
        {
            Service.Log.Error(ex, "Failed to record an action effect");
        }
    }

    private static unsafe void RecordActionEffect(EncounterLog log, uint casterId, ActionEffectHandler.Header* header,
                                                  ActionEffectHandler.TargetEffects* effects, GameObjectId* targetIds)
    {
        var sourceFlags = log.FlagsOf(casterId);
        var mine = (sourceFlags & (ActorFlags.LocalPlayer | ActorFlags.Pet)) != 0;
        var targetCount = header->NumTargets;
        var actionId = header->ActionId;
        var seq = header->GlobalSequence;
        if (mine || sourceFlags.HasFlag(ActorFlags.Enemy))
        {
            var target = EncounterLog.Id(targetCount > 0 ? EntityId(targetIds[0]) : EntityId(header->AnimationTargetId));
            log.Add(new ActionUsed
            {
                Source = casterId,
                ActionId = actionId,
                Kind = (ActionKind)header->ActionType,
                Seq = seq,
                Target = target,
                TargetCount = targetCount,
            }, casterId, target);
        }

        // Buffs and debuffs only matter on the local player's own hits (scoring), they are the same for every target of the action
        StatusRef[]? sourceStatuses = null;
        for (var i = 0; i < targetCount; i++)
        {
            var targetId = EntityId(targetIds[i]);
            for (var j = 0; j < 8; j++)
            {
                ref var effect = ref effects[i].Effects[j];
                if (effect.Type == 0)
                    continue;
                // Effects listed under a target can apply to the caster instead (Blood Weapon, Souleater's heal)
                var recipient = (effect.Param4 & 0x80) != 0 ? casterId : targetId;
                if (!mine && recipient != log.LocalId)
                    continue;
                // Values over 65535 spill their high byte into Param3
                var amount = effect.Value + ((effect.Param4 & 0x40) != 0 ? (uint)effect.Param3 << 16 : 0u);
                switch ((ActionEffectType)effect.Type)
                {
                    case ActionEffectType.Damage or ActionEffectType.BlockedDamage or ActionEffectType.ParriedDamage or ActionEffectType.Miss:
                        var flags = (ActionEffectType)effect.Type switch
                        {
                            ActionEffectType.BlockedDamage => HitFlags.Blocked,
                            ActionEffectType.ParriedDamage => HitFlags.Parried,
                            ActionEffectType.Miss => HitFlags.Miss,
                            _ => HitFlags.None,
                        };
                        if ((effect.Param0 & 0x20) != 0) flags |= HitFlags.Critical;
                        if ((effect.Param0 & 0x40) != 0) flags |= HitFlags.DirectHit;
                        if (i == 0) flags |= HitFlags.MainTarget;
                        var damage = new Damage
                        {
                            Source = casterId,
                            Target = recipient,
                            ActionId = actionId,
                            Seq = seq,
                            Amount = amount,
                            Flags = flags,
                            DamageType = (DamageType)(effect.Param1 & 0xF),
                        };
                        if (sourceFlags.HasFlag(ActorFlags.LocalPlayer))
                        {
                            damage.SourceStatuses = sourceStatuses ??= StatusesOf(casterId);
                            damage.TargetStatuses = StatusesOf(recipient);
                        }
                        log.Add(damage, casterId, recipient);
                        break;
                    case ActionEffectType.Heal:
                        log.Add(new Heal
                        {
                            Source = casterId,
                            Target = recipient,
                            ActionId = actionId,
                            Seq = seq,
                            Amount = amount,
                            // Unlike damage, the heal crit bit sits in Param1
                            Flags = (effect.Param1 & 0x20) != 0 ? HitFlags.Critical : HitFlags.None,
                        }, casterId, recipient);
                        break;
                }
            }
        }
    }

    private static uint EntityId(GameObjectId id) => (uint)(id & uint.MaxValue);

    private static StatusRef[] StatusesOf(uint entityId)
    {
        if (Service.ObjectTable.SearchByEntityId(entityId) is not Dalamud.Game.ClientState.Objects.Types.IBattleChara chara)
            return [];
        var statuses = new List<StatusRef>();
        foreach (var status in chara.StatusList)
        {
            if (status.StatusId != 0)
                statuses.Add(new StatusRef(status.StatusId, EncounterLog.Id(status.SourceId), status.Param));
        }
        return [.. statuses];
    }

    // Parameters as on the wire: DoT/HoT ticks carry status, amount and applier in p1..p3, deaths the killer in p1,
    // and interrupted casts the action in p3
    public void OnActorControl(uint entityId, uint category, uint p1, uint p2, uint p3)
    {
        if (_log is not { } log)
            return;
        try
        {
            switch ((ActorControlCategory)category)
            {
                case ActorControlCategory.DoT or ActorControlCategory.HoT:
                    var source = EncounterLog.Id(p3);
                    if (!log.IsMine(source) && entityId != log.LocalId)
                        return;
                    log.Add(new Tick
                    {
                        Source = source,
                        Target = entityId,
                        StatusId = p1,
                        Amount = p2,
                        Kind = (ActorControlCategory)category == ActorControlCategory.DoT ? TickKind.DamageOverTime : TickKind.HealOverTime,
                    }, entityId, source);
                    break;
                case ActorControlCategory.Death:
                    if (log.FlagsOf(entityId) == ActorFlags.None)
                        return;
                    var killer = EncounterLog.Id(p1);
                    log.Add(new Death { Target = entityId, Source = killer }, entityId, killer);
                    break;
                case ActorControlCategory.CancelAbility:
                    if ((log.FlagsOf(entityId) & (ActorFlags.LocalPlayer | ActorFlags.Enemy)) == 0)
                        return;
                    log.Add(new CastInterrupted { Source = entityId, ActionId = p3 }, entityId);
                    break;
            }
        }
        catch (Exception ex)
        {
            Service.Log.Error(ex, "Failed to record an actor control");
        }
    }

    private void End(EncounterOutcome outcome)
    {
        if (_log is not { } log)
            return;
        _log = null;
        _poller = null;
        if (!_config.EnableLoggingwayIntegration)
            return;

        var upload = log.Build(outcome);
        _ = Task.Run(() => UploadAsync(upload));
    }

    private async Task UploadAsync(EncounterUpload upload)
    {
        var outcome = upload.Info.Outcome;
        try
        {
            var payload = MessagePackSerializer.Serialize(upload, EncounterUpload.SerializerOptions);
            using var compressed = new MemoryStream();
            await using (var brotli = new BrotliStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
                await brotli.WriteAsync(payload).ConfigureAwait(false);
            Service.Log.Debug($"Uploading {outcome}: {upload.Events.Length} events, {upload.Actors.Length} actors, {payload.Length} bytes ({compressed.Length} compressed)");

            var reply = await _manager.SubmitEncounter(compressed.ToArray()).ConfigureAwait(false);
            if (_config.SendChatNotificationsOnUpload)
            {
                Service.ChatGui.Print(outcome == EncounterOutcome.Clear
                    ? $"[LoggingWay]Encounter uploaded for ranking at {UIHelpers.FormatUnixTime(reply.QueuedAt)}, Job ID:{reply.JobId}"
                    : "[LoggingWay]Wipe uploaded, wipes are not ranked");
            }
            if (outcome == EncounterOutcome.Clear)
                ClearUploaded?.Invoke(reply.JobId);
        }
        catch (Exception ex)
        {
            Service.Log.Error($"Error uploading encounter: {ex.Message}");
            if (_config.SendChatNotificationsOnUpload)
                Service.ChatGui.PrintError($"[LoggingWay]Encounter upload failed: {ex.Message}");
        }
    }
}
