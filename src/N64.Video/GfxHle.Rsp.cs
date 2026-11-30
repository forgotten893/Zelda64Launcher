using System.Numerics;

namespace N64.Video;

/// <summary>Geometry side of F3DEX2: display list flow, matrices, vertices, lighting, triangles.</summary>
public sealed partial class GfxHle
{
    // Geometry mode bits (F3DEX2).
    public const uint GZBuffer = 0x1, GShade = 0x4, GCullFront = 0x200, GCullBack = 0x400, GFog = 0x10000,
        GLighting = 0x20000, GTexGen = 0x40000, GTexGenLinear = 0x80000, GShadingSmooth = 0x200000;

    private struct RspVertex
    {
        public Vector3 Obj;
        public Vector4 Clip;
        public Vector4 Color;
        public Vector2 St;
        public uint Matrix;
        public bool Screen;     // position already in framebuffer pixels (MODIFYVTX)
        public Vector3 ScreenPos;
        public int ClipFlags;
    }

    private readonly uint[] _segments = new uint[16];
    private readonly Matrix4x4[] _mvStack = new Matrix4x4[32];
    private int _mvDepth;
    private Matrix4x4 _mv = Matrix4x4.Identity, _proj = Matrix4x4.Identity, _mvp = Matrix4x4.Identity;
    private Matrix4x4 _persp = Matrix4x4.Identity, _view = Matrix4x4.Identity;
    private bool _projSplit;
    private int _projMuls;
    private bool _matricesDirty = true;
    private uint _currentPair;
    private ulong _mvKey, _projKey;
    private readonly RspVertex[] _vtx = new RspVertex[64];
    private uint _geometryMode;
    private Vector4 _vpScale = new(160, 120, 511, 0), _vpTrans = new(160, 120, 511, 0);
    private float _texScaleS = 1, _texScaleT = 1;
    private int _texTile, _texLevel;
    private bool _texOn;
    private int _numLights;
    private readonly Vector3[] _lightDir = new Vector3[8];
    private readonly Vector3[] _lightCol = new Vector3[8];
    private readonly Vector3[] _lookAt = new Vector3[2];
    private float _fogMul, _fogOff;
    private uint _rdpHalf1, _rdpHalf2;

    private bool _s2dex;
    /// <summary>S2DEX object commands seen and not drawn, by opcode (diagnostics; never reset).</summary>
    public readonly long[] SkippedObjCommands = new long[9];

    private uint Seg(uint a) => (_segments[(a >> 24) & 0xF] + (a & 0x00FFFFFF)) & 0x7FFFFF;

    private void ResetTaskState()
    {
        Array.Clear(_segments);
        _mvDepth = 0;
        _mv = _proj = _mvp = Matrix4x4.Identity;
        _matricesDirty = true;
        _geometryMode = 0;
        _numLights = 0;
        _texOn = false;
        _s2dex = false;
        ResetRdpTaskState();
    }

    private void RunDisplayList(uint start)
    {
        TaskNumber++;
        Frame.Clear();
        Frame.TaskNumber = TaskNumber;
        Frame.Field = _m.Fields;
        // Matrix 0 is the identity pair used for screen-space geometry.
        Frame.Matrices.Add(new MatrixPair { ModelView = Matrix4x4.Identity, Projection = Matrix4x4.Identity, Key = ulong.MaxValue });
        ResetTaskState();
        BgSources.Clear();

        Span<uint> stack = stackalloc uint[32];
        int sp = 0;
        uint pc = start & 0x7FFFFF;
        int guard = 0;
        while (guard++ < 2_000_000)
        {
            uint w0 = BigEndian(_ram, pc), w1 = BigEndian(_ram, pc + 4);
            pc = (pc + 8) & 0x7FFFFF;
            byte op = (byte)(w0 >> 24);
            if (_s2dex && op is >= 0x01 and <= 0x08) { SkippedObjCommands[op]++; continue; } // S2DEX object commands: sprites are not drawn yet
            switch (op)
            {
                case 0x00: break; // G_NOOP
                case 0x01: Vtx(w0, w1); break;
                case 0x02: ModifyVtx(w0, w1); break;
                case 0x03: // G_CULLDL
                    if (CullDl((int)((w0 & 0xFFF) >> 1), (int)((w1 & 0xFFF) >> 1)))
                    {
                        if (sp == 0) goto done;
                        pc = stack[--sp];
                    }
                    break;
                case 0x04: // G_BRANCH_Z
                {
                    int v = (int)((w0 & 0xFFF) >> 1);
                    ref var vx = ref _vtx[v & 63];
                    float zs = vx.Clip.W != 0 ? (vx.Clip.Z / vx.Clip.W * _vpScale.Z + _vpTrans.Z) * 32 : 0;
                    if (zs <= (int)w1) pc = Seg(_rdpHalf1);
                    break;
                }
                case 0x05: Tri((int)((w0 >> 16) & 0xFF) / 2, (int)((w0 >> 8) & 0xFF) / 2, (int)(w0 & 0xFF) / 2); break;
                case 0x06:
                    Tri((int)((w0 >> 16) & 0xFF) / 2, (int)((w0 >> 8) & 0xFF) / 2, (int)(w0 & 0xFF) / 2);
                    Tri((int)((w1 >> 16) & 0xFF) / 2, (int)((w1 >> 8) & 0xFF) / 2, (int)(w1 & 0xFF) / 2);
                    break;
                case 0x07: // G_QUAD
                    Tri((int)((w0 >> 16) & 0xFF) / 2, (int)((w0 >> 8) & 0xFF) / 2, (int)(w0 & 0xFF) / 2);
                    Tri((int)((w1 >> 16) & 0xFF) / 2, (int)((w1 >> 8) & 0xFF) / 2, (int)(w1 & 0xFF) / 2);
                    break;
                case 0xD7: // G_TEXTURE
                    _texScaleS = (w1 >> 16) / 65536f;
                    _texScaleT = (w1 & 0xFFFF) / 65536f;
                    if ((w1 >> 16) == 0xFFFF) _texScaleS = 1;
                    if ((w1 & 0xFFFF) == 0xFFFF) _texScaleT = 1;
                    _texLevel = (int)((w0 >> 11) & 7);
                    _texTile = (int)((w0 >> 8) & 7);
                    _texOn = ((w0 >> 1) & 0x7F) != 0;
                    break;
                case 0xD8: // G_POPMTX
                {
                    int n = (int)(w1 / 64);
                    while (n-- > 0 && _mvDepth > 0) _mv = _mvStack[--_mvDepth];
                    _matricesDirty = true;
                    break;
                }
                case 0xD9: _geometryMode = (_geometryMode & (w0 | 0xFF000000)) | w1; break;
                case 0xDA: Mtx(w0, w1); break;
                case 0xDB: MoveWord(w0, w1); break;
                case 0xDC: MoveMem(w0, w1); break;
                case 0xDD: // G_LOAD_UCODE: data section address was sent in RDPHALF_1
                {
                    string name = IdentifyMicrocode(w1 & 0x7FFFFF, _rdpHalf1 & 0x7FFFFF, (w0 & 0xFFFF) + 1);
                    _s2dex = name.Contains("S2DEX", StringComparison.OrdinalIgnoreCase);
                    break;
                }
                case 0x09: BgRect(Seg(w1), copy: false); break; // S2DEX2 G_BG_1CYC
                case 0x0A: BgRect(Seg(w1), copy: true); break;  // S2DEX2 G_BG_COPY
                case 0x0B: break;                                 // S2DEX2 G_OBJ_RENDERMODE
                case 0xDE: // G_DL
                    if (((w0 >> 16) & 1) == 0 && sp < stack.Length) stack[sp++] = pc;
                    pc = Seg(w1);
                    break;
                case 0xDF: // G_ENDDL
                    if (sp == 0) goto done;
                    pc = stack[--sp];
                    break;
                case 0xE0: break;
                case 0xE1: _rdpHalf1 = w1; break;
                case 0xF1: _rdpHalf2 = w1; break;
                case 0xE4: case 0xE5: // texture rectangle: the next two commands carry s/t and the slopes
                {
                    uint w2 = BigEndian(_ram, pc + 4);
                    uint w3 = BigEndian(_ram, pc + 12);
                    pc = (pc + 16) & 0x7FFFFF;
                    TexRect(w0, w1, w2, w3, flip: op == 0xE5);
                    break;
                }
                default:
                    if (op >= 0xE2) RdpCommand(w0, w1, null);
                    break;
            }
        }
    done:
        FlushBatch();
        FrameRecorded?.Invoke(Frame);
    }

    private static Matrix4x4 ReadMatrix(byte[] ram, uint a)
    {
        Span<float> m = stackalloc float[16];
        for (int i = 0; i < 16; i++)
        {
            int hi = (short)(ram[(a + i * 2) & 0x7FFFFF] << 8 | ram[(a + i * 2 + 1) & 0x7FFFFF]);
            int lo = ram[(a + 32 + i * 2) & 0x7FFFFF] << 8 | ram[(a + 32 + i * 2 + 1) & 0x7FFFFF];
            m[i] = ((hi << 16) | lo) / 65536f;
        }
        return new Matrix4x4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
    }

    private void Mtx(uint w0, uint w1)
    {
        uint p = (w0 & 0xFF) ^ 1; // F3DEX2 stores the push flag inverted
        uint addr = Seg(w1);
        var m = ReadMatrix(_ram, addr);
        bool push = (p & 1) != 0, load = (p & 2) != 0, proj = (p & 4) != 0;
        ulong key = MatrixKey?.Invoke(addr, proj) ?? 0;
        if (proj)
        {
            if (load) { _persp = m; _view = Matrix4x4.Identity; _projSplit = true; _projMuls = 0; }
            else if (_projSplit && _projMuls++ == 0) _view = m;   // first MUL after the load: the camera (look-at)
            else _projSplit = false;                               // anything more complex: no split
            _proj = load ? m : m * _proj;
            _projKey = key != 0 ? key : addr;
        }
        else
        {
            if (push && _mvDepth < _mvStack.Length) _mvStack[_mvDepth++] = _mv;
            _mv = load ? m : m * _mv;
            _mvKey = key;
        }
        _matricesDirty = true;
    }

    private void MoveWord(uint w0, uint w1)
    {
        uint index = (w0 >> 16) & 0xFF;
        uint offset = w0 & 0xFFFF;
        switch (index)
        {
            case 0x02: _numLights = Math.Clamp((int)(w1 / 24), 0, 7); break; // G_MW_NUMLIGHT
            case 0x06: _segments[(offset >> 2) & 0xF] = w1 & 0x00FFFFFF; break; // G_MW_SEGMENT
            case 0x08: _fogMul = (short)(w1 >> 16); _fogOff = (short)(w1 & 0xFFFF); break; // G_MW_FOG
            case 0x0A: // G_MW_LIGHTCOL
            {
                int n = (int)(offset / 24);
                if ((offset % 24) == 0 && n < 8)
                    _lightCol[n] = new Vector3((w1 >> 24) / 255f, ((w1 >> 16) & 0xFF) / 255f, ((w1 >> 8) & 0xFF) / 255f);
                break;
            }
        }
    }

    private void MoveMem(uint w0, uint w1)
    {
        uint index = w0 & 0xFF;
        uint offset = ((w0 >> 8) & 0xFF) * 8;
        uint addr = Seg(w1);
        switch (index)
        {
            case 0x08: // G_MV_VIEWPORT
            {
                short S(int i) => (short)(_ram[(addr + i * 2) & 0x7FFFFF] << 8 | _ram[(addr + i * 2 + 1) & 0x7FFFFF]);
                // x/y are in quarter pixels; z is plain screen-Z units (0..0x3FF).
                _vpScale = new Vector4(S(0) / 4f, S(1) / 4f, S(2), 0);
                _vpTrans = new Vector4(S(4) / 4f, S(5) / 4f, S(6), 0);
                _matricesDirty = true;
                break;
            }
            case 0x0A: // G_MV_LIGHT
            {
                int slot = (int)(offset / 24) - 2;
                var col = new Vector3(_ram[addr] / 255f, _ram[(addr + 1) & 0x7FFFFF] / 255f, _ram[(addr + 2) & 0x7FFFFF] / 255f);
                var dir = new Vector3((sbyte)_ram[(addr + 8) & 0x7FFFFF], (sbyte)_ram[(addr + 9) & 0x7FFFFF], (sbyte)_ram[(addr + 10) & 0x7FFFFF]);
                if (slot >= 0 && slot < 8) { _lightCol[slot] = col; _lightDir[slot] = dir.LengthSquared() > 0 ? Vector3.Normalize(dir) : Vector3.Zero; }
                else if (slot is -2 or -1) _lookAt[slot + 2] = dir.LengthSquared() > 0 ? Vector3.Normalize(dir) : Vector3.Zero;
                break;
            }
        }
    }

    private uint CurrentPair()
    {
        if (_matricesDirty)
        {
            _mvp = _mv * _proj;
            Frame.Matrices.Add(new MatrixPair
            {
                ModelView = _mv, Projection = _proj, Key = _mvKey, ProjectionKey = _projKey,
                Perspective = _persp, View = _view, HasSplit = _projSplit && _projMuls == 1,
                VpScale = _vpScale, VpTrans = _vpTrans,
            });
            _currentPair = (uint)(Frame.Matrices.Count - 1);
            _matricesDirty = false;
        }
        return _currentPair;
    }

    private void Vtx(uint w0, uint w1)
    {
        int n = (int)((w0 >> 12) & 0xFF);
        int end = (int)((w0 >> 1) & 0x7F);
        int v0 = end - n;
        uint addr = Seg(w1);
        uint pair = CurrentPair();
        if (Frame.Matrices[(int)pair].VertexAddress == 0)
        {
            var mp = Frame.Matrices[(int)pair];
            mp.VertexAddress = addr;
            Frame.Matrices[(int)pair] = mp;
        }
        bool lighting = (_geometryMode & GLighting) != 0;
        bool texgen = (_geometryMode & GTexGen) != 0;
        Vector3[] objLight = new Vector3[_numLights];
        Vector3 lookX = default, lookY = default;
        if (lighting || texgen)
        {
            var mvt = Matrix4x4.Transpose(_mv);
            for (int i = 0; i < _numLights; i++)
            {
                var d = Vector3.TransformNormal(_lightDir[i], mvt);
                objLight[i] = d.LengthSquared() > 0 ? Vector3.Normalize(d) : Vector3.Zero;
            }
            if (texgen)
            {
                lookX = Vector3.TransformNormal(_lookAt[0], mvt);
                lookY = Vector3.TransformNormal(_lookAt[1], mvt);
                if (lookX.LengthSquared() > 0) lookX = Vector3.Normalize(lookX);
                if (lookY.LengthSquared() > 0) lookY = Vector3.Normalize(lookY);
            }
        }
        for (int i = 0; i < n; i++)
        {
            int idx = v0 + i;
            if ((uint)idx >= _vtx.Length) break;
            uint a = (addr + (uint)(i * 16)) & 0x7FFFFF;
            short x = (short)(_ram[a] << 8 | _ram[a + 1]), y = (short)(_ram[a + 2] << 8 | _ram[a + 3]), z = (short)(_ram[a + 4] << 8 | _ram[a + 5]);
            short s = (short)(_ram[a + 8] << 8 | _ram[a + 9]), t = (short)(_ram[a + 10] << 8 | _ram[a + 11]);
            byte c0 = _ram[a + 12], c1 = _ram[a + 13], c2 = _ram[a + 14], c3 = _ram[a + 15];
            ref var v = ref _vtx[idx];
            v.Obj = new Vector3(x, y, z);
            v.Clip = Vector4.Transform(new Vector4(x, y, z, 1), _mvp);
            v.Matrix = pair;
            v.Screen = false;
            v.ClipFlags = ClipCode(v.Clip);
            if (lighting)
            {
                var nrm = new Vector3((sbyte)c0, (sbyte)c1, (sbyte)c2);
                if (nrm.LengthSquared() > 0) nrm = Vector3.Normalize(nrm);
                Vector3 col = _lightCol[_numLights];
                for (int l = 0; l < _numLights; l++)
                {
                    float d = Vector3.Dot(nrm, objLight[l]);
                    if (d > 0) col += _lightCol[l] * d;
                }
                v.Color = new Vector4(Vector3.Min(col, Vector3.One), c3 / 255f);
                if (texgen)
                {
                    float dx = Vector3.Dot(nrm, lookX), dy = Vector3.Dot(nrm, lookY);
                    if ((_geometryMode & GTexGenLinear) != 0)
                    {
                        dx = MathF.Acos(Math.Clamp(-dx, -1, 1)) / MathF.PI * 2 - 1;
                        dy = MathF.Acos(Math.Clamp(-dy, -1, 1)) / MathF.PI * 2 - 1;
                    }
                    s = (short)Math.Clamp(dx * 0x7FFF, short.MinValue, short.MaxValue);
                    t = (short)Math.Clamp(dy * 0x7FFF, short.MinValue, short.MaxValue);
                    v.St = new Vector2((s + 0x8000) * _texScaleS / 32f, (t + 0x8000) * _texScaleT / 32f);
                }
                else v.St = new Vector2(s * _texScaleS / 32f, t * _texScaleT / 32f);
            }
            else
            {
                v.Color = new Vector4(c0 / 255f, c1 / 255f, c2 / 255f, c3 / 255f);
                v.St = new Vector2(s * _texScaleS / 32f, t * _texScaleT / 32f);
            }
        }
    }

    /// <summary>Widescreen: how far past the 4:3 edges (as a multiple of the half width) geometry is still visible,
    /// so triangles and culled display lists there are kept.</summary>
    public float WideClipX { get; set; } = 1;

    /// <summary>Extra room around the view when deciding what is off screen (display-list culling): in-between
    /// frames look slightly to where the camera was, and geometry culled against the real camera would leave holes
    /// at the screen edges there.</summary>
    public float CullMargin { get; set; } = 1;

    private int ClipCode(Vector4 c)
    {
        int f = 0;
        float wx = c.W * WideClipX * CullMargin, wy = c.W * CullMargin;
        if (c.X < -wx) f |= 1;
        if (c.X > wx) f |= 2;
        if (c.Y < -wy) f |= 4;
        if (c.Y > wy) f |= 8;
        if (c.Z > c.W) f |= 16;
        if (c.W <= 0) f |= 32;
        return f;
    }

    private void ModifyVtx(uint w0, uint w1)
    {
        int where = (int)((w0 >> 16) & 0xFF);
        int idx = (int)((w0 & 0xFFFF) >> 1) & 63;
        ref var v = ref _vtx[idx];
        switch (where)
        {
            case 0x10: v.Color = new Vector4((w1 >> 24) / 255f, ((w1 >> 16) & 0xFF) / 255f, ((w1 >> 8) & 0xFF) / 255f, (w1 & 0xFF) / 255f); break;
            case 0x14: v.St = new Vector2((short)(w1 >> 16) / 32f, (short)(w1 & 0xFFFF) / 32f); break;
            case 0x18:
                v.Screen = true;
                v.ScreenPos = new Vector3((short)(w1 >> 16) / 4f, (short)(w1 & 0xFFFF) / 4f, v.Clip.W != 0 ? (v.Clip.Z / v.Clip.W * _vpScale.Z + _vpTrans.Z) / 1023f : 0);
                break;
            case 0x1C:
                v.ScreenPos.Z = (w1 >> 16) / 32767f;
                break;
        }
    }

    private bool CullDl(int first, int last)
    {
        int and = 0x3F;
        for (int i = first; i <= last && i < _vtx.Length; i++) and &= _vtx[i].ClipFlags;
        return (and & 0x1F) != 0;
    }

    private void Tri(int a, int b, int c)
    {
        if ((uint)a >= 64 || (uint)b >= 64 || (uint)c >= 64) return;
        ref var va = ref _vtx[a]; ref var vb = ref _vtx[b]; ref var vc = ref _vtx[c];
        uint cull = _geometryMode & (GCullFront | GCullBack);
        if (cull != 0 && va.Clip.W > 0 && vb.Clip.W > 0 && vc.Clip.W > 0)
        {
            // Winding in normalized device coordinates (y up): counter-clockwise faces the viewer.
            float ax = va.Clip.X / va.Clip.W, ay = va.Clip.Y / va.Clip.W;
            float bx = vb.Clip.X / vb.Clip.W, by = vb.Clip.Y / vb.Clip.W;
            float cx = vc.Clip.X / vc.Clip.W, cy = vc.Clip.Y / vc.Clip.W;
            float area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
            if (cull == (GCullFront | GCullBack)) return;
            if ((cull & GCullBack) != 0 && area < 0) return;
            if ((cull & GCullFront) != 0 && area > 0) return;
        }
        // Triangles entirely outside one clip plane are dropped early (the GPU would clip them anyway).
        if ((va.ClipFlags & vb.ClipFlags & vc.ClipFlags & 0x1F) != 0) return;
        BeginTriangles();
        bool flat = (_geometryMode & GShadingSmooth) == 0;
        Vector4 flatColor = va.Color;
        Emit(ref va, flat ? flatColor : va.Color);
        Emit(ref vb, flat ? flatColor : vb.Color);
        Emit(ref vc, flat ? flatColor : vc.Color);
    }

    private void Emit(ref RspVertex v, Vector4 color)
    {
        var g = new GpuVertex { Color = color, St = v.St, Fog = -1 };
        if (v.Screen) { g.Position = v.ScreenPos; g.Matrix = 0; g.Flags = 1; }
        else { g.Position = v.Obj; g.Matrix = v.Matrix; g.Flags = 0; }
        Frame.Vertices.Add(g);
        _batchVertices++;
    }
}
