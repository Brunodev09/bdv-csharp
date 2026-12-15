#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Renders a static HTML page (its <style> blocks + <body> markup, no scripts) with BdvEngine.Dom — the C# half of the DOM
// parity loop (the Chrome half: scratchpad dom/probe.mjs on the same file).
//
//   dotnet run sketches/dom_page.cs -- --page sketches/assets/dom/pages/t1.html --shot out.png --size 800x600 --nostats [--rects]
//
// --rects prints getBoundingClientRect of every element with an id, as JSON lines (id x y w h).
using System.Globalization;
using System.Text.RegularExpressions;
using BdvEngine;
using BdvEngine.Dom;
using static BdvEngine.Dom.DOM;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var cli = Environment.GetCommandLineArgs();
string? Arg(string k) => cli.SkipWhile(a => a != k).Skip(1).FirstOrDefault();
string pagePath = Arg("--page") ?? "sketches/assets/dom/pages/t1.html";
string html = File.ReadAllText(ContentPath.Resolve(pagePath));
int frame = 0;

Sketch.Run(
    setup: w =>
    {
        DOM.paintCanvasBackground = true;
        DOM.whiteCanvas = true;   // a web page: no root / body background → the browser's white canvas
        foreach (Match m in Regex.Matches(html, @"<style[^>]*>(.*?)</style>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            var st = document.createElement("style");
            st.textContent = m.Groups[1].Value;
            document.head.appendChild(st);
        }
        var body = Regex.Match(html, @"<body[^>]*>(.*)</body>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        document.body.innerHTML = Regex.Replace(body.Success ? body.Groups[1].Value : html, @"<script.*?</script>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        // the <html> / <body> attributes of a page snapshot (class, style, data-theme …)
        void CopyAttrs(string tag, Element el)
        {
            var m = Regex.Match(html, "<" + tag + @"(\s[^>]*)?>", RegexOptions.IgnoreCase);
            if (!m.Success || !m.Groups[1].Success) return;
            foreach (Match a in Regex.Matches(m.Groups[1].Value, "([\\w:-]+)=\"([^\"]*)\""))
                el.setAttribute(a.Groups[1].Value, System.Net.WebUtility.HtmlDecode(a.Groups[2].Value));
        }
        CopyAttrs("html", document.documentElement);
        CopyAttrs("body", document.body);
    },
    update: (w, dt) =>
    {
        // scroll positions the page asks for (sticky tests): data-scrolltop / data-scrollleft, before measuring
        if (frame == 1)
            foreach (var e in document.querySelectorAll("[data-scrolltop], [data-scrollleft]"))
            {
                if (e.getAttribute("data-scrolltop") is string st) e.scrollTop = double.Parse(st, CultureInfo.InvariantCulture);
                if (e.getAttribute("data-scrollleft") is string sl) e.scrollLeft = double.Parse(sl, CultureInfo.InvariantCulture);
            }
        if (++frame != 3 || !cli.Contains("--rects")) return;
        // --within <selector>: only that element's subtree (a page snapshot's site content)
        var scope = Arg("--within") is string wsel ? document.querySelector(wsel) : null;
        foreach (var e in scope != null ? scope.querySelectorAll("[id]").Prepend(scope).Where(x => x.id.Length > 0) : document.querySelectorAll("[id]"))
        {
            var r = e.getBoundingClientRect();
            Console.WriteLine($"RECT {e.id} {r.x:0.###} {r.y:0.###} {r.width:0.###} {r.height:0.###}");
        }
        // <!-- hits x,y x,y … -->: document.elementFromPoint at each point (the Chrome half: probe_layout.mjs → <page>.hits)
        if (Regex.Match(html, @"<!--\s*hits\s+([\d,.\s]+?)\s*-->") is { Success: true } hm)
            foreach (var pt in hm.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var xy = pt.Split(',');
                double hx = double.Parse(xy[0], CultureInfo.InvariantCulture), hy = double.Parse(xy[1], CultureInfo.InvariantCulture);
                var he = document.elementFromPoint(hx, hy);
                Console.WriteLine($"HIT {xy[0]} {xy[1]} {(he == null ? "null" : he.id.Length > 0 ? he.id : he.localName)}");
            }
        if (Arg("--dump") is string sel && document.querySelector(sel) is Element de) Console.WriteLine(DOM.debugLayout(de));
    },
    hud: w => document.render(),
    title: "dom page", width: 800, height: 600);
