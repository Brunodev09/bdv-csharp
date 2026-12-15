using System;
using System.Numerics;

namespace BdvEngine;

/// <summary>
/// The single author-facing surface for a level (Q3 = Option B). Wraps a pure <see cref="Scene"/>
/// (the node graph) and owns the <see cref="Camera"/> (and, in BdvEngine, the environment).
/// (2026-11-17, BdvEngine.Core: this half is the world without a renderer — what a dedicated server has. The fluent
/// Add / Load / LoadScene / Pick / lights helpers and <c>Environment</c> are BdvEngine's, World.Rendering.cs.) Objects
/// are added fluently and just render — no manual scene pumping, no per-object id bookkeeping:
/// <code>
/// World.Add(Primitives.Cube()).At(0, 1, 0).Material(Materials.Standard(Color.Red));
/// </code>
/// </summary>
public sealed class World
{
    public Scene Scene { get; } = new();
    public Camera Camera { get; } = new();
    /// <summary>The renderer's environment (sun, sky, fog) — BdvEngine's <c>World.Environment</c>; a dedicated server never makes one.</summary>
    internal object? EnvironmentSlot;

    private int _nextId = 1;

    public World() => Scene.World = this;   // the scene tree reaches its world (camera, environment) through this

    /// <summary>Path of the most recent <see cref="LoadScene"/>, and the container it produced —
    /// what the editor's Save button writes back to. Null until a scene file is loaded (a purely
    /// code-built world has nowhere to save to until you name a file).</summary>
    public string? LoadedScenePath
    {
        get; internal set;
    }
    public SimObject? LoadedSceneRoot
    {
        get; internal set;
    }

    /// <summary>Hand out the next object id — for code building objects outside the fluent Add
    /// helpers (the editor duplicating a node, a prefab instancing itself).</summary>
    public int NextId() => _nextId++;
}
