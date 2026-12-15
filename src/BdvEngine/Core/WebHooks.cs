using BdvEngine.Dev;

namespace BdvEngine;

/// <summary>
/// Every place where the core engine calls into the opt-in web plugin (BdvEngine.WebCompat: the DOM, three.js, JS
/// workers, web views). The plugin sets these when it loads (WebCompat/WebCompatPlugin.cs). A game without the plugin
/// has no page, no three.js scene and no JS worker, so the hooks stay null and core code skips them.
/// </summary>
internal static class WebHooks
{
    // ── Canvas2D (the HTML canvas API lives in core; the page's registries live in the plugin) ──

    /// <summary><c>canvas.toDataURL()</c>: a registry handle for these pixels that an <c>img.src</c> accepts.</summary>
    internal static Func<Canvas2D, string>? CanvasSnapshotUrl;

    /// <summary>
    /// <c>getContext('2d', options)</c>: the JS truthiness of one option (null when the options object has no such
    /// property). JS objects come from compiled TypeScript, so reading them is the plugin's.
    /// </summary>
    internal static Func<object, string, bool?>? JsOptionTruthy;

    /// <summary>
    /// The page's own fonts (<c>@font-face</c>, web-font aliases) as the canvas <c>font</c> sees them: the face, and
    /// whether bold / italic must be synthesised. Null for a family the page does not declare.
    /// </summary>
    internal static Func<string, int, bool, double, (FontFace face, bool synthBold, bool synthItalic)?>?
        PageFontForCanvas;

    /// <summary>A GPU canvas changed its texture: the DOM painter's kept layers that show it are stale.</summary>
    internal static Action<Texture>? CanvasTextureChanged;

    /// <summary><c>imageData.data.buffer</c>: a tsnet ArrayBuffer over these bytes (views share the storage).</summary>
    internal static Func<byte[], object>? ArrayBufferOver;

    // ── the engine's run ──

    /// <summary><c>BDV_STATUS_PORT</c>: the localhost endpoint (<c>/status</c>, <c>/eval</c>,
    /// <c>/editor/*</c>).</summary>
    internal static Action<int>? StartStatusEndpoint;

    /// <summary>Every update: answer the status endpoint's pending <c>/editor/*</c> requests on the main
    /// thread.</summary>
    internal static Action? DrainStatusRequests;

    /// <summary>The window closes: native web views close with it (their sound stops).</summary>
    internal static Action? CloseWebViews;

    /// <summary>The run ends (the window closes, or the live host unloads it): JS worker threads end with it.</summary>
    internal static Action? TerminateJsWorkers;

    // ── dev tools ──

    /// <summary>The web page's project folder (the dev console's default folder when the page has one).</summary>
    internal static Func<string?>? PageProjectDir;

    /// <summary>The generic Rewind picker's page and three.js half.</summary>
    internal static IRewindWeb? Rewind;

    /// <summary>tsnet's array type (<c>JsArray&lt;T&gt;</c>): an exported list of a TypeScript script.</summary>
    internal static Type? JsArrayDefinition;
}
