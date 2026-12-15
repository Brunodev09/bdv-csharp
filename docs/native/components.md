# Components — Preact for C# (`BdvEngine.Dom.Components`)

Write a web UI the way you write it with Preact + JSX, in C#: function components with hooks, class components with
lifecycle and error boundaries, keyed lists, context, portals — rendered onto `BdvEngine.Dom` (the engine's browser DOM +
CSS, pixel-compared with Chrome). The reconciler is a line-by-line port of **Preact 10.29** (`diff/`, `children.js`,
`props.js`, `hooks`), so which components keep their state, which DOM nodes move, and when renders, layout effects,
effects and cleanups run are Preact's — checked against real Preact in Chrome by `tools/check_dom_components.cs`.

```csharp
using BdvEngine.Dom;                                // document, elements, events
using BdvEngine.Dom.Components;                     // VNode, Props, StyleMap, Component<P,S>, Ref<T>, Context<T>
using static BdvEngine.Dom.Components.Html;         // Div, Span, SvgPath …, C, Frag, Render, Flush, Num/Px/Pct
using static BdvEngine.Dom.Components.Hooks;        // UseState, UseEffect, UseRef …
```

In a project, make them global once (csproj): `<Using Include="BdvEngine.Dom.Components" />`,
`<Using Include="BdvEngine.Dom.Components.Html" Static="true" />`, `<Using Include="BdvEngine.Dom.Components.Hooks" Static="true" />`.

## A component, side by side

```tsx
// TS (src/content/sites-c/lastseen.tsx)
function FlyerView(p: { f: Flyer; mad: number; found?: boolean }) {
  const { f, mad } = p;
  return (
    <div class={'ls-flyer' + (p.found ? ' found' : '')} style={{ transform: `rotate(${f.rot}deg)` }}>
      <i class={'ls-pin ' + f.pin} />
      <div class="ls-h">{p.found ? 'FOUND' : 'MISSING'}</div>
      <div class="ls-name">{f.name} {f.nick && <span>{f.nick}</span>}</div>
      {!p.found && <div class="ls-call">IF YOU HAVE ANY INFORMATION CALL <b>{f.phone}</b></div>}
      {!p.found && <Tabs f={f} />}
    </div>
  );
}
```
```csharp
// C# — same shape, same order
static VNode FlyerView(FlyerProps p)
{
    var (f, mad) = (p.F, p.Mad);
    return Div(new() { Class = "ls-flyer" + (p.Found ? " found" : ""), Style = new() { Transform = $"rotate({Num(f.Rot)}deg)" } },
        I(new() { Class = "ls-pin " + f.Pin }),
        Div(new() { Class = "ls-h" }, p.Found ? "FOUND" : "MISSING"),
        Div(new() { Class = "ls-name" }, f.Name, " ", f.Nick != null ? Span(f.Nick) : null),
        !p.Found ? Div(new() { Class = "ls-call" }, "IF YOU HAVE ANY INFORMATION CALL ", B(f.Phone)) : null,
        !p.Found ? C(Tabs, new TabsProps { F = f }) : null);
}
sealed class FlyerProps { public Flyer F = null!; public double Mad; public bool Found; }

// mount
Render(C(Missing), document.getElementById("root")!);
```

Three full ports (TS → C#, same CSS, compared with Chrome running the TS on Preact) are in `sketches/dom_components.cs`:
`src/kernel/ui.tsx` (Btn, Bar, Tabs, Field, Copyable, Money, Countdown, Spinner, Empty, Table), `src/content/sites-c/
lastseen.tsx` (the whole site: data with JSX fragments, flyers, tear-off tabs, Board with children, Missing / Found /
NotFound pages), and `src/content/tumbler/` (Tumbler + Relay: `useGame` store, refs, effects, controlled select / range /
checkbox). Run one: `dotnet run sketches/dom_components.cs -- --scene lastseen --size 1200x2400` (scenes `ui`, `lastseen`,
`lastseen3`, `found`, `tumbler`; `--dom out.txt` diffs the DOM with Preact's). Pixels vs Chrome with the game's web fonts:
Tumbler + Relay 0.99 mean |Δ|, /found 1.37, LAST SEEN banner + nav 1.61, `ui.tsx` widgets 0.66 (LAST SEEN's tabs and the
`ui.tsx` Table still wait on `writing-mode` and tables in the layout engine). In all five scenes the DOM is identical to
Preact's (tags, attributes, style props, input values, text — 1,641 lines). The kernel calls they make are small stand-ins
marked EXAMPLE STUB there.

One detail the LAST SEEN port shows: TS module-level data is built at import time, so `siteUrl('viewingroom')` inside
lastseen.tsx's `MISSING` gives `http://viewingroom/` (viewingroom.tsx registers later) while the same call in a page's
render gives the onion address. The C# port keeps that by building the data in `Register()` at the same point
(PORT.md: registration order matters).

## Cheat sheet

### Elements and attributes

| JSX | C# |
|---|---|
| `<div class="a">text</div>` | `Div(new() { Class = "a" }, "text")` |
| `<div>text</div>` | `Div("text")` |
| `<br />`, `<hr />` | `Br()`, `Hr()` |
| `<a href={u} target="_blank">` | `A(new() { Href = u, Target = "_blank" }, …)` |
| `<input type="range" min={10} value={v} disabled={busy} />` | `Input(new() { Type = "range", Min = 10, Value = v, Disabled = busy })` |
| `<img src={url} width={150} draggable={false} />` | `Img(new() { Src = url, Width = 150, Draggable = false })` |
| `<span data-hid={id} aria-label="x">` | `Span(new() { ["data-hid"] = id, ["aria-label"] = "x" })` |
| `<svg viewBox="0 0 24 24" stroke-width="1.8"><path d="…"/></svg>` | `Svg(new() { ViewBox = "0 0 24 24", StrokeWidth = 1.8 }, SvgPath(new() { D = "…" }))` |
| `<s>`, `<object>`, custom tags | `El("s", "text")`, `El("my-tag", new() { … }, …)` |
| `dangerouslySetInnerHTML={{ __html: h }}` | `new() { InnerHtml = h }` |
| `{...p}` (spread) | `new(baseProps) { Class = "more" }` |

- Every HTML tag has a factory named after it (`Div`, `Span`, `P`, `A`, `B`, `I`, `U`, `H1`…`H6`, `Ul`/`Ol`/`Li`, `Table`/`Thead`/
  `Tbody`/`Tr`/`Th`/`Td`, `Button`, `Input`, `Textarea`, `Select`/`Option`, `Label`, `Form`, `Pre`, `Code`, `Small`, `Em`,
  `Strong`, `Section`, `Header`, `Footer`, `Nav`, `Article`, `Aside`, `Main`, `Canvas`, `Details`/`Summary`, `Figure` …);
  SVG tags are prefixed (`Svg`, `SvgG`, `SvgPath`, `SvgCircle`, `SvgRect`, `SvgText`, `SvgDefs`, `SvgLinearGradient`,
  `SvgStop`, `SvgFilter`, `SvgFeGaussianBlur` …) so `Path` / `Text` / `Rect` never hide .NET types, and they are created in
  the SVG namespace wherever they render. Without the prefix, `El("path")` takes the namespace of its parent (Preact).
- Typed props: `Class`, `Id`, `Style`, `Title`, `Href`, `Src`, `Alt`, `Width`/`Height`, `Type`, `Value`, `Checked`,
  `Disabled`, `Placeholder`, `TabIndex`, `Draggable`, `Spellcheck`, `ContentEditable`, `ReadOnly`, `Min`/`Max`/`Step`,
  `For`, `ColSpan`, `Open` …, SVG `ViewBox`, `D`, `Cx`, `R`, `Fill`, `Stroke`, `StrokeWidth`, `Transform`, `Offset`,
  `StopColor` … Number-or-string attributes are `object?` (`Width = 150` or `Width = "100%"`).
- Values follow Preact: `null` (or not set) = no attribute; `false` removes it (except `data-*` / `aria-*`, which print
  `"false"`); numbers print like JS `String(n)`; `Disabled`, `Hidden`, `Open`, `ReadOnly` … are DOM properties (attribute
  present / absent); `Draggable` / `Spellcheck` print `"true"` / `"false"`.

### Children

| JSX | C# |
|---|---|
| `{name}` / `{count}` / `{0.1 + 0.2}` | `name` / `count` / `0.1 + 0.2` (numbers as JS prints them: `0.30000000000000004`) |
| `{cond && <X/>}` | `cond ? X(…) : null` |
| `{a ? <X/> : <Y/>}` | `a ? X(…) : Y(…)` |
| `{list.map(i => <li key={i.id}>{i.n}</li>)}` | `list.Select(i => Li(new() { Key = i.Id }, i.N))` |
| `<>a<b/></>` | `Frag("a", B())` |
| `{p.children}` | `p.Children` |
| `` {`${n}px`} `` / `{n.toFixed(2)}` | `Px(n)` / `JsNum.toFixed(n, 2)`; `Num(n)` = `String(n)` |

`null`, `true` / `false` and delegates render nothing (holes keep their position, so a conditional never remounts its
siblings). A list argument (any `IEnumerable`, LINQ included) is a fragment; **one** list argument is the children
themselves (`Ul(items.Select(…))`, like `<ul>{items.map(…)}</ul>`). Don't build children with C# string interpolation of
doubles (`$"{x}"` differs from JS for some values): pass the number, or use `Num(x)`.

### Styles

| JSX | C# |
|---|---|
| `style={{ width: 80, marginTop: 4, opacity: .7 }}` | `Style = new() { Width = 80, MarginTop = 4, Opacity = .7 }` → `width: 80px; margin-top: 4px; opacity: 0.7` |
| `style={{ height: p.h }}` (`h?: number`) | `Style = new() { Height = p.H }` (`double?`: null = unset) |
| `style={{ ['--acc']: c }}` | `Style = new() { ["--acc"] = c }` |
| `style="color: red"` / `` style={`left:${x}px`} `` | `Style = "color: red"` (a string is cssText) |
| `const card = { padding: 16 }` … `style={{ ...card, height: 560 }}` | `static readonly StyleMap Card = new() { Padding = 16 };` … `Style = new(Card) { Height = 560 }` |

Numbers get `px` unless the property is unitless (Preact's list: `opacity`, `zIndex`, `flex`, `flexGrow`/`Shrink`, `order`,
`lineHeight`, `fontWeight`, `gridRow`/`Column…`, `zoom`, `columns`, `animationIterationCount` …); custom properties take the
value as is. Every CSS property the engine knows is a typed member (`GridTemplateColumns`, `BoxShadow`, `WebkitLineClamp`
…); the indexer takes any name (`["grid-area"]`, `["gridArea"]`). Re-rendering with the same `StyleMap` object skips the
style diff; a new one only touches the properties whose values changed.

### Events

| JSX | C# |
|---|---|
| `onClick={() => setOpen(!open)}` | `OnClick = _ => setOpen(!open)` |
| `onInput={e => p.set((e.target as HTMLInputElement).value)}` | `OnInput = e => p.Set(e.Target<HTMLInputElement>().value)` |
| `onKeyDown={e => { if (e.key === 'Enter') go(); }}` | `OnKeyDown = e => { if (e.key == "Enter") Go(); }` |
| `onPointerDown={(e: PointerEvent) => { if (e.target === e.currentTarget) … }}` | `OnPointerDown = e => { if (e.target == e.currentTarget) … }` |
| `onSubmit={e => { e.preventDefault(); … }}` | `OnSubmit = e => { e.preventDefault(); … }` |
| `onClickCapture={…}` | `OnClickCapture = …` |
| `onMyEvent={fn}` (custom event) | `["onmyevent"] = (Action<Event>)(e => …)` |
| `onClick={p.onRow ? () => p.onRow(i) : undefined}` | `OnClick = p.OnRow != null ? _ => p.OnRow(i) : null` |

Handlers are typed (`Action<MouseEvent>` for clicks, `Action<KeyboardEvent>`, `Action<PointerEvent>`, `Action<WheelEvent>`,
`Action<DragEvent>`, `Action<FocusEvent>`, `Action<Event>` for input / change / submit / scroll …); write `_ =>` when the
event is unused. One listener per element and event type: a new handler each render replaces the old one without touching
listeners. After a handler of a real input event returns, the renders it caused happen before the next listener runs:
the engine runs a microtask checkpoint after every listener of an input event, like Chrome, and Preact renders in that
microtask — so a parent's `onClick` sees the state its child just set.

### State and hooks

| Preact | C# |
|---|---|
| `const [open, setOpen] = useState(false)` | `var (open, setOpen) = UseState(false);` |
| `useState(() => expensive())` | `UseState(() => Expensive())` |
| `setN(n => n + 1)` | `setN.Update(n => n + 1)` |
| `const [s, dispatch] = useReducer(reduce, init)` | `var (s, dispatch) = UseReducer<S, A>(Reduce, init);` |
| `const ref = useRef<HTMLDivElement>(null)` … `<div ref={ref}>` … `ref.current` | `var r = UseRef<HTMLDivElement>();` … `Div(new() { Ref = r })` … `r.Current` |
| `const last = useRef(0)` | `var last = UseRef(0.0);` (`last.Current`) |
| `useEffect(() => { … }, [a, b])` | `UseEffect(() => { … }, [a, b]);` |
| `useEffect(() => { const id = setInterval(f, 500); return () => clearInterval(id); }, [])` | `UseEffect(() => { var id = setInterval(F, 500); return () => clearInterval(id); }, []);` |
| `useLayoutEffect(() => { el.scrollTop = el.scrollHeight; }, [n])` | `UseLayoutEffect(() => { … }, [n]);` |
| `useMemo(() => sort(list), [list])` / `useCallback(fn, [x])` | `UseMemo(() => Sort(list), [list])` / `UseCallback(fn, [x])` |
| `useContext(Ctx)` | `UseContext(Ctx)` |
| `useSyncExternalStore(sub, get)` (compat) | `UseSyncExternalStore(sub, get)` |
| `useId()` / `useErrorBoundary()` | `UseId()` / `var (err, reset) = UseErrorBoundary();` |
| MOTHLIGHT `useGame(hz)` (bump + throttle) | `UseStore(store, hz)` with a `Store` whose `Bump()` the game calls |

- Deps are C# collection expressions; they compare like JS `===` (strings and numbers by value, objects — records too — by
  reference). No deps: after every render; `[]`: once.
- Setting state to an equal value does nothing; several sets in one handler render once; renders flush in a microtask
  (Preact's `Promise.then`), right after an input event's handler, and at the latest just before the DOM paints.
  `Flush()` runs everything pending now (tests).
- Timing: `UseLayoutEffect` runs synchronously after the DOM update (cleanups of a component, then its effects, component by
  component, children first); `UseEffect` runs after the next frame (Preact's afterPaint: rAF + setTimeout) — or right
  before the component renders again, if that comes first. Unmount runs every cleanup, parents before children.
- Hooks are checked: calling one outside a render, or a different hook at the same position than last render, throws a
  `HookOrderException` naming the component and the hook; a changed hook *count* is tolerated like Preact (with a one-time
  warning).
- `UseState` returns `(T Value, Action<T> Set)`: the setter is a plain `Action<T>` — pass it as a prop (`Set = setTab`).

### Components

| Preact | C# |
|---|---|
| `function Bar(p: { v: number }) { … }` | `static VNode Bar(BarProps p) { … }` + `sealed class BarProps { public double V; }` |
| `<Bar v={0.5} />` | `C(Bar, new BarProps { V = 0.5 })` |
| `<Spinner />` (no props) | `C(Spinner)` |
| `<Board path="/">…</Board>` | `C(Board, new BoardProps { Path = "/" }, …children)` — `BoardProps : IChildren` |
| `<FlyerView key={f.id} f={f} />` | `C(FlyerView, new FlyerProps { F = f }).WithKey(f.Id)` |
| `memo(Row)` | `static readonly Func<RowProps, VNode?> MemoRow = Memo<RowProps>(Row);` … `C(MemoRow, …)` |
| `<Boundary k={k}>{page}</Boundary>` (class) | `C<Boundary>(new BoundaryProps { K = k }, page)` |
| `createPortal(<Menu/>, document.body)` | `Portal(document.body, C(Menu))` |
| `render(<App/>, root)` / `render(null, root)` | `Render(C(App), root)` / `Render(null, root)` |

- A function component is any `static VNode? Name(TProps p)` (or `()`) — static methods, local functions, lambdas in a
  `static readonly` field. Props are any class or record; take children with `public object? Children { get; set; }` and
  `: IChildren`. Generic components work: `C(Tabs, new TabsProps<string> { … })` infers `Tabs<string>`.
- **Never call a component directly** (`FlyerView(props)`): it would run inside the caller, its hooks would belong to the
  caller and it would never re-render on its own. Always `C(FlyerView, props)`.
- `Memo` compares props with `Equals` for records (and classes that override it), field by field (`===`) otherwise;
  pass `arePropsEqual` for anything else.

### Class components and error boundaries

```csharp
sealed class BoundaryProps : IChildren { public string K = ""; public string? By; public object? Children { get; set; } }

sealed class Boundary : Component<BoundaryProps, Exception?>          // TProps, TState
{
    public override void ComponentDidCatch(Exception e, ErrorInfo info) { ReportError("page " + Props.K, e, Props.By); SetState(e); }
    public override void ComponentDidUpdate(BoundaryProps prev, Exception? prevState, object? snapshot)
    {
        if (prev.K != Props.K && State != null) SetState((Exception?)null);
    }
    public override VNode? Render() => State != null
        ? Div(new() { Class = "ml-veil-err" }, H1("500"), P("The hidden service returned an error."), Pre(State.Message))
        : Frag(Props.Children);
}
```

- Constructor: `public X()` or `public X(XProps props)` (Preact's `constructor(props)`); `Props` is readable inside it.
- `Props`, `State` (assign it in the constructor), `SetState(next)` / `SetState((s, p) => next)` (+ callback),
  `ForceUpdate()`, `ComponentDidMount / DidUpdate / WillUnmount`, `ShouldComponentUpdate`, `GetSnapshotBeforeUpdate`,
  `GetDerivedStateFromProps`, `ContextType`.
- An error boundary is a class that overrides `ComponentDidCatch` and/or `GetDerivedStateFromError` (or a function component
  with `UseErrorBoundary`). An exception thrown while rendering, in a lifecycle method, a layout effect, an effect, a ref
  or a cleanup goes to the nearest boundary that handles it (calls SetState); the failing component keeps its last DOM
  meanwhile. With no boundary it is logged with the component stack — `[ui] uncaught exception in FlyerView: … in FlyerView
  in Missing in Board` — and rendering carries on (unlike Preact, nothing else is aborted). Route the log with
  `Html.OnError = (e, where) => …`. Exceptions in event handlers are logged the same way (Preact: uncaught).

### Context

```csharp
static readonly Context<string> Theme = CreateContext("light");          // createContext('light')
Theme.Provider(S.Os.Theme, C(Desktop))                                   // <Theme.Provider value={…}><Desktop/></Theme.Provider>
var theme = UseContext(Theme);                                           // in any component below
Theme.Consumer(t => Span(t))                                             // <Theme.Consumer>{t => …}</Theme.Consumer>
```
A changed provider value re-renders every component that read it, even below a `Memo` / `ShouldComponentUpdate`.

### Refs

`UseRef<HTMLDivElement>()` + `Ref = r` on the element: `r.Current` is the element from the commit on (before layout effects)
and null after unmount. The element type must match (`Ref<HTMLElement>` / `Ref<Element>` accept anything); a mismatch is
reported and left unset. `RefFn(el => …)` is a callback ref; `C<MyClass>(…).WithRef(r)` gives the class instance.

### Controlled inputs

`Value` / `Checked` are applied as DOM properties after the children (so `<select value>` finds its options) and only when
they differ from the live DOM value — Preact's behaviour, not React's: if a handler does not change the state, the typed
text stays in the field until the next render with a different value. `null` = uncontrolled; `DefaultValue` /
`DefaultChecked` set the initial value.

### External state (the game's state bump)

```csharp
public static readonly Store Game = new();          // MOTHLIGHT: bump() → Game.Bump()
public static RunState UseGame(double hz = 10) { UseStore(Game, hz); return S; }
```
`Store.Bump()` (any number of times a frame) notifies subscribers once in the next animation frame; each `UseStore`
re-renders its component at most `hz` times a second (the trailing bump always lands) — MOTHLIGHT's `useGame` exactly.
`UseStore` is state.ts's `useGame` line for line (a `UseState` + a `UseEffect` subscription with the same throttle), so it
uses two hook slots and its re-render timing matches the TS game; `Store.Clock` (default `performance.now()`) is the throttle
clock and `Store.Add / Remove` subscribe plain listeners. `UseSyncExternalStore(subscribe, getSnapshot)` is the general form.

### Rendering, tests, hot reload

- `Render(vnode, container)` replaces the container's content the first time and updates in place after; it is
  synchronous (DOM + layout effects done when it returns). Engine-driven: renders flush in the DOM tick; nothing to call.
- Tests: drive input with `SimulatedInput`, tick with `DOM.Tick(dt)`, or call `Flush()` / `Act(() => …)` to run renders and
  effects synchronously. `Pending` tells what is waiting.
- Live reload restarts the program, so the UI renders from scratch with fresh state. Calling `Render` again with a new
  root component type remounts the tree.

## Common mistakes

| Symptom | Cause / fix |
|---|---|
| `HookOrderException: hook #2 is UseEffect … was UseState` | a hook inside `if` / a loop / after an early `return`: move hooks to the top of the component |
| `HookOrderException: … called outside a component render` | the component was called like a method (`Row(p)`): use `C(Row, p)` |
| hooks of a child "belong" to the parent, state resets oddly | same: `C(...)`, never a direct call |
| a list re-mounts its rows (state / focus lost) on every change | no keys, or keys that change (`Key = i` on a reordered list): key by a stable id |
| `Table(new() { … })` does not compile inside a class that defines its own `Table` component | the class member hides the factory: write `Html.Table(...)` (same for any tag name you reuse as a component name) |
| `Input.IsDown(...)` / `Path.Combine(...)` stops compiling | a factory name (`Input`) hides the type `BdvEngine.Input` in files with `using static Html`: write `BdvEngine.Input.IsDown` (SVG factories are prefixed, so `Path` / `Text` are safe) |
| `cannot convert lambda expression to type 'Action<MouseEvent>'` | handlers take the event: `OnClick = _ => …` |
| `setN(n => n + 1)` does not compile | functional updates are `setN.Update(n => n + 1)` |
| `C(Board, props, child)` does not compile | the props class must implement `IChildren` (`public object? Children { get; set; }`) |
| `$"{x}px"` prints `1E+21px` / `0.1px` differs | C# number formatting ≠ JS: use `Px(x)`, `Num(x)`, or pass the number to a `StyleMap` property |
| a memoized component still re-renders | its props are a new class instance each time without value equality: make the props a `record` |
| setting `State = …` throws | `State` is assignable in the constructor only; use `SetState` |
| `Ref<HTMLDivElement> attached to a HTMLSpanElement` | the ref's type must match the element (or use `Ref<HTMLElement>`) |
| a `<s>` / `<object>` factory is missing | `El("s", …)`: `S` would hide the kernel's run state `S`, `Object` hides `System.Object` |

## How it maps, and what it costs

- **VNode** (`Html.*` factories, `C`, `Frag`) is an immutable description: the tag / component, a `Props` (only the props you
  set, a small list — not a field per attribute), and the children array the call already allocated. Strings and numbers are
  children as they are (no node objects).
- **Fiber** (internal) is the mounted state Preact keeps on vnodes: DOM node, children, component instance, hooks (a text
  child has none: its DOM text node stands in its parent's children). Diffs
  update fibers in place, so an unchanged re-render allocates nothing in the reconciler (only the VNodes your render returns,
  as in Preact); returning the same VNode object skips its subtree; `Memo`, `ShouldComponentUpdate` and the hooks'
  equal-state bail-out skip components.
- Matching and DOM moves are Preact's algorithm (skew-based keyed matching, `insert` before the old sibling), so the DOM
  operations — and therefore focus / selection / scroll of nodes that do not move — are the same as in Chrome with Preact.
- Props diff: per element, old vs new prop list (`===`), Preact's `setProperty` rules; style objects diff per property; event
  handlers swap without listener churn.
- Measured against Preact 10.29 in Chrome on the same trees (Release, M4; `sketches/dom_components_perf.cs` vs
  `mothlight/scripts/port/dom-ui/perf.js`; median per update, best of 3 runs on both sides), render alone / with style +
  layout:

  | | C# components | Preact in Chrome |
  |---|---|---|
  | 2,000-row keyed list, every row's text changes | 0.38 / 2.3–2.4 ms | 0.76 / 5.3 ms |
  | same list, one row changes | 0.35 / 0.37–0.40 ms | 0.58 / 0.56 ms |
  | 100 keyed component rows reversed / shuffled | 0.14–0.15 / 0.19–0.20 ms | 0.09–0.10 / 0.48–0.50 ms |
  | 434-element window, 100 components, one clock changes (10 Hz) | 0.060 / 0.066 ms | 0.09 / 0.10 ms |
  | mount 2,000 rows (create / destroy loop, GC included) | 1.57–1.74 / 8.2–9.8 ms | 1.97 / 6.9 ms |

  The reconciler allocates nothing on a re-render (0 KB for 434 unchanged elements; an unchanged number child is not even
  re-formatted); the garbage is the VNodes your render returns (~1 KB per row-sized component), as in Preact — skip
  subtrees with `Memo`, `ShouldComponentUpdate`, or by returning the same VNode object. A mount costs about what
  hand-written DOM code costs (2,000 rows: 1.6 ms vs 1.5 ms): text children are kept as their DOM nodes (no fiber each),
  the diff's scratch arrays are pooled per nesting level, and an element subtree without components or refs unmounts in one
  step.

## Tools

- `Html.DevTools.Track = true` (before rendering) records which component made each element: `DevTools.ComponentOf(el)`,
  `DevTools.PropsOf(el)`, `DevTools.StyleOf(el)` (the style prop as handed to the DOM).
- `Html.OnError = (e, where) => …` receives uncaught component errors with the component stack.
- `Html.Pending` = (renders queued, effects waiting); `Flush()` / `Act(() => …)` settle them.

Gate: `dotnet run tools/check_dom_components.cs` — render / effect / cleanup order logs, keyed moves, hooks, boundaries,
context, portals, controlled inputs compared with real Preact in Chrome; the three examples' DOM and pixels vs Chrome;
perf vs Preact.
