using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using Unscrambler;
using Unscrambler.Constants;
using Unscrambler.Derivation;
using Unscrambler.Unscramble;

namespace LoggingWayPlugin.Logging;

// Hooks the zone connection at the frame level, signatures and frame offsets follow Chronofoil's CaptureHookManager.
// Chat and lobby are deliberately not captured, they carry private messages and session data.
public sealed unsafe class PacketCapture : IDisposable
{
    private const string GenericRxSignature = "E8 ?? ?? ?? ?? 4C 8B 47 10 44 8B 4F 1C 45";
    private const string GenericTxSignature = "40 53 56 48 83 EC 38 48 8B D9 48 8B F2 8B";
    // ScanAllText order: Rx is chat, lobby, zone. Tx is chat, zone
    private const int ZoneRxIndex = 2;
    private const int ZoneTxIndex = 1;

    private const int FrameHeaderSize = 40;
    private const int ElementHeaderSize = 16;
    private const int IpcHeaderSize = 16;
    private const ushort IpcElementType = 3;

    private delegate nuint RxDelegate(byte* data, byte* a2, nuint a3, nuint a4, nuint a5);
    private delegate nuint TxDelegate(byte* data, nint a2);

    private readonly Hook<RxDelegate>? _zoneRxHook;
    private readonly Hook<TxDelegate>? _zoneTxHook;

    private readonly VersionConstants? _constants;
    private readonly IKeyGenerator? _keyGenerator;
    private readonly IUnscrambler? _unscrambler;
    private readonly Dictionary<int, string> _obfuscatedOpcodes = [];
    private bool _warnedCompressed;

    // Packets are only copied out while something is subscribed
    public event Action<PacketRecord>? PacketCaptured;

    public bool IsHooked => _zoneRxHook != null && _zoneTxHook != null;
    public bool IsEnabled => _zoneRxHook?.IsEnabled == true;
    public bool CanDeobfuscate => _unscrambler != null;
    public string GameVersion { get; }
    public KeySource KeySource { get; private set; }
    public readonly PacketCaptureStats Stats = new();

    public bool ObfuscationActive => _keyGenerator != null && (_keyGenerator.ObfuscationEnabled || KeySource == KeySource.Dispatcher);
    public byte[] CurrentKeys => _keyGenerator?.Keys.ToArray() ?? [];

    public PacketCapture()
    {
        GameVersion = Framework.Instance()->GameVersionString;
        try
        {
            _constants = VersionConstants.ForGameVersion(GameVersion);
            _keyGenerator = KeyGeneratorFactory.ForGameVersion(GameVersion);
            _unscrambler = UnscramblerFactory.ForGameVersion(GameVersion);
            foreach (var (name, opcode) in _constants.ObfuscatedOpcodes)
                _obfuscatedOpcodes[opcode] = name;
        }
        catch (Exception ex)
        {
            _constants = null;
            _keyGenerator = null;
            _unscrambler = null;
            Service.Log.Warning($"Unscrambler does not support game version {GameVersion}, obfuscated packets will be logged as received: {ex.Message}");
        }

        try
        {
            var rx = ResolveCalls(Service.SigScanner.ScanAllText(GenericRxSignature));
            var tx = ResolveCalls(Service.SigScanner.ScanAllText(GenericTxSignature));
            if (rx.Length != 3 || tx.Length != 2)
            {
                Service.Log.Error($"Packet capture signatures matched {rx.Length} rx and {tx.Length} tx functions, expected 3 and 2. Raw logging is disabled");
                return;
            }

            _zoneRxHook = Service.GameInteropProvider.HookFromAddress<RxDelegate>(rx[ZoneRxIndex], ZoneRxDetour);
            _zoneTxHook = Service.GameInteropProvider.HookFromAddress<TxDelegate>(tx[ZoneTxIndex], ZoneTxDetour);
        }
        catch (Exception ex)
        {
            _zoneRxHook?.Dispose();
            _zoneRxHook = null;
            _zoneTxHook = null;
            Service.Log.Error(ex, "Failed to hook packet capture, raw logging is disabled");
            return;
        }

        ReloadKeysFromDispatcher();
        _zoneRxHook.Enable();
        _zoneTxHook.Enable();
    }

    public void SetEnabled(bool enabled)
    {
        if (!IsHooked)
            return;
        if (enabled)
        {
            _zoneRxHook!.Enable();
            _zoneTxHook!.Enable();
        }
        else
        {
            _zoneRxHook!.Disable();
            _zoneTxHook!.Disable();
        }
    }

    // Unscrambler only covers server packets, Tx opcodes are a separate space
    public bool IsObfuscatedOpcode(PacketDirection direction, ushort opcode) =>
        direction == PacketDirection.Rx && _obfuscatedOpcodes.ContainsKey(opcode);

    public void Dispose()
    {
        PacketCaptured = null;
        _zoneRxHook?.Dispose();
        _zoneTxHook?.Dispose();
    }

    // The obfuscation initializer only arrives on login, so when loaded mid-session the keys are recovered from the dispatcher
    public void ReloadKeysFromDispatcher()
    {
        if (_keyGenerator == null)
            return;
        var proxy = Framework.Instance()->NetworkModuleProxy;
        if (proxy == null || proxy->ReceiverCallback == null)
            return;
        var dispatcher = &proxy->ReceiverCallback->PacketDispatcher;
        var salt = dispatcher->GameSessionRandom + dispatcher->LastPacketRandom;
        var available = dispatcher->Key0 >= salt;
        _keyGenerator.Keys[0] = available ? (byte)(dispatcher->Key0 - salt) : (byte)0;
        _keyGenerator.Keys[1] = available ? (byte)(dispatcher->Key1 - salt) : (byte)0;
        _keyGenerator.Keys[2] = available ? (byte)(dispatcher->Key2 - salt) : (byte)0;
        KeySource = available ? KeySource.Dispatcher : KeySource.None;
    }

    private static nint[] ResolveCalls(nint[] addresses)
    {
        for (var i = 0; i < addresses.Length; i++)
        {
            var ptr = (byte*)addresses[i];
            if (*ptr == 0xE8)
                addresses[i] = (nint)(ptr + 5 + *(int*)(ptr + 1));
        }
        return addresses;
    }

    private nuint ZoneRxDetour(byte* data, byte* a2, nuint a3, nuint a4, nuint a5)
    {
        var ret = _zoneRxHook!.Original(data, a2, a3, a4, a5);
        try
        {
            // Non zero means the frame is only partially consumed, it is handled on a later call
            if (*(uint*)(data + 28) == 0)
                ReadFrame(*(byte**)(data + 16), PacketDirection.Rx);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref Stats.Errors);
            Service.Log.Error(ex, "Error reading zone rx frame");
        }
        return ret;
    }

    private nuint ZoneTxDetour(byte* data, nint a2)
    {
        try
        {
            ReadFrame(*(byte**)(data + 32), PacketDirection.Tx);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref Stats.Errors);
            Service.Log.Error(ex, "Error reading zone tx frame");
        }
        return _zoneTxHook!.Original(data, a2);
    }

    private void ReadFrame(byte* frame, PacketDirection direction)
    {
        if (frame == null)
            return;
        var rx = direction == PacketDirection.Rx;
        Interlocked.Increment(ref rx ? ref Stats.FramesRx : ref Stats.FramesTx);

        var frameTime = *(ulong*)(frame + 16);
        var totalSize = *(uint*)(frame + 24);
        var count = *(ushort*)(frame + 30);
        var compression = *(frame + 33);
        if (compression != 0)
        {
            Interlocked.Increment(ref Stats.CompressedFramesSkipped);
            if (!_warnedCompressed)
            {
                _warnedCompressed = true;
                Service.Log.Warning($"Received a compressed zone {direction} frame, compressed frames are skipped");
            }
            return;
        }

        var offset = FrameHeaderSize;
        for (var i = 0; i < count; i++)
        {
            if (offset + ElementHeaderSize > totalSize)
                return;
            var element = frame + offset;
            var size = *(uint*)element;
            if (size < ElementHeaderSize || offset + size > totalSize)
                return;
            offset += (int)size;

            if (*(ushort*)(element + 12) != IpcElementType || size < ElementHeaderSize + IpcHeaderSize)
                continue;

            var ipc = new ReadOnlySpan<byte>(element + ElementHeaderSize, (int)size - ElementHeaderSize);
            var opcode = *(ushort*)(element + ElementHeaderSize + 2);
            Interlocked.Increment(ref rx ? ref Stats.PacketsRx : ref Stats.PacketsTx);

            if (rx && _constants != null && opcode == _constants.UnknownObfuscationInitOpcode)
            {
                _keyGenerator!.GenerateFromUnknownInitializer(ipc.ToArray());
                KeySource = KeySource.Initializer;
                Interlocked.Increment(ref Stats.KeyInitializations);
                Service.Log.Debug($"Obfuscation initializer received, enabled: {_keyGenerator.ObfuscationEnabled}");
            }

            var handlers = PacketCaptured;
            if (handlers == null)
                continue;

            // Copied before unscrambling, the game still owns the frame buffer
            var bytes = ipc.ToArray();
            var unscrambled = rx && Unscramble(bytes, opcode);

            handlers(new PacketRecord
            {
                TimestampMs = DateTime.UtcNow.ToUnixTimeMilliseconds(),
                Protocol = PacketProtocol.Zone,
                Direction = direction,
                FrameTimeMs = frameTime,
                SourceActor = *(uint*)(element + 4),
                TargetActor = *(uint*)(element + 8),
                Opcode = opcode,
                Data = bytes,
                Unscrambled = unscrambled,
            });
        }
    }

    private bool Unscramble(byte[] ipc, ushort opcode)
    {
        if (_unscrambler == null || !_obfuscatedOpcodes.ContainsKey(opcode) || !ObfuscationActive)
            return false;
        var keys = _keyGenerator!.Keys;
        _unscrambler.Unscramble(ipc, keys[0], keys[1], keys[2], _keyGenerator.GetOpcodeBasedKey(opcode));
        Interlocked.Increment(ref Stats.PacketsUnscrambled);
        return true;
    }
}

public enum KeySource
{
    None,
    Dispatcher,
    Initializer,
}

// Plain fields so the hooks can Interlocked.Increment them
public sealed class PacketCaptureStats
{
    public long FramesRx;
    public long FramesTx;
    public long PacketsRx;
    public long PacketsTx;
    public long PacketsUnscrambled;
    public long CompressedFramesSkipped;
    public long KeyInitializations;
    public long Errors;
}
