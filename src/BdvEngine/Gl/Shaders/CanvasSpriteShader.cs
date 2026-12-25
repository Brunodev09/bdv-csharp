namespace BdvEngine;

/// <summary>A <see cref="Canvas2D"/> in the sprite batch (<see cref="CanvasComponent"/>). A canvas drawn on the GPU keeps its
/// colours multiplied by their alpha (<c>u_premultiplied</c> 1), one uploaded from the CPU does not; the batch blends straight
/// alpha, so both leave here straight.</summary>
internal sealed class CanvasSpriteShader : Shader
{
    public CanvasSpriteShader() : base("canvas_sprite")
    {
        Load(VertexSource, FragmentSource);
    }

    // the depth packing of BatchSpriteShader, so a canvas sorts with the other sprites of the Object layer
    private const string VertexSource = @"#version 410 core
layout(location = 0) in vec3 a_pos;
layout(location = 1) in vec2 a_textCoord;
layout(location = 2) in vec4 a_color;
uniform mat4 u_proj;
uniform float u_zScale;
uniform float u_zBias;
out vec2 v_textCoord;
out vec4 v_color;
void main()
{
    gl_Position = u_proj * vec4(a_pos.xy, 0.0, 1.0);
    gl_Position.z = 1.0 - (a_pos.z - u_zBias) * u_zScale;
    v_textCoord = a_textCoord;
    v_color = a_color;
}";

    private const string FragmentSource = @"#version 410 core
in vec2 v_textCoord;
in vec4 v_color;
uniform sampler2D u_diffuse;
uniform float u_premultiplied;
out vec4 fragColor;
void main()
{
    vec4 c = texture(u_diffuse, v_textCoord);
    if (c.a <= 0.0) discard;
    if (u_premultiplied > 0.5) c.rgb /= c.a;
    fragColor = c * v_color;
}";
}
