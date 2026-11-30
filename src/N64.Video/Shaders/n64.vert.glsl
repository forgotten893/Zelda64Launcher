#version 450
// N64 geometry: object-space positions with a (modelview, projection) pair, so a frame can be re-rendered with
// interpolated matrices. Screen-space vertices (rectangles) carry framebuffer pixels directly.

struct MatrixPair { mat4 mv; mat4 proj; vec4 vpScale; vec4 vpTrans; };
layout(std430, set = 0, binding = 0) readonly buffer Matrices { MatrixPair mats[]; };

struct State {
    uvec4 combineModes;   // combine hi, combine lo, other mode H, other mode L
    vec4 prim, env, fogColor, blendColor, fill;
    uvec4 flags;          // x geometry mode, y blend flags, z cycle type, w kind
    vec4 misc;            // x prim LOD frac, y K4, z K5, w unused
    vec4 fogParams;       // x multiplier, y offset
    vec4 t0a, t0b; ivec4 t0c;
    vec4 t1a, t1b; ivec4 t1c;
};
layout(std430, set = 0, binding = 1) readonly buffer States { State states[]; };

// padX: widescreen padding in N64 pixels on each side; targetSize includes it.
layout(push_constant) uniform Push { uint stateIndex; float padX; vec2 targetSize; } pc;

layout(location = 0) in vec3 inPos;
layout(location = 1) in uint inMatrix;
layout(location = 2) in vec4 inColor;
layout(location = 3) in vec2 inSt;
layout(location = 4) in float inFog;
layout(location = 5) in uint inFlags;

layout(location = 0) out vec4 outShade;
layout(location = 1) out vec2 outSt;
layout(location = 2) out vec2 outClipZW; // clip-space z, w: fog is computed per pixel from their ratio

const uint G_FOG = 0x10000u;

void main() {
    State s = states[pc.stateIndex];
    vec4 shade = inColor;
    if ((inFlags & 1u) != 0u) {
        // Screen space: x, y in framebuffer pixels, z in 0..1. The RDP never clips rectangles by depth: clamp.
        gl_Position = vec4((inPos.x + pc.padX) / pc.targetSize.x * 2.0 - 1.0, inPos.y / pc.targetSize.y * 2.0 - 1.0, clamp(inPos.z, 0.0, 1.0), 1.0);
    } else {
        MatrixPair m = mats[inMatrix];
        vec4 clip = m.proj * (m.mv * vec4(inPos, 1.0));
        // N64 viewport: screen = vtrans + ndc * vscale (y inverted), written so the GPU still clips correctly.
        float x = clip.x * m.vpScale.x + clip.w * (m.vpTrans.x + pc.padX);
        float y = clip.w * m.vpTrans.y - clip.y * m.vpScale.y;
        float z = (clip.z * m.vpScale.z + clip.w * m.vpTrans.z) / 1023.0;
        // Orthographic projections (HUD, beating heart): the RSP clamps screen Z instead of clipping, so geometry
        // slightly outside the depth range still shows. w is constant there, so clamping per vertex is exact.
        if (abs(m.proj[2][3]) < 1e-6) z = clamp(z, 0.0, clip.w);
        gl_Position = vec4(x * 2.0 / pc.targetSize.x - clip.w, y * 2.0 / pc.targetSize.y - clip.w, z, clip.w);
        outClipZW = clip.zw;
    }
    if ((inFlags & 1u) != 0u) outClipZW = vec2(0.0, 1.0);
    outShade = shade;
    outSt = inSt;
}
