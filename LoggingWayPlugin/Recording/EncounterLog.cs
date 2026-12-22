using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using LoggingWay.Contracts;
using System.Diagnostics;

namespace LoggingWayPlugin.Recording;

// Events and actor table of the encounter being recorded. Framework thread only
internal sealed class EncounterLog
{
    public const uint NoEntity = 0xE0000000;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<CombatEvent> _events = [];
    private readonly Dictionary<uint, Actor> _actors = [];
    // Classification of every actor looked at, referenced or not. Entity ids are not reused within a duty
    private readonly Dictionary<uint, ActorFlags> _flags = [];

    public EncounterInfo Info { get; }
    public LocalPlayer Player { get; }
    public uint LocalId => Player.EntityId;
    public uint Now => (uint)_clock.ElapsedMilliseconds;
    public int EventCount => _events.Count;

    public EncounterLog(EncounterInfo info, LocalPlayer player)
    {
        Info = info;
        Player = player;
    }

    // Normalizes the game's "no actor" to 0
    public static uint Id(uint entityId) => entityId == NoEntity ? 0 : entityId;

    public void Add(CombatEvent e, uint actor, uint other = 0)
    {
        e.T = Now;
        _events.Add(e);
        Reference(actor);
        Reference(other);
    }

    public bool Knows(uint entityId) => _actors.ContainsKey(entityId);

    public bool IsMine(uint entityId) => (FlagsOf(entityId) & (ActorFlags.LocalPlayer | ActorFlags.Pet)) != 0;

    public ActorFlags FlagsOf(uint entityId)
    {
        if (entityId is 0 or NoEntity)
            return ActorFlags.None;
        if (!_flags.TryGetValue(entityId, out var flags))
        {
            // Unknown actors are not cached, they may not have spawned yet
            if (Service.ObjectTable.SearchByEntityId(entityId) is not { } obj)
                return ActorFlags.None;
            _flags[entityId] = flags = Classify(obj);
        }
        return flags;
    }

    public ActorFlags FlagsOf(IGameObject obj)
    {
        if (!_flags.TryGetValue(obj.EntityId, out var flags))
            _flags[obj.EntityId] = flags = Classify(obj);
        return flags;
    }

    private ActorFlags Classify(IGameObject obj)
    {
        if (obj.EntityId == LocalId)
            return ActorFlags.LocalPlayer;
        if (obj.OwnerId == LocalId)
            return ActorFlags.Pet;
        return obj switch
        {
            IPlayerCharacter p when p.StatusFlags.HasFlag(StatusFlags.PartyMember) => ActorFlags.Party,
            IBattleNpc { BattleNpcKind: BattleNpcSubKind.Combatant } => ActorFlags.Enemy,
            _ => ActorFlags.None,
        };
    }

    private void Reference(uint entityId)
    {
        if (entityId is 0 or NoEntity || _actors.ContainsKey(entityId))
            return;
        var actor = new Actor { EntityId = entityId };
        if (Service.ObjectTable.SearchByEntityId(entityId) is { } obj)
        {
            actor.Kind = (byte)obj.ObjectKind;
            actor.BaseId = obj.BaseId;
            actor.OwnerId = Id(obj.OwnerId);
            actor.Flags = FlagsOf(obj);
            if (obj is ICharacter c)
            {
                actor.ClassJob = (byte)c.ClassJob.RowId;
                actor.Level = c.Level;
                actor.MaxHp = c.MaxHp;
                // Players are not named, the local player's name is in LocalPlayer
                if (obj is not IPlayerCharacter)
                    actor.NameId = c.NameId;
            }
        }
        _actors[entityId] = actor;
    }

    public EncounterUpload Build(EncounterOutcome outcome)
    {
        Info.DurationMs = Now;
        Info.Outcome = outcome;
        return new EncounterUpload
        {
            Info = Info,
            Player = Player,
            Actors = [.. _actors.Values],
            Events = [.. _events],
        };
    }
}
