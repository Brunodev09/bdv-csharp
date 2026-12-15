using System.Runtime.CompilerServices;
using BdvEngine.Dom;
using BdvEngine.Three;

namespace BdvEngine;

/// <summary>
/// The web plugin inside a <see cref="GameScene"/>: an HTML/CSS layer (<see cref="UseDom"/>) and a three.js scene
/// (<see cref="UseThree"/>), both released when the scene stops.
/// <code>
/// public override void Create()
/// {
///     var dom = this.UseDom();
///     dom.Css(".hud-bar { position: fixed; left: 16px; top: 16px; color: #ffd27a; }");
///     dom.MountHtml("&lt;div class='hud-bar'&gt;THE FLAME 88 / 100&lt;/div&gt;");
///
///     var three = this.UseThree();
///     three.scene.add(new Mesh(new BoxGeometry(1, 1, 1), new MeshStandardMaterial { color = 0xc95a30 }));
/// }
/// </code>
/// </summary>
public static class GameSceneWebExtensions
{
    private static readonly ConditionalWeakTable<GameScene, SceneDom> Doms = new();
    private static readonly ConditionalWeakTable<GameScene, ThreeApp> Threes = new();

    /// <summary>The scene's part of the page: a container in <c>document.body</c> for its HTML and CSS. The page is
    /// one document for the whole game, drawn once a frame in the HUD pass of the lowest scene that uses it (above
    /// that scene's <see cref="GameScene.Ui"/>, under the scenes above). The container goes when the scene stops.
    /// </summary>
    public static SceneDom UseDom(this GameScene scene)
    {
        if (Doms.TryGetValue(scene, out var dom) && dom.IsMounted)
            return dom;
        dom = new SceneDom(scene);
        Doms.AddOrUpdate(scene, dom);
        scene.AddHudLayer(RenderPage);
        scene.AddCleanup(() =>
        {
            dom.Unmount();
            Doms.Remove(scene);
        });
        return dom;
    }

    /// <summary>
    /// A three.js app for the scene, as <c>ThreeApp.Run</c> gives a sketch: a ready <c>scene</c>, <c>camera</c> and
    /// <c>renderer</c> drawn into the game's world every frame the scene is active (paused with it, hidden while it
    /// sleeps). While it runs, its camera is the world's camera. Its <c>onFrame</c> and <c>onHud</c> callbacks run
    /// with the scene; everything it made leaves the world when the scene stops.
    /// <para>The engine draws its picture together with the scene's own objects (<c>Add.*</c>): the renderer's
    /// <c>screenThroughEngine</c> is on. Each side lights its own materials: three.js lights light three.js meshes,
    /// engine lights (<c>Add.Light</c>) light the scene's own objects. Turn <c>screenThroughEngine</c> off for a scene
    /// that is three.js only and should rasterise exactly as Chrome does (it then covers the window, as a WebGL canvas
    /// does).</para>
    /// </summary>
    public static ThreeApp UseThree(this GameScene scene)
    {
        if (Threes.TryGetValue(scene, out var app))
            return app;
        app = ThreeApp.ForScene(scene.World);
        app.renderer.AttachParent = scene.Root;
        app.renderer.screenThroughEngine = true;
        Threes.AddOrUpdate(scene, app);
        var three = app;
        scene.Timers.EveryFrame(dt => three.Frame(dt));
        scene.AddHudLayer(() =>
        {
            three.RunHud();
            RenderPage();
        });
        scene.AddCleanup(() =>
        {
            three.Release();
            Threes.Remove(scene);
        });
        return app;
    }

    // a ThreeApp draws the page in its HUD pass (DOM.autoRender); scenes do the same, once a frame between them
    private static void RenderPage()
    {
        if (DOM.autoRender)
            DOM.RenderOnce();
    }
}

/// <summary>A scene's part of the page (<see cref="GameSceneWebExtensions.UseDom"/>).</summary>
public sealed class SceneDom
{
    internal SceneDom(GameScene scene)
    {
        Root = DOM.document.createElement("div");
        Root.setAttribute("data-scene", scene.SceneKey);
        DOM.document.body.appendChild(Root);
    }

    /// <summary>The scene's container (<c>&lt;div data-scene="SceneKey"&gt;</c> in the body): scope CSS with
    /// <c>[data-scene="HudScene"] .bar</c>.</summary>
    public HTMLElement Root
    {
        get;
    }

    /// <summary>Is the container still in the page (false once the scene stopped)?</summary>
    public bool IsMounted
    {
        get; private set;
    } = true;

    /// <summary>Add <paramref name="html"/> at the end of the scene's container; returns the first element it made
    /// (null for text only).</summary>
    public Element? MountHtml(string html)
    {
        int before = Root.childElementCount;
        Root.insertAdjacentHTML("beforeend", html);
        bool madeAnElement = Root.childElementCount > before;
        return madeAnElement ? Root.children[before] : null;
    }

    /// <summary>Add CSS rules (a <c>&lt;style&gt;</c> in the scene's container: they go with it).</summary>
    public SceneDom Css(string css)
    {
        var style = DOM.document.createElement("style");
        style.textContent = css;
        Root.appendChild(style);
        return this;
    }

    /// <summary>The first element under the scene's container matching <paramref name="selector"/>.</summary>
    public Element? Query(string selector) => Root.querySelector(selector);

    internal void Unmount()
    {
        if (!IsMounted)
            return;
        IsMounted = false;
        Root.remove();
    }
}
