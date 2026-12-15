#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Compile-and-run check of the BdvEngine.Dom.Components authoring surface (every pattern docs/native/components.md shows).
//   dotnet run sketches/dom_components_api.cs
using BdvEngine.Dom;
using BdvEngine.Dom.Components;
using static BdvEngine.Dom.DOM;
using static BdvEngine.Dom.Components.Html;
using static BdvEngine.Dom.Components.Hooks;
using static Ui;

DOM.OverrideViewport = (800, 600);
DOM.OverrideDpr = 1;
var root = document.createElement("div");
document.body.appendChild(root);
Render(C(Demo.Page), root);
Flush();
Console.WriteLine(root.innerHTML);
Render(Demo.Theme.Provider("dark", C(Demo.Page)), root);
Flush();
Console.WriteLine(root.querySelector(".theme")?.textContent);

static class Demo
{
    public static readonly Context<string> Theme = CreateContext("light", "Theme");
    static readonly StyleMap Card = new() { Padding = 16, Background = "#fff", ["--acc"] = "#ffb066" };
    static readonly Func<RowProps, VNode?> MemoRow = Memo<RowProps>(Row);

    public static VNode Page()
    {
        var (tab, setTab) = UseState("a");
        var (n, setN) = UseState(() => 41);
        var box = UseRef<HTMLDivElement>();
        var theme = UseContext(Theme);
        var doubled = UseMemo(() => n * 2, [n]);
        var onClick = UseCallback((Action)(() => setN.Update(x => x + 1)), []);
        UseEffect(() => { var id = setInterval(() => { }, 1000); return () => clearInterval(id); }, []);
        UseLayoutEffect(() => { _ = box.Current?.offsetWidth; });
        return Div(new() { Ref = box, Class = "page", Style = new(Card) { Height = 560 } },
            Span(new() { Class = "theme" }, theme),
            C(Tabs, new TabsProps<string> { Items = [new("a", "Alpha"), new("b", "Beta", 3)], On = tab, Set = setTab }),
            C(Bar, new BarProps { V = 0.25, Label = "25%" }),
            C(Btn, new BtnProps { Kind = "primary", OnClick = onClick }, "Add ", doubled),
            Table(new TableProps { Head = ["a", "b"], Rows = [["1", "2"]], OnRow = i => setN(i) }),
            Ul(new[] { 1, 2, 3 }.Select(i => C(MemoRow, new RowProps(i, "row " + i)).WithKey(i))),
            C<Boundary>(new BoundaryProps { K = "x" }, C(Thrower)),
            Theme.Consumer(t => B(t)),
            Svg(new() { ViewBox = "0 0 16 16", Width = 16, Height = 16 },
                SvgRect(new() { Width = 16, Height = 16, Fill = "#b07a45" }),
                SvgCircle(new() { Cx = 8, Cy = 2, R = 1.6, Fill = "#d22" })),
            El("s", "struck"),
            Input(new() { Type = "range", Min = 10, Max = 400, Step = 10, Value = 60, OnInput = e => setN(int.Parse(e.Target<HTMLInputElement>().value)) }),
            n > 100 ? P("big") : null,
            Frag("a", 1, 2.5, true, null, Br()));
    }

    static VNode Row(RowProps p) => Li(new() { ["data-i"] = p.I }, p.Text);
    static VNode Thrower() => throw new InvalidOperationException("boom");
}

record RowProps(int I, string Text);
sealed class BoundaryProps : IChildren { public string K = ""; public object? Children { get; set; } }

sealed class Boundary : Component<BoundaryProps, Exception?>
{
    public override void ComponentDidCatch(Exception error, ErrorInfo info) => SetState(error);
    public override void ComponentDidUpdate(BoundaryProps prev, Exception? prevState, object? snapshot)
    {
        if (prev.K != Props.K && State != null) SetState((Exception?)null);
    }
    public override VNode? Render() => State != null ? Div(new() { Class = "err" }, "500: ", State.Message) : Frag(Props.Children);
}

/// <summary>A port of src/kernel/ui.tsx's shapes (the full port lives in sketches/dom_components.cs).</summary>
static class Ui
{
    public static VNode Btn(BtnProps p) =>
        Button(new() { Class = $"ml-ui-btn {(p.Kind != null ? "ml-ui-btn-" + p.Kind : "")} {(p.Small ? "ml-ui-btn-sm" : "")} {p.Class ?? ""}", Disabled = p.Disabled, Title = p.Title,
                       OnClick = _ => { if (p.Disabled) return; p.OnClick?.Invoke(); } },
            p.Children);

    public static VNode Bar(BarProps p) =>
        Div(new() { Class = "ml-ui-bar " + (p.Class ?? ""), Style = new() { Height = p.H } },
            I(new() { Style = new() { Width = Pct(Math.Max(0, Math.Min(1, p.V)) * 100), Background = p.Color } }),
            !string.IsNullOrEmpty(p.Label) ? Span(p.Label) : null);

    public static VNode Tabs<T>(TabsProps<T> p) =>
        Div(new() { Class = "ml-ui-tabs " + (p.Class ?? "") },
            p.Items.Select(t => Div(new() { Key = t.Id, Class = "ml-ui-tab" + (Equals(t.Id, p.On) ? " on" : ""), OnClick = _ => p.Set(t.Id) },
                t.Label, Truthy(t.Badge) ? Span(new() { Class = "ml-badge" }, t.Badge) : null)));

    public static VNode Table(TableProps p) =>
        Html.Table(new() { Class = "ml-ui-table " + (p.Class ?? "") },
            Thead(Tr(p.Head.Select((h, i) => Th(new() { Key = i }, h)))),
            Tbody(p.Rows.Select((r, i) => Tr(new() { Key = i, OnClick = p.OnRow != null ? _ => p.OnRow(i) : null, Class = p.OnRow != null ? "click" : "" },
                r.Select((c, j) => Td(new() { Key = j }, c))))));
}

sealed class BtnProps : IChildren { public Action? OnClick; public bool Disabled; public string? Kind; public string? Title; public string? Class; public bool Small; public object? Children { get; set; } }
sealed class BarProps { public double V; public string? Color; public string? Label; public string? Class; public double? H; }
sealed record Tab<T>(T Id, object? Label, object? Badge = null);
sealed class TabsProps<T> { public List<Tab<T>> Items = []; public T On = default!; public Action<T> Set = _ => { }; public string? Class; }
sealed class TableProps { public object?[] Head = []; public object?[][] Rows = []; public string? Class; public Action<int>? OnRow; }
