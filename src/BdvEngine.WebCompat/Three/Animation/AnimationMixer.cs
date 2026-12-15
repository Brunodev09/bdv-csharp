namespace BdvEngine.Three;

/// <summary>
/// three.js <c>AnimationMixer</c>: the player for animations on a particular object in the scene. Actions are
/// created with <see cref="clipAction(AnimationClip, Object3D?, int?)"/> and advanced by <see cref="update"/>;
/// dispatches <c>'loop'</c> (<see cref="Event.action"/>, <see cref="Event.loopDelta"/>) and <c>'finished'</c>
/// (<see cref="Event.action"/>, <see cref="Event.direction"/>) events.
/// </summary>
public class AnimationMixer : EventDispatcher
{
    private static readonly Float32Array _controlInterpolantsResultBuffer = new(1);

    internal readonly Object3D _root;
    internal int _accuIndex;
    /// <summary>Global mixer time in seconds (starts at 0 when the mixer is created).</summary>
    public double time;
    /// <summary>Scale factor for the global mixer time.</summary>
    public double timeScale;

    private sealed class ActionsForClip
    {
        public readonly List<AnimationAction> knownActions = new();
        public readonly OrderedDictionary<string, AnimationAction> actionByRoot = new();
    }

    // memory manager
    internal List<AnimationAction> _actions = null!; // 'nActiveActions' followed by inactive ones
    internal int _nActiveActions;
    private OrderedDictionary<string, ActionsForClip> _actionsByClip = null!;
    internal List<PropertyMixer> _bindings = null!; // 'nActiveBindings' followed by inactive ones
    internal int _nActiveBindings;
    private OrderedDictionary<string, OrderedDictionary<string, PropertyMixer>> _bindingsByRootAndName = null!; // inside: Map< name, PropertyMixer >
    internal List<Interpolant> _controlInterpolants = null!; // same game as above
    internal int _nActiveControlInterpolants;

    /// <summary>Memory-manager statistics (three's <c>mixer.stats</c>).</summary>
    public MixerStats stats = null!;

    public sealed class MixerStats
    {
        private readonly AnimationMixer _m;
        internal MixerStats(AnimationMixer m)
        {
            _m = m;
            actions = new(() => _m._actions.Count, () => _m._nActiveActions);
            bindings = new(() => _m._bindings.Count, () => _m._nActiveBindings);
            controlInterpolants = new(() => _m._controlInterpolants.Count, () => _m._nActiveControlInterpolants);
        }
        public readonly Counter actions, bindings, controlInterpolants;
        public sealed class Counter
        {
            private readonly Func<int> _total, _inUse;
            internal Counter(Func<int> total, Func<int> inUse)
            {
                _total = total;
                _inUse = inUse;
            }
            public int total => _total();
            public int inUse => _inUse();
        }
    }

    public AnimationMixer(Object3D root)
    {
        _root = root;
        _initMemoryManager();
        _accuIndex = 0;
        time = 0;
        timeScale = 1.0;
    }

    private void _bindAction(AnimationAction action, AnimationAction? prototypeAction)
    {
        var root = action._localRoot ?? _root;
        var tracks = action._clip.tracks;
        int nTracks = tracks.Count;
        var bindings = action._propertyBindings;
        var interpolants = action._interpolants;
        string rootUuid = root.uuid;
        var bindingsByRoot = _bindingsByRootAndName;

        if (!bindingsByRoot.TryGetValue(rootUuid, out var bindingsByName))
        {
            bindingsByName = new OrderedDictionary<string, PropertyMixer>();
            bindingsByRoot[rootUuid] = bindingsByName;
        }

        for (int i = 0; i != nTracks; ++i)
        {
            var track = tracks[i];
            string trackName = track.name;

            if (bindingsByName.TryGetValue(trackName, out var binding))
            {
                ++binding.referenceCount;
                bindings[i] = binding;
            }
            else
            {
                binding = bindings[i];
                if (binding != null)
                {
                    // existing binding, make sure the cache knows
                    if (binding._cacheIndex == null)
                    {
                        ++binding.referenceCount;
                        _addInactiveBinding(binding, rootUuid, trackName);
                    }
                    continue;
                }

                var path = prototypeAction?._propertyBindings[i]?.binding.parsedPath;
                binding = new PropertyMixer(PropertyBinding.create(root, trackName, path), track.ValueTypeName, track.getValueSize());
                ++binding.referenceCount;
                _addInactiveBinding(binding, rootUuid, trackName);
                bindings[i] = binding;
            }

            interpolants[i].resultBuffer = binding.buffer;
        }
    }

    internal void _activateAction(AnimationAction action)
    {
        if (!_isActiveAction(action))
        {
            if (action._cacheIndex == null)
            {
                // this action has been forgotten by the cache, but the user appears to be still using it -> rebind
                string rootUuid = (action._localRoot ?? _root).uuid, clipUuid = action._clip.uuid;
                _actionsByClip.TryGetValue(clipUuid, out var actionsForClip);
                _bindAction(action, actionsForClip != null && actionsForClip.knownActions.Count > 0 ? actionsForClip.knownActions[0] : null);
                _addInactiveAction(action, clipUuid, rootUuid);
            }

            var bindings = action._propertyBindings;
            // increment reference counts / sort out state
            for (int i = 0, n = bindings.Length; i != n; ++i)
            {
                var binding = bindings[i]!;
                if (binding.useCount++ == 0)
                {
                    _lendBinding(binding);
                    binding.saveOriginalState();
                }
            }

            _lendAction(action);
        }
    }

    internal void _deactivateAction(AnimationAction action)
    {
        if (_isActiveAction(action))
        {
            var bindings = action._propertyBindings;
            // decrement reference counts / sort out state
            for (int i = 0, n = bindings.Length; i != n; ++i)
            {
                var binding = bindings[i]!;
                if (--binding.useCount == 0)
                {
                    binding.restoreOriginalState();
                    _takeBackBinding(binding);
                }
            }
            _takeBackAction(action);
        }
    }

    // Memory manager

    private void _initMemoryManager()
    {
        _actions = new List<AnimationAction>(); // 'nActiveActions' followed by inactive ones
        _nActiveActions = 0;
        _actionsByClip = new OrderedDictionary<string, ActionsForClip>();
        // inside:
        // {
        //   knownActions: Array< AnimationAction > - used as prototypes
        //   actionByRoot: AnimationAction - lookup
        // }

        _bindings = new List<PropertyMixer>(); // 'nActiveBindings' followed by inactive ones
        _nActiveBindings = 0;
        _bindingsByRootAndName = new OrderedDictionary<string, OrderedDictionary<string, PropertyMixer>>(); // inside: Map< name, PropertyMixer >

        _controlInterpolants = new List<Interpolant>(); // same game as above
        _nActiveControlInterpolants = 0;

        stats = new MixerStats(this);
    }

    // Memory management for AnimationAction objects

    internal bool _isActiveAction(AnimationAction action)
    {
        var index = action._cacheIndex;
        return index != null && index < _nActiveActions;
    }

    private void _addInactiveAction(AnimationAction action, string clipUuid, string rootUuid)
    {
        var actions = _actions;
        var actionsByClip = _actionsByClip;

        if (!actionsByClip.TryGetValue(clipUuid, out var actionsForClip))
        {
            actionsForClip = new ActionsForClip();
            actionsForClip.knownActions.Add(action);
            action._byClipCacheIndex = 0;
            actionsByClip[clipUuid] = actionsForClip;
        }
        else
        {
            var knownActions = actionsForClip.knownActions;
            action._byClipCacheIndex = knownActions.Count;
            knownActions.Add(action);
        }

        action._cacheIndex = actions.Count;
        actions.Add(action);

        actionsForClip.actionByRoot[rootUuid] = action;
    }

    private void _removeInactiveAction(AnimationAction action)
    {
        var actions = _actions;
        var lastInactiveAction = actions[actions.Count - 1];
        int cacheIndex = action._cacheIndex!.Value;

        lastInactiveAction._cacheIndex = cacheIndex;
        actions[cacheIndex] = lastInactiveAction;
        actions.RemoveAt(actions.Count - 1);

        action._cacheIndex = null;

        string clipUuid = action._clip.uuid;
        var actionsByClip = _actionsByClip;
        var actionsForClip = actionsByClip[clipUuid];
        var knownActionsForClip = actionsForClip.knownActions;
        var lastKnownAction = knownActionsForClip[knownActionsForClip.Count - 1];
        int byClipCacheIndex = action._byClipCacheIndex!.Value;

        lastKnownAction._byClipCacheIndex = byClipCacheIndex;
        knownActionsForClip[byClipCacheIndex] = lastKnownAction;
        knownActionsForClip.RemoveAt(knownActionsForClip.Count - 1);

        action._byClipCacheIndex = null;

        var actionByRoot = actionsForClip.actionByRoot;
        string rootUuid = (action._localRoot ?? _root).uuid;
        actionByRoot.Remove(rootUuid);

        if (knownActionsForClip.Count == 0)
            actionsByClip.Remove(clipUuid);

        _removeInactiveBindingsForAction(action);
    }

    private void _removeInactiveBindingsForAction(AnimationAction action)
    {
        var bindings = action._propertyBindings;
        for (int i = 0, n = bindings.Length; i != n; ++i)
        {
            var binding = bindings[i]!;
            if (--binding.referenceCount == 0)
                _removeInactiveBinding(binding);
        }
    }

    private void _lendAction(AnimationAction action)
    {
        // [ active actions |  inactive actions  ]
        // [  active actions >| inactive actions ]
        //                 s        a
        //                  <-swap->
        //                 a        s
        var actions = _actions;
        int prevIndex = action._cacheIndex!.Value;
        int lastActiveIndex = _nActiveActions++;
        var firstInactiveAction = actions[lastActiveIndex];

        action._cacheIndex = lastActiveIndex;
        actions[lastActiveIndex] = action;

        firstInactiveAction._cacheIndex = prevIndex;
        actions[prevIndex] = firstInactiveAction;
    }

    private void _takeBackAction(AnimationAction action)
    {
        // [  active actions  | inactive actions ]
        // [ active actions |< inactive actions  ]
        //        a        s
        //         <-swap->
        //        s        a
        var actions = _actions;
        int prevIndex = action._cacheIndex!.Value;
        int firstInactiveIndex = --_nActiveActions;
        var lastActiveAction = actions[firstInactiveIndex];

        action._cacheIndex = firstInactiveIndex;
        actions[firstInactiveIndex] = action;

        lastActiveAction._cacheIndex = prevIndex;
        actions[prevIndex] = lastActiveAction;
    }

    // Memory management for PropertyMixer objects

    private void _addInactiveBinding(PropertyMixer binding, string rootUuid, string trackName)
    {
        var bindingsByRoot = _bindingsByRootAndName;
        var bindings = _bindings;

        if (!bindingsByRoot.TryGetValue(rootUuid, out var bindingByName))
        {
            bindingByName = new OrderedDictionary<string, PropertyMixer>();
            bindingsByRoot[rootUuid] = bindingByName;
        }

        bindingByName[trackName] = binding;

        binding._cacheIndex = bindings.Count;
        bindings.Add(binding);
    }

    private void _removeInactiveBinding(PropertyMixer binding)
    {
        var bindings = _bindings;
        var propBinding = binding.binding;
        string rootUuid = propBinding.rootNode.uuid, trackName = propBinding.path;
        var bindingsByRoot = _bindingsByRootAndName;
        bindingsByRoot.TryGetValue(rootUuid, out var bindingByName);
        var lastInactiveBinding = bindings[bindings.Count - 1];
        int cacheIndex = binding._cacheIndex!.Value;

        lastInactiveBinding._cacheIndex = cacheIndex;
        bindings[cacheIndex] = lastInactiveBinding;
        bindings.RemoveAt(bindings.Count - 1);

        if (bindingByName != null)
        {
            bindingByName.Remove(trackName);
            if (bindingByName.Count == 0)
                bindingsByRoot.Remove(rootUuid);
        }
    }

    private void _lendBinding(PropertyMixer binding)
    {
        var bindings = _bindings;
        int prevIndex = binding._cacheIndex!.Value;
        int lastActiveIndex = _nActiveBindings++;
        var firstInactiveBinding = bindings[lastActiveIndex];

        binding._cacheIndex = lastActiveIndex;
        bindings[lastActiveIndex] = binding;

        firstInactiveBinding._cacheIndex = prevIndex;
        bindings[prevIndex] = firstInactiveBinding;
    }

    private void _takeBackBinding(PropertyMixer binding)
    {
        var bindings = _bindings;
        int prevIndex = binding._cacheIndex!.Value;
        int firstInactiveIndex = --_nActiveBindings;
        var lastActiveBinding = bindings[firstInactiveIndex];

        binding._cacheIndex = firstInactiveIndex;
        bindings[firstInactiveIndex] = binding;

        lastActiveBinding._cacheIndex = prevIndex;
        bindings[prevIndex] = lastActiveBinding;
    }

    // Memory management of Interpolants for weight and time scale

    internal Interpolant _lendControlInterpolant()
    {
        var interpolants = _controlInterpolants;
        int lastActiveIndex = _nActiveControlInterpolants++;
        Interpolant interpolant;
        if (lastActiveIndex < interpolants.Count)
            interpolant = interpolants[lastActiveIndex];
        else
        {
            interpolant = new LinearInterpolant(new Float32Array(2), new Float32Array(2), 1, _controlInterpolantsResultBuffer);
            interpolant.__cacheIndex = lastActiveIndex;
            interpolants.Add(interpolant);
        }
        return interpolant;
    }

    internal void _takeBackControlInterpolant(Interpolant interpolant)
    {
        var interpolants = _controlInterpolants;
        int prevIndex = interpolant.__cacheIndex;
        int firstInactiveIndex = --_nActiveControlInterpolants;
        var lastActiveInterpolant = interpolants[firstInactiveIndex];

        interpolant.__cacheIndex = firstInactiveIndex;
        interpolants[firstInactiveIndex] = interpolant;

        lastActiveInterpolant.__cacheIndex = prevIndex;
        interpolants[prevIndex] = lastActiveInterpolant;
    }

    // return an action for a clip optionally using a custom root target object (this method allocates a lot of
    // dynamic memory in case a previously unknown clip/root combination is specified)

    /// <summary>Returns the (cached or new) action for <paramref name="clip"/> on <paramref name="optionalRoot"/> (the
    /// mixer's root by default) with <paramref name="blendMode"/> (the clip's by default).</summary>
    public AnimationAction clipAction(AnimationClip clip, Object3D? optionalRoot = null, int? blendMode = null)
        => _clipAction(clip, clip.uuid, optionalRoot, blendMode)!;

    /// <summary>Returns the action for the clip named <paramref name="clipName"/> in <c>root.animations</c>, or null.</summary>
    public AnimationAction? clipAction(string clipName, Object3D? optionalRoot = null, int? blendMode = null)
    {
        var root = optionalRoot ?? _root;
        var clipObject = AnimationClip.findByName(root, clipName);
        return _clipAction(clipObject, clipObject != null ? clipObject.uuid : clipName, optionalRoot, blendMode);
    }

    private AnimationAction? _clipAction(AnimationClip? clipObject, string clipUuid, Object3D? optionalRoot, int? blendMode)
    {
        var root = optionalRoot ?? _root;
        string rootUuid = root.uuid;
        _actionsByClip.TryGetValue(clipUuid, out var actionsForClip);
        AnimationAction? prototypeAction = null;

        if (blendMode == null)
        {
            if (clipObject != null)
                blendMode = clipObject.blendMode;
            else
                blendMode = THREE.NormalAnimationBlendMode;
        }

        if (actionsForClip != null)
        {
            if (actionsForClip.actionByRoot.TryGetValue(rootUuid, out var existingAction) && existingAction.blendMode == blendMode)
                return existingAction;

            // we know the clip, so we don't have to parse all the bindings again but can just copy
            prototypeAction = actionsForClip.knownActions[0];

            // also, take the clip from the prototype action
            clipObject ??= prototypeAction._clip;
        }

        // clip must be known when specified via string
        if (clipObject == null)
            return null;

        // allocate all resources required to run it
        var newAction = new AnimationAction(this, clipObject, optionalRoot, blendMode);
        _bindAction(newAction, prototypeAction);

        // and make the action known to the memory manager
        _addInactiveAction(newAction, clipUuid, rootUuid);

        return newAction;
    }

    /// <summary>Returns an existing action for the clip (or clip name) on the root, or null.</summary>
    public AnimationAction? existingAction(AnimationClip clip, Object3D? optionalRoot = null) => _existingAction(clip.uuid, optionalRoot);

    public AnimationAction? existingAction(string clipName, Object3D? optionalRoot = null)
    {
        var root = optionalRoot ?? _root;
        var clipObject = AnimationClip.findByName(root, clipName);
        return _existingAction(clipObject != null ? clipObject.uuid : clipName, optionalRoot);
    }

    private AnimationAction? _existingAction(string clipUuid, Object3D? optionalRoot)
    {
        var root = optionalRoot ?? _root;
        if (_actionsByClip.TryGetValue(clipUuid, out var actionsForClip))
            return actionsForClip.actionByRoot.TryGetValue(root.uuid, out var a) ? a : null;
        return null;
    }

    /// <summary>Deactivates all previously scheduled actions on this mixer.</summary>
    public AnimationMixer stopAllAction()
    {
        var actions = _actions;
        int nActions = _nActiveActions;
        for (int i = nActions - 1; i >= 0; --i)
            actions[i].stop();
        return this;
    }

    /// <summary>Advances the global mixer time and updates the animation.</summary>
    public AnimationMixer update(double deltaTime)
    {
        deltaTime *= timeScale;

        var actions = _actions;
        int nActions = _nActiveActions;
        double t = time += deltaTime;
        double timeDirection = JsMath.sign(deltaTime);
        int accuIndex = _accuIndex ^= 1;

        // run active actions
        for (int i = 0; i != nActions; ++i)
        {
            var action = actions[i];
            action._update(t, deltaTime, timeDirection, accuIndex);
        }

        // update scene graph
        var bindings = _bindings;
        int nBindings = _nActiveBindings;
        for (int i = 0; i != nBindings; ++i)
            bindings[i].apply(accuIndex);

        return this;
    }

    /// <summary>Sets the global mixer time and updates the animation (all action times are reset to 0 first).</summary>
    public AnimationMixer setTime(double time)
    {
        this.time = 0; // Zero out time attribute for AnimationMixer object;
        for (int i = 0; i < _actions.Count; i++)
            _actions[i].time = 0; // Zero out time attribute for all associated AnimationAction objects.
        return update(time); // Update used to set exact time. Returns "this" AnimationMixer object.
    }

    /// <summary>The object whose animations this mixer plays.</summary>
    public Object3D getRoot() => _root;

    /// <summary>Frees all resources allocated for <paramref name="clip"/>.</summary>
    public void uncacheClip(AnimationClip clip)
    {
        var actions = _actions;
        string clipUuid = clip.uuid;
        var actionsByClip = _actionsByClip;

        if (actionsByClip.TryGetValue(clipUuid, out var actionsForClip))
        {
            // note: just calling _removeInactiveAction would mess up the iteration state and also require updating
            // the state we can just throw away
            var actionsToRemove = actionsForClip.knownActions;
            for (int i = 0, n = actionsToRemove.Count; i != n; ++i)
            {
                var action = actionsToRemove[i];
                _deactivateAction(action);

                int cacheIndex = action._cacheIndex!.Value;
                var lastInactiveAction = actions[actions.Count - 1];

                action._cacheIndex = null;
                action._byClipCacheIndex = null;

                lastInactiveAction._cacheIndex = cacheIndex;
                actions[cacheIndex] = lastInactiveAction;
                actions.RemoveAt(actions.Count - 1);

                _removeInactiveBindingsForAction(action);
            }
            actionsByClip.Remove(clipUuid);
        }
    }

    /// <summary>Frees all resources allocated for <paramref name="root"/>.</summary>
    public void uncacheRoot(Object3D root)
    {
        string rootUuid = root.uuid;
        var actionsByClip = _actionsByClip;

        foreach (var clipUuid in actionsByClip.Keys.ToList())
        {
            if (!actionsByClip.TryGetValue(clipUuid, out var afc))
                continue;
            if (afc.actionByRoot.TryGetValue(rootUuid, out var action))
            {
                _deactivateAction(action);
                _removeInactiveAction(action);
            }
        }

        var bindingsByRoot = _bindingsByRootAndName;
        if (bindingsByRoot.TryGetValue(rootUuid, out var bindingByName))
        {
            foreach (var trackName in bindingByName.Keys.ToList())
            {
                if (!bindingByName.TryGetValue(trackName, out var binding))
                    continue;
                binding.restoreOriginalState();
                _removeInactiveBinding(binding);
            }
        }
    }

    /// <summary>Frees all resources allocated for the action of <paramref name="clip"/> on the root.</summary>
    public void uncacheAction(AnimationClip clip, Object3D? optionalRoot = null)
    {
        var action = existingAction(clip, optionalRoot);
        if (action != null)
        {
            _deactivateAction(action);
            _removeInactiveAction(action);
        }
    }

    public void uncacheAction(string clipName, Object3D? optionalRoot = null)
    {
        var action = existingAction(clipName, optionalRoot);
        if (action != null)
        {
            _deactivateAction(action);
            _removeInactiveAction(action);
        }
    }
}
