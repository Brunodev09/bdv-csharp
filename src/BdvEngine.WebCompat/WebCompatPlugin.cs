using System.Runtime.CompilerServices;
using BdvEngine.Dev;
using BdvEngine.Dom.Paint;
using BdvEngine.Dom.Typography;
using BdvEngine.Js;

namespace BdvEngine;

/// <summary>
/// The web plugin's entry point. The engine loads this assembly when it starts (core: Core/EnginePlugins.cs) and this
/// initializer plugs the DOM, three.js, JS workers and web views into the core engine's <see cref="WebHooks"/>.
/// </summary>
internal static class WebCompatPlugin
{
    [ModuleInitializer]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255",
        Justification = "A plugin's entry point: the engine loads this assembly and runs it (Core/EnginePlugins.cs).")]
    internal static void Install()
    {
        // Canvas2D: the page's image registry, JS option objects, the page's fonts, the DOM painter's texture stamps
        WebHooks.CanvasSnapshotUrl = ImageRegistry.Snapshot;
        WebHooks.JsOptionTruthy = (options, key) => JsDyn.Get(options, key) is { } value ? Js.Js.Truthy(value) : null;
        WebHooks.PageFontForCanvas = FontRegistry.ResolveForCanvas;
        WebHooks.CanvasTextureChanged = TextureCache.StampExternal;
        WebHooks.ArrayBufferOver = bytes => new Three.Uint8ClampedArray(bytes);

        // the engine's run
        WebHooks.StartStatusEndpoint = port => Web.WebStatus.StartOnce(port);
        WebHooks.DrainStatusRequests = Web.WebStatus.DrainOnMainThread;
        WebHooks.CloseWebViews = Web.WebViewHost.Shutdown;
        WebHooks.TerminateJsWorkers = WebAudio.JsWorker.TerminateAll;

        // dev tools
        WebHooks.PageProjectDir = () => Web.WebApp.ProjectDir;
        WebHooks.Rewind = new RewindWeb();
        WebHooks.JsArrayDefinition = typeof(JsArray<>);
    }
}
