using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Group;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using LoggingWayPlugin.Game;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Action = Lumina.Excel.Sheets.Action;
using Status = Lumina.Excel.Sheets.Status;
using BattleNpcSubKind = Dalamud.Game.ClientState.Objects.Enums.BattleNpcSubKind;

namespace LoggingWayPlugin.Meter;

// Live damage meter that follows the NativeMeters internal parser rules, so it matches what the overlay shows:
// an encounter runs from the first damage to the end of combat, pets count for their owner, limit breaks get their own row,
// and only players and companions are listed. Everyone is tracked, but only in-scope actors (the local player, party,
// alliance and their pets) can start an encounter. Hooks and Framework.Update both run on the framework thread
public sealed unsafe class LiveMeter : IDisposable
{
    private const uint NoEntity = 0xE0000000;
    private const uint MountActionOffset = 0xD000000;
    private const uint ItemActionOffset = 0x2000000;
    private const uint LimitBreakCategory = 9;
    private const int MaxTrackedEffects = 4096;
    private const string LimitBreakName = "Limit Break";
    private static readonly TimeSpan SnapshotInterval = TimeSpan.FromMilliseconds(500);

    private readonly record struct Hit
    {
        public DateTime At { get; init; }
        public Actor Source { get; init; }
        public uint TargetId { get; init; }
        public string TargetName { get; init; }
        public uint TargetJobId { get; init; }
        public bool PlayerTarget { get; init; }
        public uint TargetHp { get; init; }
        public uint TargetMaxHp { get; init; }
        public long Damage { get; init; }
        public long Healing { get; init; }
        public bool Crit { get; init; }
        public bool DirectHit { get; init; }
        public bool Miss { get; init; }
        public bool Periodic { get; init; }
        public bool LimitBreak { get; init; }
        public string Skill { get; init; }
    }

    private readonly record struct Actor(uint Id, string Name, uint JobId, bool InScope);

    private sealed class Tracker(uint actorId, string name, uint jobId)
    {
        public uint ActorId { get; } = actorId;
        public string Name { get; set; } = name;
        public uint JobId { get; set; } = jobId;
        public bool IsLimitBreak { get; init; }
        public bool InScope { get; set; }
        public long Damage, Healed, OverHeal, DamageTaken, HealsTaken, MaxHit, MaxHeal;
        public int Hits, Misses, Swings, CritHits, DirectHits, CritDirectHits, Heals, CritHeals, Deaths;
        public string MaxHitSkill = string.Empty, MaxHealSkill = string.Empty;

        public void Add(in Hit hit)
        {
            if (hit.Damage > 0)
            {
                Damage += hit.Damage;
                Hits++;
                Swings++;
                if (hit.Crit) CritHits++;
                if (hit.DirectHit) DirectHits++;
                if (hit.Crit && hit.DirectHit) CritDirectHits++;
                if (hit.Damage > MaxHit)
                {
                    MaxHit = hit.Damage;
                    MaxHitSkill = hit.Skill;
                }
            }
            else if (hit.Miss)
            {
                Misses++;
                Swings++;
            }
            else if (hit.Healing > 0)
            {
                // Read when the packet arrives, before the game applies the heal
                var missing = hit.TargetMaxHp > hit.TargetHp ? hit.TargetMaxHp - hit.TargetHp : 0;
                Healed += hit.Healing;
                OverHeal += Math.Max(0, hit.Healing - missing);
                Heals++;
                if (hit.Crit) CritHeals++;
                if (hit.Healing > MaxHeal)
                {
                    MaxHeal = hit.Healing;
                    MaxHealSkill = hit.Skill;
                }
            }
        }

        public void AddTaken(in Hit hit)
        {
            DamageTaken += hit.Damage;
            HealsTaken += hit.Healing;
        }
    }

    private readonly ExcelSheet<Action> _actions = Service.DataManager.GetExcelSheet<Action>();
    private readonly ExcelSheet<Status> _statuses = Service.DataManager.GetExcelSheet<Status>();
    private readonly Dictionary<uint, Tracker> _trackers = [];
    private readonly Dictionary<string, uint> _idByName = [];
    // A player who changes entity id (zone, rejoin) keeps their row
    private readonly Dictionary<uint, uint> _aliases = [];
    private readonly Dictionary<string, long> _enemyDamage = [];
    private readonly HashSet<(uint Source, uint Seq, uint Target, int Index)> _seenEffects = [];
    private readonly Queue<(uint Source, uint Seq, uint Target, int Index)> _effectOrder = new();

    private bool _active;
    private bool _wasInCombat;
    private DateTime _start = DateTime.MinValue;
    private DateTime _lastAction = DateTime.MinValue;
    private DateTime _end = DateTime.MinValue;
    private string _zoneName = string.Empty;
    private string _encounterName = string.Empty;
    private long _unattributed;
    private DateTime _lastSnapshot = DateTime.MinValue;
    private volatile MeterSnapshot _snapshot = MeterSnapshot.Empty;

    public MeterSnapshot Snapshot => _snapshot;

    public LiveMeter()
    {
        Service.Framework.Update += OnFrameworkUpdate;
        Service.ClientState.TerritoryChanged += OnTerritoryChanged;
    }

    public void Dispose()
    {
        Service.Framework.Update -= OnFrameworkUpdate;
        Service.ClientState.TerritoryChanged -= OnTerritoryChanged;
    }

    private void OnTerritoryChanged(uint territory)
    {
        _seenEffects.Clear();
        _effectOrder.Clear();
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        var inCombat = Service.Condition[ConditionFlag.InCombat];
        if (!_wasInCombat && inCombat && !_active)
        {
            Reset();
            Start(null);
        }
        else if (_wasInCombat && !inCombat && _active)
        {
            _end = DateTime.UtcNow;
            _active = false;
            _snapshot = BuildSnapshot();
        }
        _wasInCombat = inCombat;

        var now = DateTime.UtcNow;
        if (now - _lastSnapshot < SnapshotInterval)
            return;
        _lastSnapshot = now;
        _snapshot = BuildSnapshot();
    }

    public void OnActionEffect(uint casterId, Character* caster, ActionEffectHandler.Header* header,
                               ActionEffectHandler.TargetEffects* effects, GameObjectId* targetIds)
    {
        try
        {
            if (header == null || caster == null || effects == null || targetIds == null || header->NumTargets == 0)
                return;
            RecordActionEffect(casterId, caster, header, effects, targetIds);
        }
        catch (Exception ex)
        {
            Service.Log.Error(ex, "Meter failed to process an action effect");
        }
    }

    private void RecordActionEffect(uint casterId, Character* caster, ActionEffectHandler.Header* header,
                                    ActionEffectHandler.TargetEffects* effects, GameObjectId* targetIds)
    {
        var at = DateTime.UtcNow;
        var source = Resolve(casterId) ?? new Actor(casterId, caster->NameString, 0, false);
        var actionId = (ActionType)header->ActionType switch
        {
            ActionType.Mount => MountActionOffset + header->ActionId,
            ActionType.Item => ItemActionOffset + header->ActionId,
            _ => header->SpellId,
        };
        var action = actionId is > 0 and < ItemActionOffset ? _actions.GetRowOrDefault(actionId) : null;
        var limitBreak = action?.ActionCategory.RowId == LimitBreakCategory;
        var skill = action?.Name.ExtractText() ?? string.Empty;

        for (var i = 0; i < header->NumTargets; i++)
        {
            var targetId = (uint)(targetIds[i] & uint.MaxValue);
            if (IsDuplicate(casterId, header->GlobalSequence, targetId, i))
                continue;
            for (var j = 0; j < 8; j++)
            {
                ref var effect = ref effects[i].Effects[j];
                var type = (ActionEffectType)effect.Type;
                if (type is not (ActionEffectType.Damage or ActionEffectType.BlockedDamage or ActionEffectType.ParriedDamage
                    or ActionEffectType.Heal or ActionEffectType.Miss))
                    continue;

                // Effects listed under a target can apply to the caster instead
                var recipientId = (effect.Param4 & 0x80) != 0 ? casterId : targetId;
                if (recipientId is 0 or NoEntity)
                    continue;
                var recipient = Service.ObjectTable.SearchByEntityId(recipientId);
                if (recipient == null && type is ActionEffectType.Heal or ActionEffectType.Miss)
                    continue;
                // Values over 65535 spill their high byte into Param3
                var amount = effect.Value + ((effect.Param4 & 0x40) != 0 ? (uint)effect.Param3 << 16 : 0u);

                var hit = TargetOf(recipientId, recipient) with
                {
                    At = at,
                    Source = source,
                    LimitBreak = limitBreak,
                    Skill = skill,
                };
                hit = type switch
                {
                    ActionEffectType.Heal => hit with { Healing = amount, Crit = (effect.Param1 & 0x20) != 0 },
                    ActionEffectType.Miss => hit with { Miss = true },
                    _ => hit with { Damage = amount, Crit = (effect.Param0 & 0x20) != 0, DirectHit = (effect.Param0 & 0x40) != 0 },
                };
                Record(hit, source.InScope || InScope(recipientId));
            }
        }
    }

    // Parameters as on the wire: DoT/HoT ticks carry status, amount and applier in p1..p3
    public void OnActorControl(uint entityId, uint category, uint p1, uint p2, uint p3)
    {
        try
        {
            switch ((ActorControlCategory)category)
            {
                case ActorControlCategory.DoT:
                    OnDamageTick(entityId, p1, p2, p3);
                    break;
                case ActorControlCategory.HoT:
                    OnHealTick(entityId, p1, p2, p3);
                    break;
                case ActorControlCategory.Death:
                    if (Service.ObjectTable.SearchByEntityId(entityId) is { } dead && IsListed(dead)
                        && _trackers.TryGetValue(Canonical(entityId), out var tracker))
                        tracker.Deaths++;
                    break;
            }
        }
        catch (Exception ex)
        {
            Service.Log.Error(ex, "Meter failed to process an actor control");
        }
    }

    private void OnDamageTick(uint targetId, uint statusId, uint amount, uint applierId)
    {
        if (amount == 0)
            return;
        var sourceId = applierId is not (0 or NoEntity) && Service.ObjectTable.SearchByEntityId(applierId) != null
            ? applierId
            : UniqueApplier(targetId, statusId);
        if (sourceId == 0 || Resolve(sourceId) is not { } source)
        {
            if (_active)
                _unattributed += amount;
            return;
        }

        var target = Service.ObjectTable.SearchByEntityId(targetId);
        Record(TargetOf(targetId, target) with
        {
            At = DateTime.UtcNow,
            Source = source,
            Damage = amount,
            Periodic = true,
            Skill = StatusName(statusId),
        }, source.InScope || InScope(targetId));
    }

    private void OnHealTick(uint targetId, uint statusId, uint amount, uint applierId)
    {
        if (amount == 0 || Service.ObjectTable.SearchByEntityId(targetId) is not { } target || !IsListed(target))
            return;
        var sourceId = applierId is not (0 or NoEntity) && Service.ObjectTable.SearchByEntityId(applierId) != null
            ? applierId
            : UniqueApplier(targetId, statusId);
        // Without a known applier the heal is credited to whoever received it, as the overlay does
        var source = (sourceId != 0 ? Resolve(sourceId) : null) ?? Resolve(targetId)!.Value;
        Record(TargetOf(targetId, target) with
        {
            At = DateTime.UtcNow,
            Source = source,
            Healing = amount,
            Periodic = true,
            Skill = StatusName(statusId),
        }, source.InScope || InScope(targetId));
    }

    // Ticks without an applier are only attributed when a single actor has that status on the target
    private static uint UniqueApplier(uint targetId, uint statusId)
    {
        if (statusId == 0 || Service.ObjectTable.SearchByEntityId(targetId) is not IBattleChara target)
            return 0;
        uint found = 0;
        foreach (var status in target.StatusList)
        {
            if (status.StatusId != statusId || status.SourceId is 0 or NoEntity || status.SourceId == found)
                continue;
            if (found != 0)
                return 0;
            found = status.SourceId;
        }
        return found;
    }

    private void Record(in Hit hit, bool inScope)
    {
        var belongsToEnded = hit.Periodic && !_active && hit.At >= _start && hit.At <= _end;
        if (hit.Damage > 0 && inScope)
        {
            if (!_active && !belongsToEnded)
            {
                Reset();
                Start(hit.At);
            }
            if (_lastAction == DateTime.MinValue || hit.At < _start)
                _start = hit.At;
            if (hit.At > _lastAction)
                _lastAction = hit.At;
        }
        if (!_active && !belongsToEnded)
            return;

        if (hit.LimitBreak)
        {
            // Only the party's limit breaks, the row has no owner to scope it by
            if (hit.Source.InScope)
                GetTracker(new Actor(0, LimitBreakName, 0, true), limitBreak: true).Add(hit);
        }
        else
        {
            GetTracker(hit.Source).Add(hit);
        }

        if (hit.TargetId != 0 && hit.PlayerTarget)
            GetTracker(new Actor(hit.TargetId, hit.TargetName, hit.TargetJobId, InScope(hit.TargetId))).AddTaken(hit);

        if (hit.Damage > 0 && inScope && !hit.PlayerTarget && hit.TargetName.Length > 0)
        {
            _enemyDamage[hit.TargetName] = _enemyDamage.GetValueOrDefault(hit.TargetName) + hit.Damage;
            _encounterName = _enemyDamage.MaxBy(kv => kv.Value).Key;
        }
    }

    private Hit TargetOf(uint targetId, IGameObject? target) => new()
    {
        TargetId = targetId,
        TargetName = target?.Name.TextValue ?? string.Empty,
        TargetJobId = target != null && IsListed(target) ? ((ICharacter)target).ClassJob.RowId : 0,
        PlayerTarget = target != null && IsListed(target),
        TargetHp = (target as IBattleChara)?.CurrentHp ?? 0,
        TargetMaxHp = (target as IBattleChara)?.MaxHp ?? 0,
        Skill = string.Empty,
    };

    // Pets and other owned actors count as their owner, companions keep their own row
    private Actor? Resolve(uint entityId)
    {
        if (Service.ObjectTable.SearchByEntityId(entityId) is not { } obj)
            return null;
        if (obj is IBattleNpc npc && IsCompanion(npc))
            return new Actor(entityId, npc.Name.TextValue, npc.ClassJob.RowId, true);
        if (obj.OwnerId is not (0 or NoEntity) && Service.ObjectTable.SearchByEntityId(obj.OwnerId) is IPlayerCharacter owner)
            return new Actor(owner.EntityId, owner.Name.TextValue, owner.ClassJob.RowId, InScope(owner.EntityId));
        if (obj is IPlayerCharacter player)
            return new Actor(entityId, player.Name.TextValue, player.ClassJob.RowId, InScope(entityId));
        return new Actor(entityId, obj.Name.TextValue, 0, false);
    }

    private static bool IsListed(IGameObject obj) => obj is IPlayerCharacter || (obj is IBattleNpc npc && IsCompanion(npc));

    private static bool IsCompanion(IBattleNpc npc) => npc.BattleNpcKind is BattleNpcSubKind.NpcPartyMember or BattleNpcSubKind.Buddy;

    private static bool InScope(uint entityId)
    {
        if (Service.ObjectTable.LocalPlayer is not { } local || entityId is 0 or NoEntity)
            return false;
        if (entityId == local.EntityId)
            return true;
        var obj = Service.ObjectTable.SearchByEntityId(entityId);
        if (obj is IBattleNpc npc && IsCompanion(npc))
            return true;
        var ownerId = obj?.OwnerId is { } owner and not (0 or NoEntity) ? owner : 0;
        if (ownerId == local.EntityId)
            return true;
        var groupManager = GroupManager.Instance();
        if (groupManager == null)
            return false;
        ref var group = ref groupManager->MainGroup;
        return group.IsEntityIdInParty(entityId) || group.IsEntityIdInAlliance(entityId)
            || (ownerId != 0 && (group.IsEntityIdInParty(ownerId) || group.IsEntityIdInAlliance(ownerId)));
    }

    private bool IsDuplicate(uint sourceId, uint seq, uint targetId, int index)
    {
        if (seq == 0)
            return false;
        var key = (sourceId, seq, targetId, index);
        if (!_seenEffects.Add(key))
            return true;
        _effectOrder.Enqueue(key);
        if (_effectOrder.Count > MaxTrackedEffects)
            _seenEffects.Remove(_effectOrder.Dequeue());
        return false;
    }

    private string StatusName(uint statusId) =>
        statusId != 0 && _statuses.GetRowOrDefault(statusId) is { } status ? status.Name.ExtractText() : string.Empty;

    private uint Canonical(uint actorId) => _aliases.GetValueOrDefault(actorId, actorId);

    private Tracker GetTracker(Actor actor, bool limitBreak = false)
    {
        var id = Canonical(actor.Id);
        if (_trackers.TryGetValue(id, out var tracker) ||
            (_idByName.TryGetValue(actor.Name, out var existing) && _trackers.TryGetValue(existing, out tracker)))
        {
            if (tracker.ActorId != id)
                _aliases[actor.Id] = tracker.ActorId;
            if (actor.JobId != 0)
                tracker.JobId = actor.JobId;
            if (actor.Name.Length > 0)
                tracker.Name = actor.Name;
            tracker.InScope |= actor.InScope;
            return tracker;
        }

        tracker = new Tracker(id, actor.Name, actor.JobId) { IsLimitBreak = limitBreak, InScope = actor.InScope };
        _trackers[id] = tracker;
        if (actor.Name.Length > 0)
            _idByName[actor.Name] = id;
        return tracker;
    }

    private void Start(DateTime? at)
    {
        _active = true;
        _start = at ?? DateTime.UtcNow;
        _lastAction = at ?? DateTime.MinValue;
        _end = DateTime.MinValue;
        _zoneName = Utils.GetCurrentZoneName();
        _encounterName = _zoneName;
    }

    private void Reset()
    {
        _trackers.Clear();
        _idByName.Clear();
        _aliases.Clear();
        _enemyDamage.Clear();
        _unattributed = 0;
        _active = false;
        _start = _lastAction = _end = DateTime.MinValue;
    }

    // An ended encounter stops at its last damage, not when combat dropped
    private TimeSpan Duration()
    {
        if (_start == DateTime.MinValue)
            return TimeSpan.Zero;
        var end = _active ? DateTime.UtcNow : _lastAction != DateTime.MinValue ? _lastAction : _end;
        var duration = end - _start;
        return duration.TotalSeconds < 1 ? TimeSpan.FromSeconds(1) : duration;
    }

    private MeterSnapshot BuildSnapshot()
    {
        if (_trackers.Count == 0 || _start == DateTime.MinValue)
            return MeterSnapshot.Empty;

        var localId = Service.ObjectTable.LocalPlayer?.EntityId;
        var combatants = new Dictionary<string, MeterCombatant>();
        foreach (var t in _trackers.Values)
        {
            if (t.JobId == 0 && !t.IsLimitBreak)
                continue;
            if (combatants.TryGetValue(t.Name, out var same) && same.Damage >= t.Damage)
                continue;
            combatants[t.Name] = new MeterCombatant
            {
                ActorId = t.ActorId,
                Name = t.Name,
                JobId = t.JobId,
                IsLimitBreak = t.IsLimitBreak,
                IsLocalPlayer = t.ActorId == localId,
                InScope = t.InScope,
                Damage = t.Damage,
                Hits = t.Hits,
                Misses = t.Misses,
                Swings = t.Swings,
                CritHits = t.CritHits,
                DirectHits = t.DirectHits,
                CritDirectHits = t.CritDirectHits,
                MaxHit = t.MaxHit,
                MaxHitSkill = t.MaxHitSkill,
                Healed = t.Healed,
                OverHeal = t.OverHeal,
                Heals = t.Heals,
                CritHeals = t.CritHeals,
                MaxHeal = t.MaxHeal,
                MaxHealSkill = t.MaxHealSkill,
                DamageTaken = t.DamageTaken,
                HealsTaken = t.HealsTaken,
                Deaths = t.Deaths,
            };
        }

        return new MeterSnapshot(true, _active, _start, Duration(), _encounterName, _zoneName, [.. combatants.Values], _unattributed);
    }
}
