using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using LoggingWay.Contracts;
using LoggingWayPlugin.Game;
using MessagePack;

namespace LoggingWayPlugin.Recording;

// Turns what has no packet hook into events by diffing it every frame: statuses, casts, HP/MP, targetability,
// and the local player's stats and gauge. Framework thread only
internal sealed class StatePoller(Stats initialStats)
{
    private const uint LocalResourceIntervalMs = 200;
    private const uint EnemyResourceIntervalMs = 1000;
    // A status whose timer goes up by more than this was refreshed
    private const float RefreshThreshold = 1f;

    private sealed class StatusState
    {
        public Dictionary<(uint StatusId, uint Source), (ushort Param, float Remaining)> Current = [];
        public Dictionary<(uint StatusId, uint Source), (ushort Param, float Remaining)> Previous = [];
    }

    private readonly Dictionary<uint, StatusState> _statuses = [];
    private readonly Dictionary<uint, uint> _casts = [];
    private readonly Dictionary<uint, (uint Hp, uint Mp, byte Shield, uint At)> _resources = [];
    private readonly Dictionary<uint, bool> _targetable = [];
    private readonly HashSet<uint> _seen = [];
    private Stats _stats = initialStats;
    private byte[]? _gauge;
    private bool _dead;

    public void Poll(EncounterLog log)
    {
        if (Service.ObjectTable.LocalPlayer is not { } local || local.EntityId != log.LocalId)
            return;

        _seen.Clear();
        PollLocalPlayer(log, local);
        foreach (var obj in Service.ObjectTable)
        {
            if (obj is not IBattleChara chara || obj.EntityId == log.LocalId)
                continue;
            var flags = log.FlagsOf(obj);
            if (flags.HasFlag(ActorFlags.Pet))
            {
                _seen.Add(obj.EntityId);
                PollStatuses(log, chara);
            }
            // Enemies are followed once engaged, and stay followed when they drop combat (untargetable phases)
            else if (flags.HasFlag(ActorFlags.Enemy) && (chara.StatusFlags.HasFlag(StatusFlags.InCombat) || log.Knows(obj.EntityId)))
            {
                _seen.Add(obj.EntityId);
                PollStatuses(log, chara);
                PollCast(log, chara);
                PollResources(log, chara, EnemyResourceIntervalMs);
                PollTargetable(log, chara);
            }
        }

        // Despawned actors take their statuses with them, nothing to report
        foreach (var id in _statuses.Keys.Where(id => id != log.LocalId && !_seen.Contains(id)).ToList())
            _statuses.Remove(id);
    }

    private void PollLocalPlayer(EncounterLog log, IPlayerCharacter local)
    {
        _seen.Add(local.EntityId);
        PollStatuses(log, local);
        PollCast(log, local);
        PollResources(log, local, LocalResourceIntervalMs);

        if (_dead && !local.IsDead)
            log.Add(new Revived { Target = local.EntityId }, local.EntityId);
        _dead = local.IsDead;

        var stats = ReadStats();
        if (stats != _stats)
        {
            _stats = stats;
            log.Add(new StatsChanged { Stats = stats }, local.EntityId);
        }

        if (GaugeMapper.Read((byte)local.ClassJob.RowId) is { } gauge)
        {
            var withoutTimers = MessagePackSerializer.Serialize(GaugeMapper.Map(gauge, timers: false));
            if (_gauge == null || !withoutTimers.AsSpan().SequenceEqual(_gauge))
            {
                _gauge = withoutTimers;
                log.Add(new GaugeChanged { Gauge = GaugeMapper.Map(gauge, timers: true) }, local.EntityId);
            }
        }
    }

    private void PollStatuses(EncounterLog log, IBattleChara actor)
    {
        var target = actor.EntityId;
        if (!_statuses.TryGetValue(target, out var state))
            _statuses[target] = state = new StatusState();
        (state.Previous, state.Current) = (state.Current, state.Previous);
        var current = state.Current;
        var previous = state.Previous;
        current.Clear();

        foreach (var status in actor.StatusList)
        {
            if (status.StatusId == 0)
                continue;
            var key = (status.StatusId, EncounterLog.Id(status.SourceId));
            if (current.ContainsKey(key))
                continue;
            current[key] = (status.Param, status.RemainingTime);
            // Timers can sit at or below 0 until the game confirms the status, going positive then is not a refresh
            var applied = !previous.TryGetValue(key, out var before)
                          || before.Param != status.Param
                          || (before.Remaining > 0 && status.RemainingTime > before.Remaining + RefreshThreshold);
            if (applied)
            {
                log.Add(new StatusApplied
                {
                    Source = key.Item2,
                    Target = target,
                    StatusId = status.StatusId,
                    DurationMs = (uint)Math.Max(0, status.RemainingTime * 1000),
                    Param = status.Param,
                }, target, key.Item2);
            }
        }

        foreach (var key in previous.Keys)
        {
            if (!current.ContainsKey(key))
                log.Add(new StatusRemoved { Source = key.Source, Target = target, StatusId = key.StatusId }, target, key.Source);
        }
    }

    private void PollCast(EncounterLog log, IBattleChara actor)
    {
        var casting = actor.IsCasting ? actor.CastActionId : 0;
        if (casting != 0 && casting != _casts.GetValueOrDefault(actor.EntityId))
        {
            var target = EncounterLog.Id((uint)actor.CastTargetObjectId);
            log.Add(new CastStarted
            {
                Source = actor.EntityId,
                ActionId = casting,
                Kind = (ActionKind)actor.CastActionType,
                Target = target,
                CastTimeMs = (uint)(actor.TotalCastTime * 1000),
            }, actor.EntityId, target);
        }
        _casts[actor.EntityId] = casting;
    }

    private void PollResources(EncounterLog log, IBattleChara actor, uint intervalMs)
    {
        var now = log.Now;
        var current = (actor.CurrentHp, actor.CurrentMp, actor.ShieldPercentage);
        if (_resources.TryGetValue(actor.EntityId, out var last) && ((last.Hp, last.Mp, last.Shield) == current || now - last.At < intervalMs))
            return;
        _resources[actor.EntityId] = (current.CurrentHp, current.CurrentMp, current.ShieldPercentage, now);
        log.Add(new ResourcesChanged { Actor = actor.EntityId, Hp = current.CurrentHp, Mp = current.CurrentMp, ShieldPercent = current.ShieldPercentage }, actor.EntityId);
    }

    private void PollTargetable(EncounterLog log, IBattleChara actor)
    {
        var targetable = actor.IsTargetable;
        if (_targetable.TryGetValue(actor.EntityId, out var before) && before != targetable)
            log.Add(new TargetableChanged { Actor = actor.EntityId, Targetable = targetable }, actor.EntityId);
        _targetable[actor.EntityId] = targetable;
    }

    public static unsafe Stats ReadStats()
    {
        var state = UIState.Instance()->PlayerState;
        var caster = GameConstants.Casters.Contains(state.CurrentClassJobId);
        // Weapon stats are read straight from InventoryManager, there is no named field for them
        var weaponData = (ushort*)((nint)InventoryManager.Instance() + 9360);
        return new Stats
        {
            AttackPower = (uint)state.Attributes[caster ? 33 : 20],
            CriticalHit = (uint)state.Attributes[(int)PlayerAttribute.CriticalHit],
            DirectHit = (uint)state.Attributes[(int)PlayerAttribute.DirectHitRate],
            Determination = (uint)state.Attributes[(int)PlayerAttribute.Determination],
            SkillSpeed = (uint)state.Attributes[(int)PlayerAttribute.SkillSpeed],
            SpellSpeed = (uint)state.Attributes[(int)PlayerAttribute.SpellSpeed],
            Tenacity = (uint)state.Attributes[(int)PlayerAttribute.Tenacity],
            Piety = (uint)state.Attributes[(int)PlayerAttribute.Piety],
            WeaponDamage = (uint)(weaponData[caster ? 21 : 20] + weaponData[33]),
        };
    }
}
