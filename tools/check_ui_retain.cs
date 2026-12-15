#:project GateKit/GateKit.csproj
// [wyrdmark-perf-ui] Retained UI layers (UiCompositor.Retain, docs/native/hud.md "Retained layers"), on WebGPU AND OpenGL.
//
//   dotnet run tools/check_ui_retain.cs
//
// Runs sketches/ui_retain_gate.cs on both backends. Every step renders the same styled UI twice — layers drawn every frame (the old
// path) and retained layers — and compares the two read-backs texel by texel. Checks:
//   pixels    every step, both backends: the retained picture equals the immediate one exactly (drop-shadow chains, blur, colour
//             matrix, px-stop mask, rounded overflow clip, rotation, translate + scale, blend mode, cached filtered images, layers
//             nested in layers — plain ones composited in the parent's batch, masked ones through the shader);
//   reuse     a frame where nothing changed draws no layer and runs no pass;
//   invalidation  a change redraws exactly the layers whose pixels it changes (and their ancestors), nothing else: a text, a
//             canvas upload under a nested mask, a child of the round clip, a texture rewritten in place (Texture.Update bumps
//             ContentVersion), a nested box's colour, an opacity; a move of a translated box redraws nothing (its layer is
//             composited at the new place).
using GateKit;

Gate.TimeoutSeconds = 300;
// what each step must redraw (retained layers drawn); the warm-up frames before step 0 drew every layer once
var want = new Dictionary<string, int>
{
    ["first"] = 0, ["steady"] = 0, ["text"] = 1, ["steady2"] = 0, ["canvas"] = 2, ["round-child"] = 1, ["move"] = 0,
    ["tex-update"] = 1, ["nested-colour"] = 2, ["opacity"] = 1, ["steady3"] = 0,
};
foreach (var backend in new[] { Gate.WebGpu, Gate.Gl })
{
    string o = Gate.RunSketchOn(backend, "sketches/ui_retain_gate.cs", "--shot", Gate.TempFile($"retain_{backend}.png"), "--size", "960x540", "--frames", "60", "--nostats");
    string B = backend == Gate.Gl ? "GL    " : "WebGPU";
    if (!Gate.Has(o, "RETAINGATE done")) { Console.Error.WriteLine($"  {backend}: the sketch did not finish\n{o}"); Gate.Check($"{B} sketch ran", false, "no 'RETAINGATE done'"); continue; }
    int layers = 0; bool anyBatched = false;
    foreach (var line in o.Split('\n'))
    {
        if (!line.StartsWith("RETAINGATE step=")) continue;
        Gate.Info($"{B} {line.Trim()}");
        string name = Gate.Text(line, @"name=(\S+)") ?? "?";
        int drawn = Gate.Int(line, @" drawn=(\d+)"), lay = Gate.Int(line, @"layers=(\d+)"), passes = Gate.Int(line, @" passes=(\d+)");
        int diff = Gate.Int(line, @"diff=(\d+)"), inb = Gate.Int(line, @"inbatch=(\d+)"), changed = Gate.Int(line, @"changed=(\d+)");
        float maxd = Gate.Float(line, @"maxd=([\d.]+)");
        if (inb > 0) anyBatched = true;
        if (name == "first") layers = lay;
        Gate.Check($"{B} {name}: retained picture = immediate picture", diff == 0, $"{diff} channels differ, max |Δ| {maxd}/255");
        if (!want.TryGetValue(name, out int w)) continue;
        bool steady = name.StartsWith("steady") || name == "first";
        int immDrawn = Gate.Int(line, @"immediateDrawn=(\d+)");
        if (name == "first") Gate.Check($"{B} first: the immediate path draws every layer, the warm cache none", immDrawn == lay && drawn == 0, $"immediate {immDrawn} of {lay}, retained {drawn}");
        if (w == 0 && steady) Gate.Check($"{B} {name}: nothing drawn, no pass, the same picture", drawn == 0 && passes == 0 && changed == 0, $"drawn {drawn}, passes {passes}, {changed} channels changed");
        else if (w == 0) Gate.Check($"{B} {name}: the picture changes, no layer redrawn", drawn == 0 && passes == 0 && changed > 0, $"drawn {drawn}, passes {passes}, {changed} channels changed");
        else Gate.Check($"{B} {name}: exactly the changed layers redrawn", drawn == w && changed > 0, $"drawn {drawn} (want {w}), {changed} channels changed");
    }
    Gate.Check($"{B} plain layers are composited in the batch", anyBatched, "no layer drawn in the batch");
    Gate.Check($"{B} all layer kinds present", layers >= 10, $"{layers} layers");
}
return Gate.Report("UI RETAIN PASS — retained layers draw the same pixels and are redrawn exactly when they change", "UI RETAIN FAIL");
