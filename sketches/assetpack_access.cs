#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [wyrdmark-assets] Can this process read the WYRDMARK asset pack? macOS privacy rules gate ~/Desktop per launching app.
// Prints ACCESS lines for the pack read directly and through a symlink made in the temp folder (docs/native/assets.md §1).
//   dotnet run sketches/assetpack_access.cs -- --exit-after 10 [--pack <dir>]     (also under tools/bdv-live / tools/bdv-editor)
using BdvEngine;
var cli = Environment.GetCommandLineArgs();
int pi = Array.IndexOf(cli, "--pack");
string pack = pi >= 0 && pi + 1 < cli.Length ? cli[pi + 1] : Path.Combine(Environment.GetEnvironmentVariable("HOME")!, "Desktop/Work/bdv-architect/wyrdmark/port-assets");
string link = Path.Combine(Path.GetTempPath(), $"assetpack-access-{Environment.ProcessId}");
try { if (!Directory.Exists(link)) Directory.CreateSymbolicLink(link, pack); } catch (Exception e) { Console.WriteLine($"ACCESS symlink not made: {e.Message}"); }
string Probe(string r)
{
    try { var b = File.ReadAllBytes(Path.Combine(r, "manifests/veg.json")); var n = Directory.GetFiles(Path.Combine(r, "glb/veg")).Length; return $"ok {b.Length} B, {n} veg GLBs"; }
    catch (Exception e) { return $"FAIL {e.GetType().Name}: {e.Message}"; }
}
int frames = 0;
Sketch.Run(setup: w => { Console.WriteLine($"ACCESS direct {pack}: {Probe(pack)}"); Console.WriteLine($"ACCESS symlink {link}: {Probe(link)}"); w.Camera.Position = new System.Numerics.Vector3(0, 2, 4); },
           update: (w, dt) => { if (++frames == 3) { Console.WriteLine($"ACCESS-UPDATE direct: {Probe(pack)}; symlink: {Probe(link)}"); try { Directory.Delete(link); } catch { } } });
