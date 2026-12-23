using System.IO.MemoryMappedFiles;

namespace LoggingWayPlugin.Overlay.Browser;

// Reads a view's frame section written by OverlayHost/src/frames.rs: a 64 byte header (magic, layout version, sequence,
// newest buffer index, then width and height of each buffer) followed by two straight alpha RGBA buffers
public sealed unsafe class SharedFrameReader : IDisposable
{
    private const int Header = 64;
    private const uint Magic = 0x564F574C; // "LWOV"

    private readonly MemoryMappedFile file;
    private readonly MemoryMappedViewAccessor accessor;
    private readonly byte* basePointer;
    private readonly int capacity;

    private SharedFrameReader(MemoryMappedFile file, MemoryMappedViewAccessor accessor, byte* basePointer, int capacity)
    {
        this.file = file;
        this.accessor = accessor;
        this.basePointer = basePointer;
        this.capacity = capacity;
    }

    // Sequence of the last frame copied without being overwritten mid-copy
    public uint LastSequence { get; set; } = uint.MaxValue;

    public static SharedFrameReader Open(string name, int capacity)
    {
        var file = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
        try
        {
            var accessor = file.CreateViewAccessor(0, Header + 2L * capacity, MemoryMappedFileAccess.Read);
            byte* pointer = null;
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            pointer += accessor.PointerOffset;
            if (*(uint*)pointer != Magic || ((uint*)pointer)[1] != 1)
            {
                accessor.SafeMemoryMappedViewHandle.ReleasePointer();
                accessor.Dispose();
                throw new InvalidDataException($"{name} is not an overlay frame section");
            }
            return new SharedFrameReader(file, accessor, pointer, capacity);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public uint Sequence => Volatile.Read(ref ((uint*)basePointer)[2]);

    // The newest frame, or false if none was published yet or it does not fit the section
    public bool TryGetNewest(out byte* pixels, out int width, out int height)
    {
        var index = Volatile.Read(ref ((uint*)basePointer)[3]) & 1;
        width = (int)((uint*)basePointer)[4 + index * 2];
        height = (int)((uint*)basePointer)[5 + index * 2];
        pixels = basePointer + Header + index * capacity;
        return width > 0 && height > 0 && (long)width * height * 4 <= capacity;
    }

    public void Dispose()
    {
        accessor.SafeMemoryMappedViewHandle.ReleasePointer();
        accessor.Dispose();
        file.Dispose();
    }
}
