using System.Numerics;

namespace BdvEngine;

/// <summary>[webgpu] GL's uniform model, backend-neutral: <c>SetUniform(name, value)</c> on a program whose values persist
/// until changed; a sampler uniform takes a texture unit. Implemented by <see cref="Shader"/> (GL program, or on WebGPU its
/// translated <see cref="Rhi.Shaders.GpuGlslProgram"/>) and by <see cref="Rhi.Shaders.GpuGlslProgram"/> itself, so uniform
/// code (MeshShader families, post-fx, sprite, DOM painters) runs on either backend unchanged.</summary>
public interface IUniformTarget
{
    void SetUniform(string name, int v);
    void SetUniform(string name, float v);
    void SetUniform(string name, Vector2 v);
    void SetUniform(string name, Vector3 v);
    void SetUniform(string name, Vector4 v);
    void SetUniform(string name, Matrix4x4 m);
    /// <summary><c>mat4 name[N]</c> from element 0 (<c>"u_joints[0]"</c>), <paramref name="count"/> matrices.</summary>
    void SetUniformArray(string firstElementName, Matrix4x4[] values, int count);
}
