using Dalamud.Hooking;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Common.Math;
using LoggingWayPlugin.Meter;
using LoggingWayPlugin.Recording;

namespace LoggingWayPlugin.Providers;

// Forwards ActionEffect and ActorControl packets to the encounter recorder and the live meter
public class PacketHandlersHooks : IDisposable
{
    private unsafe delegate void ProcessPacketActionEffectDelegate(
        uint casterEntityId, Character* casterPtr, Vector3* targetPos, ActionEffectHandler.Header* header, ActionEffectHandler.TargetEffects* effects,
        GameObjectId* targetEntityIds);

    private delegate void ProcessPacketActorControlDelegate(
        uint category, uint eventId, uint param1, uint param2, uint param3, uint param4, uint param5, uint param6, uint param7, uint param8, ulong targetId,
        byte param9);

    private readonly Hook<ProcessPacketActionEffectDelegate> processPacketActionEffectHook;

    [Signature("E8 ?? ?? ?? ?? 0F B7 0B 83 E9 64", DetourName = nameof(ProcessPacketActorControlDetour))]
    private readonly Hook<ProcessPacketActorControlDelegate> processPacketActorControlHook = null!;

    private readonly EncounterRecorder _recorder;
    private readonly LiveMeter _meter;

    public unsafe PacketHandlersHooks(EncounterRecorder recorder, LiveMeter meter)
    {
        Service.Log.Debug("Initializing PacketHandlersHooks");
        Service.GameInteropProvider.InitializeFromAttributes(this);
        _recorder = recorder;
        _meter = meter;
        processPacketActionEffectHook =
            Service.GameInteropProvider.HookFromSignature<ProcessPacketActionEffectDelegate>(ActionEffectHandler.Addresses.Receive.String,
                ProcessPacketActionEffectDetour);
        processPacketActionEffectHook.Enable();
        processPacketActorControlHook.Enable();
        Service.Log.Debug("Hooks enabled");
    }

    private unsafe void ProcessPacketActionEffectDetour(
        uint casterEntityId, Character* casterPtr, Vector3* targetPos, ActionEffectHandler.Header* effectHeader, ActionEffectHandler.TargetEffects* effectArray,
        GameObjectId* targetEntityIds)
    {
        processPacketActionEffectHook.Original(casterEntityId, casterPtr, targetPos, effectHeader, effectArray, targetEntityIds);
        _recorder.OnActionEffect(casterEntityId, effectHeader, effectArray, targetEntityIds);
        _meter.OnActionEffect(casterEntityId, casterPtr, effectHeader, effectArray, targetEntityIds);
    }

    private void ProcessPacketActorControlDetour(
        uint entityId, uint category, uint param1, uint param2, uint param3, uint param4, uint param5, uint param6, uint param7, uint param8, ulong targetId,
        byte param9)
    {
        processPacketActorControlHook.Original(entityId, category, param1, param2, param3, param4, param5, param6, param7, param8, targetId, param9);
        _recorder.OnActorControl(entityId, category, param1, param2, param3);
        _meter.OnActorControl(entityId, category, param1, param2, param3);
    }

    public void Dispose()
    {
        processPacketActionEffectHook.Dispose();
        processPacketActorControlHook.Dispose();
    }
}
