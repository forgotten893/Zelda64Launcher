using System.Numerics;
using System.Runtime.InteropServices;

namespace N64.Video;

/// <summary>
/// One vertex as the GPU receives it. Positions stay in object space together with the index of the
/// modelview/projection pair that transformed them, so the renderer can re-render a frame with interpolated
/// matrices (transform-based frame interpolation). Screen-space geometry (rectangles, MODIFYVTX) uses matrix 0,
/// the identity, with positions already in framebuffer pixels and <see cref="Flags"/> bit 0 set.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct GpuVertex
{
    public Vector3 Position;
    public uint Matrix;          // index into DrawFrame.Matrices (pairs), 0 = screen space
    public Vector4 Color;        // shade color (lit / vertex color), alpha = shade alpha or fog factor source
    public Vector2 St;           // texture coordinates in texels (already scaled by gSPTexture)
    public float Fog;            // fog factor 0..1 (computed from depth when G_FOG is on), -1 = not used
    public uint Flags;           // bit 0: screen space (x,y in pixels, z in 0..1 depth)
}

/// <summary>A matrix pair for one batch of vertices: modelview and projection, plus an interpolation key.</summary>
public struct MatrixPair
{
    public Matrix4x4 ModelView;
    public Matrix4x4 Projection;
    /// <summary>Stable identity across frames (0 = unknown, renderer uses heuristics; ulong.MaxValue = never
    /// interpolate).</summary>
    public ulong Key;
    /// <summary>Key of the projection (camera) used, for camera-cut detection.</summary>
    public ulong ProjectionKey;
    /// <summary>Viewport scale and translation in framebuffer pixels (N64 vscale/vtrans / 4).</summary>
    public Vector4 VpScale, VpTrans;
    /// <summary>The projection split into its parts when the game loaded them separately (projection LOAD then
    /// MUL): Projection = View * Perspective. Interpolating the parts keeps camera motion rigid.</summary>
    public Matrix4x4 Perspective, View;
    public bool HasSplit;
    /// <summary>RDRAM address of the first vertex batch drawn with this pair (stable per model/limb across frames;
    /// the generic interpolation match key).</summary>
    public uint VertexAddress;
}

/// <summary>A tile descriptor resolved to a decoded texture for one draw.</summary>
public struct TextureBinding
{
    public int TextureId;     // index into DrawFrame.Textures, -1 = none
    public int Width, Height; // texels in the decoded image
    public float Sl, Tl;      // tile origin (texels)
    public int ClampS, ClampT, MirrorS, MirrorT;
    public int MaskS, MaskT;  // 0 = no mask, else wrap at 1 << mask texels
    public float ShiftScaleS, ShiftScaleT;
    public float ClampMaxS, ClampMaxT; // (sh - sl), (th - tl) in texels
    /// <summary>Non-zero: sample the GPU render target of this N64 framebuffer (address) instead of a decoded
    /// texture; Width/Height are the framebuffer's size and Sl/Tl the negative texel origin of the load.</summary>
    public uint FramebufferAddress;
    public int FramebufferWidth;
}

/// <summary>Render state that ends a batch when it changes.</summary>
public struct DrawState
{
    public ulong Combine;
    public uint OtherModeH, OtherModeL;
    public Vector4 PrimColor, EnvColor, FogColor, BlendColor, FillColor;
    public float PrimLodFrac, PrimDepth;
    public uint GeometryMode;
    public TextureBinding Tex0, Tex1;
    public Vector4 Scissor; // x0,y0,x1,y1 in framebuffer pixels
    public float KeyScaleR, KeyScaleG, KeyScaleB;
    public Vector4 ConvertK; // K4, K5 as floats (x, y)
    public Vector2 Fog;      // fog multiplier / offset (G_MW_FOG), used when G_FOG is on

    public readonly bool SameAs(in DrawState o) =>
        Combine == o.Combine && OtherModeH == o.OtherModeH && OtherModeL == o.OtherModeL &&
        PrimColor == o.PrimColor && EnvColor == o.EnvColor && FogColor == o.FogColor && BlendColor == o.BlendColor &&
        FillColor == o.FillColor && PrimLodFrac == o.PrimLodFrac && PrimDepth == o.PrimDepth &&
        GeometryMode == o.GeometryMode && Tex0.TextureId == o.Tex0.TextureId && Tex1.TextureId == o.Tex1.TextureId &&
        Tex0.Sl == o.Tex0.Sl && Tex0.Tl == o.Tex0.Tl && Tex1.Sl == o.Tex1.Sl && Tex1.Tl == o.Tex1.Tl &&
        Tex0.ShiftScaleS == o.Tex0.ShiftScaleS && Tex0.ShiftScaleT == o.Tex0.ShiftScaleT &&
        Tex0.FramebufferAddress == o.Tex0.FramebufferAddress && Tex1.FramebufferAddress == o.Tex1.FramebufferAddress &&
        Scissor == o.Scissor && ConvertK == o.ConvertK && Fog == o.Fog;
}

public enum DrawKind { Triangles, FillRect, ClearDepth, CopyFramebuffer }

/// <summary>A contiguous run of triangles sharing one state, or a special operation.</summary>
public struct DrawCall
{
    public DrawKind Kind;
    public int FirstVertex, VertexCount;
    public int StateIndex;
    public int Target;        // index into DrawFrame.Targets
    public bool DepthTest, DepthWrite, Decal;
    public int CullMode;      // 0 none, 1 front, 2 back (N64 meaning, in screen space)
    /// <summary>Interpolation group of this draw (from the matrix pair); used for HUD/scroll handling.</summary>
    public ulong GroupKey;
}

/// <summary>A color image (render target) the display list drew into.</summary>
public struct TargetInfo
{
    public uint Address;
    public int Width, Height;
    public int Format, Size; // N64 image format/size of SetColorImage
    public uint DepthAddress;
}

/// <summary>Decoded RGBA8 texture.</summary>
public sealed class DecodedTexture
{
    public required ulong Hash;
    public required int Width, Height;
    public required byte[] Rgba;
    /// <summary>RDRAM address the texture was loaded from (diagnostics).</summary>
    public uint Source { get; init; }
}

/// <summary>Everything one graphics task drew: the renderer turns it into pixels, possibly several times with
/// interpolated matrices.</summary>
public sealed class DrawFrame
{
    public readonly List<GpuVertex> Vertices = new(65536);
    public readonly List<MatrixPair> Matrices = new(1024);
    public readonly List<DrawState> States = new(1024);
    public readonly List<DrawCall> Calls = new(2048);
    public readonly List<TargetInfo> Targets = new(8);
    public readonly List<DecodedTexture> Textures = new(256);
    public long Field;
    public long TaskNumber;

    /// <summary>Text dump for debugging (targets, calls, modes, first vertices).</summary>
    public string Dump(int maxCalls = 400)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"task {TaskNumber} field {Field}: {Vertices.Count} verts, {Calls.Count} calls, {Matrices.Count} matrices, {Textures.Count} textures");
        for (int i = 0; i < Targets.Count; i++)
            sb.AppendLine($"  target {i}: {Targets[i].Address:X6} {Targets[i].Width}x{Targets[i].Height} fmt {Targets[i].Format}/{Targets[i].Size} z {Targets[i].DepthAddress:X6}");
        for (int i = 0; i < Matrices.Count; i++)
        {
            var m = Matrices[i];
            sb.AppendLine($"  m{i}: vp scale {m.VpScale} trans {m.VpTrans} vtx {m.VertexAddress:X6}");
            sb.AppendLine($"     mv {m.ModelView}");
            sb.AppendLine($"     pr {m.Projection}");
        }
        int n = 0;
        foreach (var c in Calls)
        {
            if (n++ >= maxCalls) { sb.AppendLine("  ..."); break; }
            var s = States[c.StateIndex];
            sb.Append($"  {c.Kind} t{c.Target} v{c.FirstVertex}+{c.VertexCount} cyc {(s.OtherModeH >> 20) & 3} comb {s.Combine:X14} L {s.OtherModeL:X8} H {s.OtherModeH:X8} z {(c.DepthTest ? "T" : "-")}{(c.DepthWrite ? "W" : "-")} tex {s.Tex0.TextureId}/{s.Tex1.TextureId}{(s.Tex0.TextureId >= 0 && s.Tex0.TextureId < Textures.Count ? $" @{Textures[s.Tex0.TextureId].Source:X6}" : "")}{(s.Tex0.FramebufferAddress != 0 ? $" fb {s.Tex0.FramebufferAddress:X6}" : "")}{(s.Tex1.FramebufferAddress != 0 ? $" fb1 {s.Tex1.FramebufferAddress:X6}" : "")} a0 ({s.Tex0.Sl},{s.Tex0.Tl}) a1 ({s.Tex1.Sl},{s.Tex1.Tl}) env {s.EnvColor} prim {s.PrimColor} sc {s.Scissor}");
            if (c.VertexCount > 0)
            {
                var v = Vertices[c.FirstVertex];
                sb.Append($" v0 ({v.Position.X:F1},{v.Position.Y:F1},{v.Position.Z:F2}) m{v.Matrix} f{v.Flags} st ({v.St.X:F1},{v.St.Y:F1}) col {v.Color}");
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public void CopyFrom(DrawFrame o)
    {
        Clear();
        Vertices.AddRange(o.Vertices); Matrices.AddRange(o.Matrices); States.AddRange(o.States);
        Calls.AddRange(o.Calls); Targets.AddRange(o.Targets); Textures.AddRange(o.Textures);
        Field = o.Field; TaskNumber = o.TaskNumber;
    }

    public void Clear()
    {
        Vertices.Clear(); Matrices.Clear(); States.Clear(); Calls.Clear(); Targets.Clear(); Textures.Clear();
    }
}
