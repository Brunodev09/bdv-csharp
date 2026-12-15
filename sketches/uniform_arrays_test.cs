#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [malleus-environment] vec4 uniform ARRAYS (Material.Set(name, Vector4[]) / SurfaceHook.Set) and ShaderGlobals in custom
// GLSL programs (Materials.Shader), on both backends. Run tools/check_uniform_arrays.cs for the measured version.
//
//   dotnet run sketches/uniform_arrays_test.cs -- --shot /tmp/ua.png --frames 40 [--gl]
//
// Top-down view of six tiles in two rows. Each pair must render the SAME colour:
//   row 1 (custom GLSL):  uArr[2] (array, edited in place after the first frames) | uRef (a plain vec4)
//                         uGateGlobal (a ShaderGlobals uniform)                    | uRef2 (a plain vec4)
//   row 2 (hooked PBR):   emissive = uHArr[1] (array on the hook's material)       | emissive = uHRef (a plain vec4)
using BdvEngine;
using System;
using System.Numerics;

var arr = new Vector4[4];
var harr = new Vector4[3];
var final = new Vector4(0.85f, 0.25f, 0.1f, 1);      // what uArr[2] holds from frame 10 on (edited in place, no re-Set)
var hcol = new Vector4(0.1f, 0.55f, 0.9f, 1);
var gcol = new Vector4(0.2f, 0.7f, 0.3f, 1);
int frame = 0;

Sketch.Run(setup: w =>
{
    w.Camera.Perspective(fovDegrees: 40, near: 0.5f, far: 60f);
    w.Camera.Position = new Vector3(0, 14f, 0.01f);
    w.Camera.Target = Vector3.Zero;
    w.Environment.Sky = Vector3.Zero;
    w.Environment.Ambient = Vector3.Zero;
    ShaderGlobals.Declare("uGateGlobal", gcol);

    const string CustomArr = @"
uniform vec4 uArr[4];
void main() { fragColor = finalColor(uArr[2].rgb, 1.0); }";
    const string CustomRef = @"
uniform vec4 uRef;
void main() { fragColor = finalColor(uRef.rgb, 1.0); }";
    const string CustomGlobal = @"
void main() { fragColor = finalColor(uGateGlobal.rgb, 1.0); }";
    // the array starts WRONG (green in slot 2) and is fixed in place at frame 10
    arr[0] = new Vector4(1, 1, 1, 1); arr[1] = new Vector4(0, 0, 1, 1); arr[2] = new Vector4(0, 1, 0, 1); arr[3] = new Vector4(1, 0, 1, 1);
    var mArr = Materials.Shader("ua.arr", CustomArr).Set("uArr", arr);
    var mRef = Materials.Shader("ua.ref", CustomRef).Set("uRef", final);
    var mGlob = Materials.Shader("ua.glob", CustomGlobal);
    var mRef2 = Materials.Shader("ua.ref2", CustomRef.Replace("uRef", "uRef2")).Set("uRef2", gcol);

    var hookArr = new SurfaceHook("ua.hook.arr") { Uniforms = "uniform vec4 uHArr[3];", Fragment = "albedo = vec3(0.0); emissive = uHArr[1].rgb;" };
    var hookRef = new SurfaceHook("ua.hook.ref") { Uniforms = "uniform vec4 uHRef;", Fragment = "albedo = vec3(0.0); emissive = uHRef.rgb;" };
    harr[0] = new Vector4(1, 0, 0, 1); harr[1] = hcol; harr[2] = new Vector4(0, 1, 0, 1);
    var mHArr = Materials.New("ua.harr").WithPhysical(0, 1); mHArr.SurfaceHook = hookArr; mHArr.Set("uHArr", harr);
    var mHRef = Materials.New("ua.href").WithPhysical(0, 1); mHRef.SurfaceHook = hookRef; mHRef.Set("uHRef", hcol);

    void Tile(Material m, float x, float z) => w.Add(Primitives.Plane(2.6f)).At(x, 0, z).Material(m.Name);
    Tile(mArr, -4.5f, -3); Tile(mRef, -1.5f, -3); Tile(mGlob, 1.5f, -3); Tile(mRef2, 4.5f, -3);
    Tile(mHArr, -1.5f, 1.5f); Tile(mHRef, 1.5f, 1.5f);
    Console.WriteLine($"[ua] backend={(Gfx.IsRhi ? "webgpu" : "gl")}");
}, update: (w, dt) =>
{
    if (++frame == 10) arr[2] = final;   // in place: the material keeps the caller's array
});
