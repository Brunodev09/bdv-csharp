using System.Numerics;

namespace BdvEngine;

/// <summary>
/// Plays <see cref="AnimationClip"/>s onto a skeleton — the runtime half of skeletal animation, and
/// three.js's <c>AnimationMixer</c>. Attach to the node that owns the joints (a loaded model's root,
/// or the root of a creature built in code); each frame it advances its actions, mixes them through
/// its layers and writes the result into the joint nodes, then runs pose modifiers (IK, look-at,
/// foot planting, your own lambdas) on the result.
///
/// <code>
/// var hero = World.Load("assets/hero.glb").At(0, 0, 0);
/// var anim = hero.Object.GetComponent&lt;Animator&gt;()!;   // the loader attaches one if the glb has clips
///
/// // one clip at a time (the original API — unchanged):
/// anim.Play("Walk");
/// anim.CrossFade("Run", 0.2f);
///
/// // layers (three.js AnimationMixer parity + masks + additive):
/// var upper = anim.AddLayer("upper", JointMask.Subtree("spine"));
/// var hits  = anim.AddLayer("hits", blend: LayerBlend.Additive);
/// upper.Play("Attack", fade: 0.08f, timing: (windup: 0.3f, active: 0.12f, recovery: 0.4f), fadeOut: 0.15f)
///      .Once("windupEnd", a => DealDamage());
/// hits.Play("Flinch");
/// </code>
///
/// <para>Deliberately a mixer, not a state-machine graph. A graph editor is a large chunk of Unity's
/// complexity, and for this workflow a <c>switch</c> in game code both diffs and reviews better — and
/// an agent can write it.</para>
///
/// <para><b>Allocation-free per frame</b> once every action has been played once: bindings, mix
/// buffers and event queues are allocated on first use and reused.</para>
/// </summary>
public sealed class Animator : BaseComponent
{
    private readonly Dictionary<string, AnimationClip> _clips = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AnimationLayer> _layers = new();
    private readonly Dictionary<(AnimationClip, AnimationLayer), AnimationAction> _actions = new();
    private readonly Dictionary<AnimationClip, ClipBinding> _bindings = new(ReferenceEqualityComparer.Instance);
    private readonly List<IPoseModifier> _modifiers = new();
    private Rig? _rig;
    private AnimationAction? _legacy;   // the action the original Play/CrossFade API is steering

    /// <summary>Global playback rate for every layer. 1 = authored speed; negative plays backwards;
    /// 0 freezes everything including fades (hit-stop).</summary>
    public float Speed = 1f;

    /// <summary>Whether the clip started by <see cref="Play(string, bool)"/> / <see cref="CrossFade"/>
    /// wraps at its end or holds the final pose.</summary>
    public bool Loop = true;

    public Animator() : base(new AnimatorData())
    {
        _layers.Add(new AnimationLayer(this, "base", 0, LayerBlend.Override, null, 1f));
    }

    // ───────────────────────────────────────────────────────────── legacy single-clip API

    /// <summary>Clip the base layer is playing, or null when stopped.</summary>
    public AnimationClip? Current => Base.Current is { IsActive: true } a ? a.Clip : null;

    /// <summary>Playhead into <see cref="Current"/>, in clip seconds.</summary>
    public float Time => Base.Current is { IsActive: true } a ? a.ClipTime : 0f;

    /// <summary>True once a non-looping base clip has reached its end.</summary>
    public bool Finished => Base.Current is { } a && a.IsFinished;

    public IReadOnlyCollection<string> ClipNames => _clips.Keys;
    public bool Has(string clip) => _clips.ContainsKey(clip);
    public AnimationClip? Get(string clip) => _clips.GetValueOrDefault(clip);

    /// <summary>Register a clip (replacing one with the same name).</summary>
    public void Add(AnimationClip clip)
    {
        _clips[clip.Name] = clip;
        if (clip.MorphChannels.Count > 0)
            _hasMorphClips = true;   // [wyrdmark-assets]
        if (_rig != null)
            AddTargets(_rig, clip);
    }

    /// <summary>Play a clip on the base layer from the start, cutting instantly. Unknown names are
    /// ignored (with a warning) rather than thrown — a missing clip should not take the game down
    /// mid-frame.</summary>
    public void Play(string name, bool loop = true)
    {
        if (!_clips.TryGetValue(name, out var clip))
        {
            WarnMissing(name);
            return;
        }
        Play(clip, loop);
    }

    public void Play(AnimationClip clip, bool loop = true)
    {
        Loop = loop;
        _legacy = Base.Play(clip, 0f, loop ? LoopMode.Repeat : LoopMode.Once);
        _legacy.ClampWhenFinished = true;
    }

    /// <summary>Blend the base layer into a clip over <paramref name="seconds"/> instead of
    /// snapping. Re-requesting the clip already playing is a no-op, so this is safe to call every
    /// frame from state logic.</summary>
    public void CrossFade(string name, float seconds = 0.2f, bool loop = true)
    {
        if (!_clips.TryGetValue(name, out var clip))
        {
            WarnMissing(name);
            return;
        }
        if (ReferenceEquals(clip, Current) && Base.Current is { IsFadingOut: false, PendingStop: false })
            return;
        if (seconds <= 0f || Current == null)
        {
            Play(clip, loop);
            return;
        }
        Loop = loop;
        _legacy = Base.Play(clip, seconds, loop ? LoopMode.Repeat : LoopMode.Once);
        _legacy.ClampWhenFinished = true;
    }

    /// <summary>Stop every action on every layer. The pose stays where it is (joints are not
    /// returned to rest, unlike an action that merely finishes).</summary>
    public void Stop()
    {
        foreach (var l in _layers)
            l.Stop();
        _freezeReleased = true;
    }

    /// <summary>Jump the base clip's playhead (clamped, or wrapped when looping) and pose
    /// immediately — for scrubbing from the editor or posing a frame in a headless capture.</summary>
    public void Seek(float seconds)
    {
        var a = Base.Current;
        if (a == null || !a.IsActive)
            return;
        SyncLegacy();
        a.Seek(seconds);
        Evaluate();
    }

    // ───────────────────────────────────────────────────────────── layered API

    /// <summary>Layer 0: full body, override, weight 1. The legacy API plays here.</summary>
    public AnimationLayer Base => _layers[0];

    public IReadOnlyList<AnimationLayer> Layers => _layers;

    /// <summary>Add a layer on top of the stack (later layers apply over earlier ones).</summary>
    public AnimationLayer AddLayer(string name, JointMask? mask = null, LayerBlend blend = LayerBlend.Override, float weight = 1f)
    {
        if (TryGetLayer(name, out var existing))
            return existing;
        var l = new AnimationLayer(this, name, _layers.Count, blend, mask, weight);
        _layers.Add(l);
        return l;
    }

    /// <summary>Layer by name. Throws with the list of layers when absent.</summary>
    public AnimationLayer Layer(string name)
        => TryGetLayer(name, out var l) ? l
           : throw new KeyNotFoundException($"Animator on '{Owner?.Name}' has no layer '{name}'. " +
                                            $"Has: {string.Join(", ", _layers.Select(x => x.Name))}");

    public bool TryGetLayer(string name, out AnimationLayer layer)
    {
        foreach (var l in _layers)
            if (string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                layer = l;
                return true;
            }
        layer = null!;
        return false;
    }

    /// <summary>The (cached) action for a clip on a layer (base by default) — three's <c>clipAction</c>.</summary>
    public AnimationAction Action(string clip, AnimationLayer? layer = null) => Action(ClipOrPlaceholder(clip), layer);

    public AnimationAction Action(string clip, string layer) => Action(ClipOrPlaceholder(clip), Layer(layer));

    public AnimationAction Action(AnimationClip clip, AnimationLayer? layer = null)
    {
        layer ??= Base;
        if (!ReferenceEquals(layer.Animator, this))
            throw new ArgumentException("That layer belongs to a different Animator.", nameof(layer));
        if (_actions.TryGetValue((clip, layer), out var a))
            return a;
        if (!_clips.ContainsKey(clip.Name))
            _clips[clip.Name] = clip;
        a = new AnimationAction(this, layer, clip);
        _actions[(clip, layer)] = a;
        return a;
    }

    /// <summary>Play a one-shot with gameplay phase timing (markers <c>windupEnd</c>/<c>activeEnd</c>
    /// land exactly on the given durations) on <paramref name="layer"/> (base when null).</summary>
    public AnimationAction Play(string name, PhaseTiming timing, string? layer = null, float fade = 0.1f, float fadeOut = 0.15f)
        => LayerOrBase(layer).Play(name, fade, LoopMode.Once, timing, null, fadeOut);

    /// <summary>Play a clip once, fitted to exactly <paramref name="seconds"/>.</summary>
    public AnimationAction PlayFor(string name, float seconds, string? layer = null, float fade = 0.1f, float fadeOut = 0f)
        => LayerOrBase(layer).Play(name, fade, LoopMode.Once, null, seconds, fadeOut);

    private AnimationLayer LayerOrBase(string? name) => name == null ? Base : Layer(name);

    /// <summary>Raised when any action finishes.</summary>
    public event Action<AnimationAction>? ActionFinished;

    /// <summary>Raised when any looping action wraps.</summary>
    public event Action<AnimationAction>? ActionLooped;

    /// <summary>Raised when any playing action crosses one of its clip's markers — the Unity
    /// "animation event" style: subscribe once, switch on the marker name.</summary>
    public event Action<AnimationAction, string>? MarkerReached;

    // ───────────────────────────────────────────────────────────── skeleton, poses, modifiers

    /// <summary>The joint hierarchy this animator drives (built lazily from its owner).</summary>
    public Rig Rig => EnsureRig();

    /// <summary>Joint by name (exact, case-insensitive, or namespace-stripped), or null.</summary>
    public SimObject? Joint(string name) => Rig[name];

    /// <summary>Snapshot the current local pose.</summary>
    public Pose CapturePose() => Pose.Capture(Rig);

    /// <summary>Snapshot the current local pose into an existing <see cref="Pose"/> (no allocation).</summary>
    public Pose CapturePose(Pose into) => into.CaptureCurrent();

    public Quaternion GetLocalRotation(string joint) => Rig.LocalRotation(JointOrThrow(joint).Transform);

    /// <summary>Overwrite a joint's local rotation. Joints the mixer drives are rewritten every
    /// update, so for procedural tweaks ON TOP of animation do this inside a modifier
    /// (<see cref="AddModifier(Action{Animator, float})"/>), which runs after the mix.</summary>
    public void SetLocalRotation(string joint, Quaternion rotation)
    {
        var t = JointOrThrow(joint).Transform;
        t.Orientation = rotation;
        t.UseOrientation = true;
    }

    /// <summary>Rotate a joint further by Euler degrees in its own local frame (post-multiplied).</summary>
    public void RotateJoint(string joint, float x = 0f, float y = 0f, float z = 0f)
    {
        var t = JointOrThrow(joint).Transform;
        t.Orientation = Quaternion.Normalize(Rig.LocalRotation(t) * Rig.Euler(x, y, z));
        t.UseOrientation = true;
    }

    private SimObject JointOrThrow(string joint)
        => Rig[joint] ?? throw new KeyNotFoundException($"Animator on '{Owner?.Name}': no joint '{joint}'.");

    /// <summary>Run <paramref name="modifier"/> after the mix every update, in the order added.</summary>
    public T AddModifier<T>(T modifier) where T : IPoseModifier
    {
        _modifiers.Add(modifier);
        return modifier;
    }

    /// <summary>Run a lambda after the mix every update — the place for procedural tweaks on top
    /// of animation: <c>anim.AddModifier((a, dt) => a.RotateJoint("head", y: look))</c>.</summary>
    public IPoseModifier AddModifier(Action<Animator, float> apply) => AddModifier<IPoseModifier>(new DelegateModifier(apply));

    public bool RemoveModifier(IPoseModifier modifier) => _modifiers.Remove(modifier);

    public IReadOnlyList<IPoseModifier> Modifiers => _modifiers;

    /// <summary>Two-bone IK on a limb, run after the mix. Set <see cref="TwoBoneIK.Target"/> each frame.</summary>
    public TwoBoneIK AddTwoBoneIK(string upper, string lower, string end)
        => AddModifier(new TwoBoneIK(upper, lower, end));

    /// <summary>Aim a joint (or a chain, sharing the turn) at a target, within angle limits.</summary>
    public LookAtIK AddLookAt(params (string joint, float share)[] chain) => AddModifier(new LookAtIK(chain));

    /// <summary>Plant feet on the ground under them; see <see cref="FootPlanting"/>.</summary>
    public FootPlanting AddFootPlanting(string? hips = null) => AddModifier(new FootPlanting(hips));

    /// <summary>Parent a rigid object to a joint with a local offset — a sword in a hand, a helmet
    /// on a head. The object keeps following the joint wherever the animation takes it.</summary>
    public SimObject Attach(SimObject obj, string joint, Vector3 position = default, Quaternion? rotation = null)
        => SkeletonBinding.Attach(JointOrThrow(joint), obj, position, rotation ?? Quaternion.Identity);

    /// <summary>Make every skinned mesh under <paramref name="attachment"/> (armor, clothing, a
    /// second body part exported against the same joint names) deform with THIS skeleton.</summary>
    public SkeletonBinding.Report AttachSkinned(SimObject attachment)
        => SkeletonBinding.BindSkinnedMeshes(attachment, Owner ?? throw new InvalidOperationException(
               "AttachSkinned: the Animator is not attached to an object yet."), Rig);

    // ───────────────────────────────────────────────────────────── per frame

    public override void Update(double deltaTime) => Tick((float)deltaTime);

    /// <summary>Advance by <paramref name="dt"/> seconds, mix, write the pose and run modifiers.</summary>
    public void Tick(float dt)
    {
        var rig = EnsureRig();
        SyncLegacy();
        float sdt = dt * Speed;
        float fadeDt = MathF.Abs(sdt);

        for (int l = 0; l < _layers.Count; l++)
        {
            var layer = _layers[l];
            layer.AdvanceWeight(fadeDt);
            var acts = layer.Active;
            for (int i = 0; i < acts.Count; i++)
                acts[i].Advance(sdt, fadeDt);
        }
        DispatchEvents();
        for (int l = 0; l < _layers.Count; l++)
            _layers[l].Compact();

        Mix(rig);
        MixMorphs();   // [wyrdmark-assets]
        RunModifiers(dt);
    }

    /// <summary>Write the current mix into the joints without advancing time (then run modifiers
    /// with dt = 0).</summary>
    public void Evaluate()
    {
        var rig = EnsureRig();
        for (int l = 0; l < _layers.Count; l++)
            _layers[l].Compact();
        Mix(rig);
        MixMorphs();   // [wyrdmark-assets]
        RunModifiers(0f);
    }

    // ───────────────────────────────────────────────────────────── [wyrdmark-assets] morph weights
    // glTF "weights" channels: per active action, weighted like three's PropertyMixer (a total under 1 fills from the node's
    // initial weights), written into the node's MorphTargets, which re-blends its meshes only when a weight moved.
    private readonly Dictionary<AnimationClip, MorphTargets?[]> _morphBind = new(ReferenceEqualityComparer.Instance);
    private readonly List<MorphTargets> _morphTouched = new();
    private int _morphStamp;
    private bool _hasMorphClips;

    private MorphTargets?[] MorphBinding(AnimationClip clip)
    {
        if (_morphBind.TryGetValue(clip, out var b))
            return b;
        b = new MorphTargets?[clip.MorphChannels.Count];
        for (int k = 0; k < b.Length; k++)
        {
            var ch = clip.MorphChannels[k];
            var node = ch.Target != null && (Owner == null || Owner.Descendants().Contains(ch.Target)) ? ch.Target : null;
            node ??= Owner?.Descendants().FirstOrDefault(n => n.Name == ch.NodeName);
            b[k] = node?.GetComponent<MorphTargets>();
        }
        _morphBind[clip] = b;
        return b;
    }

    private void MixMorphs()
    {
        if (!_hasMorphClips)
            return;
        int stamp = ++_morphStamp;
        _morphTouched.Clear();
        for (int l = 0; l < _layers.Count; l++)
        {
            var layer = _layers[l];
            float lw = layer.EffectiveWeight;
            var acts = layer.Active;
            if (lw <= 0f)
                continue;
            for (int a = 0; a < acts.Count; a++)
            {
                var act = acts[a];
                if (act.Clip.MorphChannels.Count == 0)
                    continue;
                float w = act.EffectiveWeight * lw;
                if (w <= 0f)
                    continue;
                var binds = MorphBinding(act.Clip);
                for (int k = 0; k < binds.Length; k++)
                {
                    var mt = binds[k];
                    if (mt == null)
                        continue;
                    if (mt.MixStamp != stamp)
                    {
                        mt.MixStamp = stamp;
                        Array.Clear(mt.MixAcc);
                        mt.MixSum = 0f;
                        _morphTouched.Add(mt);
                    }
                    act.Clip.MorphChannels[k].Sampler.SampleInto(act.ClipTime, mt.MixTmp);
                    for (int i = 0; i < mt.MixAcc.Length; i++)
                        mt.MixAcc[i] += mt.MixTmp[i] * w;
                    mt.MixSum += w;
                }
            }
        }
        for (int i = 0; i < _morphTouched.Count; i++)
        {
            var mt = _morphTouched[i];
            float sum = mt.MixSum, rest = MathF.Max(0f, 1f - sum), div = MathF.Max(1f, sum);
            for (int k = 0; k < mt.Weights.Length; k++)
                mt.Weights[k] = (mt.MixAcc[k] + rest * mt.InitialWeights[k]) / div;
            mt.Apply();
        }
    }

    private void RunModifiers(float dt)
    {
        for (int i = 0; i < _modifiers.Count; i++)
            if (_modifiers[i].Enabled)
                _modifiers[i].Apply(this, dt);
    }

    private void SyncLegacy()
    {
        var a = _legacy;
        if (a == null || !ReferenceEquals(Base.Current, a) || !a.IsActive)
            return;
        var want = Loop ? LoopMode.Repeat : LoopMode.Once;
        if (a.Loop == want)
            return;
        a.Loop = want;
        a.ClampWhenFinished = true;
        if (want == LoopMode.Repeat && a.IsFinished)
            a.ClearFinished();
    }

    // ───────────────────────────────────────────────────────────── the mixer

    private const byte FlagT = 1, FlagR = 2, FlagS = 4;

    // result of the whole stack
    private Vector3[] _rT = Array.Empty<Vector3>(), _rS = Array.Empty<Vector3>();
    private Quaternion[] _rR = Array.Empty<Quaternion>();
    private byte[] _rFlags = Array.Empty<byte>();
    private int[] _rStamp = Array.Empty<int>();
    private int[] _touched = Array.Empty<int>();
    private int _touchedCount, _frameStamp;

    // what the previous mix wrote, so paths nobody drives any more go back to rest (three.js
    // restores a binding's original state when its last action deactivates)
    private int[] _prevTouched = Array.Empty<int>();
    private byte[] _prevFlags = Array.Empty<byte>();
    private int _prevTouchedCount;
    private bool _freezeReleased;

    // per-layer accumulators
    private Vector3[] _aT = Array.Empty<Vector3>(), _aS = Array.Empty<Vector3>();
    private Quaternion[] _aR = Array.Empty<Quaternion>();
    private float[] _awT = Array.Empty<float>(), _awR = Array.Empty<float>(), _awS = Array.Empty<float>();
    private int[] _aStamp = Array.Empty<int>();
    private int[] _layerTouched = Array.Empty<int>();
    private int _layerTouchedCount, _layerStamp;

    private void EnsureBuffers(int n)
    {
        if (_rT.Length >= n)
            return;
        int cap = Math.Max(16, n);
        Array.Resize(ref _rT, cap);
        Array.Resize(ref _rS, cap);
        Array.Resize(ref _rR, cap);
        Array.Resize(ref _rFlags, cap);
        Array.Resize(ref _rStamp, cap);
        Array.Resize(ref _touched, cap);
        Array.Resize(ref _prevTouched, cap);
        Array.Resize(ref _prevFlags, cap);
        Array.Resize(ref _aT, cap);
        Array.Resize(ref _aS, cap);
        Array.Resize(ref _aR, cap);
        Array.Resize(ref _awT, cap);
        Array.Resize(ref _awR, cap);
        Array.Resize(ref _awS, cap);
        Array.Resize(ref _aStamp, cap);
        Array.Resize(ref _layerTouched, cap);
    }

    /// <summary>
    /// Mix every layer into one pose and write it to the joints.
    ///
    /// <para>Per layer: actions accumulate into a weighted average (override) or a weighted sum of
    /// deltas (additive) — three.js's PropertyMixer arithmetic. The layer result is then combined
    /// with the stack below it by layer weight x mask. A joint path nobody drives is never written,
    /// so procedural code and other components can own it; a driven path whose total weight is
    /// under 1 fills the remainder from the REST pose, as three.js fills from the original state.</para>
    /// </summary>
    private void Mix(Rig rig)
    {
        EnsureBuffers(rig.Count);
        int frame = ++_frameStamp;
        _touchedCount = 0;
        var restT = rig.RestT;
        var restR = rig.RestR;
        var restS = rig.RestS;

        for (int l = 0; l < _layers.Count; l++)
        {
            var layer = _layers[l];
            float lw = layer.EffectiveWeight;
            var acts = layer.Active;
            if (lw <= 0f || acts.Count == 0)
                continue;
            bool additive = layer.Blend == LayerBlend.Additive;
            float[]? mask = layer.ResolveMask(rig);
            int ls = ++_layerStamp;
            _layerTouchedCount = 0;

            for (int a = 0; a < acts.Count; a++)
            {
                var act = acts[a];
                float w = act.EffectiveWeight;
                if (w <= 0f)
                    continue;
                var b = BindingFor(act, rig);
                float ct = act.ClipTime;
                var joints = b.Joint;
                var paths = b.Path;
                var samplers = b.Sampler;
                bool rel = b.RestRelative;

                for (int k = 0; k < b.Count; k++)
                {
                    int j = joints[k];
                    if (_aStamp[j] != ls)
                    {
                        _aStamp[j] = ls;
                        _awT[j] = 0f;
                        _awR[j] = 0f;
                        _awS[j] = 0f;
                        _layerTouched[_layerTouchedCount++] = j;
                    }
                    switch (paths[k])
                    {
                        case AnimationPath.Rotation:
                            {
                                var q = samplers[k].SampleQuaternion(ct);
                                if (rel)
                                    q = restR[j] * q;
                                if (additive)
                                {
                                    q = act.RefInvR[k] * q;
                                    if (w < 1f)
                                        q = Quaternion.Slerp(Quaternion.Identity, q, w);
                                    _aR[j] = _awR[j] == 0f ? q : _aR[j] * q;
                                }
                                else
                                {
                                    _aR[j] = _awR[j] == 0f ? q : Quaternion.Slerp(_aR[j], q, w / (_awR[j] + w));
                                }
                                _awR[j] += w;
                                break;
                            }
                        case AnimationPath.Translation:
                            {
                                var v = samplers[k].SampleVec3(ct);
                                if (rel)
                                    v = restT[j] + v;
                                if (additive)
                                {
                                    var d = (v - act.RefT[k]) * w;
                                    _aT[j] = _awT[j] == 0f ? d : _aT[j] + d;
                                }
                                else
                                {
                                    _aT[j] = _awT[j] == 0f ? v : Vector3.Lerp(_aT[j], v, w / (_awT[j] + w));
                                }
                                _awT[j] += w;
                                break;
                            }
                        default:
                            {
                                var v = samplers[k].SampleVec3(ct);
                                if (rel)
                                    v = restS[j] * v;
                                if (additive)
                                {
                                    var d = (v - act.RefS[k]) * w;
                                    _aS[j] = _awS[j] == 0f ? d : _aS[j] + d;
                                }
                                else
                                {
                                    _aS[j] = _awS[j] == 0f ? v : Vector3.Lerp(_aS[j], v, w / (_awS[j] + w));
                                }
                                _awS[j] += w;
                                break;
                            }
                    }
                }
            }

            // combine this layer with the stack below
            for (int i = 0; i < _layerTouchedCount; i++)
            {
                int j = _layerTouched[i];
                float m = mask != null ? lw * mask[j] : lw;
                if (m <= 0f)
                    continue;
                if (_rStamp[j] != frame)
                {
                    _rStamp[j] = frame;
                    _rFlags[j] = 0;
                    _rT[j] = restT[j];
                    _rR[j] = restR[j];
                    _rS[j] = restS[j];
                    _touched[_touchedCount++] = j;
                }
                if (additive)
                {
                    if (_awR[j] > 0f)
                    {
                        _rR[j] = _rR[j] * (m >= 1f ? _aR[j] : Quaternion.Slerp(Quaternion.Identity, _aR[j], m));
                        _rFlags[j] |= FlagR;
                    }
                    if (_awT[j] > 0f)
                    {
                        _rT[j] += _aT[j] * m;
                        _rFlags[j] |= FlagT;
                    }
                    if (_awS[j] > 0f)
                    {
                        _rS[j] += _aS[j] * m;
                        _rFlags[j] |= FlagS;
                    }
                }
                else
                {
                    if (_awR[j] > 0f)
                    {
                        float f = MathF.Min(_awR[j], 1f) * m;
                        _rR[j] = f >= 1f ? _aR[j] : Quaternion.Slerp(_rR[j], _aR[j], f);
                        _rFlags[j] |= FlagR;
                    }
                    if (_awT[j] > 0f)
                    {
                        float f = MathF.Min(_awT[j], 1f) * m;
                        _rT[j] = f >= 1f ? _aT[j] : Vector3.Lerp(_rT[j], _aT[j], f);
                        _rFlags[j] |= FlagT;
                    }
                    if (_awS[j] > 0f)
                    {
                        float f = MathF.Min(_awS[j], 1f) * m;
                        _rS[j] = f >= 1f ? _aS[j] : Vector3.Lerp(_rS[j], _aS[j], f);
                        _rFlags[j] |= FlagS;
                    }
                }
            }
        }

        for (int i = 0; i < _touchedCount; i++)
        {
            int j = _touched[i];
            byte fl = _rFlags[j];
            if (fl == 0)
                continue;
            var t = rig[j].Transform;
            if ((fl & FlagT) != 0)
                t.Position = _rT[j];
            if ((fl & FlagR) != 0)
            {
                t.Orientation = Quaternion.Normalize(_rR[j]);
                t.UseOrientation = true;
            }
            if ((fl & FlagS) != 0)
                t.Scale = _rS[j];
        }

        // Paths written last mix but not this one were released (their last action finished or
        // faded out, or their layer went to weight 0): put them back to rest once, so a one-shot on
        // a joint nothing else animates doesn't leave it stuck in its final frame.
        for (int i = 0; i < _prevTouchedCount; i++)
        {
            int j = _prevTouched[i];
            byte now = _rStamp[j] == frame ? _rFlags[j] : (byte)0;
            byte released = (byte)(_prevFlags[j] & ~now);
            _prevFlags[j] = 0;
            if (released == 0 || _freezeReleased)
                continue;
            var t = rig[j].Transform;
            if ((released & FlagT) != 0)
                t.Position = restT[j];
            if ((released & FlagR) != 0)
            {
                t.Orientation = restR[j];
                t.UseOrientation = true;
            }
            if ((released & FlagS) != 0)
                t.Scale = restS[j];
        }
        _freezeReleased = false;
        _prevTouchedCount = 0;
        for (int i = 0; i < _touchedCount; i++)
        {
            int j = _touched[i];
            if (_rFlags[j] == 0)
                continue;
            _prevFlags[j] = _rFlags[j];
            _prevTouched[_prevTouchedCount++] = j;
        }
    }

    // ───────────────────────────────────────────────────────────── binding

    private Rig EnsureRig()
    {
        var owner = _owner;
        if (_rig == null || (owner != null && !ReferenceEquals(_rig.Root, owner)))
        {
            _rig = new Rig(owner);
            foreach (var c in _clips.Values)
                AddTargets(_rig, c);
        }
        return _rig;
    }

    /// <summary>Re-scan the owner's hierarchy for joints added since the rig was built (rare: the
    /// rig already contains everything present at first use).</summary>
    public void RefreshRig() => EnsureRig().Refresh();

    // An animator that isn't attached to anything has no hierarchy to scan, so its joints are the
    // clips' own target nodes (the original standalone usage). An attached animator never adopts
    // foreign nodes: a clip whose targets live on ANOTHER skeleton binds here by joint name
    // instead — which is what makes playing one character's clips on another work.
    private static void AddTargets(Rig rig, AnimationClip clip)
    {
        if (rig.Root != null)
            return;
        foreach (var ch in clip.Channels)
            if (ch.Target != null && rig.IndexOf(ch.Target) < 0)
                rig.Add(ch.Target);
    }

    private ClipBinding BindingFor(AnimationAction act, Rig rig)
    {
        var layer = act.Layer;
        bool additive = layer.Blend == LayerBlend.Additive;
        var b = act.Binding;
        if (b != null && b.RigVersion == rig.Version && act.BoundAdditive == additive
            && (!additive || act.BoundReference == layer.AdditiveReference))
            return b;

        if (!_bindings.TryGetValue(act.Clip, out b) || b.RigVersion != rig.Version)
        {
            AddTargets(rig, act.Clip);
            b = Bind(act.Clip, rig);
            _bindings[act.Clip] = b;
        }
        act.Binding = b;
        act.BoundAdditive = additive;
        act.BoundReference = layer.AdditiveReference;
        if (additive)
            ComputeAdditiveReference(act, b, rig, layer.AdditiveReference);
        return b;
    }

    private ClipBinding Bind(AnimationClip clip, Rig rig)
    {
        var joints = new List<int>(clip.Channels.Count);
        var paths = new List<AnimationPath>(clip.Channels.Count);
        var samplers = new List<AnimationSampler>(clip.Channels.Count);
        List<string>? missing = null;
        foreach (var ch in clip.Channels)
        {
            int j = ch.Target != null ? rig.IndexOf(ch.Target) : -1;
            if (j < 0)
                j = rig.IndexOf(ch.JointName);
            if (j < 0)
            {
                (missing ??= new()).Add(ch.JointName);
                continue;
            }
            if (ch.Sampler.KeyCount == 0)
                continue;
            joints.Add(j);
            paths.Add(ch.Path);
            samplers.Add(ch.Sampler);
        }
        if (missing != null)
            Console.Error.WriteLine($"[anim] clip '{clip.Name}' on '{Owner?.Name}': no joint(s) " +
                                    $"{string.Join(", ", missing.Distinct())} — those channels are ignored.");
        return new ClipBinding
        {
            RigVersion = rig.Version,
            Count = joints.Count,
            Joint = joints.ToArray(),
            Path = paths.ToArray(),
            Sampler = samplers.ToArray(),
            RestRelative = clip.RestRelative,
        };
    }

    private static void ComputeAdditiveReference(AnimationAction act, ClipBinding b, Rig rig, AdditiveReference reference)
    {
        if (act.RefInvR.Length < b.Count)
        {
            act.RefInvR = new Quaternion[b.Count];
            act.RefT = new Vector3[b.Count];
            act.RefS = new Vector3[b.Count];
        }
        for (int k = 0; k < b.Count; k++)
        {
            int j = b.Joint[k];
            if (reference == AdditiveReference.RestPose)
            {
                act.RefInvR[k] = Quaternion.Inverse(rig.RestR[j]);
                act.RefT[k] = rig.RestT[j];
                act.RefS[k] = rig.RestS[j];
                continue;
            }
            var s = b.Sampler[k];
            switch (b.Path[k])
            {
                case AnimationPath.Rotation:
                    {
                        var q = s.SampleQuaternion(0f);
                        if (b.RestRelative)
                            q = rig.RestR[j] * q;
                        act.RefInvR[k] = Quaternion.Inverse(Quaternion.Normalize(q));
                        break;
                    }
                case AnimationPath.Translation:
                    {
                        var v = s.SampleVec3(0f);
                        act.RefT[k] = b.RestRelative ? rig.RestT[j] + v : v;
                        break;
                    }
                default:
                    {
                        var v = s.SampleVec3(0f);
                        act.RefS[k] = b.RestRelative ? rig.RestS[j] * v : v;
                        break;
                    }
            }
        }
    }

    internal AnimationClip ClipOrPlaceholder(string name)
    {
        if (_clips.TryGetValue(name, out var clip))
            return clip;
        WarnMissing(name);
        // An empty clip keeps the caller's code path alive: a one-shot finishes at once, a loop does nothing.
        clip = new AnimationClip(name, new List<AnimationChannel>(), 0f);
        _clips[name] = clip;
        return clip;
    }

    private void WarnMissing(string name)
        => Console.Error.WriteLine(
            $"[anim] no clip '{name}' on '{Owner?.Name}'. Have: {string.Join(", ", _clips.Keys)}");

    // ───────────────────────────────────────────────────────────── events (deferred)

    private const byte EvMarker = 0, EvCallback = 1, EvLooped = 2, EvFinished = 3;

    private struct PendingEvent
    {
        public AnimationAction Action;
        public Action<AnimationAction>? Callback;
        public string? Marker;
        public byte Kind;
    }

    private PendingEvent[] _events = new PendingEvent[16];
    private int _eventCount;

    private void Queue(AnimationAction a, byte kind, string? marker, Action<AnimationAction>? cb)
    {
        if (_eventCount == _events.Length)
            Array.Resize(ref _events, _events.Length * 2);
        _events[_eventCount++] = new PendingEvent { Action = a, Kind = kind, Marker = marker, Callback = cb };
    }

    internal void QueueMarker(AnimationAction a, string marker) => Queue(a, EvMarker, marker, null);
    internal void QueueCallback(AnimationAction a, Action<AnimationAction> cb) => Queue(a, EvCallback, null, cb);
    internal void QueueLooped(AnimationAction a) => Queue(a, EvLooped, null, null);
    internal void QueueFinished(AnimationAction a) => Queue(a, EvFinished, null, null);

    // Callbacks run after EVERY action has advanced, so one that starts or stops actions can't
    // corrupt the iteration — and runs before the mix, so a follow-up it starts shows this frame.
    private void DispatchEvents()
    {
        if (_eventCount == 0)
            return;
        int n = _eventCount;
        try
        {
            for (int i = 0; i < n; i++)
            {
                ref var e = ref _events[i];
                switch (e.Kind)
                {
                    case EvMarker:
                        MarkerReached?.Invoke(e.Action, e.Marker!);
                        break;
                    case EvCallback:
                        e.Callback!(e.Action);
                        break;
                    case EvLooped:
                        e.Action.RaiseLooped();
                        ActionLooped?.Invoke(e.Action);
                        break;
                    case EvFinished:
                        e.Action.RaiseFinished();
                        ActionFinished?.Invoke(e.Action);
                        break;
                }
            }
        }
        finally
        {
            // Anything queued while dispatching (a callback ticking another animator) keeps its slot.
            int extra = _eventCount - n;
            if (extra > 0)
                Array.Copy(_events, n, _events, 0, extra);
            Array.Clear(_events, Math.Max(extra, 0), n);
            _eventCount = Math.Max(extra, 0);
        }
    }

    private sealed class AnimatorData : IComponentData
    {
        public string Name { get; set; } = "animator";
        public void SetFromJson(System.Text.Json.JsonElement json)
        {
        }
    }
}

/// <summary>Something that adjusts the pose after the <see cref="Animator"/> has mixed it — IK,
/// look-at, foot planting, procedural overlays. Runs every update in the order added.</summary>
public interface IPoseModifier
{
    bool Enabled
    {
        get;
    }
    void Apply(Animator animator, float dt);
}

internal sealed class DelegateModifier : IPoseModifier
{
    private readonly Action<Animator, float> _fn;
    public DelegateModifier(Action<Animator, float> fn) => _fn = fn;
    public bool Enabled => true;
    public void Apply(Animator animator, float dt) => _fn(animator, dt);
}
