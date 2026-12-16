using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;

namespace LoggingWayPlugin.Logging;

public static class ActorSnapshots
{
    // Reads the object table, framework thread only
    public static ActorSnapshotRecord Capture(string reason)
    {
        var actors = new List<ActorSnapshot>();
        foreach (var obj in Service.ObjectTable)
        {
            var snapshot = new ActorSnapshot
            {
                EntityId = obj.EntityId,
                BaseId = obj.BaseId,
                ObjectKind = (byte)obj.ObjectKind,
                SubKind = obj.SubKind,
                Name = obj.Name.TextValue,
                OwnerId = obj.OwnerId,
                X = obj.Position.X,
                Y = obj.Position.Y,
                Z = obj.Position.Z,
                Rotation = obj.Rotation,
                ObjectIndex = obj.ObjectIndex,
            };
            if (obj is ICharacter character)
            {
                snapshot.ClassJob = (byte)character.ClassJob.RowId;
                snapshot.Level = character.Level;
                snapshot.CurrentHp = character.CurrentHp;
                snapshot.MaxHp = character.MaxHp;
            }
            if (obj is IPlayerCharacter player)
                snapshot.HomeWorld = (ushort)player.HomeWorld.RowId;
            actors.Add(snapshot);
        }

        return new ActorSnapshotRecord
        {
            TimestampMs = DateTime.UtcNow.ToUnixTimeMilliseconds(),
            Reason = reason,
            LocalPlayerEntityId = Service.ObjectTable.LocalPlayer?.EntityId ?? 0,
            Actors = actors.ToArray(),
        };
    }
}
