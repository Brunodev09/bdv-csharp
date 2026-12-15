#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=true
// The C# half of the dom-text gate (tools/check_dom_text.cs): renders a whole static page — <head> (<link rel=stylesheet>,
// <style>) + <body> — with BdvEngine.Dom, optionally runs a scripted scenario with real input (SimulatedInput: drags,
// double / triple clicks, keys) and prints what the Chrome half (tools/baselines/dom_text/probe_text.mjs) prints.
//
//   dotnet run sketches/dom_text.cs -- --page sketches/assets/dom/text/fonts.html --shot out.png --size 960x470 --offscreen --dpr 1 --nostats [--rects] [--scenario name]
using System.Globalization;
using System.Text.RegularExpressions;
using BdvEngine;
using BdvEngine.Dom;
using static BdvEngine.Dom.DOM;
using Event = BdvEngine.Three.Event;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var cli = Environment.GetCommandLineArgs();
string? Arg(string k) => cli.SkipWhile(a => a != k).Skip(1).FirstOrDefault();
string pagePath = Arg("--page") ?? "sketches/assets/dom/text/fonts.html";
string html = File.ReadAllText(ContentPath.Resolve(pagePath));
string? scenario = Arg("--scenario");
int frame = 0;
var log = new List<string>();
IEnumerator<int>? script = null;

Sketch.Run(
    setup: w =>
    {
        DOM.paintCanvasBackground = true;
        var head = Regex.Match(html, @"<head[^>]*>(.*?)</head>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (head.Success) document.head.innerHTML = head.Groups[1].Value;
        var body = Regex.Match(html, @"<body[^>]*>(.*)</body>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        document.body.innerHTML = Regex.Replace(body.Success ? body.Groups[1].Value : html, @"<script.*?</script>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (scenario != null) script = TextScenarios.Run(scenario, log).GetEnumerator();
        // --canvas "id|font|fillStyle|x|y|text": the fillText the page's (stripped) script does
        if (Arg("--canvas") is string cvs && cvs.Split('|', 6) is { Length: 6 } cp && document.getElementById(cp[0]) is HTMLCanvasElement cel)
        {
            var c = (Canvas2D)cel.getContext("2d")!;
            c.font = cp[1]; c.fillStyle = cp[2];
            c.fillText(cp[5], double.Parse(cp[3], System.Globalization.CultureInfo.InvariantCulture), double.Parse(cp[4], System.Globalization.CultureInfo.InvariantCulture));
        }
    },
    update: (w, dt) =>
    {
        frame++;
        if (script != null && frame >= 3)
        {
            if (!script.MoveNext()) script = null;
            return;
        }
        if (frame == 3 && Arg("--probe") is string psel)
            foreach (var e in document.querySelectorAll(psel))
            {
                var r = e.getBoundingClientRect();
                Console.WriteLine($"PROBE {psel} {r.x:0.###} {r.y:0.###} {r.width:0.###} {r.height:0.###} | " + string.Join(" ", e.getClientRects().Select(q => $"[{q.x:0.##},{q.y:0.##},{q.width:0.##},{q.height:0.##}]")));
            }
        if (frame == 3 && Arg("--styles") is string sty)
            foreach (var e in document.querySelectorAll(sty.Split(' ')[0]))
            {
                var cs = getComputedStyle(e);
                Console.WriteLine("STYLE " + e.id + " " + string.Join(" | ", sty.Split(' ')[1].Split(',').Select(p => p + "=" + cs.getPropertyValue(p))));
            }
        if (frame == 3 && Arg("--innertext") is string its)
            foreach (var e in document.querySelectorAll(its))
                Console.WriteLine("IT " + e.id + " " + System.Text.Json.JsonSerializer.Serialize(((HTMLElement)e).innerText, new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        if (frame == 3 && Arg("--bbox") is string bbs)
            foreach (var e in document.querySelectorAll(bbs))
            {
                var r = ((SVGElement)e).getBBox();
                Console.WriteLine($"BBOX {e.id} {r.x:0.###} {r.y:0.###} {r.width:0.###} {r.height:0.###}");
            }
        if (frame != 3 || !cli.Contains("--rects")) return;
        foreach (var e in document.querySelectorAll("[id]"))
        {
            var r = e.getBoundingClientRect();
            Console.WriteLine($"RECT {e.id} {r.x:0.###} {r.y:0.###} {r.width:0.###} {r.height:0.###}");
        }
    },
    hud: w => document.render(),
    title: "dom text", width: 960, height: 600);

/// <summary>Scripted scenarios (the same steps as tools/baselines/dom_text/*.mjs drive in Chrome). Each yield = one frame.</summary>
static class TextScenarios
{
    static string Desc(Node? n)
    {
        if (n == null) return "null";
        if (n is Element e) return e.id.Length > 0 ? "#" + e.id : e.localName;
        var p = n.parentNode!;
        int i = 0; foreach (var c in p.childNodes) { if (ReferenceEquals(c, n)) break; i++; }
        return Desc(p) + "/" + (n is Text ? "text" : "node") + i;
    }

    static string Report(int changes)
    {
        var s = document.getSelection();
        var r = s.rangeCount > 0 ? s.getRangeAt(0) : null;
        var found = new List<string>();
        if (r != null && !s.isCollapsed)
        {
            var root = r.commonAncestorContainer as Element ?? r.commonAncestorContainer.parentElement;
            var cands = new List<Element>();
            if (root?.closest(".ml-hidden") is Element anc) cands.Add(anc);
            if (root != null) foreach (var e in root.querySelectorAll(".ml-hidden")) if (!cands.Contains(e)) cands.Add(e);
            foreach (var el in cands) if (r.intersectsNode(el) && r.toString().Trim().Length >= 2) found.Add(el.getAttribute("data-hid") ?? "");
        }
        var o = new System.Text.Json.Nodes.JsonObject
        {
            ["str"] = s.toString(), ["type"] = s.type, ["collapsed"] = s.isCollapsed, ["count"] = s.rangeCount,
            ["anchor"] = Desc(s.anchorNode) + ":" + s.anchorOffset, ["focus"] = Desc(s.focusNode) + ":" + s.focusOffset,
            ["range"] = r?.toString(), ["start"] = r == null ? null : Desc(r.startContainer) + ":" + r.startOffset,
            ["end"] = r == null ? null : Desc(r.endContainer) + ":" + r.endOffset, ["common"] = r == null ? null : Desc(r.commonAncestorContainer),
            ["hidden"] = new System.Text.Json.Nodes.JsonArray(found.Select(x => (System.Text.Json.Nodes.JsonNode?)x).ToArray()), ["changes"] = changes,
        };
        return o.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    static string R(DOMRect r) => string.Join(",", new[] { r.x, r.y, r.width, r.height }.Select(v => (Math.Round(v * 100) / 100).ToString(System.Globalization.CultureInfo.InvariantCulture)));
    static string J(string v) => System.Text.Json.JsonSerializer.Serialize(v, new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    static string B(bool b) => b ? "true" : "false";

    /// <summary>The same calls as tools/baselines/dom_text/api_actions.mjs, the same lines.</summary>
    static List<string> Api()
    {
        var o = new List<string>();
        Element E(string id) => document.getElementById(id)!;
        var r = document.createRange();
        r.selectNodeContents(E("a"));
        o.Add("rects " + string.Join(" | ", r.getClientRects().Select(R)));
        o.Add("bbox " + R(r.getBoundingClientRect()));
        r.setStart(E("ab").firstChild!, 2); r.setEnd(E("h1").firstChild!, 5);
        o.Add("str " + J(r.toString()) + " common " + Desc(r.commonAncestorContainer) + " collapsed " + B(r.collapsed));
        o.Add("intersects h1 " + B(r.intersectsNode(E("h1"))) + " b " + B(r.intersectsNode(E("b"))) + " ab " + B(r.intersectsNode(E("ab"))));
        o.Add("comparePoint b0 " + r.comparePoint(E("b"), 0) + " a0 " + r.comparePoint(E("a"), 0) + " ab.t3 " + r.comparePoint(E("ab").firstChild!, 3));
        o.Add("isPointInRange ab.t1 " + B(r.isPointInRange(E("ab").firstChild!, 1)) + " h1.t5 " + B(r.isPointInRange(E("h1").firstChild!, 5)));
        var f = r.cloneContents();
        o.Add("clone " + J(f.textContent ?? "") + " kids " + f.childNodes.Count + " first " + f.firstChild!.nodeName);
        o.Add("rects2 " + string.Join(" | ", r.getClientRects().Select(R)));
        var r3 = r.cloneRange(); r3.collapse(true); o.Add("collapsed clone " + Desc(r3.startContainer) + ":" + r3.startOffset + " " + B(r3.collapsed));
        o.Add("compareBoundaryPoints " + string.Join(",", new[] { 0, 1, 2, 3 }.Select(h => r.compareBoundaryPoints(h, r3))));
        var s = document.getSelection();
        s.removeAllRanges(); s.addRange(r);
        o.Add("sel " + s.type + " " + J(s.toString()) + " same " + B(ReferenceEquals(s.getRangeAt(0), r)) + " dir " + s.direction);
        o.Add("containsNode ab " + B(s.containsNode(E("ab"))) + "/" + B(s.containsNode(E("ab"), true)) + " h1 " + B(s.containsNode(E("h1"))) + "/" + B(s.containsNode(E("h1"), true)) + " c " + B(s.containsNode(E("c"), true)));
        s.collapse(E("a").firstChild, 2);
        o.Add("collapse " + s.type + " " + Desc(s.anchorNode) + ":" + s.anchorOffset);
        s.extend(E("c").firstChild!, 4);
        o.Add("extend " + Desc(s.anchorNode) + ":" + s.anchorOffset + " -> " + Desc(s.focusNode) + ":" + s.focusOffset + " " + s.direction + " " + J(s.toString()));
        s.extend(E("a").firstChild!, 0);
        o.Add("extend back " + Desc(s.anchorNode) + ":" + s.anchorOffset + " -> " + Desc(s.focusNode) + ":" + s.focusOffset + " " + s.direction + " range " + Desc(s.getRangeAt(0).startContainer) + ":" + s.getRangeAt(0).startOffset);
        s.collapseToEnd(); o.Add("collapseToEnd " + Desc(s.anchorNode) + ":" + s.anchorOffset);
        s.selectAllChildren(E("b")); o.Add("selectAllChildren " + s.type + " " + Desc(s.anchorNode) + ":" + s.anchorOffset + " " + Desc(s.focusNode) + ":" + s.focusOffset + " " + J(s.toString()));
        s.setBaseAndExtent(E("c").firstChild!, 5, E("a").firstChild!, 1); var st = s.toString(); o.Add("setBaseAndExtent " + s.direction + " " + J(st.Substring(0, Math.Min(40, st.Length))));
        s.removeAllRanges(); o.Add("removeAll " + s.type + " " + s.rangeCount + " " + Desc(s.anchorNode));
        var t = (Text)E("c").firstChild!; var lr = document.createRange(); lr.setStart(t, 5); lr.setEnd(t, 9);
        t.insertData(0, "XX"); o.Add("live insertData " + lr.startOffset + "," + lr.endOffset);
        t.deleteData(0, 3); o.Add("live deleteData " + lr.startOffset + "," + lr.endOffset);
        t.splitText(6); o.Add("live splitText " + Desc(lr.startContainer) + ":" + lr.startOffset + " " + Desc(lr.endContainer) + ":" + lr.endOffset);
        t.parentNode!.normalize(); o.Add("after normalize " + Desc(lr.startContainer) + ":" + lr.startOffset + " " + Desc(lr.endContainer) + ":" + lr.endOffset);
        var er = document.createRange(); er.setStart(E("b"), 2); er.setEnd(E("b"), 4);
        E("b").removeChild(E("bi")); o.Add("live remove " + er.startOffset + "," + er.endOffset);
        E("b").insertBefore(document.createElement("u"), E("b").firstChild); o.Add("live insert " + er.startOffset + "," + er.endOffset);
        var inner = document.createRange(); inner.selectNodeContents(E("rd")); E("rd").remove(); o.Add("live removed subtree " + Desc(inner.startContainer) + ":" + inner.startOffset + " " + B(inner.collapsed));
        t.data = "replaced text"; o.Add("live data= " + lr.startOffset + "," + lr.endOffset);
        var cr = document.caretRangeFromPoint(100, 23)!; o.Add("caretRangeFromPoint " + Desc(cr.startContainer) + ":" + cr.startOffset);
        var cr2 = document.caretRangeFromPoint(600, 47)!; o.Add("caretRangeFromPoint end " + Desc(cr2.startContainer) + ":" + cr2.startOffset);
        var cr3 = document.caretRangeFromPoint(5, 400)!; o.Add("caretRangeFromPoint below " + Desc(cr3.startContainer) + ":" + cr3.startOffset);
        string? copied = null; document.addEventListener("copy", (Event e) => copied = ((Node)e.target!).nodeName + " " + B(((DomEvent)e).isTrusted));
        s.selectAllChildren(E("dark")); bool ok = document.execCommand("copy"); o.Add("execCommand copy " + B(ok) + " event " + copied);
        return o;
    }

    public static IEnumerable<int> Run(string name, List<string> log)
    {
        yield return 0;
        if (name == "selection")
        {
            string file = ContentPath.Resolve("tools/baselines/dom_text/" + (Environment.GetEnvironmentVariable("SEL_FILE") ?? "sel_scenarios.json"));
            var scen = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file)).RootElement;
            string? only = Environment.GetEnvironmentVariable("SEL_ONLY");
            int changes = 0;
            document.addEventListener("selectionchange", () => changes++);
            double px = 0, py = 0;
            foreach (var sc in scen.EnumerateArray())
            {
                string sn = sc.GetProperty("name").GetString()!;
                if (only != null && sn != only) continue;
                document.getSelection().removeAllRanges();
                SimulatedInput.mouseMove(5, 400); px = 5; py = 400; yield return 0;
                SimulatedInput.mouseDown(); yield return 0; SimulatedInput.mouseUp(); yield return 0;
                for (int k = 0; k < 40; k++) yield return 0;   // (600 ms: no click count carries over)
                changes = 0;
                foreach (var st in sc.GetProperty("steps").EnumerateArray())
                {
                    string op = st[0].GetString()!;
                    double x, y; int n;
                    if (op.EndsWith("El"))
                    {
                        // element-relative: [op, selector, dx, dy, n] from the element's rect origin
                        var er = document.querySelector(st[1].GetString()!)!.getBoundingClientRect();
                        x = er.x + st[2].GetDouble(); y = er.y + st[3].GetDouble(); n = st.GetArrayLength() > 4 ? st[4].GetInt32() : 1;
                        op = op[..^2];
                    }
                    else
                    {
                        x = st.GetArrayLength() > 1 ? st[1].GetDouble() : 0; y = st.GetArrayLength() > 2 ? st[2].GetDouble() : 0;
                        n = st.GetArrayLength() > 3 ? st[3].GetInt32() : 1;
                    }
                    switch (op)
                    {
                        case "move": SimulatedInput.mouseMove(x, y); px = x; py = y; yield return 0; break;
                        case "moveTo":
                            for (int i = 1; i <= n; i++) { SimulatedInput.mouseMove(px + (x - px) * i / n, py + (y - py) * i / n); yield return 0; }
                            px = x; py = y;
                            break;
                        case "down": SimulatedInput.mouseDown(); yield return 0; break;
                        case "up": SimulatedInput.mouseUp(); yield return 0; break;
                        case "click":
                            SimulatedInput.mouseMove(x, y); px = x; py = y; yield return 0;
                            SimulatedInput.mouseDown(); yield return 0; SimulatedInput.mouseUp(); yield return 0;
                            break;
                        case "shift-click":
                            SimulatedInput.keyDown(Key.ShiftLeft); yield return 0;
                            SimulatedInput.mouseMove(x, y); px = x; py = y; yield return 0;
                            SimulatedInput.mouseDown(); yield return 0; SimulatedInput.mouseUp(); yield return 0;
                            SimulatedInput.keyUp(Key.ShiftLeft); yield return 0;
                            break;
                    }
                    yield return 0; yield return 0;
                }
                for (int k = 0; k < 6; k++) yield return 0;
                log.Add("SCEN " + sn + " " + Report(changes));
                Console.WriteLine("SCEN " + sn + " " + Report(changes));
                if (Environment.GetEnvironmentVariable("SEL_SHOT") is string shotPat)
                {
                    BdvEngine.Dev.FrameCapture.Request(shotPat.Replace("%s", sn));
                    yield return 0; yield return 0;
                }
            }
            yield break;
        }
        if (name == "api") { foreach (var l in Api()) Console.WriteLine("API " + l); yield break; }
        if (name == "cssom")
        {
            // the cases of tools/baselines/dom_text/cssom_actions.mjs: specified value, cssText, computed value
            foreach (var line in File.ReadAllLines(ContentPath.Resolve("tools/baselines/dom_text/cssom.out")))
            {
                var m = Regex.Match(line, @"^CSSOM (\S+): (.*?) => \[");
                if (!m.Success) continue;
                string p = m.Groups[1].Value, v = m.Groups[2].Value;
                var d = (HTMLElement)document.createElement("div"); d.style.setProperty(p, v); document.body.appendChild(d);
                Console.WriteLine($"CSSOM {p}: {v} => [{d.style.getPropertyValue(p)}] css=[{d.style.cssText}] cs=[{getComputedStyle(d).getPropertyValue(p)}]");
                d.remove();
            }
            yield break;
        }
        if (name == "selall")
        {
            var r = document.createRange(); r.setStart(document.getElementById("p1")!, 0); r.setEnd(document.getElementById("p5")!, 1);
            var sl = document.getSelection(); sl.removeAllRanges(); sl.addRange(r);
            for (int k = 0; k < 4; k++) yield return 0;
            yield break;
        }
        log.Add("unknown scenario " + name);
    }
}
