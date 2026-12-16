using System.Collections.Concurrent;
using System.Text.Json;

namespace LoggingWayPlugin.Logging.Decoding;

// Opcode names per game build, from zhyupe/ffxiv-opcode-worker (AGPL-3.0, json/<patch>.json).
// To support a new build, save that JSON as Opcodes/<ffxivgame.ver>.json, minus the non-opcode
// entries InventoryHandlerOffset and PartyFinderListCount
public static class OpcodeTable
{
    // The worker's tables carry no direction and client/server opcodes collide, these are the client names.
    // Taken from the outgoing flags in FFXIV-Packet-Dissector's generated opcode tables
    private static readonly HashSet<string> ClientPackets =
    [
        "ActionRequest", "ActionRequestGroundTargeted", "ChatHandler", "ClientCountdownInitiate", "ClientTrigger",
        "ClientVersionInfo", "EventHandlerReturn", "EventHandlerReturn4", "InventoryModifyHandler", "LogoutHandler",
        "MarketBoardPurchaseHandler", "MarketBoardRequestItemListingInfo", "Ping", "ReqCharCreate", "ReqCharDelete",
        "ReqCharList", "ReqEnterWorld", "SetSearchInfoHandler", "UpdatePositionHandler", "UpdatePositionInstance",
        "YieldEventScene2", "YieldEventScene4", "YieldEventScene8",
    ];

    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<(PacketDirection, ushort), string>> Cache = new();

    public static IReadOnlyDictionary<(PacketDirection, ushort), string> ForGameVersion(string gameVersion) =>
        Cache.GetOrAdd(gameVersion, Load);

    private static IReadOnlyDictionary<(PacketDirection, ushort), string> Load(string gameVersion)
    {
        var result = new Dictionary<(PacketDirection, ushort), string>();
        using var stream = typeof(OpcodeTable).Assembly.GetManifestResourceStream($"Opcodes.{gameVersion}.json");
        if (stream == null)
            return result;
        var names = JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? [];
        foreach (var (name, hex) in names)
        {
            var opcode = Convert.ToUInt16(hex, 16);
            var direction = ClientPackets.Contains(name) ? PacketDirection.Tx : PacketDirection.Rx;
            result.TryAdd((direction, opcode), name);
        }
        return result;
    }
}
