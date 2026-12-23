using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_CPU_ACCESS_FLAG;
using static TerraFX.Interop.DirectX.D3D11_MAP;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace LoggingWayPlugin.Overlay.Browser;

// A view's latest frame for ImGui. Render thread only. Frames are copied straight from shared memory into whichever
// of two dynamic textures is not shown, which is only shown if the helper did not overwrite the frame during the copy.
// Uploading only maps textures, so no pipeline state of the game or of Dalamud's renderer changes
public sealed unsafe class FrameTexture : IDisposable
{
    private readonly ID3D11Device* device;
    private readonly ID3D11DeviceContext* context;
    private readonly Slot[] slots = [new(), new()];
    private int front = -1;

    private sealed class Slot
    {
        public ID3D11Texture2D* Texture;
        public ID3D11ShaderResourceView* View;
        public int Width;
        public int Height;
    }

    public FrameTexture(nint deviceHandle)
    {
        device = (ID3D11Device*)deviceHandle;
        device->AddRef();
        ID3D11DeviceContext* ctx;
        device->GetImmediateContext(&ctx);
        context = ctx;
    }

    public bool HasContent => front >= 0;
    public int Width => front >= 0 ? slots[front].Width : 0;
    public int Height => front >= 0 ? slots[front].Height : 0;
    public ulong Handle => front >= 0 ? (ulong)slots[front].View : 0;

    // Returns true when a new frame became visible
    public bool Update(SharedFrameReader reader)
    {
        var sequence = reader.Sequence;
        if (sequence == reader.LastSequence || !reader.TryGetNewest(out var pixels, out var width, out var height))
            return false;

        var backIndex = front == 0 ? 1 : 0;
        var back = slots[backIndex];
        EnsureSize(back, width, height);
        D3D11_MAPPED_SUBRESOURCE mapped;
        Check(context->Map((ID3D11Resource*)back.Texture, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map");
        var rowBytes = width * 4;
        for (var y = 0; y < height; y++)
            Buffer.MemoryCopy(pixels + (long)y * rowBytes, (byte*)mapped.pData + (long)y * mapped.RowPitch, mapped.RowPitch, rowBytes);
        context->Unmap((ID3D11Resource*)back.Texture, 0);

        if (reader.Sequence != sequence)
            return false;
        reader.LastSequence = sequence;
        front = backIndex;
        return true;
    }

    private void EnsureSize(Slot slot, int width, int height)
    {
        if (slot.Texture != null && slot.Width == width && slot.Height == height)
            return;
        Release(slot);

        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_R8G8B8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC(1, 0),
            Usage = D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Texture2D* texture;
        Check(device->CreateTexture2D(&desc, null, &texture), "CreateTexture2D");
        slot.Texture = texture;
        ID3D11ShaderResourceView* view;
        Check(device->CreateShaderResourceView((ID3D11Resource*)texture, null, &view), "CreateShaderResourceView");
        slot.View = view;
        slot.Width = width;
        slot.Height = height;
    }

    private static void Release(Slot slot)
    {
        if (slot.View != null)
            slot.View->Release();
        slot.View = null;
        if (slot.Texture != null)
            slot.Texture->Release();
        slot.Texture = null;
        slot.Width = 0;
        slot.Height = 0;
    }

    // Drops the shown frame, for when the view starts over in a new helper
    public void Clear()
    {
        front = -1;
        Release(slots[0]);
        Release(slots[1]);
    }

    public void Dispose()
    {
        Clear();
        context->Release();
        device->Release();
    }

    private static void Check(HRESULT hr, string what)
    {
        if (hr.FAILED)
            throw new InvalidOperationException($"{what} failed (0x{(int)hr:X8})");
    }
}
