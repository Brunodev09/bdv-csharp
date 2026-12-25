#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Gate: CSS files and font faces. Headless, from the repo root:
//
//   dotnet run tools/check_css_files.cs [font.woff2|ttf]
//
// A picture's relative address in a linked CSS file starts from that file's folder; in a <style> from the page's.
// A face with size-adjust: 125% lays out like the same font without it at 125 % of the font size: the widths of texts and
// the height of a line. A face without size-adjust, or with 100%, is not touched.
using System.Globalization;
using BdvEngine;
using BdvEngine.Dom;
using GateKit;
using static BdvEngine.Dom.DOM;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Gate.TimeoutSeconds = 600;
DOM.OverrideViewport = (1200, 800);
DOM.OverrideDpr = 1;
string font = args.Length > 0 ? args[0] : "/System/Library/Fonts/Supplemental/Georgia.ttf";
if (!File.Exists(font))
{
    Console.WriteLine($"no font at {font}: name one");
    return 2;
}

var style = document.createElement("style");
style.textContent = $$"""
    @font-face { font-family: Plain; src: url('{{font}}'); }
    @font-face { font-family: Same; src: url('{{font}}'); size-adjust: 100%; }
    @font-face { font-family: Larger; src: url('{{font}}'); size-adjust: 125%; }
    div { position: absolute; white-space: nowrap; line-height: normal; }
    """;
document.head.appendChild(style);

(double Width, double Height) Measure(string family, double size, string text)
{
    var line = document.createElement("div");
    line.setAttribute("style", $"font-family: {family}; font-size: {size}px");
    line.textContent = text;
    document.body.appendChild(line);
    DOM.Tick(1 / 60.0);
    var bounds = line.getBoundingClientRect();
    line.remove();
    return (bounds.width, bounds.height);
}

string folder = Directory.CreateTempSubdirectory("bdv_css_files").FullName;
Directory.CreateDirectory(Path.Combine(folder, "css", "area"));
const string Rules = """
    NAME.plain { background-image: url(../../art/a.png) }
    NAME.quoted { background-image: url("../../art/a.png") }
    NAME.spaced { background-image: url( '../../art/a.png' ) }
    NAME.whole { background-image: url(/art/a.png) }
    NAME.data { background-image: url(data:image/gif;base64,R0lGODlhAQABAAAAACw=) }
    """;
string file = Path.Combine(folder, "css", "area", "skin.css");
File.WriteAllText(file, Rules.Replace("NAME", ".linked"));
var link = document.createElement("link");
link.setAttribute("rel", "stylesheet");
link.setAttribute("href", file);
document.head.appendChild(link);
var inline = document.createElement("style");
inline.textContent = Rules.Replace("NAME", ".inline");
document.head.appendChild(inline);

string AddressOf(string classes)
{
    var box = document.createElement("div");
    box.setAttribute("class", classes);
    document.body.appendChild(box);
    DOM.Tick(1 / 60.0);
    string shown = getComputedStyle(box).backgroundImage;
    box.remove();
    return shown.Replace("\"", "").Replace("'", "");
}

foreach (string rule in new[] { "plain", "quoted", "spaced" })
{
    Gate.Check($"linked file: {rule}", AddressOf("linked " + rule) == $"url({folder}/art/a.png)", AddressOf("linked " + rule));
    Gate.Check($"<style> as written: {rule}", AddressOf("inline " + rule) == "url(../../art/a.png)", AddressOf("inline " + rule));
}
foreach (string rule in new[] { "whole", "data" })
    Gate.Check($"left alone: {rule}", AddressOf("linked " + rule) == AddressOf("inline " + rule), AddressOf("linked " + rule));
Directory.Delete(folder, true);

foreach (string text in new[] { "Hollow Rat", "Odette, 14 credits", "jgpqy AVTo" })
{
    var plain = Measure("Plain", 20, text);
    var same = Measure("Same", 20, text);
    var grown = Measure("Plain", 25, text);
    var larger = Measure("Larger", 20, text);
    Gate.Check($"100% changes nothing: {text}", plain == same, $"{plain} = {same}");
    // the em square is a whole number of units: 125 % of 2048 rounds to 1638, which is 0.02 % off
    Gate.Check($"125% of 20 px = 25 px: {text}", Math.Abs(larger.Width - grown.Width) < 0.06 && Math.Abs(larger.Height - grown.Height) <= 1,
               $"{larger} = {grown}");
}
return Gate.Report("CSS files: PASS", "CSS files: FAIL");
