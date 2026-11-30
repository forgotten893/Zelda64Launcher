using System.Numerics;

namespace N64.Video;

/// <summary>
/// Transform-based frame interpolation. The game draws a new frame every few fields (20 FPS logic); between two
/// recorded frames the newest one is re-rendered with every matrix blended from its counterpart in the previous
/// frame. Matrices are matched by an explicit key when game hooks provide one, otherwise by the model data they
/// draw (vertex address) and the order it appears in. Anything unmatched, teleporting, or flagged as a camera cut
/// is shown as-is (graceful fallback for new actors/effects in romhacks).
/// </summary>
public sealed class FrameInterpolator
{
    private DrawFrame _prev = new(), _cur = new();
    private bool _hasPrev, _hasCur;
    private long _curField;
    private int _interval = 3;
    private int[] _match = [];
    private MatrixPair[] _out = [];
    private bool _cameraCut;

    /// <summary>Set by game hooks when the camera cuts this frame (scene change, cutscene shot).</summary>
    public bool ForceCut;

    /// <summary>Translation jump (game units) above which a matrix is not interpolated.</summary>
    public float TeleportDistance = 600;

    public DrawFrame? Current => _hasCur ? _cur : null;
    public ReadOnlySpan<MatrixPair> CurrentMatrices => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_cur.Matrices);
    public int Interval => _interval;
    public bool LastWasCut => _cameraCut;
    public int MatchedCount { get; private set; }
    /// <summary>The last matrices returned were blended (an in-between frame), not the game frame itself.</summary>
    public bool LastWasInBetween => _lastInterpolated;
    /// <summary>Statistics since start: frames pushed, matrices seen / matched, camera cuts.</summary>
    public long FramesPushed, PairsSeen, PairsMatched, Cuts;

    public void Push(DrawFrame f, long field)
    {
        (_prev, _cur) = (_cur, _prev);
        _hasPrev = _hasCur;
        _cur.CopyFrom(f);
        _hasCur = true;
        if (_hasPrev) _interval = (int)Math.Clamp(field - _curField, 1, 6);
        _curField = field;
        BuildMatch();
        BuildCallMatch();
        _cameraCut = ForceCut || DetectCut();
        ForceCut = false;
        FramesPushed++;
        PairsSeen += Math.Max(0, _cur.Matrices.Count - 1);
        PairsMatched += MatchedCount;
        if (_cameraCut) Cuts++;
    }

    private void BuildMatch()
    {
        int n = _cur.Matrices.Count;
        if (_match.Length < n) _match = new int[Math.Max(n, 256) * 2];
        if (_out.Length < n) _out = new MatrixPair[Math.Max(n, 256) * 2];
        MatchedCount = 0;
        if (!_hasPrev) { Array.Fill(_match, -1, 0, n); return; }
        var prevIndex = new Dictionary<(ulong, int), int>(_prev.Matrices.Count);
        var counts = new Dictionary<ulong, int>();
        for (int j = 1; j < _prev.Matrices.Count; j++)
        {
            ulong key = KeyOf(_prev.Matrices[j]);
            if (key == 0) continue;
            int occ = counts.GetValueOrDefault(key);
            counts[key] = occ + 1;
            prevIndex[(key, occ)] = j;
        }
        var prevCounts = counts;
        counts = new Dictionary<ulong, int>();
        // Occurrence totals in the new frame: when a model appears a different number of times (effects spawning
        // or dying), order-based pairing is unreliable, so those are not interpolated.
        var curTotals = new Dictionary<ulong, int>();
        for (int i = 1; i < n; i++) { ulong k = KeyOf(_cur.Matrices[i]); if (k != 0) curTotals[k] = curTotals.GetValueOrDefault(k) + 1; }
        _match[0] = -1;
        for (int i = 1; i < n; i++)
        {
            _match[i] = -1;
            var m = _cur.Matrices[i];
            if (m.Key == ulong.MaxValue) continue;
            ulong key = KeyOf(m);
            if (key == 0) continue;
            int occ = counts.GetValueOrDefault(key);
            counts[key] = occ + 1;
            bool explicitKey = m.Key != 0;
            if (!explicitKey && prevCounts.GetValueOrDefault(key) != curTotals[key]) continue;
            if (prevIndex.TryGetValue((key, occ), out int j)) { _match[i] = j; MatchedCount++; }
        }
    }

    // ------------------------------------------------------------------ scrolling textures
    private int[] _callMatch = [];
    private DrawState[] _statesOut = [];
    private float _lastT = 1;
    private bool _lastInterpolated;

    /// <summary>Pairs each textured 3D draw with the same draw in the previous frame (same model key, same order).</summary>
    private void BuildCallMatch()
    {
        int n = _cur.Calls.Count;
        if (_callMatch.Length < n) _callMatch = new int[Math.Max(n, 256) * 2];
        Array.Fill(_callMatch, -1, 0, n);
        if (!_hasPrev) return;
        var prevIndex = new Dictionary<(ulong, int), int>();
        var counts = new Dictionary<ulong, int>();
        for (int j = 0; j < _prev.Calls.Count; j++)
        {
            ulong key = CallKey(_prev, j);
            if (key == 0) continue;
            int occ = counts.GetValueOrDefault(key);
            counts[key] = occ + 1;
            prevIndex[(key, occ)] = j;
        }
        counts.Clear();
        for (int i = 0; i < n; i++)
        {
            ulong key = CallKey(_cur, i);
            if (key == 0) continue;
            int occ = counts.GetValueOrDefault(key);
            counts[key] = occ + 1;
            if (prevIndex.TryGetValue((key, occ), out int j)) _callMatch[i] = j;
        }
    }

    private static ulong CallKey(DrawFrame f, int callIndex)
    {
        var call = f.Calls[callIndex];
        if (call.Kind != DrawKind.Triangles || call.VertexCount == 0) return 0;
        uint m = f.Vertices[call.FirstVertex].Matrix;
        if (m == 0 || m >= f.Matrices.Count) return 0;
        ulong k = KeyOf(f.Matrices[(int)m]);
        return k == 0 ? 0 : k * 31 + (ulong)f.States[call.StateIndex].Combine;
    }

    /// <summary>Draw states for the output frame last computed by <see cref="Matrices"/>: texture tile origins that
    /// scroll every game frame (water, lava, clouds) are blended like the matrices. Empty = use the frame's own.</summary>
    public ReadOnlySpan<DrawState> States()
    {
        if (!_lastInterpolated) return default;
        int ns = _cur.States.Count;
        if (_statesOut.Length < ns) _statesOut = new DrawState[Math.Max(ns, 256) * 2];
        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_cur.States).CopyTo(_statesOut);
        for (int i = 0; i < _cur.Calls.Count; i++)
        {
            int j = _callMatch[i];
            if (j < 0) continue;
            ref var s = ref _statesOut[_cur.Calls[i].StateIndex];
            var p = _prev.States[_prev.Calls[j].StateIndex];
            s.Tex0 = ScrollBlend(p.Tex0, s.Tex0, _lastT);
            s.Tex1 = ScrollBlend(p.Tex1, s.Tex1, _lastT);
        }
        return _statesOut.AsSpan(0, ns);
    }

    private static TextureBinding ScrollBlend(in TextureBinding a, in TextureBinding b, float t)
    {
        if (a.TextureId < 0 || b.TextureId < 0 || a.Width != b.Width || a.Height != b.Height) return b;
        var r = b;
        r.Sl = Scroll(a.Sl, b.Sl, b.MaskS != 0 ? 1 << b.MaskS : b.Width, t);
        r.Tl = Scroll(a.Tl, b.Tl, b.MaskT != 0 ? 1 << b.MaskT : b.Height, t);
        return r;
    }

    private static float Scroll(float a, float b, int period, float t)
    {
        if (a == b) return b;
        float d = b - a;
        if (period > 0) { if (d > period / 2f) d -= period; else if (d < -period / 2f) d += period; }
        if (MathF.Abs(d) > 32) return b; // a jump, not a scroll
        return b - d * (1 - t);
    }

    private static ulong KeyOf(in MatrixPair m) => m.Key != 0 ? m.Key : m.VertexAddress;

    private bool DetectCut()
    {
        if (!_hasPrev || _prev.Matrices.Count < 2 || _cur.Matrices.Count < 2) return true;
        // Compare the main camera (the most used projection) of both frames.
        var pa = MainPair(_prev);
        var pb = MainPair(_cur);
        if (pa.HasSplit && pb.HasSplit && Matrix4x4.Invert(pa.View, out var ia) && Matrix4x4.Invert(pb.View, out var ib))
        {
            // Eye moved far, or the view turned sharply in one game frame: a cut, not motion.
            float moved = Vector3.Distance(ia.Translation, ib.Translation);
            var fa = Vector3.Normalize(new Vector3(ia.M31, ia.M32, ia.M33));
            var fb = Vector3.Normalize(new Vector3(ib.M31, ib.M32, ib.M33));
            float cos = Vector3.Dot(fa, fb);
            return moved > 300 || cos < 0.82f; // ~35 degrees
        }
        var a = pa.Projection;
        var b = pb.Projection;
        float diff = 0, norm = 0;
        for (int r = 0; r < 4; r++)
            for (int c = 0; c < 4; c++)
            {
                float x = a[r, c], y = b[r, c];
                diff += (x - y) * (x - y);
                norm += y * y;
            }
        return norm > 0 && diff / norm > 0.08f;
    }

    private static MatrixPair MainPair(DrawFrame f)
    {
        var counts = new Dictionary<Matrix4x4, int>();
        MatrixPair best = f.Matrices[0];
        int bestN = 0;
        for (int i = 1; i < f.Matrices.Count; i++)
        {
            var p = f.Matrices[i].Projection;
            int c = counts.GetValueOrDefault(p) + 1;
            counts[p] = c;
            if (c > bestN) { bestN = c; best = f.Matrices[i]; }
        }
        return best;
    }

    /// <summary>Matrices for an output frame: <paramref name="field"/> is the current field count, <paramref name="phase"/>
    /// the fraction (0..1] of the way to the next field.</summary>
    public ReadOnlySpan<MatrixPair> Matrices(long field, double phase)
    {
        int n = _cur.Matrices.Count;
        double t = Math.Clamp((field - _curField + phase) / _interval, 0, 1);
        _lastInterpolated = false;
        if (!_hasPrev || _cameraCut || t >= 0.999) return CurrentMatrices;
        float tf = (float)t;
        _lastT = tf;
        _lastInterpolated = true;
        for (int i = 0; i < n; i++)
        {
            var c = _cur.Matrices[i];
            int j = _match[i];
            if (j >= 0)
            {
                var p = _prev.Matrices[j];
                c.ModelView = Blend(p.ModelView, c.ModelView, tf, TeleportDistance);
                c.Projection = BlendProjection(p, c, tf);
            }
            else if (i > 0)
            {
                // Unmatched geometry (new actor, effect) still moves with the camera.
                c.Projection = CameraFor(c.Projection, tf);
            }
            _out[i] = c;
        }
        return _out.AsSpan(0, n);
    }

    private Matrix4x4 CameraFor(Matrix4x4 curProj, float t)
    {
        // Find a matched pair using the same projection and reuse its blended projection.
        for (int i = 1; i < _cur.Matrices.Count; i++)
        {
            if (_match[i] < 0) continue;
            if (_cur.Matrices[i].Projection == curProj)
                return BlendProjection(_prev.Matrices[_match[i]], _cur.Matrices[i], t);
        }
        return curProj;
    }

    /// <summary>Camera blend: when both frames loaded perspective and view separately, the view (rotation +
    /// position) is blended rigidly and the perspective linearly; blending the product directly shears nearby
    /// geometry during fast camera moves.</summary>
    private static Matrix4x4 BlendProjection(in MatrixPair p, in MatrixPair c, float t)
    {
        if (p.HasSplit && c.HasSplit)
            return Blend(p.View, c.View, t, float.MaxValue) * Matrix4x4.Lerp(p.Perspective, c.Perspective, t);
        return Matrix4x4.Lerp(p.Projection, c.Projection, t);
    }

    /// <summary>Blends two affine transforms: scale and translation linearly, rotation by quaternion slerp.</summary>
    public static Matrix4x4 Blend(in Matrix4x4 a, in Matrix4x4 b, float t, float teleport)
    {
        if (a == b) return b;
        var ta = a.Translation; var tb = b.Translation;
        if (Vector3.DistanceSquared(ta, tb) > teleport * teleport) return b;
        if (Matrix4x4.Decompose(a, out var sa, out var ra, out var pa) && Matrix4x4.Decompose(b, out var sb, out var rb, out var pb) &&
            IsFinite(sa) && IsFinite(sb) && Math.Abs(a.M14) + Math.Abs(a.M24) + Math.Abs(a.M34) < 1e-4f)
        {
            var s = Vector3.Lerp(sa, sb, t);
            var r = Quaternion.Slerp(ra, rb, t);
            var p = Vector3.Lerp(pa, pb, t);
            return Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(r) * Matrix4x4.CreateTranslation(p);
        }
        return Matrix4x4.Lerp(a, b, t);
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
