#:project GateKit/GateKit.csproj
// [wyrdmark-lead 2026-11-28] Quitting never touches a released GPU device. _window.Close() (Engine.Quit, --exit-after, the end
// of --bench, a present capture) raises Closing SYNCHRONOUSLY and the device is disposed inside it; the rest of that frame —
// OnUpdate's finally: the frame-end services (EngineFrame.End: WYRDMARK's vfx, flora, places, fauna … views) and
// GpuUploads.Pump(), and any render callback — must not run. Before the guard (Engine._shutDown) a frame-end handler that
// created a GPU buffer on the quit frame reached wgpu-native with a released device: "invalid device" in
// wgpuDeviceCreateBuffer, a Rust panic that cannot unwind → the process aborted (WYRDMARK crash reports of 2026-11-28,
// after --bench and quit). sketches/quit_pending_test.cs: 200 uploads queued under a one-item budget, Engine.Quit(), and a
// frame-end handler that creates a GPU buffer on the frame the window closes.
//
//   ~/dev/bdv-mal/tools/onelock.sh game dotnet run tools/check_quit.cs
using GateKit;

foreach (var be in new[] { "webgpu", "gl" })
{
    var r = Gate.TryRunSketchOn(be, "sketches/quit_pending_test.cs", new[] { "--size", "320x200", "--nostats", be == "gl" ? "--gl" : "--webgpu" }, 180);
    bool queued = r.Output.Contains("[quit-pending] quitting with");
    bool late = r.Output.Contains("frame-end GPU buffer on the quit frame");
    bool panic = r.Output.Contains("invalid device") || r.Output.Contains("panicked");
    Gate.Check($"[{be}] quit with uploads queued: the process exits cleanly", r.Ok && queued && r.Output.Contains("[quit-pending] clean exit") && !panic,
               $"exit {r.ExitCode}{(r.TimedOut ? " (timeout)" : "")} · queued at quit {queued} · panic {panic}");
    Gate.Check($"[{be}] no frame-end work after the window closed", !late, late ? "a frame-end handler ran after Close()" : "none");
}
return Gate.Report("QUIT PASS — closing the window mid-frame never touches the released GPU device (frame-end services, uploads, render)",
                   "QUIT FAIL");
