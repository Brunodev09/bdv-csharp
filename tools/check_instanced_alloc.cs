#:project GateKit/GateKit.csproj
// [malleus-roads] Instanced draws allocate nothing per frame when many InstancedMeshComponents share one mesh (each draw
// re-points the mesh's vertex array at that component's instance stream). sketches/instanced_shared_alloc.cs renders twelve
// components × 16 cubes with a shadow-casting material, once sharing one mesh and once with a copy each; the shared run
// must allocate no more per frame than the own-mesh run, on GL and on WebGPU (WebGPU rebuilt its vertex layout on every
// re-point: ~1 KB per draw and pass, docs/WEBGPU.md "vertex layouts").
//
//   dotnet run tools/check_instanced_alloc.cs        (both backends, ~1 min)
using System.Globalization;
using GateKit;

foreach (var be in new[] { "gl", "webgpu" })
{
    double shared = Run(be, false), own = Run(be, true);
    Gate.Check($"{be}: shared mesh allocates as own", shared >= 0 && own >= 0 && shared - own < 256,
               $"shared {shared:F0} B/frame, own meshes {own:F0} B/frame");
}
return Gate.Report("INSTANCED ALLOC PASS — a mesh shared by many instanced components draws without garbage",
                   "INSTANCED ALLOC FAIL");

static double Run(string backend, bool own)
{
    string png = Gate.TempFile($"isa_{backend}_{(own ? "own" : "shared")}.png");
    var args = new List<string> { "--shot", png, "--frames", "120" };
    if (own) args.Add("--own");
    string output = Gate.RunSketchOn(backend, "sketches/instanced_shared_alloc.cs", args.ToArray());
    var v = Gate.Text(output, @"bytesPerFrame=([\d.]+)");
    return v != null ? double.Parse(v, CultureInfo.InvariantCulture) : -1;
}
