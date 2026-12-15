#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// The DOM clock under a fixed step (tools/check_dom_fixes.cs): prints the requestAnimationFrame timestamp step each frame.
//   dotnet run sketches/dom_fixes_clock.cs -- --fixed-dt 0.016 --exit-after 12 --offscreen --nostats
using System.Globalization;
using BdvEngine;
using BdvEngine.Dom;
using static BdvEngine.Dom.DOM;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
double last = double.NaN;
void Frame(double t)
{
    if (!double.IsNaN(last)) Console.WriteLine($"CLOCK {(t - last).ToString("R", CultureInfo.InvariantCulture)}");
    last = t;
    requestAnimationFrame(Frame);
}
Sketch.Run(
    setup: w => { document.body.innerHTML = "<div>clock</div>"; requestAnimationFrame(Frame); },
    hud: w => document.render(),
    title: "dom clock", width: 320, height: 200);
