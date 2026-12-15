using System.Security.Cryptography;
using System.Text;

namespace BdvEngine.Rhi;

/// <summary>[webgpu] Records every GLSL program the GL backend links, so the WebGPU shader translator can be tested on
/// the shaders the engine and games really compile (engine materials, three.js ProgramBuilder output, SurfaceHooks, game
/// MeshShaders, post-fx, Canvas2D/DOM painters). Off unless <c>BDV_DUMP_GLSL=&lt;dir&gt;</c> is set: then each distinct
/// program is written once as <c>&lt;dir&gt;/&lt;name&gt;__&lt;hash&gt;.vert</c> + <c>.frag</c>. Costs one null check per link otherwise.</summary>
public static class ShaderCorpus
{
    private static readonly string? Dir = Environment.GetEnvironmentVariable("BDV_DUMP_GLSL") is { Length: > 0 } d ? d : null;
    private static readonly HashSet<string> Seen = new();

    /// <summary>True when programs are being recorded.</summary>
    public static bool Enabled => Dir != null;

    public static void Record(string name, string vertex, string fragment)
    {
        if (Dir == null)
            return;
        try
        {
            string hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(vertex + "\u0000" + fragment)))[..10].ToLowerInvariant();
            lock (Seen)
            if (!Seen.Add(hash))
                return;
            var safe = new StringBuilder(name.Length);
            foreach (char c in name)
                safe.Append(char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_');
            Directory.CreateDirectory(Dir);
            string stem = Path.Combine(Dir, $"{(safe.Length > 60 ? safe.ToString(0, 60) : safe)}__{hash}");
            File.WriteAllText(stem + ".vert", vertex);
            File.WriteAllText(stem + ".frag", fragment);
        }
        catch (Exception e) { Console.Error.WriteLine($"[ShaderCorpus] {e.Message}"); }
    }
}
