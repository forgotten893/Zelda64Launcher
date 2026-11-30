using System.Numerics;

namespace N64.Video;

/// <summary>RDP side: images, tiles, texture loads, colors, modes, rectangles, and batching into draw calls.</summary>
public sealed partial class GfxHle
{
    public readonly Tmem Tmem = new();
    private readonly Tile[] _tiles = new Tile[8];
    private uint _timgAddr; private int _timgFmt, _timgSize, _timgWidth;
    private uint _cimgAddr; private int _cimgFmt, _cimgSize, _cimgWidth;
    private uint _zimgAddr;
    private DrawState _state;
    private int _target = -1;

    // Batch being built.
    private int _batchStart, _batchVertices;
    private bool _batchOpen;

    /// <summary>Decoded textures reused across frames (key: TMEM content hash).</summary>
    private readonly Dictionary<ulong, DecodedTexture> _textureCache = [];
    private readonly Dictionary<ulong, int> _frameTextureIds = [];

    /// <summary>Colour images ever drawn into, keyed by (address, width): the same memory can hold images of
    /// different widths (OoT draws Link for the equipment screen into the main framebuffer's memory as a 64-wide
    /// image). Value: pixel size and the rows drawn. Texture loads from them are framebuffer reads.</summary>
    private readonly Dictionary<(uint Address, int Width), (int Size, int Height)> _framebuffers = [];
    /// <summary>Source addresses of S2DEX background draws this frame (diagnostics).</summary>
    public readonly List<uint> BgSources = [];
    public IReadOnlyDictionary<(uint Address, int Width), (int Size, int Height)> KnownFramebuffers => _framebuffers;

    private void RegisterFramebuffer()
    {
        int h = Math.Clamp((int)MathF.Ceiling(_state.Scissor.W), 1, 240);
        if (_framebuffers.TryGetValue((_cimgAddr, _cimgWidth), out var old)) h = Math.Max(h, old.Height);
        _framebuffers[(_cimgAddr, _cimgWidth)] = (_cimgSize, h);
    }

    /// <summary>What the last load into each TMEM address read: its RDRAM source, and when that lies in a
    /// framebuffer, which one and the framebuffer texel that TMEM column 0 / row 0 holds. Keyed by TMEM address
    /// because games load through one tile (G_TX_LOADTILE) and draw with another that shares the address.</summary>
    private readonly Dictionary<int, (uint Source, uint Fb, int FbWidth, int FbHeight, int X, int Y)> _tmemLoads = [];

    private void MarkLoad(in Tile tile, int loadS, int loadT)
    {
        uint fb = 0; int fbw = 0, fbh = 0, x = 0, y = 0;
        foreach (var ((addr, w), (siz, height)) in _framebuffers)
        {
            // Only an image of the same width is the one being read (the load walks rows of that width).
            if (w != _timgWidth) continue;
            int bpp = siz == 3 ? 4 : 2;
            uint end = addr + (uint)(w * height * bpp);
            if (_timgAddr < addr || _timgAddr >= end) continue;
            int idx = (int)(_timgAddr - addr) / bpp;
            fb = addr; fbw = w; fbh = height;
            x = idx % w + loadS; y = idx / w + loadT;
            break;
        }
        _tmemLoads[tile.TmemAddr] = (_timgAddr, fb, fbw, fbh, x, y);
    }

    public int CycleType => (int)((_state.OtherModeH >> 20) & 3);

    private void ResetRdpTaskState()
    {
        _target = -1;
        _batchOpen = false;
        _frameTextureIds.Clear();
        if (_textureCache.Count > 4096) _textureCache.Clear();
    }

    private static Vector4 Rgba(uint c) => new((c >> 24) / 255f, ((c >> 16) & 0xFF) / 255f, ((c >> 8) & 0xFF) / 255f, (c & 0xFF) / 255f);

    private void RdpCommand(uint w0, uint w1, Func<(uint, uint)>? next)
    {
        switch (w0 >> 24)
        {
            case 0xE2: // G_SETOTHERMODE_L
            {
                int len = (int)(w0 & 0xFF) + 1;
                int sft = 32 - (int)((w0 >> 8) & 0xFF) - len;
                uint mask = (uint)(((1UL << len) - 1) << sft);
                _state.OtherModeL = (_state.OtherModeL & ~mask) | (w1 & mask);
                break;
            }
            case 0xE3: // G_SETOTHERMODE_H
            {
                int len = (int)(w0 & 0xFF) + 1;
                int sft = 32 - (int)((w0 >> 8) & 0xFF) - len;
                uint mask = (uint)(((1UL << len) - 1) << sft);
                _state.OtherModeH = (_state.OtherModeH & ~mask) | (w1 & mask);
                break;
            }
            case 0xE4: case 0xE5:
                if (next != null) { var (a, _) = next(); var (b, _) = next(); TexRect(w0, w1, a, b, (w0 >> 24) == 0xE5); }
                break;
            case 0xE6: case 0xE7: case 0xE8: case 0xE9: break; // syncs
            case 0xEA: break; // key GB
            case 0xEB: break; // key R
            case 0xEC: // G_SETCONVERT: K4, K5 are what the combiner can read
                _state.ConvertK = new Vector4((int)((w1 >> 9) & 0x1FF) / 255f, (int)(w1 & 0x1FF) / 255f, 0, 0);
                break;
            case 0xED: // G_SETSCISSOR
                _state.Scissor = new Vector4(((w0 >> 12) & 0xFFF) / 4f, (w0 & 0xFFF) / 4f, ((w1 >> 12) & 0xFFF) / 4f, (w1 & 0xFFF) / 4f);
                if (_target >= 0) GrowTarget(_target, (int)_state.Scissor.W);
                break;
            case 0xEE: _state.PrimDepth = ((w1 >> 16) & 0x7FFF) / 32767f; break; // G_SETPRIMDEPTH: 15-bit z (0xFFFF = max)
            case 0xEF: _state.OtherModeH = w0 & 0x00FFFFFF; _state.OtherModeL = w1; break; // G_RDPSETOTHERMODE
            case 0xF0: // G_LOADTLUT
            {
                int t = (int)((w1 >> 24) & 7);
                int sl = (int)((w0 >> 12) & 0xFFF) >> 2, sh = (int)((w1 >> 12) & 0xFFF) >> 2;
                Tmem.LoadTlut(_ram, _timgAddr, _tiles[t], sl, sh);
                break;
            }
            case 0xF2: // G_SETTILESIZE
            {
                ref var tile = ref _tiles[(w1 >> 24) & 7];
                tile.Sl = (int)((w0 >> 12) & 0xFFF); tile.Tl = (int)(w0 & 0xFFF);
                tile.Sh = (int)((w1 >> 12) & 0xFFF); tile.Th = (int)(w1 & 0xFFF);
                break;
            }
            case 0xF3: // G_LOADBLOCK
            {
                int t = (int)((w1 >> 24) & 7);
                int sl = (int)((w0 >> 12) & 0xFFF), tl = (int)(w0 & 0xFFF);
                int sh = (int)((w1 >> 12) & 0xFFF), dxt = (int)(w1 & 0xFFF);
                Tmem.LoadBlock(_ram, _timgAddr, _timgWidth, _timgSize, _tiles[t], sl, tl, sh, dxt);
                ref var tile = ref _tiles[t];
                MarkLoad(tile, sl, tl);
                tile.Sl = sl << 2; tile.Tl = tl << 2; tile.Sh = sh << 2; tile.Th = tl << 2;
                break;
            }
            case 0xF4: // G_LOADTILE
            {
                int t = (int)((w1 >> 24) & 7);
                int sl = (int)((w0 >> 12) & 0xFFF), tl = (int)(w0 & 0xFFF);
                int sh = (int)((w1 >> 12) & 0xFFF), th = (int)(w1 & 0xFFF);
                Tmem.LoadTile(_ram, _timgAddr, _timgWidth, _timgSize, _tiles[t], sl >> 2, tl >> 2, sh >> 2, th >> 2);
                ref var tile = ref _tiles[t];
                MarkLoad(tile, sl >> 2, tl >> 2);
                tile.Sl = sl; tile.Tl = tl; tile.Sh = sh; tile.Th = th;
                break;
            }
            case 0xF5: // G_SETTILE
            {
                ref var tile = ref _tiles[(w1 >> 24) & 7];
                tile.Format = (int)((w0 >> 21) & 7); tile.Size = (int)((w0 >> 19) & 3);
                tile.Line = (int)((w0 >> 9) & 0x1FF); tile.TmemAddr = (int)(w0 & 0x1FF);
                tile.Palette = (int)((w1 >> 20) & 0xF);
                tile.Cmt = (int)((w1 >> 18) & 3); tile.MaskT = (int)((w1 >> 14) & 0xF); tile.ShiftT = (int)((w1 >> 10) & 0xF);
                tile.Cms = (int)((w1 >> 8) & 3); tile.MaskS = (int)((w1 >> 4) & 0xF); tile.ShiftS = (int)(w1 & 0xF);
                break;
            }
            case 0xF6: FillRect(w0, w1); break;
            case 0xF7: _state.FillColor = Rgba(w1); _fillColorRaw = w1; break;
            case 0xF8: _state.FogColor = Rgba(w1); break;
            case 0xF9: _state.BlendColor = Rgba(w1); break;
            case 0xFA: _state.PrimColor = Rgba(w1); _state.PrimLodFrac = (w0 & 0xFF) / 255f; break;
            case 0xFB: _state.EnvColor = Rgba(w1); break;
            case 0xFC: _state.Combine = ((ulong)(w0 & 0x00FFFFFF) << 32) | w1; break;
            case 0xFD: // G_SETTIMG
                _timgFmt = (int)((w0 >> 21) & 7); _timgSize = (int)((w0 >> 19) & 3);
                _timgWidth = (int)(w0 & 0xFFF) + 1; _timgAddr = Seg(w1);
                break;
            case 0xFE: _zimgAddr = Seg(w1); break; // G_SETZIMG
            case 0xFF: // G_SETCIMG
                _cimgFmt = (int)((w0 >> 21) & 7); _cimgSize = (int)((w0 >> 19) & 3);
                _cimgWidth = (int)(w0 & 0xFFF) + 1; _cimgAddr = Seg(w1);
                SelectTarget();
                break;
        }
    }

    private uint _fillColorRaw;

    private void SelectTarget()
    {
        FlushBatch();
        for (int i = 0; i < Frame.Targets.Count; i++)
            if (Frame.Targets[i].Address == _cimgAddr && Frame.Targets[i].Width == _cimgWidth) { _target = i; return; }
        Frame.Targets.Add(new TargetInfo
        {
            Address = _cimgAddr, Width = _cimgWidth, Height = _cimgWidth * 3 / 4, Format = _cimgFmt, Size = _cimgSize,
            DepthAddress = _zimgAddr,
        });
        _target = Frame.Targets.Count - 1;
    }

    private void GrowTarget(int index, int bottom)
    {
        var t = Frame.Targets[index];
        if (bottom > t.Height && bottom <= 1024) { t.Height = bottom; Frame.Targets[index] = t; }
    }

    // ------------------------------------------------------------------ batching
    private void BeginTriangles()
    {
        if (_target < 0) SelectTargetDefault();
        // Anything drawn as colour makes this image a framebuffer, even the z-buffer's memory (MM saves its
        // pause background there); later texture/background reads from it then sample the GPU copy.
        RegisterFramebuffer();
        BindTextures();
        _state.GeometryMode = _geometryMode;
        _state.Fog = new Vector2(_fogMul, _fogOff);
        if (_batchOpen)
        {
            var last = Frame.Calls[^1];
            if (last.Kind == DrawKind.Triangles && last.Target == _target && Frame.States[last.StateIndex].SameAs(_state)) return;
            FlushBatch();
        }
        Frame.States.Add(_state);
        uint ml = _state.OtherModeL;
        bool zbuf = (_geometryMode & GZBuffer) != 0;
        Frame.Calls.Add(new DrawCall
        {
            Kind = DrawKind.Triangles, FirstVertex = Frame.Vertices.Count, StateIndex = Frame.States.Count - 1,
            Target = _target, DepthTest = zbuf && (ml & 0x10) != 0, DepthWrite = zbuf && (ml & 0x20) != 0,
            Decal = ((ml >> 10) & 3) == 3,
        });
        _batchOpen = true;
        _batchStart = Frame.Vertices.Count;
        _batchVertices = 0;
    }

    private void FlushBatch()
    {
        if (!_batchOpen) return;
        var call = Frame.Calls[^1];
        call.VertexCount = Frame.Vertices.Count - call.FirstVertex;
        Frame.Calls[^1] = call;
        if (call.VertexCount == 0) Frame.Calls.RemoveAt(Frame.Calls.Count - 1);
        _batchOpen = false;
    }

    private void SelectTargetDefault()
    {
        _cimgAddr = 0; _cimgWidth = 320; _cimgSize = 2;
        SelectTarget();
    }

    // ------------------------------------------------------------------ textures
    private void BindTextures()
    {
        _state.Tex0 = Bind(_texTile);
        _state.Tex1 = CycleType == 1 ? Bind((_texTile + 1) & 7) : new TextureBinding { TextureId = -1 };
    }

    private TextureBinding Bind(int tileIndex)
    {
        ref var tile = ref _tiles[tileIndex];
        _tmemLoads.TryGetValue(tile.TmemAddr, out var load);
        if (load.Fb != 0)
        {
            // Texture read from a framebuffer: the renderer samples a snapshot of that GPU target. The tile's
            // origin maps to the framebuffer texel the load put at TMEM column/row 0.
            return new TextureBinding
            {
                TextureId = -1, FramebufferAddress = load.Fb, FramebufferWidth = load.FbWidth,
                Width = load.FbWidth, Height = load.FbHeight, Sl = tile.Sl / 4f - load.X, Tl = tile.Tl / 4f - load.Y,
                ClampS = 1, ClampT = 1, ShiftScaleS = ShiftScale(tile.ShiftS), ShiftScaleT = ShiftScale(tile.ShiftT),
                ClampMaxS = load.FbWidth - 1, ClampMaxT = load.FbHeight - 1,
            };
        }
        int sizeW = ((tile.Sh - tile.Sl) >> 2) + 1, sizeH = ((tile.Th - tile.Tl) >> 2) + 1;
        if (sizeW <= 0) sizeW = 1;
        if (sizeH <= 0) sizeH = 1;
        int w = tile.MaskS != 0 ? Math.Max(1 << tile.MaskS, sizeW) : sizeW;
        int h = tile.MaskT != 0 ? Math.Max(1 << tile.MaskT, sizeH) : sizeH;
        w = Math.Clamp(w, 1, 1024); h = Math.Clamp(h, 1, 1024);
        int tlut = (int)((_state.OtherModeH >> 14) & 3);
        ulong hash = Tmem.HashFor(tile, w, h, tlut);
        if (!_frameTextureIds.TryGetValue(hash, out int id))
        {
            if (!_textureCache.TryGetValue(hash, out var tex))
            {
                var d = Tmem.Decode(tile, w, h, tlut);
                tex = new DecodedTexture { Hash = hash, Width = d.Width, Height = d.Height, Rgba = d.Rgba, Source = load.Source };
                _textureCache[hash] = tex;
            }
            Frame.Textures.Add(tex);
            id = Frame.Textures.Count - 1;
            _frameTextureIds[hash] = id;
        }
        return new TextureBinding
        {
            TextureId = id, Width = w, Height = h, Sl = tile.Sl / 4f, Tl = tile.Tl / 4f,
            ClampS = (tile.Cms & 2) != 0 || tile.MaskS == 0 ? 1 : 0, ClampT = (tile.Cmt & 2) != 0 || tile.MaskT == 0 ? 1 : 0,
            MirrorS = tile.Cms & 1, MirrorT = tile.Cmt & 1, MaskS = tile.MaskS, MaskT = tile.MaskT,
            ShiftScaleS = ShiftScale(tile.ShiftS), ShiftScaleT = ShiftScale(tile.ShiftT),
            ClampMaxS = (tile.Sh - tile.Sl) / 4f, ClampMaxT = (tile.Th - tile.Tl) / 4f,
        };
    }

    private static float ShiftScale(int shift) => shift == 0 ? 1f : shift <= 10 ? 1f / (1 << shift) : 1 << (16 - shift);

    // ------------------------------------------------------------------ S2DEX backgrounds
    /// <summary>G_BG_COPY / G_BG_1CYC: draws a whole background image straight from RDRAM (pre-rendered rooms).
    /// uObjBg: imageX u10.5, imageW u10.2, frameX s10.2, frameW u10.2, imageY, imageH, frameY, frameH, imagePtr,
    /// imageLoad, imageFmt, imageSiz, imagePal, imageFlip, then (scaled form) scaleW/scaleH u5.10.</summary>
    private void BgRect(uint obj, bool copy)
    {
        ushort U16(uint o) => (ushort)(_ram[(obj + o) & 0x7FFFFF] << 8 | _ram[(obj + o + 1) & 0x7FFFFF]);
        float imageX = U16(0x00) / 32f, imageW = U16(0x02) / 4f, frameX = (short)U16(0x04) / 4f, frameW = U16(0x06) / 4f;
        float imageY = U16(0x08) / 32f, imageH = U16(0x0A) / 4f, frameY = (short)U16(0x0C) / 4f, frameH = U16(0x0E) / 4f;
        uint ptr = Seg(BigEndian(_ram, (obj + 0x10) & 0x7FFFFF));
        int fmt = _ram[(obj + 0x16) & 0x7FFFFF], siz = _ram[(obj + 0x17) & 0x7FFFFF];
        int pal = U16(0x18);
        float scaleW = copy ? 1 : Math.Max(1, (int)U16(0x1C)) / 1024f, scaleH = copy ? 1 : Math.Max(1, (int)U16(0x1E)) / 1024f;
        int w = (int)imageW, h = (int)imageH;
        if (w <= 0 || h <= 0 || w > 1024 || h > 1024) return;

        TextureBinding binding;
        if (_framebuffers.ContainsKey((ptr, w)))
        {
            // The background image is a framebuffer the game drew earlier (pause-screen capture): sample the GPU copy.
            binding = new TextureBinding
            {
                TextureId = -1, FramebufferAddress = ptr, FramebufferWidth = w, Width = w, Height = Math.Min(h, 240),
                ClampS = 1, ClampT = 1, ShiftScaleS = 1, ShiftScaleT = 1, ClampMaxS = w - 1, ClampMaxT = Math.Min(h, 240) - 1,
            };
        }
        else
        {
            var tex = DecodeRdramImage(ptr, w, h, fmt, siz, pal);
            if (!_frameTextureIds.TryGetValue(tex.Hash, out int id))
            {
                Frame.Textures.Add(tex);
                id = Frame.Textures.Count - 1;
                _frameTextureIds[tex.Hash] = id;
            }
            binding = new TextureBinding
            {
                TextureId = id, Width = w, Height = h, ClampS = 1, ClampT = 1, ShiftScaleS = 1, ShiftScaleT = 1,
                ClampMaxS = w - 1, ClampMaxT = h - 1,
            };
        }
        BgSources.Add(ptr);
        if (_target < 0) SelectTargetDefault();
        RegisterFramebuffer();
        float x0 = frameX, y0 = frameY, x1 = frameX + frameW, y1 = frameY + frameH;
        float s0 = imageX, t0 = imageY, s1 = imageX + frameW * scaleW, t1 = imageY + frameH * scaleH;
        uint saveGeo = _geometryMode;
        _geometryMode = 0;
        FlushBatch();
        var st = _state;
        st.Tex0 = binding;
        st.Tex1 = new TextureBinding { TextureId = -1 };
        st.GeometryMode = 0;
        st.Fog = default;
        Frame.States.Add(st);
        Frame.Calls.Add(new DrawCall { Kind = DrawKind.Triangles, FirstVertex = Frame.Vertices.Count, VertexCount = 6, StateIndex = Frame.States.Count - 1, Target = _target });
        var c = Vector4.One;
        GpuVertex V(float x, float y, float s, float t) => new() { Position = new Vector3(x, y, 0), Color = c, St = new Vector2(s, t), Fog = -1, Flags = 1 };
        Frame.Vertices.Add(V(x0, y0, s0, t0)); Frame.Vertices.Add(V(x1, y0, s1, t0)); Frame.Vertices.Add(V(x0, y1, s0, t1));
        Frame.Vertices.Add(V(x1, y0, s1, t0)); Frame.Vertices.Add(V(x1, y1, s1, t1)); Frame.Vertices.Add(V(x0, y1, s0, t1));
        _geometryMode = saveGeo;
    }

    private DecodedTexture DecodeRdramImage(uint addr, int w, int h, int fmt, int siz, int pal)
    {
        int bpp2 = Tmem.BytesPerTexelX2(siz);
        int bytes = (w * h * bpp2 + 1) / 2;
        var hasher = new System.IO.Hashing.XxHash64();
        if (addr + bytes <= _ram.Length) hasher.Append(_ram.AsSpan((int)addr, bytes));
        bool ci = fmt == Tmem.FmtCi;
        if (ci) hasher.Append(Tmem.Mem.AsSpan(0x800, 0x800));
        Span<int> key = [w, h, fmt, siz, pal];
        hasher.Append(System.Runtime.InteropServices.MemoryMarshal.AsBytes(key));
        ulong hash = hasher.GetCurrentHashAsUInt64();
        if (_textureCache.TryGetValue(hash, out var cached)) return cached;
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                byte r, g, b, a;
                if (siz == Tmem.Siz16 && !ci)
                {
                    uint o = (addr + (uint)i * 2) & 0x7FFFFF;
                    ushort v = (ushort)(_ram[o] << 8 | _ram[o + 1]);
                    if (fmt == Tmem.FmtIa) { r = g = b = (byte)(v >> 8); a = (byte)v; }
                    else { int r5 = v >> 11, g5 = (v >> 6) & 31, b5 = (v >> 1) & 31; r = (byte)(r5 << 3 | r5 >> 2); g = (byte)(g5 << 3 | g5 >> 2); b = (byte)(b5 << 3 | b5 >> 2); a = (byte)((v & 1) != 0 ? 255 : 0); }
                }
                else if (siz == Tmem.Siz8 && ci)
                {
                    int idx = _ram[(addr + (uint)i) & 0x7FFFFF];
                    int ta = 0x800 + idx * 8;
                    ushort v = (ushort)(Tmem.Mem[ta & 0xFFF] << 8 | Tmem.Mem[(ta + 1) & 0xFFF]);
                    int r5 = v >> 11, g5 = (v >> 6) & 31, b5 = (v >> 1) & 31;
                    r = (byte)(r5 << 3 | r5 >> 2); g = (byte)(g5 << 3 | g5 >> 2); b = (byte)(b5 << 3 | b5 >> 2); a = (byte)((v & 1) != 0 ? 255 : 0);
                }
                else if (siz == Tmem.Siz32)
                {
                    uint o = (addr + (uint)i * 4) & 0x7FFFFF;
                    r = _ram[o]; g = _ram[o + 1]; b = _ram[o + 2]; a = _ram[o + 3];
                }
                else { r = g = b = a = _ram[(addr + (uint)i * bpp2 / 2) & 0x7FFFFF]; }
                rgba[i * 4] = r; rgba[i * 4 + 1] = g; rgba[i * 4 + 2] = b; rgba[i * 4 + 3] = a;
            }
        var tex = new DecodedTexture { Hash = hash, Width = w, Height = h, Rgba = rgba };
        _textureCache[hash] = tex;
        return tex;
    }

    // ------------------------------------------------------------------ rectangles
    private void FillRect(uint w0, uint w1)
    {
        float x1 = ((w0 >> 12) & 0xFFF) / 4f, y1 = (w0 & 0xFFF) / 4f;
        float x0 = ((w1 >> 12) & 0xFFF) / 4f, y0 = (w1 & 0xFFF) / 4f;
        int cycle = CycleType;
        if (cycle >= 2) { x1 += 1; y1 += 1; } // fill and copy modes include the last pixel
        if (_target < 0) SelectTargetDefault();
        if (cycle == 3 && _cimgAddr == _zimgAddr)
        {
            FlushBatch();
            Frame.Calls.Add(new DrawCall { Kind = DrawKind.ClearDepth, Target = _target, StateIndex = AddState() });
            return;
        }
        // Only fill mode writes a solid color; in 1/2-cycle mode a filled rectangle goes through the combiner and
        // blender like any primitive (fades use this with prim alpha).
        if (cycle == 3) RectQuad(x0, y0, x1, y1, 0, 0, 0, 0, FillColorFor(), textured: false, DrawKind.FillRect);
        else RectQuad(x0, y0, x1, y1, 0, 0, 0, 0, _state.PrimColor, textured: false, DrawKind.Triangles);
    }

    private Vector4 FillColorFor()
    {
        if (_cimgSize == 3) return Rgba(_fillColorRaw);
        // 16-bit framebuffers: the fill color is two RGBA5551 pixels; use the first.
        uint c = _fillColorRaw >> 16;
        int r = (int)(c >> 11) & 31, g = (int)(c >> 6) & 31, b = (int)(c >> 1) & 31;
        return new Vector4(r / 31f, g / 31f, b / 31f, (c & 1) != 0 ? 1 : 1);
    }

    private int AddState()
    {
        Frame.States.Add(_state);
        return Frame.States.Count - 1;
    }

    private void TexRect(uint w0, uint w1, uint w2, uint w3, bool flip)
    {
        float x1 = ((w0 >> 12) & 0xFFF) / 4f, y1 = (w0 & 0xFFF) / 4f;
        int tile = (int)((w1 >> 24) & 7);
        float x0 = ((w1 >> 12) & 0xFFF) / 4f, y0 = (w1 & 0xFFF) / 4f;
        float s = (short)(w2 >> 16) / 32f, t = (short)(w2 & 0xFFFF) / 32f;
        float dsdx = (short)(w3 >> 16) / 1024f, dtdy = (short)(w3 & 0xFFFF) / 1024f;
        int cycle = CycleType;
        if (cycle == 2) { dsdx /= 4; x1 += 1; y1 += 1; } // copy mode: 4 texels per clock, inclusive edges
        if (_target < 0) SelectTargetDefault();
        float w = x1 - x0, h = y1 - y0;
        float s1, t1;
        if (!flip) { s1 = s + dsdx * w; t1 = t + dtdy * h; }
        else { s1 = s + dsdx * h; t1 = t + dtdy * w; }
        int saveTile = _texTile;
        _texTile = tile;
        RectQuad(x0, y0, x1, y1, s, t, s1, t1, _state.PrimColor, textured: true, DrawKind.Triangles, flip);
        _texTile = saveTile;
    }

    private void RectQuad(float x0, float y0, float x1, float y1, float s0, float t0, float s1, float t1,
        Vector4 color, bool textured, DrawKind kind, bool flip = false)
    {
        if (x1 <= x0 || y1 <= y0) return;
        // Rectangles are drawn like triangles of the current state, in screen space.
        uint saveGeo = _geometryMode;
        _geometryMode = 0; // no culling, no z-buffer from geometry mode; depth comes from other mode + prim depth
        bool zsrcPrim = (_state.OtherModeL & 4) != 0;
        BeginTriangles();
        var call = Frame.Calls[^1];
        if (kind == DrawKind.FillRect && call.Kind != DrawKind.FillRect)
        {
            FlushBatch();
            Frame.States.Add(_state);
            Frame.Calls.Add(new DrawCall { Kind = DrawKind.FillRect, FirstVertex = Frame.Vertices.Count, StateIndex = Frame.States.Count - 1, Target = _target });
            _batchOpen = true;
        }
        else if (zsrcPrim)
        {
            call.DepthTest = (_state.OtherModeL & 0x10) != 0;
            call.DepthWrite = (_state.OtherModeL & 0x20) != 0;
            Frame.Calls[^1] = call;
        }
        float z = zsrcPrim ? _state.PrimDepth : 0;
        GpuVertex V(float x, float y, float s, float t) => new()
        {
            Position = new Vector3(x, y, z), Matrix = 0, Color = color, St = new Vector2(s, t), Fog = -1, Flags = 1,
        };
        GpuVertex a, b, c, d;
        if (!flip) { a = V(x0, y0, s0, t0); b = V(x1, y0, s1, t0); c = V(x0, y1, s0, t1); d = V(x1, y1, s1, t1); }
        else { a = V(x0, y0, s0, t0); b = V(x1, y0, s0, t1); c = V(x0, y1, s1, t0); d = V(x1, y1, s1, t1); }
        Frame.Vertices.Add(a); Frame.Vertices.Add(b); Frame.Vertices.Add(c);
        Frame.Vertices.Add(b); Frame.Vertices.Add(d); Frame.Vertices.Add(c);
        _geometryMode = saveGeo;
    }
}
