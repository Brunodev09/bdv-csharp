#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Headless smoke test of BdvEngine.Dom.Components (no window): render, state, keyed lists, effects.
//   dotnet run sketches/dom_components_smoke.cs
using BdvEngine.Dom;
using BdvEngine.Dom.Components;
using static BdvEngine.Dom.DOM;
using static BdvEngine.Dom.Components.Html;
using static BdvEngine.Dom.Components.Hooks;

DOM.OverrideViewport = (800, 600);
DOM.OverrideDpr = 1;
void Tick(int n = 1) { for (int i = 0; i < n; i++) DOM.Tick(1 / 60.0); }

var root = document.createElement("div");
document.body.appendChild(root);
var log = new List<string>();
Action<int>? bump = null;
Action<string[]>? setItems = null;

Render(C(App), root);
Console.WriteLine("mount:   " + root.innerHTML);
Console.WriteLine("log:     " + string.Join(", ", log)); log.Clear();
Tick(3);
Console.WriteLine("after 3 ticks log: " + string.Join(", ", log)); log.Clear();
bump!(5);
Console.WriteLine("pending after set: " + Pending);
Tick();
Console.WriteLine("after set: " + root.innerHTML);
Console.WriteLine("log:     " + string.Join(", ", log)); log.Clear();
var liB = root.querySelector("li[data-k=b]");
setItems!(new[] { "c", "b", "a", "d" });
Flush();
Console.WriteLine("reorder: " + root.innerHTML + "  same <li b>: " + ReferenceEquals(liB, root.querySelector("li[data-k=b]")));
Console.WriteLine("log:     " + string.Join(", ", log)); log.Clear();
Render(null, root);
Flush();
Console.WriteLine("unmount: '" + root.innerHTML + "'  log: " + string.Join(", ", log));

VNode App()
{
    var (n, setN) = UseState(1);
    var (items, set) = UseState(new[] { "a", "b", "c" });
    bump = setN; setItems = set;
    log.Add("render App " + n);
    UseLayoutEffect(() => { log.Add("layout App " + n); return () => log.Add("layout cleanup App"); }, [n]);
    UseEffect(() => { log.Add("effect App " + n); return () => log.Add("cleanup App"); }, [n]);
    return Div(new() { Class = "app", Style = new() { Width = 100, Opacity = 0.5, ["--x"] = 3 }, ["data-n"] = n },
        H1("Count: ", n, " ", 0.1 + 0.2),
        n > 2 ? Span(new() { Class = "big" }, "big") : null,
        Ul(items.Select(i => Li(new() { Key = i, ["data-k"] = i }, i))),
        C(Child, new ChildProps { Label = "kid", Log = log }));
}

static VNode Child(ChildProps p)
{
    p.Log.Add("render Child");
    UseEffect(() => { p.Log.Add("effect Child"); return () => p.Log.Add("cleanup Child"); }, []);
    return B(p.Label);
}

sealed class ChildProps { public string Label = ""; public List<string> Log = null!; }
