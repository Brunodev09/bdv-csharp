#:project ../../src/BdvEngine/BdvEngine.csproj
#:project ../../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// qa-final: the 2,000-row imperative mount as dom_components_perf.cs times it (10 mounts timed, then 10 mounts + layout),
// with the time split into phases and the GCs that land in each phase
using System.Diagnostics;
using System.Globalization;
using BdvEngine.Dom;
using static BdvEngine.Dom.DOM;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
DOM.OverrideViewport = (1600, 900);
DOM.OverrideDpr = 1;
var root = document.createElement("div"); root.id = "root"; document.body.appendChild(root);
document.body.style.cssText = "margin:0";
var css = document.createElement("style");
css.textContent = ".list,.rows{margin:0;padding:0;list-style:none;font:12px Arial} .row.hot{color:red}";
document.head.appendChild(css);
bool noLayout = args.Contains("--nolayout");
var ph = new double[4]; var gcs = new int[4]; int nm = 0;
string[] names = ["remove old", "build ul (create+class+text+append)", "root.appendChild", "total"];
int G() => GC.CollectionCount(0) + GC.CollectionCount(1) * 1000 + GC.CollectionCount(2) * 1000000;
void Step(bool m)
{
    long t0 = Stopwatch.GetTimestamp(); int g0 = G();
    while (root.lastChild != null) root.removeChild(root.lastChild);
    long t1 = Stopwatch.GetTimestamp(); int g1 = G();
    var ul = document.createElement("ul"); ul.className = "list";
    for (int r = 0; r < 2000; r++)
    {
        var li = document.createElement("li"); li.className = "row";
        li.append("Row ", r.ToString(CultureInfo.InvariantCulture), ": ", (r * 3).ToString(CultureInfo.InvariantCulture));
        ul.appendChild(li);
    }
    long t2 = Stopwatch.GetTimestamp(); int g2 = G();
    root.appendChild(ul);
    long t3 = Stopwatch.GetTimestamp(); int g3 = G();
    if (!m) return;
    ph[0] += Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds; gcs[0] += g1 - g0;
    ph[1] += Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds; gcs[1] += g2 - g1;
    ph[2] += Stopwatch.GetElapsedTime(t2, t3).TotalMilliseconds; gcs[2] += g3 - g2;
    ph[3] += Stopwatch.GetElapsedTime(t0, t3).TotalMilliseconds; gcs[3] += g3 - g0;
    nm++;
}
var med = new List<double>();
for (int pass = 0; pass < 4; pass++)
{
    for (int i = 0; i < 3; i++) { Step(false); _ = root.offsetHeight; }
    for (int s = 0; s < 15; s++)
    {
        _ = root.offsetHeight;
        long t0 = Stopwatch.GetTimestamp();
        for (int j = 0; j < 3; j++) Step(pass > 0);
        if (pass > 0) med.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds / 3);
        _ = root.offsetHeight;
        for (int j = 0; j < 3; j++) { Step(false); if (!noLayout) _ = root.offsetHeight; }
    }
}
med.Sort();
Console.WriteLine($"MOUNT median {med[med.Count / 2]:0.000} ms over {med.Count} samples");
for (int i = 0; i < 4; i++) Console.WriteLine($"PHASE {names[i],-38} {ph[i] / nm:0.000} ms   GCs in phase (g0 + 1000 g1 + 1e6 g2) {gcs[i]}");
Console.WriteLine($"GCs gen0 {GC.CollectionCount(0)} gen1 {GC.CollectionCount(1)} gen2 {GC.CollectionCount(2)}; heap {GC.GetTotalMemory(false) / 1048576.0:0.0} MB");
