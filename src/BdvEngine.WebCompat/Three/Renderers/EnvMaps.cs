using System.Runtime.CompilerServices;

namespace BdvEngine.Three.Renderers;

/// <summary>
/// three's <c>WebGLEnvironments</c>: environment textures as programs see them. A CubeUV texture (a
/// <see cref="PMREMGenerator"/> result) is used as is; any other texture (equirectangular, or a plain 2D texture read as
/// one) is converted once to a PMREM — at the start of the next <see cref="WebGLRenderer.render"/>, never in the middle
/// of a render — and the conversion is cached per texture (dropped on <c>texture.dispose()</c>; a render-target texture is
/// re-filtered when its <c>pmremVersion</c> changes, like three).
/// </summary>
internal static class EnvMaps
{
    private sealed class Entry
    {
        public WebGLRenderTarget Target = null!;
    }
    private static readonly ConditionalWeakTable<Texture, Entry> _pmrem = new();
    private static readonly List<WeakReference<Texture>> _pending = new();
    private static readonly ConditionalWeakTable<WebGLRenderer, PMREMGenerator> _generators = new();

    public static bool IsEquirect(Texture t) => t.mapping is THREE.EquirectangularReflectionMapping or THREE.EquirectangularRefractionMapping;

    /// <summary>The CubeUV texture <paramref name="t"/> stands for, or null while it is not converted (queued then).</summary>
    public static Texture? Get(Texture? t)
    {
        if (t == null)
            return null;
        if (t.mapping == THREE.CubeUVReflectionMapping)
            return t;
        if (_pmrem.TryGetValue(t, out var e))
        {
            if (!t.isRenderTargetTexture || e.Target.texture.pmremVersion == t.pmremVersion)
                return e.Target.texture;
            Queue(t);
            return e.Target.texture;   // the previous filtering until the re-conversion
        }
        Queue(t);
        return null;
    }

    private static void Queue(Texture t)
    {
        foreach (var w in _pending)
        if (w.TryGetTarget(out var p) && ReferenceEquals(p, t))
            return;
        _pending.Add(new WeakReference<Texture>(t));
    }

    /// <summary>Convert <paramref name="environment"/> (when it needs it) and everything queued, with
    /// <paramref name="renderer"/>. Called at the start of a top-level render.</summary>
    public static void Prepare(WebGLRenderer renderer, Texture? environment)
    {
        if (PMREMGenerator.Busy > 0)
            return;
        if (environment != null && environment.mapping != THREE.CubeUVReflectionMapping)
            Get(environment);
        if (_pending.Count == 0)
            return;
        var work = _pending.ToArray();
        _pending.Clear();
        foreach (var w in work)
        {
            if (!w.TryGetTarget(out var t))
                continue;
            if (t.width <= 0 || t.height <= 0)
            {
                _pending.Add(w);
                continue;
            }   // image not ready: next frame
            Convert(renderer, t);
        }
    }

    private static void Convert(WebGLRenderer renderer, Texture t)
    {
        var gen = _generators.GetValue(renderer, r => new PMREMGenerator(r));
        _pmrem.TryGetValue(t, out var e);
        var rt = gen.fromEquirectangular(t, e?.Target);
        rt.texture.pmremVersion = t.pmremVersion;
        if (e == null)
        {
            _pmrem.AddOrUpdate(t, new Entry { Target = rt });
            t.addEventListener("dispose", OnDispose);
        }
    }

    private static void OnDispose(Event ev)
    {
        if (ev.target is not Texture t)
            return;
        t.removeEventListener("dispose", OnDispose);
        if (_pmrem.TryGetValue(t, out var e))
        {
            _pmrem.Remove(t);
            e.Target.dispose();
        }
    }
}
