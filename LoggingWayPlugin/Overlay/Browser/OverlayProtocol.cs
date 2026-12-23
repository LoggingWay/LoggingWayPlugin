using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace LoggingWayPlugin.Overlay.Browser;

// Mirrors OverlayHost/src/protocol.rs: a little-endian u32 length, a u8 type, then the fields. Strings are a u32 byte
// length and UTF-8. Both sides have to change together, and ProtocolVersion with them
internal static class OverlayProtocol
{
    public const uint ProtocolVersion = 1;
    private const int MaxMessage = 1 << 20;

    public enum CommandType : byte
    {
        CreateView = 1,
        DestroyView = 2,
        Navigate = 3,
        Resize = 4,
        SetScale = 5,
        SetVisible = 6,
        Reload = 7,
        SetFocus = 8,
        MouseMove = 9,
        MouseButton = 10,
        MouseLeave = 11,
        Wheel = 12,
        Key = 13,
        Shutdown = 14,
    }

    public enum EventType : byte
    {
        Hello = 100,
        FrameBuffer = 101,
        LoadStatus = 102,
        Cursor = 103,
        Console = 104,
        Crashed = 105,
        Keyboard = 106,
        Log = 107,
    }

    public sealed class Writer(CommandType type)
    {
        private readonly MemoryStream stream = Start(type);

        private static MemoryStream Start(CommandType type)
        {
            var stream = new MemoryStream();
            stream.Write([0, 0, 0, 0, (byte)type]);
            return stream;
        }

        public Writer U8(byte value)
        {
            stream.WriteByte(value);
            return this;
        }

        public Writer Bool(bool value) => U8(value ? (byte)1 : (byte)0);

        public Writer U32(uint value)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
            stream.Write(buffer);
            return this;
        }

        public Writer F32(float value)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteSingleLittleEndian(buffer, value);
            stream.Write(buffer);
            return this;
        }

        public Writer String(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            U32((uint)bytes.Length);
            stream.Write(bytes);
            return this;
        }

        public byte[] ToArray()
        {
            var bytes = stream.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)(bytes.Length - 4));
            return bytes;
        }
    }

    public ref struct Reader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> data = data;

        public byte U8()
        {
            var value = data[0];
            data = data[1..];
            return value;
        }

        public bool Bool() => U8() != 0;

        public uint U32()
        {
            var value = BinaryPrimitives.ReadUInt32LittleEndian(data);
            data = data[4..];
            return value;
        }

        public string String()
        {
            var length = (int)U32();
            var value = Encoding.UTF8.GetString(data[..length]);
            data = data[length..];
            return value;
        }
    }

    // Null at the end of the stream
    public static async Task<byte[]?> ReadMessageAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        if (!await ReadExactlyAsync(stream, header, token).ConfigureAwait(false))
            return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxMessage)
            throw new InvalidDataException($"Bad message length {length}");
        var message = new byte[length];
        return await ReadExactlyAsync(stream, message, token).ConfigureAwait(false) ? message : null;
    }

    private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), token).ConfigureAwait(false);
            if (n == 0)
                return false;
            read += n;
        }
        return true;
    }
}
