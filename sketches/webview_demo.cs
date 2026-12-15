#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [web-view] <webview>: a real web page inside the engine window (docs/native/webview.md). A "window" box holds the page;
// a menu box drawn above it covers part of it (the page shows around it and the menu keeps its clicks), a second box
// fades in over it (the page turns into its snapshot), the window moves and resizes. Status lines go to stdout.
//
//   dotnet run sketches/webview_demo.cs                                  # a local test page (no network)
//   dotnet run sketches/webview_demo.cs -- --url https://example.com     # a real site
//   dotnet run sketches/webview_demo.cs -- --script                      # scripted moves / covers, then stays open
using BdvEngine;
using BdvEngine.Dom;
using BdvEngine.Web;
using static BdvEngine.Dom.DOM;

var cli = Environment.GetCommandLineArgs();
string Arg(string k, string d) => Array.IndexOf(cli, k) is int i && i >= 0 && i + 1 < cli.Length ? cli[i + 1] : d;
bool scripted = cli.Contains("--script");
string? shotDir = Arg("--shots", "") is { Length: > 0 } sd ? sd : null;   // window captures (web view included) every 2 s
const string TestPage = "data:text/html,<html><head><title>Local test page</title><style>body{margin:0;font:16px -apple-system;background:linear-gradient(90deg,%23f6d365,%23fda085)}div{height:80px;border-bottom:2px solid %23000;padding:8px}</style></head><body><div>Stripe 1 <input placeholder='type here'></div><div>Stripe 2 <a href='about:blank' target='_blank'>new window</a></div><div>Stripe 3 <button onclick='alert(1)'>alert</button></div><div>Stripe 4</div><div>Stripe 5</div><div>Stripe 6</div><div>Stripe 7</div><div>Stripe 8</div></body></html>";
string url = Arg("--url", TestPage);
var dataDir = Arg("--data", Path.Combine(Path.GetTempPath(), "bdv-webview-demo"));
WebView.Settings.DataDirectory = dataDir;

HTMLElement? win = null, menu = null, fade = null, status = null;
HTMLWebViewElement? wv = null;
WebView? page = null;
int frame = 0;

Sketch.Run(
    setup: w =>
    {
        DOM.paintCanvasBackground = true;
        var st = document.createElement("style");
        st.textContent = """
            body{margin:0;background:#1d1f24;color:#ddd;font:13px -apple-system,Helvetica}
            .win{position:absolute;left:60px;top:50px;width:820px;height:540px;display:flex;flex-direction:column;background:#2b2e36;border:1px solid #555;border-radius:6px;overflow:hidden}
            .bar{height:30px;line-height:30px;padding:0 10px;background:#383c46;flex:none}
            webview{flex:1;width:100%}
            .menu{position:absolute;left:640px;top:300px;width:260px;height:180px;background:#40465a;border:1px solid #889;z-index:5;padding:10px;box-sizing:border-box}
            .fade{position:absolute;left:0;top:0;right:0;bottom:0;background:rgba(0,0,0,.45);z-index:9;display:none}
            .status{position:absolute;left:10px;bottom:8px;right:10px;font:12px Menlo,monospace;color:#9c9;white-space:pre}
            """;
        document.head.appendChild(st);
        win = (HTMLElement)document.createElement("div"); win.className = "win";
        var bar = (HTMLElement)document.createElement("div"); bar.className = "bar"; bar.textContent = "web view";
        page = new WebView(url);
        page.NewWindow += (v, nw) => { Console.WriteLine($"[demo] new window {nw.Url} background={nw.Background} popup={nw.Popup}"); };
        page.Dialog += (v, d) => { Console.WriteLine($"[demo] dialog {d.Kind} '{d.Message}' from {d.Origin}"); d.Resolve(true); };
        wv = (HTMLWebViewElement)document.createElement("webview");
        wv.view = page;
        win.append(bar, wv);
        menu = (HTMLElement)document.createElement("div"); menu.className = "menu"; menu.textContent = "A game menu above the page: its clicks stay with the game.";
        menu.addEventListener("click", () => Console.WriteLine("[demo] menu clicked (the game got it)"));
        fade = (HTMLElement)document.createElement("div"); fade.className = "fade";
        status = (HTMLElement)document.createElement("div"); status.className = "status";
        document.body.append(win, menu, fade, status);
        Console.WriteLine($"[demo] web view: supported={WebView.IsSupported} canShow={WebView.CanShow} reason={WebView.UnavailableReason ?? "-"}");
    },
    update: (w, dt) =>
    {
        frame++;
        if (page == null || win == null || status == null || menu == null || fade == null) return;
        status.textContent = $"url {page.Url}\ntitle {page.Title}  loading {page.IsLoading} {page.Progress:0.00}  back {page.CanGoBack}  live {page.IsLive}  focus {page.HasFocus}  snapshot v{page.SnapshotVersion}  {page.Error}";
        if (frame % 120 == 0) Console.WriteLine($"[demo] f{frame} url={(page.Url.Length > 60 ? page.Url[..60] + "…" : page.Url)} title='{page.Title}' loading={page.IsLoading} live={page.IsLive} focus={page.HasFocus} snap=v{page.SnapshotVersion} err={page.Error ?? "-"}");
        if (shotDir != null && frame % 120 == 60) Console.WriteLine($"[demo] shot f{frame}: {WebView.CaptureWindowPng(Path.Combine(shotDir, $"wv_{frame:0000}.png"))}");
        if (!scripted) return;
        // the script: move, cover, fade, shrink, hide, show
        switch (frame)
        {
            case 300: win.style.left = "200px"; win.style.top = "90px"; Console.WriteLine("[demo] moved"); break;
            case 420: menu.style.display = "none"; Console.WriteLine("[demo] menu hidden"); break;
            case 540: fade.style.display = "block"; Console.WriteLine("[demo] fade over"); break;
            case 660: fade.style.display = "none"; win.style.width = "600px"; win.style.height = "400px"; Console.WriteLine("[demo] resized"); break;
            case 780: win.style.display = "none"; Console.WriteLine("[demo] window hidden"); break;
            case 900: win.style.display = "flex"; menu.style.display = "block"; Console.WriteLine("[demo] window shown"); break;
        }
    },
    hud: w => document.render(),
    title: "web view demo", width: 1100, height: 700);
