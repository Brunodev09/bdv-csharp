#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// Editor input self-test for tools/check_editor.cs (either backend: --webgpu / BDV_BACKEND=webgpu). Injects key events into
// the engine's real input context — the GLFW keyboard's KeyDown / KeyUp / KeyChar delegates, the same path a key press
// takes — and checks that ImGui and the editor see them: Ctrl+P and Cmd+P toggle play ⇄ pause (ImGui 1.91 derives
// io.KeyCtrl / KeySuper from ImGuiMod_* events: Silk 2.23's GL controller never sent them), a plain P does nothing,
// Ctrl+F focuses the scene search and typed characters + Backspace edit it. --f1: the editor starts closed and F1 opens
// it (its fonts join the atlas, whose texture is rebuilt between frames).
// Prints "EDITOR INPUT PASS" / "EDITOR INPUT FAIL" and exits with the number of failures. Opens a window for ~2 s.
//   dotnet run sketches/editor_input_test.cs -- [--webgpu] [--f1]
using System.Reflection;
using BdvEngine;
using BdvEngine.Editor;
using Silk.NET.Input;
using Key = Silk.NET.Input.Key;

bool f1Mode = args.Contains("--f1");
var cfg = new EngineConfig { EditorVisible = !f1Mode, Size = new(1100, 700), Title = "editor_input_test", ExitAfterFrames = 120 };
InputTest.F1Mode = f1Mode;
var engine = new Engine(new InputTest(), cfg);
InputTest.E = engine;
engine.Run();
Console.WriteLine(InputTest.Failures == 0 && InputTest.Done ? "EDITOR INPUT PASS" : $"EDITOR INPUT FAIL ({InputTest.Failures} failed{(InputTest.Done ? "" : ", did not finish")})");
return InputTest.Failures + (InputTest.Done ? 0 : 1);

sealed class InputTest : Game
{
    public static Engine E = null!;
    public static int Failures;
    public static bool F1Mode, Done;
    private int _frame;
    private IKeyboard? _kb;

    public override void Init()
    {
        World.Camera.Position = new System.Numerics.Vector3(0, 2, 6);
        World.Add(Primitives.Cube());
    }

    public override void Update(double dt) { }

    private void Raise(string evt, params object[] a)
    {
        for (var t = _kb!.GetType(); t != null; t = t.BaseType)
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                if (f.Name == evt && f.GetValue(_kb) is Delegate d) { d.DynamicInvoke(a); return; }
        Check($"keyboard event {evt} reachable", false, $"no {evt} delegate on {_kb.GetType().Name}");
    }
    private void Down(Key k) => Raise("KeyDown", _kb!, k, 0);
    private void Up(Key k) => Raise("KeyUp", _kb!, k, 0);
    private void Char(char c) => Raise("KeyChar", _kb!, c);

    private static void Check(string name, bool ok, string detail)
    {
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {name,-44} {detail}");
        if (!ok) Failures++;
    }

    // OnHud runs every rendered frame, also while the editor pauses the game
    public override void OnHud()
    {
        _frame++;
        if (_kb == null)
        {
            var input = (IInputContext)typeof(Engine).GetField("_input", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(E)!;
            _kb = input.Keyboards[0];
            Console.WriteLine($"  editor input test on {E.Backend}{(F1Mode ? " (F1)" : "")}");
        }
        if (F1Mode) { F1Steps(); return; }
        var sh = E.EditorShell!;
        switch (_frame)
        {
            case 20: Down(Key.ControlLeft); break;
            case 22: Down(Key.P); break;
            case 24: Up(Key.P); break;
            case 26: Up(Key.ControlLeft); break;
            case 32: Check("Ctrl+P toggles play → pause", !sh.Playing, $"playing={sh.Playing}"); Down(Key.SuperLeft); break;
            case 34: Down(Key.P); break;
            case 36: Up(Key.P); break;
            case 38: Up(Key.SuperLeft); break;
            case 44: Check("Cmd+P toggles pause → play", sh.Playing, $"playing={sh.Playing}"); Down(Key.P); break;
            case 46: Up(Key.P); break;
            case 50: Check("plain P does nothing", sh.Playing, $"playing={sh.Playing}"); Down(Key.ControlLeft); break;
            case 52: Down(Key.F); break;
            case 54: Up(Key.F); break;
            case 56: Up(Key.ControlLeft); break;
            case 60: Char('c'); break;
            case 61: Char('u'); break;
            case 62: Char('b'); break;
            case 64: Down(Key.Backspace); break;
            case 66: Up(Key.Backspace); break;
            case 70:
            {
                var tree = typeof(EditorShell).GetField("Tree", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sh)!;
                var filter = (string)tree.GetType().GetField("Filter")!.GetValue(tree)!;
                Check("Ctrl+F, type 'cub', Backspace → search box", filter == "cu", $"\"{filter}\"");
                Done = true;
                Engine.Quit();
                break;
            }
        }
    }

    private void F1Steps()
    {
        if (_frame == 10) { Check("editor closed at start", E.EditorShell?.Active != true, $"active={E.EditorShell?.Active == true}"); Down(Key.F1); }
        if (_frame == 12) Up(Key.F1);
        if (_frame == 40)
        {
            Check("F1 opens the editor with its fonts", E.EditorShell?.Active == true && EditorTheme.FontsLoaded,
                  $"active={E.EditorShell?.Active == true}, editor fonts in the atlas={EditorTheme.FontsLoaded}");
            Done = true;
            Engine.Quit();
        }
    }
}
