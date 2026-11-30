#version 450
// N64 color combiner + alpha compare as one uber shader. Blending with the framebuffer is fixed-function (the
// pipeline is chosen from the blender settings on the CPU); the fog blender cycle is applied here.

struct State {
    uvec4 combineModes;
    vec4 prim, env, fogColor, blendColor, fill;
    uvec4 flags;
    vec4 misc;
    vec4 fogParams;
    vec4 t0a, t0b; ivec4 t0c;
    vec4 t1a, t1b; ivec4 t1c;
};
layout(std430, set = 0, binding = 1) readonly buffer States { State states[]; };
layout(set = 1, binding = 0) uniform sampler2D tex0;
layout(set = 1, binding = 1) uniform sampler2D tex1;
layout(push_constant) uniform Push { uint stateIndex; float padX; vec2 targetSize; } pc;

layout(location = 0) in vec4 inShade;
layout(location = 1) in vec2 inSt;
layout(location = 2) in vec2 inClipZW;
layout(location = 0) out vec4 outColor;

// blend flags (flags.y)
const uint BF_FOG_CYCLE = 1u;      // first blender cycle mixes fog color by shade alpha
const uint BF_ALPHA_COMPARE = 2u;  // discard below blend color alpha
const uint BF_CVG_CUTOUT = 4u;     // alpha-as-coverage: discard when coverage (alpha * 8, 3 bits) is zero
const uint BF_FILL = 8u;           // fill mode: output fill color
const uint BF_COPY = 16u;          // copy mode: output texel 0

int wrapCoord(int i, int mask, int clampOn, int mirror, float clampMax) {
    if (clampOn != 0) i = clamp(i, 0, int(clampMax));
    if (mask != 0) {
        int m = 1 << mask;
        if (mirror != 0 && ((i >> mask) & 1) != 0) i = (m - 1) - (i & (m - 1));
        else i &= (m - 1);
    }
    return i;
}

vec4 fetchTile(sampler2D t, vec4 a, vec4 b, ivec4 c, ivec2 i) {
    int clampS = c.z & 1, clampT = (c.z >> 1) & 1, mirS = (c.z >> 2) & 1, mirT = (c.z >> 3) & 1;
    int s = wrapCoord(i.x, c.x, clampS, mirS, b.x);
    int tt = wrapCoord(i.y, c.y, clampT, mirT, b.y);
    s = clamp(s, 0, int(b.z) - 1);
    tt = clamp(tt, 0, int(b.w) - 1);
    // c.w: 1 for decoded textures; the upscale factor when sampling a framebuffer snapshot.
    int sc = max(c.w, 1);
    return texelFetch(t, ivec2(s, tt) * sc + ivec2(sc / 2), 0);
}

vec4 sampleTile(sampler2D t, vec4 a, vec4 b, ivec4 c, vec2 st, bool bilinear) {
    if (c.w == 0) return vec4(0.0);
    vec2 p = st * a.zw - a.xy;
    if (c.w > 1) {
        // Framebuffer snapshot (upscaled by c.w): sample at full resolution, not per N64 texel.
        vec2 q = clamp(p, vec2(0.0), vec2(b.z, b.w) - 1.0 / float(c.w));
        return texelFetch(t, ivec2(q * float(c.w)), 0);
    }
    if (!bilinear) return fetchTile(t, a, b, c, ivec2(floor(p)));
    p -= 0.5;
    ivec2 i = ivec2(floor(p));
    vec2 f = fract(p);
    vec4 c00 = fetchTile(t, a, b, c, i), c10 = fetchTile(t, a, b, c, i + ivec2(1, 0));
    vec4 c01 = fetchTile(t, a, b, c, i + ivec2(0, 1)), c11 = fetchTile(t, a, b, c, i + ivec2(1, 1));
    return mix(mix(c00, c10, f.x), mix(c01, c11, f.x), f.y);
}

float noise(vec2 p) { return fract(sin(dot(p, vec2(12.9898, 78.233))) * 43758.5453); }

vec3 colorA(uint k, vec4 comb, vec4 t0, vec4 t1, State s, vec4 shade) {
    switch (k) {
        case 0u: return comb.rgb; case 1u: return t0.rgb; case 2u: return t1.rgb; case 3u: return s.prim.rgb;
        case 4u: return shade.rgb; case 5u: return s.env.rgb; case 6u: return vec3(1.0);
        case 7u: return vec3(noise(gl_FragCoord.xy));
        default: return vec3(0.0);
    }
}
vec3 colorB(uint k, vec4 comb, vec4 t0, vec4 t1, State s, vec4 shade) {
    switch (k) {
        case 0u: return comb.rgb; case 1u: return t0.rgb; case 2u: return t1.rgb; case 3u: return s.prim.rgb;
        case 4u: return shade.rgb; case 5u: return s.env.rgb; case 6u: return vec3(0.0); // key center
        case 7u: return vec3(s.misc.y); // K4
        default: return vec3(0.0);
    }
}
vec3 colorC(uint k, vec4 comb, vec4 t0, vec4 t1, State s, vec4 shade) {
    switch (k) {
        case 0u: return comb.rgb; case 1u: return t0.rgb; case 2u: return t1.rgb; case 3u: return s.prim.rgb;
        case 4u: return shade.rgb; case 5u: return s.env.rgb; case 6u: return vec3(1.0); // key scale
        case 7u: return vec3(comb.a); case 8u: return vec3(t0.a); case 9u: return vec3(t1.a);
        case 10u: return vec3(s.prim.a); case 11u: return vec3(shade.a); case 12u: return vec3(s.env.a);
        case 13u: return vec3(0.0); // LOD fraction
        case 14u: return vec3(s.misc.x); case 15u: return vec3(s.misc.z); // prim LOD fraction, K5
        default: return vec3(0.0);
    }
}
vec3 colorD(uint k, vec4 comb, vec4 t0, vec4 t1, State s, vec4 shade) {
    switch (k) {
        case 0u: return comb.rgb; case 1u: return t0.rgb; case 2u: return t1.rgb; case 3u: return s.prim.rgb;
        case 4u: return shade.rgb; case 5u: return s.env.rgb; case 6u: return vec3(1.0);
        default: return vec3(0.0);
    }
}
float alphaABD(uint k, vec4 comb, vec4 t0, vec4 t1, State s, vec4 shade) {
    switch (k) {
        case 0u: return comb.a; case 1u: return t0.a; case 2u: return t1.a; case 3u: return s.prim.a;
        case 4u: return shade.a; case 5u: return s.env.a; case 6u: return 1.0; default: return 0.0;
    }
}
float alphaC(uint k, vec4 comb, vec4 t0, vec4 t1, State s, vec4 shade) {
    switch (k) {
        case 0u: return 0.0; case 1u: return t0.a; case 2u: return t1.a; case 3u: return s.prim.a;
        case 4u: return shade.a; case 5u: return s.env.a; case 6u: return s.misc.x; default: return 0.0;
    }
}

vec4 combineCycle(uint hi, uint lo, int cyc, vec4 comb, vec4 t0, vec4 t1, State s, vec4 shade) {
    uint a, b, c, d, aa, ab, ac, ad;
    if (cyc == 0) {
        a = (hi >> 20) & 0xFu; c = (hi >> 15) & 0x1Fu; aa = (hi >> 12) & 7u; ac = (hi >> 9) & 7u;
        b = (lo >> 28) & 0xFu; d = (lo >> 15) & 7u; ab = (lo >> 12) & 7u; ad = (lo >> 9) & 7u;
    } else {
        a = (hi >> 5) & 0xFu; c = hi & 0x1Fu; b = (lo >> 24) & 0xFu; aa = (lo >> 21) & 7u;
        ac = (lo >> 18) & 7u; d = (lo >> 6) & 7u; ab = (lo >> 3) & 7u; ad = lo & 7u;
    }
    vec3 rgb = (colorA(a, comb, t0, t1, s, shade) - colorB(b, comb, t0, t1, s, shade)) * colorC(c, comb, t0, t1, s, shade)
               + colorD(d, comb, t0, t1, s, shade);
    float al = (alphaABD(aa, comb, t0, t1, s, shade) - alphaABD(ab, comb, t0, t1, s, shade)) * alphaC(ac, comb, t0, t1, s, shade)
               + alphaABD(ad, comb, t0, t1, s, shade);
    return clamp(vec4(rgb, al), 0.0, 1.0);
}

void main() {
    State s = states[pc.stateIndex];
    uint blendFlags = s.flags.y;
    if ((blendFlags & BF_FILL) != 0u) { outColor = s.fill; return; }
    // Fog (G_FOG) replaces shade alpha, as on the RSP; computed per pixel from the true depth so triangles that
    // cross the near plane fog correctly.
    vec4 shade = inShade;
    if ((s.flags.x & 0x10000u) != 0u) {
        float w = max(inClipZW.y, 1e-4);
        shade.a = clamp((inClipZW.x / w) * s.fogParams.x + s.fogParams.y, 0.0, 255.0) / 255.0;
    }
    bool bilinear = ((s.combineModes.z >> 12) & 3u) != 0u;
    vec4 t0 = sampleTile(tex0, s.t0a, s.t0b, s.t0c, inSt, bilinear);
    vec4 t1 = s.t1c.w != 0 ? sampleTile(tex1, s.t1a, s.t1b, s.t1c, inSt, bilinear) : t0;
    vec4 color;
    if ((blendFlags & BF_COPY) != 0u) {
        color = t0;
    } else {
        vec4 c0 = combineCycle(s.combineModes.x, s.combineModes.y, 0, vec4(0.0), t0, t1, s, shade);
        color = s.flags.z == 1u ? combineCycle(s.combineModes.x, s.combineModes.y, 1, c0, t0, t1, s, shade) : c0;
    }
    if ((blendFlags & BF_ALPHA_COMPARE) != 0u && color.a < max(s.blendColor.a, 1.0 / 255.0)) discard;
    if ((blendFlags & BF_CVG_CUTOUT) != 0u && color.a < 0.125) discard;
    if ((blendFlags & BF_FOG_CYCLE) != 0u) color.rgb = mix(color.rgb, s.fogColor.rgb, shade.a);
    outColor = color;
}
