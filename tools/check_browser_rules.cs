#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=true
// Gate: the page rules of DOM.newerBrowserRules against Chrome. Headless, from the repo root:
//
//   dotnet run tools/check_browser_rules.cs          with the rules: every place as in Chrome (within 0.1 px)
//   dotnet run tools/check_browser_rules.cs old      without them: prints what the rules change, and by how much
//
// tools/baselines/browser_rules: page.html (small examples) and chrome.json (made with measure.mjs there); scroll.html,
// scroll_steps.json and scroll.json (made with scroll.mjs there): what pressing and dragging scroll bars does.
using System.Globalization;
using System.Text.Json;
using BdvEngine;
using BdvEngine.Dom;
using GateKit;
using static BdvEngine.Dom.DOM;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Gate.TimeoutSeconds = 600;
bool isOld = args.Contains("old");
DOM.newerBrowserRules = !isOld;
DOM.OverrideViewport = (1200, 3000);
DOM.OverrideDpr = 1;
string folder = Path.Combine(Gate.Root, "tools/baselines/browser_rules");
string page = File.ReadAllText(Path.Combine(folder, "page.html")).Replace("FONTS", folder);
int styleEnd = page.IndexOf("</style>", StringComparison.Ordinal);
var style = document.createElement("style");
style.textContent = page[(page.IndexOf('>') + 1)..styleEnd];
document.head.appendChild(style);
var body = document.createElement("div");
body.innerHTML = page[(styleEnd + "</style>".Length)..];
document.body.setAttribute("style", "margin: 0");
document.body.appendChild(body);

double[] PlaceOf(Element element)
{
    if (element.hasAttribute("data-s"))
        return [element.scrollWidth, element.scrollHeight, element.clientWidth, element.clientHeight];
    var section = element.closest("section")!.getBoundingClientRect();
    var place = element.getBoundingClientRect();
    return [place.x - section.x, place.y - section.y, place.width, place.height];
}

string Print(double[] place) => string.Join(" ", place.Select(number => number.ToString("0.###")));

var chrome = JsonSerializer.Deserialize<Dictionary<string, double[]>>(File.ReadAllText(Path.Combine(folder, "chrome.json")))!;
Tick(1 / 60.0);
// a second layout of the same page must give the same places
foreach (string round in new[] { "", " again" })
{
    foreach (var element in body.querySelectorAll("[data-k], [data-s]"))
    {
        string name = element.getAttribute("data-k") ?? element.getAttribute("data-s")!;
        double[] here = PlaceOf(element);
        double most = here.Zip(chrome[name], (a, b) => Math.Abs(a - b)).Max();
        if (!isOld)
            Gate.Check(name + round, most <= 0.1, $"{Print(here)} (Chrome {Print(chrome[name])})");
        else if (most > 0.1 && round == "")
            Console.WriteLine($"  {name}: {Print(here)} (Chrome {Print(chrome[name])})");
    }
    foreach (var section in body.querySelectorAll("section"))
        section.setAttribute("style", "width: 421px");
    Tick(1 / 60.0);
    foreach (var section in body.querySelectorAll("section"))
        section.removeAttribute("style");
    Tick(1 / 60.0);
}
// a list in a page that is scaled to half: the row has to come into view, no more and no less (as in Chrome: 300)
var small = document.createElement("div");
small.innerHTML = "<div style=\"transform: scale(0.5); transform-origin: 0 0\"><div style=\"height: 100px; overflow: auto\">"
    + string.Concat(Enumerable.Repeat("<div style=\"height: 40px\"></div>", 10)) + "</div></div>";
document.body.appendChild(small);
Tick(1 / 60.0);
var list = small.firstElementChild!.firstElementChild!;
list.lastElementChild!.scrollIntoView(new { block = "nearest" });
Gate.Check("scrollIntoView in a scaled page", Math.Abs(list.scrollTop - 300) < 0.5, $"{list.scrollTop} (Chrome 300)");
if (!isOld)
    CheckScrollBars();
return isOld ? 0 : Gate.Report("browser rules: PASS", "browser rules: FAIL");

// Scroll bars pressed and dragged with the mouse. In Chrome the corner between two bars belongs to nobody, so what is heard
// there is not compared.
void CheckScrollBars()
{
    document.head.replaceChildren();
    document.body.replaceChildren();
    string html = File.ReadAllText(Path.Combine(folder, "scroll.html"));
    int end = html.IndexOf("</style>", StringComparison.Ordinal);
    var look = document.createElement("style");
    look.textContent = html[(html.IndexOf('>') + 1)..end];
    document.head.appendChild(look);
    document.body.innerHTML = html[(end + "</style>".Length)..];
    var heard = new List<string>();
    bool isPressed = false;
    foreach (string type in new[] { "pointerdown", "mousedown", "pointermove", "mousemove", "pointerup", "mouseup", "click" })
    {
        window.addEventListener(type, happened =>
        {
            var target = (Element)happened.target!;
            if (isPressed || !type.EndsWith("move"))
                heard.Add($"{type} {(target.id != "" ? target.id : target.localName)}");
        }, true);
    }
    void Frames(int count)
    {
        for (int i = 0; i < count; i++)
            Tick(1 / 60.0);
    }
    void MoveTo(JsonElement place) => SimulatedInput.mouseMove(place[0].GetSingle(), place[1].GetSingle());
    Frames(2);
    var answers = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "scroll.json"))).RootElement;
    foreach (var step in JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "scroll_steps.json"))).RootElement.EnumerateArray())
    {
        string name = step.GetProperty("name").GetString()!;
        var box = document.getElementById(step.GetProperty("box").GetString()!)!;
        MoveTo(step.GetProperty("press"));
        Frames(2);
        heard.Clear();
        isPressed = true;
        SimulatedInput.mouseDown(0);
        Frames(1);
        foreach (var place in step.GetProperty("moves").EnumerateArray())
        {
            MoveTo(place);
            Frames(1);
        }
        SimulatedInput.mouseUp(0);
        Frames(1);
        isPressed = false;
        var answer = answers.GetProperty(name);
        double left = answer.GetProperty("left").GetDouble(), top = answer.GetProperty("top").GetDouble();
        bool isSamePlace = Math.Abs(box.scrollLeft - left) <= 1 && Math.Abs(box.scrollTop - top) <= 1;
        Gate.Check($"scroll bar: {name}", isSamePlace, $"{box.scrollLeft} {box.scrollTop} (Chrome {left} {top})");
        string events = string.Join(", ", heard), chromeEvents = answer.GetProperty("heard").GetString()!;
        if (!name.Contains("corner"))
            Gate.Check($"scroll bar: {name}, events", events == chromeEvents, $"{events} (Chrome {chromeEvents})");
    }
}
