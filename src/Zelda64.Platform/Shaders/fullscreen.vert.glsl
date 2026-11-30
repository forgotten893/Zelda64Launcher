#version 450
// Fullscreen triangle: three vertices, no vertex buffer. UV (0,0) is the top left of the viewport.
layout(location = 0) out vec2 vUV;

void main()
{
    vUV = vec2((gl_VertexIndex << 1) & 2, gl_VertexIndex & 2);
    gl_Position = vec4(vUV * 2.0 - 1.0, 0.0, 1.0);
}
