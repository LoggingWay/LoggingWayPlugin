using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using GameTexture = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture;

namespace LoggingWayPlugin.Profile;

internal sealed class PortraitImage(byte[] webp, int frameCount, int durationMs, IDalamudTextureWrap preview) : IDisposable
{
    public byte[] Webp { get; } = webp;
    // 1 for a still portrait
    public int FrameCount { get; } = frameCount;
    public int DurationMs { get; } = durationMs;
    // First frame
    public IDalamudTextureWrap Preview { get; } = preview;

    public void Dispose() => Preview.Dispose();
}

// The pose is paused but weapon VFX keep animating, so the portrait is sampled for a few seconds. One that changes becomes
// a looping animated WebP cut where it best matches its first frame, one that doesn't a single frame
internal static class PortraitCapture
{
    private const int DxgiFormatB8G8R8A8Unorm = 87;
    private const int MaxHeight = 840;
    private const int Quality = 85;
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(1000.0 / 12);
    private static readonly TimeSpan SampleDuration = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MinLoop = TimeSpan.FromSeconds(1);
    // Mean per channel difference below which two frames count as the same picture
    private const double SameFrameThreshold = 0.5;

    private sealed record Frame(byte[] Pixels, long AtMs);

    // Framework thread. The game texture is kept alive while sampling, so the plate can close in the meantime
    public static unsafe Task<PortraitImage> CaptureAsync(GameTexture* texture, CancellationToken ct)
    {
        if (!Service.TextureProvider.IsDxgiFormatSupportedForCreateFromExistingTextureAsync(DxgiFormatB8G8R8A8Unorm))
            return Task.FromException<PortraitImage>(new NotSupportedException("The portrait texture cannot be converted to BGRA"));
        var width = (int)texture->ActualWidth;
        var height = (int)texture->ActualHeight;
        var scale = Math.Min(1f, (float)MaxHeight / height);
        var source = new GameTextureWrap((nint)texture->D3D11ShaderResourceView, (int)texture->AllocatedWidth, (int)texture->AllocatedHeight);
        var args = new TextureModificationArgs
        {
            DxgiFormat = DxgiFormatB8G8R8A8Unorm,
            Uv1 = new Vector2((float)width / texture->AllocatedWidth, (float)height / texture->AllocatedHeight),
            NewWidth = (int)(width * scale),
            NewHeight = (int)(height * scale),
        };
        texture->IncRef();
        return SampleAndEncodeAsync(source, args, (nint)texture, ct);
    }

    private static async Task<PortraitImage> SampleAndEncodeAsync(GameTextureWrap source, TextureModificationArgs args, nint texture, CancellationToken ct)
    {
        var frames = new List<Frame>();
        RawImageSpecification spec = default;
        var clock = Stopwatch.StartNew();
        try
        {
            while (clock.Elapsed < SampleDuration)
            {
                var next = clock.Elapsed + FrameInterval;
                var (specification, pixels) = await Service.TextureReadbackProvider.GetRawImageAsync(source, args, true, ct).ConfigureAwait(false);
                spec = specification;
                if (frames.Count == 0 || Difference(pixels, frames[^1].Pixels) >= SameFrameThreshold)
                    frames.Add(new Frame(pixels, clock.ElapsedMilliseconds));
                var wait = next - clock.Elapsed;
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _ = Service.Framework.RunOnFrameworkThread(() => Release(texture));
        }

        // Readbacks can complete on the render thread, keep the encoding off it
        var sampledMs = clock.ElapsedMilliseconds;
        var (webp, endMs) = await Task.Run(() =>
        {
            var loopEndMs = TrimToLoop(frames, sampledMs);
            return (Encode(frames, loopEndMs, spec), loopEndMs);
        }, ct).ConfigureAwait(false);
        var preview = await Service.TextureProvider.CreateFromRawAsync(spec, frames[0].Pixels, "LoggingWay portrait", ct).ConfigureAwait(false);
        return new PortraitImage(webp, frames.Count, frames.Count == 1 ? 0 : (int)endMs, preview);
    }

    // Drops the frames after the one closest to the first, so the loop restarts where it looks most alike. Returns when the loop ends
    private static long TrimToLoop(List<Frame> frames, long endMs)
    {
        if (frames.Count < 3)
            return endMs;
        var best = -1;
        var bestDifference = double.MaxValue;
        for (var i = 1; i < frames.Count; i++)
        {
            if (frames[i].AtMs < MinLoop.TotalMilliseconds)
                continue;
            var difference = Difference(frames[i].Pixels, frames[0].Pixels);
            if (difference < bestDifference)
            {
                best = i;
                bestDifference = difference;
            }
        }
        if (best < 0)
            return endMs;
        var loopEnd = frames[best].AtMs;
        frames.RemoveRange(best, frames.Count - best);
        return loopEnd;
    }

    private static byte[] Encode(List<Frame> frames, long endMs, RawImageSpecification spec)
    {
        using var image = Load(frames[0], spec);
        for (var i = 1; i < frames.Count; i++)
        {
            using var frame = Load(frames[i], spec);
            image.Frames.AddFrame(frame.Frames.RootFrame);
        }
        if (frames.Count > 1)
        {
            image.Metadata.GetWebpMetadata().RepeatCount = 0;
            for (var i = 0; i < frames.Count; i++)
            {
                var metadata = image.Frames[i].Metadata.GetWebpMetadata();
                var until = i + 1 < frames.Count ? frames[i + 1].AtMs : endMs;
                metadata.FrameDelay = (uint)Math.Max(1, until - frames[i].AtMs);
                metadata.BlendMethod = WebpBlendMethod.Source;
                metadata.DisposalMethod = WebpDisposalMethod.DoNotDispose;
            }
        }
        using var stream = new MemoryStream();
        image.Save(stream, new WebpEncoder { FileFormat = WebpFileFormatType.Lossy, Quality = Quality });
        return stream.ToArray();
    }

    private static Image<Bgra32> Load(Frame frame, RawImageSpecification spec)
    {
        var rowBytes = spec.Width * 4;
        if (spec.Pitch == rowBytes)
            return Image.LoadPixelData<Bgra32>(frame.Pixels, spec.Width, spec.Height);
        var packed = new byte[rowBytes * spec.Height];
        for (var y = 0; y < spec.Height; y++)
            Buffer.BlockCopy(frame.Pixels, y * spec.Pitch, packed, y * rowBytes, rowBytes);
        return Image.LoadPixelData<Bgra32>(packed, spec.Width, spec.Height);
    }

    // Mean absolute difference per channel over a sample of the pixels, 0 to 255
    private static double Difference(byte[] a, byte[] b)
    {
        const int step = 4 * 7;
        long total = 0;
        long count = 0;
        for (var i = 0; i + 3 < a.Length; i += step)
        {
            total += Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]) + Math.Abs(a[i + 3] - b[i + 3]);
            count += 4;
        }
        return count == 0 ? 0 : (double)total / count;
    }

    private static unsafe void Release(nint texture) => ((GameTexture*)texture)->DecRef();

    // Lends the game's shader resource view to Dalamud for the readback, the game owns it
    private sealed class GameTextureWrap(nint shaderResourceView, int width, int height) : IDalamudTextureWrap
    {
        public ImTextureID Handle { get; } = new(shaderResourceView);
        public int Width { get; } = width;
        public int Height { get; } = height;

        public void Dispose()
        {
        }
    }
}
