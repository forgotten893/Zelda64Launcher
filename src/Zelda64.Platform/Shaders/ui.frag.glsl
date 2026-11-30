#version 450
// Samples the UI layer (premultiplied BGRA from SkiaSharp) and multiplies by a premultiplied tint
// (opacity o = (o, o, o, o)). Blending: ONE, ONE_MINUS_SRC_ALPHA.
layout(location = 0) in vec2 vUV;
layout(location = 0) out vec4 outColor;
layout(set = 0, binding = 0) uniform sampler2D uTexture;
layout(push_constant) uniform PushConstants { vec4 tint; } pc;

void main()
{
    outColor = texture(uTexture, vUV) * pc.tint;
}
