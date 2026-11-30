using System.Runtime.InteropServices;
using SkiaSharp;

namespace Zelda64.Platform;

/// <summary>
/// A 2D layer drawn on the CPU with SkiaSharp (raster, premultiplied BGRA) that <see cref="UiCompositor"/> uploads
/// and alpha-blends over the frame. Draw between <see cref="BeginDraw"/> and <see cref="EndDraw"/>; only changed
/// layers are re-uploaded.
/// </summary>
public sealed unsafe class UiLayer : IDisposable
{
    private void* _pixels;
    private SKSurface? _surface;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int RowBytes => Width * 4;
    public IntPtr Pixels => (IntPtr)_pixels;
    public SKSurface Surface => _surface ?? throw new ObjectDisposedException(nameof(UiLayer));
    public SKCanvas Canvas => Surface.Canvas;
    /// <summary>Bumped by <see cref="EndDraw"/> / <see cref="MarkDirty"/>; the compositor re-uploads when it changes.</summary>
    public long Version { get; private set; } = 1;
    /// <summary>Bumped when the size changes (GPU texture rebuilt).</summary>
    internal long SizeVersion { get; private set; }

    public UiLayer(int width, int height) => Allocate(width, height);

    private void Allocate(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        _surface?.Dispose();
        if (_pixels != null) NativeMemory.AlignedFree(_pixels);
        Width = width;
        Height = height;
        nuint bytes = (nuint)width * (nuint)height * 4;
        _pixels = NativeMemory.AlignedAlloc(bytes, 64);
        NativeMemory.Clear(_pixels, bytes);
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        _surface = SKSurface.Create(info, (IntPtr)_pixels, width * 4) ?? throw new InvalidOperationException("SKSurface.Create failed");
        SizeVersion++;
        Version++;
    }

    /// <summary>Changes the layer size (contents cleared). No-op when unchanged.</summary>
    public void Resize(int width, int height)
    {
        if (width == Width && height == Height) return;
        Allocate(width, height);
    }

    /// <summary>Returns the canvas, cleared to transparent unless <paramref name="clear"/> is false.</summary>
    public SKCanvas BeginDraw(bool clear = true)
    {
        var c = Surface.Canvas;
        c.ResetMatrix();
        if (clear) c.Clear(SKColors.Transparent);
        return c;
    }

    public void EndDraw()
    {
        Surface.Canvas.Flush();
        Version++;
    }

    public void MarkDirty() => Version++;

    public void Dispose()
    {
        _surface?.Dispose();
        _surface = null;
        if (_pixels != null) { NativeMemory.AlignedFree(_pixels); _pixels = null; }
    }
}
