using BdvEngine;

namespace MyGameApp;

// The crate's custom material: the texture pulsing toward its tint, with a round vignette. (Moved verbatim.)
internal sealed class TintPulseShader : Shader
{
    public TintPulseShader() : base("tint_pulse")
    {
        Load(VertexSource, FragmentSource);
    }

    private const string VertexSource = @"#version 410 core
layout(location = 0) in vec3 a_pos;
layout(location = 1) in vec2 a_textCoord;

uniform mat4 u_proj;
uniform mat4 u_transf;

out vec2 v_textCoord;

void main()
{
    gl_Position = u_proj * u_transf * vec4(a_pos, 1.0);
    v_textCoord = a_textCoord;
}";

    private const string FragmentSource = @"#version 410 core
in vec2 v_textCoord;

uniform sampler2D u_diffuse;
uniform vec4 u_color;
uniform float u_time;

out vec4 fragColor;

void main()
{
    vec4 texColor = texture(u_diffuse, v_textCoord);
    float pulse = (sin(u_time * 3.0) + 1.0) * 0.5;
    vec3 tinted = mix(texColor.rgb, u_color.rgb, pulse * 0.6);
    float dist = distance(v_textCoord, vec2(0.5, 0.5));
    float vignette = smoothstep(0.7, 0.2, dist);
    fragColor = vec4(tinted * vignette, texColor.a * u_color.a);
}";
}
