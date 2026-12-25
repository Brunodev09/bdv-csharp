#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=true
// Gate: the page rules of DOM.newerBrowserRules against Chrome. Headless, from the repo root:
//
//   dotnet run tools/check_browser_rules.cs          with the rules: every place as in Chrome (within 0.1 px)
//   dotnet run tools/check_browser_rules.cs old      without them: prints what the rules change, and by how much
//
// tools/baselines/browser_rules: page.html (small examples) and chrome.json (made with measure.mjs there).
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
    foreach (var element in body.querySelectorAll("[data-k]"))
    {
        string name = element.getAttribute("data-k")!;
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
return isOld ? 0 : Gate.Report("browser rules: PASS", "browser rules: FAIL");
