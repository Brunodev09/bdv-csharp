#:project GateKit/GateKit.csproj
// Dual-backend gate (WebGPU phase B, docs/WEBGPU.md §7): renders every SCENE below on OpenGL and on WebGPU and compares
// the pictures, reruns whole GATES on both backends, and prints a WebGPU coverage table (also <out>/coverage.md).
//
//   dotnet run tools/check_backends.cs                      scenes + gates (long: the gates alone take ~1 h on GL + WebGPU)
//   dotnet run tools/check_backends.cs -- --quick           the rows marked Quick (a few minutes)
//   dotnet run tools/check_backends.cs -- --scenes          scenes only            --gates   gates only
//   dotnet run tools/check_backends.cs -- --only hello3d,skin_test,check_lod      (names; a trailing * is a prefix match)
//   dotnet run tools/check_backends.cs -- --list            the rows, nothing run
//   options: --out DIR      PNGs (<name>.gl/.webgpu/.diff/.compare.png), logs/ and coverage.md   (default /tmp/bdv_backends)
//            --pairs DIR    also copy every side-by-side there as <name>_gl_vs_webgpu.png
//            --reuse-gl     keep <out>/<name>.gl.png from an earlier run (GL pictures don't change while WebGPU is ported)
//            --repeat-gl    render GL twice too: a "GL vs GL" column shows which scenes are not deterministic
//            --timeout S    per sketch/game run (default 240; builds get 900, whole gates 40 min)
//            --no-build     run the dlls of earlier builds (projects' bin/Debug, sketches' newest file-app build): no build
//            --keep-tmp     keep <out>/tmp-gl and <out>/tmp-webgpu: every child (sketch, game, gate and what a gate starts)
//                           runs with TMPDIR there, so the backends never share temp files (deleted at the end otherwise)
// Exit code: non-zero iff a Required row fails (a Required scene must give the same picture on both backends within its
// tolerance with no wgpu validation errors; a Required gate must pass on WebGPU).
//
// [wave 3 editor] Editor rows: a sketch / project with --editor is shot with the editor open (the whole editor window) from a
// fresh editor home (BDV_EDITOR_HOME per run: default layout, nothing of the user's); target "editorhost:[<target>]" runs the
// editor host (tools/Live --editor --offscreen, no target = the Project Manager) and saves /editor/screenshot?what=editor.
// Ignore = regions left out of the comparison (fractions x0,y0,x1,y1;… — painted grey in both pictures): the console's
// text and the fps counter differ by backend / machine load, not by rendering.
//
// Make ANY gate run on WebGPU without this driver:  BDV_GATE_BACKEND=webgpu dotnet run tools/check_x.cs
//                                              or:  dotnet run tools/check_x.cs -- --webgpu
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using GateKit;
using static Expect;

// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
// SCENES — later waves edit this table: flip a row to Required when its feature lands on WebGPU (and set its tolerance).
//
// Every scene renders with   --shot <png> --frames <Frames> --size <Size> --offscreen --dpr <Dpr> --nostats --fixed-dt 0.016667
// (Dpr default 1; the "_dpr2" rows render at 2 device px per CSS / window px, like a Retina window)
// plus its Args. Target = a sketch (built once, its dll run on both backends from the repo root) or a project directory
// (built once, its dll run from that directory).
// Expect: Required = must match on WebGPU (fails the run) | Tracking = reported only (GL-only today / expected to differ).
// Tol8 / Tol24 (default 0.5 / 0.1): a match is at most Tol8 % of the pixels off by > 8 (largest channel difference) and
//        Tol24 % off by > 24. Phase A's static scenes differ by 0.00–0.02 % (z-fighting, edge pixels), so the default
//        catches a missing object or a wrong tone curve but not a single missing line; tighten a row if that matters.
// Needs: phase-B features the picture depends on beyond phase A (static meshes, lights, sun shadows, material maps,
//        blending, fog, ImGui): sky, postfx, particles, skinned, instanced, custom-shader, hooks, overlay, snapshot, 2d,
//        ui, fonts, canvas (dynamic textures), three, render-targets, batching, game-passes. The summary lists a feature
//        as GL-only while any row that needs it still differs / fails.
// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
// [wave 3 editor] regions of the editor rows left out of the comparison: the console panel (its text: backend log lines,
// timings) and the top bar's fps counter, in the default 1600x1000 layout
const string EditorIgnore = "0.4175,0.722,0.7575,1;0.86,0,1,0.022";
const string ManagerIgnore = "0.86,0,1,0.025";
Scene[] scenes =
[
    //  name                target                          args                     expect    needs                                       note
    new("webgpu_demo",      "sketches/webgpu_demo.cs",      "",                      Required, "",                                         "phase A picture test: lit + textured + shadowed static meshes", Frames: 4, Quick: true),
    new("hello3d",          "sketches/hello3d.cs",          "",                      Required, "",                                         "PBR sphere, unlit grid lines (the grid z-fights with the floor: 0.02 % differ)", Quick: true),
    new("render_test",      "sketches/render_test.cs",      "",                      Required, "postfx custom-shader overlay",             "vertex colours, normal/emissive maps, 24 lights, overlay layer, additive shader material, HDR bloom", Frames: 20),
    new("shadow_test",      "sketches/shadow_test.cs",      "",                      Required, "skinned",                                  "sun shadows from static + skinned casters", Quick: true),
    new("cutout_test",      "sketches/cutout_test.cs",      "",                      Required, "",                                         "alpha-cutout card and its holed shadow"),
    new("sdf_demo",         "sketches/sdf_demo.cs",         "--view head",           Required, "",                                         "SDF sculpt kit: MALLEUS's Crouching Shadow meshed off the main thread (SdfMesher.BuildAsync), candle-lit close-up (docs/native/geometry.md)", Frames: 30),
    new("geometry_tools",   "sketches/geometry_tools_test.cs", "",                   Required, "instanced skinned",                        "Raycaster hits (static / instanced / skinned), a projected decal, SurfaceSampler pebbles on a torus knot", Frames: 12),
    new("culling_test",     "sketches/culling_test.cs",     "",                      Required, "",                                         "frustum culling of a big field + automatic instancing"),
    new("lod_test",         "sketches/lod_test.cs",         "",                      Required, "",                                         "LodComponent ladder"),
    new("sky_test",         "sketches/sky_test.cs",         "",                      Required, "sky",                                      "sky gradient + fog over a pillar row", Frames: 40),
    new("transparency_test","sketches/transparency_test.cs","",                      Required, "",                                         "sorted transparent panes"),
    new("parity_test",      "sketches/parity_test.cs",      "",                      Required, "postfx",                                   "three.js parity, default --scene shadow: PCF shadows, tone-mapped output + clear colour"),
    new("postfx_test",      "sketches/postfx_test.cs",      "",                      Required, "postfx",                                   "tonemap, exposure, bloom, grading, vignette"),
    new("particles_test",   "sketches/particles_test.cs",   "",                      Required, "particles",                                "4 particle systems, blend modes", Frames: 60),
    new("skin_test",        "sketches/skin_test.cs",        "",                      Required, "skinned",                                  "skinned glTF capsule, animated", Frames: 90),
    new("shaderhook_test",  "sketches/shaderhook_test.cs",  "",                      Required, "hooks custom-shader instanced skinned",    "surface hooks on static/instanced/skinned lanes"),
    new("three_materials",  "sketches/three_materials.cs",  "",                      Required, "three",                                    "three.js Standard/Physical/Lambert/Toon/Basic materials (wave 2: WebGLRenderer / ThreeProgram on Gfx.Ctx)"),
    new("three_rt_targets", "sketches/three_rt_targets.cs", "",                      Required, "three",       "three.js render targets + ShaderMaterial (wave 2)"),
    new("three_points",     "sketches/three_points.cs",     "",                      Required, "three points",                             "three.js Points (gl_PointSize: point sprites as instanced quads on WebGPU), lines, line loops, sprites"),
    new("canvas2d_demo",    "sketches/canvas2d_demo.cs",    "",                      Required, "canvas",                                   "Canvas2D into CanvasTextures (re-uploaded every frame)", Quick: true),
    new("hello2d",          "sketches/hello2d.cs",          "",                      Required, "2d",                                       "SpriteBatcher / Draw in an ortho camera (wave 2: 2D lane on Gfx.Ctx)"),
    new("ui_game_demo",     "sketches/ui_game_demo.cs",     "",                      Required, "ui fonts 2d",                              "game UI widgets over a lit 3D scene (--state tooltip; wave 2: UiDraw / SpriteBatcher / fonts on Gfx.Ctx)"),
    new("font_atlas_demo",  "sketches/font_atlas_demo.cs",  "",                      Required, "fonts 2d",                                 "pre-rendered font atlases on the HUD (wave 2)"),
    // [wave 2 2d] Retina: the HUD text paths at --dpr 2 (atlas / SDF / pixel fonts, SpriteBatcher Label, UiDraw SDF text over 3D)
    new("font_atlas_demo_dpr2","sketches/font_atlas_demo.cs","",                     Required, "fonts 2d",                                 "font atlases at --dpr 2 (Retina): multi-size atlases, BMFont, SDF outline/glow, pixel font, classic Label", Dpr: 2, Quick: true),
    new("ui_game_demo_dpr2", "sketches/ui_game_demo.cs",    "",                      Required, "ui fonts 2d",                              "game UI at --dpr 2 (Retina): SDF text, nine-slice, icons over a lit 3D scene", Dpr: 2),
    new("proctex_demo",     "sketches/proctex_demo.cs",     "",                      Required, "",                                         "procedural textures on lit/PBR blocks"),
    new("webgpu_resources", "sketches/webgpu_resources.cs", "",                      Required, "render-targets snapshot instanced custom-shader hooks", "phase B wave 1 resources: data/float/half/R8/RG8/RGB textures, arrays, generated mips, sub-rect updates, snapshot texture, InstancedMeshComponent + attributes, dynamic mesh, draw range, lines", Frames: 12),
    new("webgpu_device",    "sketches/webgpu_device_test.cs", "",                    Required, "render-targets",                           "[wave 3] device completeness through Gfx.Ctx: stencil test (REPLACE / INCR / EQUAL / NOTEQUAL + read mask, stencil clears, stencil kept across a target switch), 4x MSAA renderbuffers resolved by a blit, glPolygonMode wireframe, base-instance draw, GL_TIME_ELAPSED query", Frames: 8, Quick: true),
    new("render_features_demo","sketches/render_features_demo.cs","",                Required, "postfx custom-shader overlay",             "ACES + bloom + vignette over many lights (HDR rounding: ±1–2 levels)", Frames: 20),
    new("pixelart_test",    "sketches/pixelart_test.cs",    "",                      Required, "postfx render-targets",                    "pixel-art post-fx: outlines from the depth texture"),
    new("battlemap_test",   "sketches/battlemap_test.cs",   "",                      Required, "postfx render-targets",                    "battlemap look: ink outlines, top-down AO, 2D night lights (depth texture)"),
    new("attributes_test",  "sketches/attributes_test.cs",  "",                      Required, "hooks custom-shader instanced",            "custom per-vertex / per-instance attributes on every lane"),
    new("view_model",       "sketches/view_model.cs",       "",                      Required, "overlay",                                  "first-person overlay layer"),
    new("geometry_demo",    "sketches/geometry_demo.cs",    "",                      Required, "",                                         "procedural geometry"),
    // the games: a dev view or a quick start under --fixed-dt (Netherreign mutes itself under --shot)
    new("netherreign_smoke","src/Examples/Netherreign",     "--view smoke",          Required, "postfx skinned",                           "foundation view: exported models + battlemap look (post-fx), characters skinned"),
    new("netherreign_quick","src/Examples/Netherreign",     "--quick --seed 7",      Required, "game-passes ui fonts 2d", "quick start with the HUD visible: terrain shader, fog of war, portal ring, villagers, the game UI (Gui / UiDraw / font atlases); the portal VFX is not deterministic on GL (3.8 % > 8, 1.4 % > 24 between two GL runs; the HUD itself matches)", Frames: 60, Tol8: 4.5, Tol24: 2.0),
    new("novaroma_smoke",   "src/Examples/NovaRoma",        "--view smoke",          Required, "postfx skinned",                           "foundation view: models + pixel look (post-fx), skinned human"),
    new("darkerbelow_smoke","src/Examples/DarkerBelow",     "--view smoke",          Required, "postfx skinned",                           "foundation view: ACES + bloom (post-fx), skinned skeleton"),
    new("delvehold_terrain","src/Examples/Delvehold",       "--view port_terrain",   Required, "three",                     "Delvehold PixelRenderer: three.js into pixel render targets (wave 2)"),
    // [wave 2] the games' HUDs and the C# Delvehold (three + DOM), quick starts under --fixed-dt
    // (the games' quick starts are not deterministic on GL — NovaRoma's camera, DarkerBelow's grain: their UI dev views are)
    new("novaroma_ui",      "src/Examples/NovaRoma",        "--view ui",             Required, "ui fonts 2d",                              "the game UI with the TS mock data (Gui / UiDraw / font atlases / icons)", Frames: 30),
    new("darkerbelow_hud",  "src/Examples/DarkerBelow",     "--view ui_hud --still", Required, "ui fonts 2d",                              "in-raid HUD fed by a fake game loop (Gui / UiDraw / font atlases)", Frames: 30),
    new("delvehold_title",  "src/Examples/Delvehold",       "",                      Required, "three dom",                                "title screen: three.js backdrop (PixelRenderer) + HTML/CSS menu (BdvEngine.Dom)", Frames: 60),
    new("delvehold_quick",  "src/Examples/Delvehold",       "--quick --seed 7",      Required, "three dom",                                "quick start: three.js world into pixel render targets + the DOM HUD; the heroes' AI, the portal and the portraits are not deterministic on GL (2.3–3.9 % > 8 between two GL runs): the tolerance catches a missing world / HUD, not a moved hero", Frames: 60, Tol8: 6, Tol24: 5),
    new("delvehold_ui",     "src/Examples/Delvehold",       "--view ui --panel inventory", Required, "three dom fonts",                    "DOM UI dev view on the mock GameApi over a small scene (inventory panel)", Frames: 30),
    // [wave 2] text at 2 device px per CSS px (Retina windows): pixel-ratio bugs (1× targets / glyphs magnified) only show here
    new("dom_text_dpr2",    "sketches/dom_page.cs",         "--page sketches/assets/dom/pages/glyphs.html", Required, "dom fonts",            "DOM text at --dpr 2: 60 runs of Chrome glyph-atlas text (fallback fonts, sizes, weights, italics)", Frames: 6, Size: "800x200", Dpr: 2, Quick: true),
    new("dom_delvehold_dpr2","sketches/dom_delvehold.cs",   "--scene menu",          Required, "dom fonts",                                "Delvehold UI chunk at --dpr 2: HUD + Menu window text over layers (clip-path shields, shadows)", Frames: 10, Size: "1000x600", Dpr: 2),
    new("delvehold_monsters","src/Examples/Delvehold",      "--view port_monsters --hud 0 --flicker 0", Required, "three skinned",         "every monster (skinned three.js models), frozen for parity", Frames: 30),
    // [wave 2] the original TypeScript games compiled by tsnet (docs/TSNET.md §10), on the deterministic page protocol (--vt:
    // seeded Math.random / uuids, virtual clock) of tools/check_tsnet_web.cs; the first run compiles (cached afterwards)
    new("tsnet_netherreign_menu",  "tsnet:netherreign",  "",                     Required, "three dom canvas",                         "TS Netherreign title menu (three.js backdrop + DOM menu)", Vt: "seed=1;uuidSeed=0x5eed;start=fonts;frames=120;maxFrames=600"),
    new("tsnet_netherreign_quick", "tsnet:netherreign",  "",                     Required, "three dom canvas",                         "TS Netherreign ?quick=1&seed=7: three.js world + the DOM HUD (minimap canvas, panels)", Vt: "seed=1;uuidSeed=0x5eed;frames=60;hold=420;maxFrames=1500", App: "--quick 1 --seed 7"),
    new("tsnet_darkerbelow_menu",  "tsnet:darker-below", "",                     Required, "three dom postfx",                         "TS Darker Below title menu over the 3D lobby (EffectComposer: UnrealBloom / OutputPass)", Vt: "seed=1;uuidSeed=0x5eed;start=fonts;frames=180;maxFrames=900"),
    new("tsnet_novaroma_quick",    "tsnet:nova-roma",    "",                     Required, "three dom",                                "TS Nova Roma ?quick=1&seed=7: three.js world + DOM HUD", Vt: "seed=1;uuidSeed=0x5eed;frames=60;hold=300;maxFrames=1500", App: "--quick 1 --seed 7"),
    new("tsnet_delvehold_quick",   "tsnet:delvehold",    "",                     Required, "three dom",                                "TS Delvehold ?quick=1&seed=1234: pixel-art world (PixelRenderer render targets, toon + outlines) + the DOM HUD", Vt: "seed=1;uuidSeed=0x5eed;start=playing;frames=120;maxFrames=1500", App: "--quick 1 --seed 1234"),
    new("tsnet_rocketshop_station","tsnet:rocket-shop",  "",                     Required, "three dom postfx",                         "TS Rocket Shop ?quick=1: the street (MSAA + depth-texture ink outlines, UnrealBloom, grade) + DOM HUD; the ink pass reads the depth of an MSAA target — GL resolves it with a depth blit, WebGPU renders it single-sampled at sample 0 — so the chain-link fence's thin wires differ (0.13 % > 24)", Vt: "seed=1;uuidSeed=0x5eed;start=fonts;frames=300;maxFrames=1500", App: "--quick 1", Tol24: 0.3),
    new("tsnet_rocketshop_bench",  "tsnet:rocket-shop",  "",                     Required, "three dom postfx",                         "TS Rocket Shop bench close-up of the refuel station: GTAO + OutlinePass + bloom + grade, DOM side panel", Vt: "seed=1;uuidSeed=0x5eed;start=fonts;pre=240;frames=240;maxFrames=2500;eval=dbg.machine('refuel_station')", App: "--quick 1"),
    // played rows (start=ready, scripted input, virtual audio clock): the screen the input leads to must look the same on both backends
    new("tsnet_cultlamb_newgame", "tsnet:cult-lamb",    "",                     Required, "three dom",                                "TS Fold of the Lamb: title → New Game → slot 1 by mouse clicks, the difficulty screen over the save slots (CSS backdrop-filter blur over the title's three.js backdrop)", Vt: "seed=1;uuidSeed=0x5eed;start=ready;vaudio=1;frames=220;input=60:click 295 368,120:click 300 380", Size: "1280x720"),
    new("tsnet_cultlamb_dungeon", "tsnet:cult-lamb",    "",                     Required, "three dom postfx",                         "TS Fold of the Lamb: a Gloomwood combat room after walk / combo / roll input (painted cards with alpha-to-coverage on the MSAA composer target, bloom, grade, DOM HUD)", Vt: "seed=1;uuidSeed=0x5eed;start=ready;vaudio=1;frames=160;input=30:keydown KeyW,70:keyup KeyW,80:key KeyK,95:key KeyK,110:key KeyK,130:key Space", App: "--quick dungeon --biome gloomwood --level 1 --room combat", Size: "1280x720"),
    new("tsnet_diveordie_camp",   "tsnet:dive-or-die",  "",                     Required, "three dom",                                "TS Dive or Die: the camp with the Diving Deck opened by a click (DOM panels with masks / backdrop-filter over the painted camp)", Vt: "seed=1;uuidSeed=0x5eed;start=ready;vaudio=1;frames=120;input=40:click 38 152", App: "--quick camp --day 3", Size: "1280x720"),
    new("tsnet_diveordie_dive",   "tsnet:dive-or-die",  "",                     Required, "three dom",                                "TS Dive or Die: a dive after swim / dash / lantern input (2D side view on three.js, the diver light, the DOM HUD and O2 tank)", Vt: "seed=1;uuidSeed=0x5eed;start=ready;vaudio=1;frames=200;input=20:keydown KeyD,80:keyup KeyD,85:keydown KeyS,130:keyup KeyS,140:key KeyF,150:keydown ShiftLeft,151:keydown KeyA,190:keyup KeyA,191:keyup ShiftLeft", App: "--quick dive", Size: "1280x720"),
    new("tsnet_malleus_village",  "tsnet:malleus",      "",                     Required, "three dom postfx",                         "TS MALLEUS ?quick=village: the valley after the briefing closes (SunLight cascades, ShaderLib height fog / wind, WebGL3DRenderTarget clouds, MSAA composer + FX pass, instanced foliage, skinned villagers, DOM HUD); animals / villagers move and worker meshes land at different frames, so the tolerance catches a missing world, not a moved goose", Vt: "seed=1;uuidSeed=0x5eed;start=ready;vaudio=1;frames=150;input=50:eval document.querySelector('.m-btn').click()", App: "--quick village --title 0 --hour 10", Size: "1280x720", Tol8: 12, Tol24: 6),
    new("tsnet_malleus_storm",    "tsnet:malleus",      "",                     Required, "three dom postfx",                         "TS MALLEUS: a stormy night with the torch lit (point light pool, rain, lightning, fog banks); rain streaks and lightning are random per run", Vt: "seed=1;uuidSeed=0x5eed;start=ready;vaudio=1;frames=150;input=50:eval document.querySelector('.m-btn').click(),90:key KeyF", App: "--quick village --title 0 --weather storm --hour 22", Size: "1280x720", Tol8: 6, Tol24: 3),
    new("tsnet_diveordie_dive_dpr2","tsnet:dive-or-die", "",                     Required, "three dom fonts",                          "TS Dive or Die: the dive at --dpr 2 (Retina): the page sees devicePixelRatio 2 from its first script (the game's 1.5× targets) and the zone title's large blurred text needs a glyph atlas grown for 2× glyphs", Vt: "seed=1;uuidSeed=0x5eed;start=ready;vaudio=1;frames=120", App: "--quick dive", Size: "1280x720", Dpr: 2),
    // [wave 3 editor] the docked editor (RhiImGui: fonts, docking, images; the game in the Viewport panel's texture, grid,
    // gizmo; asset thumbnails) and the Project Manager (editor host, readback present). Console text / fps ignored (see top).
    new("editor_hello3d",      "sketches/hello3d.cs",       "--editor",              Required, "editor",                                   "the editor over hello3d: tree, viewport (game camera), inspector, assets with model thumbnails, console tabs", Frames: 30, Size: "1600x1000", Ignore: EditorIgnore, Quick: true),
    new("editor_hello3d_dpr2", "sketches/hello3d.cs",       "--editor",              Required, "editor",                                   "the editor at --dpr 2 (Retina): DPR-scaled editor fonts must be as crisp as GL's", Frames: 30, Size: "1600x1000", Dpr: 2, Ignore: EditorIgnore),
    new("editor_starter",      "src/Examples/Starter",      "--editor",              Required, "editor",                                   "standard project in edit mode (scripts off): scene tree of a .scene.json, the edited level in the viewport", Frames: 30, Size: "1600x1000", Ignore: EditorIgnore),
    new("editor_netherreign",  "src/Examples/Netherreign",  "--view smoke --editor", Required, "editor postfx skinned",                    "Netherreign's smoke view inside the editor (battlemap post-fx into the viewport texture)", Frames: 30, Size: "1600x1000", Ignore: EditorIgnore),
    new("project_manager",     "editorhost:",               "",                      Required, "editor",                                   "the Project Manager (tools/bdv-editor without a project) through the editor host: hosted WebGPU, readback", Size: "1400x900", Ignore: ManagerIgnore),
    new("project_manager_dpr2","editorhost:",               "",                      Required, "editor",                                   "the Project Manager at --dpr 2", Size: "1400x900", Dpr: 2, Ignore: ManagerIgnore),
];

// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
// GATES — each runs twice: GL (as always), then BDV_GATE_BACKEND=webgpu (every sketch it starts boots on WebGPU).
// Gates that compare against stored GL baselines, Chrome/three.js references or tune thresholds to GL output may need
// per-gate handling (a WebGPU-specific baseline, a looser threshold) before they can turn Required: see Note.
// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
GateRow[] gates =
[
    //  gate (tools/<name>.cs)  args        expect    needs                                  note
    new("check_render",         "",         Required, "custom-shader overlay postfx",        "feature on/off diffs within one backend"),
    new("check_cutout",         "",         Required, "",                                    "shadow-sample counts within one backend"),
    new("check_culling",        "",         Required, "instanced",                           "draw calls fall, picture holds (GLStats is fed by RhiGl on WebGPU)"),
    new("check_lod",            "",         Required, "",                                    "vertices fall, near field untouched"),
    new("check_parity",         "",         Tracking, "postfx skinned hooks snapshot",       "vs three.js r186 reference PNGs; 'draw range vs three' hinges on ONE edge pixel (max 87 vs <= 24): GL flips between 9 and 87 run to run, WebGPU always lands on 87 (GL vs WebGPU max 1)"),
    new("check_shaderhooks",    "",         Required, "hooks custom-shader instanced skinned", "prebuilt dlls (inherit BDV_BACKEND); also reads GLStats draw calls"),
    new("check_postfx",         "",         Required, "postfx",                              "knob on/off diffs within one backend"),
    new("check_three",          "",         Required, "three render-targets batching",       "vs three r186 baselines; prebuilt dlls (wave 2: 43/43 on WebGPU)"),
    new("check_three_rt",       "",         Required, "three render-targets",                "vs three r186 / TS viewer references; prebuilt dlls"),
    new("check_autobatch",      "--quick",  Required, "three batching",                      "autoBatch on vs off within one backend (--quick: no Netherreign; the full gate passes on WebGPU too). WebGPU tolerates Metal's fast-math edge pixels between batched and one-by-one programs (≤ 0.05 % > 8, peak ≤ 64); GL stays exact"),
    new("check_particles",      "",         Required, "particles",                           "culling check reads GLStats draw calls"),
    new("check_animation",      "",         Required, "skinned",                             "layers, masks, IK … (numeric) + skinned draws"),
    new("check_sdf",            "",         Required, "",                                    "SDF kit: exact pruning, SIMD == scalar, MALLEUS's shadow == the TS kit, normals / colours vs three.js r186 renders"),
    new("check_geometry",       "",         Required, "instanced skinned",                   "generators / curves / BufferGeometryUtils vs three r186, sampler, decals, raycaster; its 512² texture timings are load-sensitive (Debug, 400 ms)"),
    new("check_fonts",          "",         Required, "fonts 2d",                            "opens a window briefly"),
    new("check_ui",             "",         Required, "ui fonts 2d",                         "part 2 parses UIGATE lines printed from OnHud (draws on WebGPU since wave 2); its 'UI CPU < 1 ms' checks are load-sensitive on both backends"),
    new("check_css",            "",         Required, "ui fonts",                            "opens a window briefly", Quick: true),
    new("check_dom",            "",         Required, "dom fonts",                           "BdvEngine.Dom pages + Delvehold UI vs Chrome (rects, pixels), incremental = full repaint"),
    new("check_webapp",         "",         Required, "dom canvas",                          "web app host: index.html + compiled page (canvas in the DOM = window copy pixel for pixel)"),
    new("check_canvas",         "",         Required, "canvas",                              "CPU Canvas2D vs Chrome: backend-independent except the CanvasTexture part"),
];

// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

var cli = Environment.GetCommandLineArgs();
string? Opt(string k) { int i = Array.IndexOf(cli, k); return i >= 0 && i + 1 < cli.Length ? cli[i + 1] : null; }
bool Flag(string k) => cli.Contains(k);

string outDir = Path.GetFullPath(Opt("--out") ?? Path.Combine(Path.GetTempPath(), "bdv_backends"));
string? pairsDir = Opt("--pairs") is { } pd ? Path.GetFullPath(pd.StartsWith("~/") ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), pd[2..]) : pd) : null;
bool quick = Flag("--quick"), reuseGl = Flag("--reuse-gl"), repeatGl = Flag("--repeat-gl"), keepTmp = Flag("--keep-tmp");
// --no-build: run the dlls an earlier build left (projects: bin/Debug/<tfm>/<name>.dll; sketches: the newest `dotnet run`
// file-app build) — for long comparisons while other work rebuilds the tree; targets never built are built as usual
bool noBuild = Flag("--no-build");
bool doScenes = Flag("--scenes") || !Flag("--gates"), doGates = Flag("--gates") || !Flag("--scenes");
int runTimeout = int.TryParse(Opt("--timeout"), out var rt) ? rt : 240;
const int BuildTimeout = 900, GateTimeout = 40 * 60;
string[]? only = Opt("--only")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
bool Selected(string name, bool rowQuick)
    => only != null ? only.Any(o => o.EndsWith('*') ? name.StartsWith(o[..^1], StringComparison.Ordinal) : o == name) : !quick || rowQuick;

var selScenes = doScenes ? scenes.Where(s => Selected(s.Name, s.Quick)).ToList() : [];
var selGates = doGates ? gates.Where(g => Selected(g.Name, g.Quick)).ToList() : [];

if (Flag("--list"))
{
    Console.WriteLine("SCENES (rendered on GL and WebGPU, pictures compared)");
    foreach (var s in scenes)
        Console.WriteLine($"  {(selScenes.Contains(s) ? "*" : " ")} {s.Name,-20} {s.Expect,-9} {s.Target} {s.Args}  frames={s.Frames} tol={s.Tol8}/{s.Tol24}{(s.Quick ? " quick" : "")}  needs: {s.Needs}");
    Console.WriteLine("GATES (run with BDV_GATE_BACKEND unset, then =webgpu)");
    foreach (var g in gates)
        Console.WriteLine($"  {(selGates.Contains(g) ? "*" : " ")} {g.Name,-20} {g.Expect,-9} {g.Args}{(g.Quick ? " quick" : "")}  needs: {g.Needs}  {g.Note}");
    Console.WriteLine("(* = selected by the current flags)");
    return 0;
}
if (selScenes.Count + selGates.Count == 0) { Console.Error.WriteLine("check_backends: nothing selected (see --list)"); return 2; }

Directory.CreateDirectory(outDir);
Directory.CreateDirectory(Path.Combine(outDir, "logs"));
// Each backend's children get their own TMPDIR: gates write fixed names under Path.GetTempPath(), so runs sharing one
// (GL vs WebGPU, or this driver vs anything else on the machine) would overwrite each other's files.
var tmpDirs = new Dictionary<string, string> { [Gate.Gl] = Path.Combine(outDir, "tmp-gl"), [Gate.WebGpu] = Path.Combine(outDir, "tmp-webgpu") };
foreach (var d in tmpDirs.Values) { if (Directory.Exists(d)) Directory.Delete(d, true); Directory.CreateDirectory(d); }
if (pairsDir != null) Directory.CreateDirectory(pairsDir);
var started = DateTime.Now;
var total = Stopwatch.StartNew();
var rows = new List<Row>();
Console.WriteLine($"check_backends: {selScenes.Count} scenes, {selGates.Count} gates -> {outDir}{(pairsDir != null ? $" (pairs: {pairsDir})" : "")}");

// ── scenes ────────────────────────────────────────────────────────────────────────────────────────────────────────────
var builds = new Dictionary<string, (string? Dll, string Log)>();
foreach (var s in selScenes)
{
    var row = new Row { Name = s.Name, Kind = "scene", Expect = s.Expect, Needs = s.Needs, Note = s.Note, Link = $"{s.Name}.compare.png" };
    rows.Add(row);
    string P(string suffix) => Path.Combine(outDir, $"{s.Name}.{suffix}");
    string glPng = P("gl.png"), wgPng = P("webgpu.png");
    foreach (var f in new[] { wgPng, P("diff.png"), P("compare.png"), P("gl2.png") }) if (File.Exists(f)) File.Delete(f);
    bool keepGl = reuseGl && File.Exists(glPng);
    if (!keepGl && File.Exists(glPng)) File.Delete(glPng);

    // build once (tsnet targets compile inside their first run: `tsnet run` caches the generated C#)
    bool isTsnet = s.Target.StartsWith("tsnet:", StringComparison.Ordinal);
    string? tsDir = isTsnet ? Path.Combine(Environment.GetEnvironmentVariable("BDV_GAMES_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop/Work/bdv-architect"), s.Target[6..]) : null;
    if (isTsnet && !File.Exists(Path.Combine(tsDir!, "index.html")))
    {
        row.Gl = row.Wg = "skipped";
        row.Notes.Add($"no TS game at {tsDir}");
        row.Status = "skipped";
        Done(row);
        continue;
    }
    if (isTsnet) builds[s.Target] = ("tsnet", "");
    // [wave 3 editor] editorhost:[<target>] — the editor host (tools/Live, Release), built once
    bool isEditorHost = s.Target.StartsWith("editorhost:", StringComparison.Ordinal);
    string liveBin = Path.Combine(Gate.Root, "tools", "Live", "bin", "Release", "net10.0", "Live");
    if (isEditorHost && !builds.ContainsKey("editorhost"))
    {
        if (noBuild && File.Exists(liveBin)) builds["editorhost"] = (liveBin, "");
        else
        {
            Console.Write("  build tools/Live (Release) ... ");
            var lb = Gate.Exec("dotnet", ["build", "tools/Live", "-c", "Release", "-v", "q", "--nologo"], Gate.Root, null, BuildTimeout);
            builds["editorhost"] = (lb.Ok && File.Exists(liveBin) ? liveBin : null, lb.Output);
            Console.WriteLine(lb.Ok ? $"{lb.Seconds:F0} s" : "FAILED");
        }
    }
    if (isEditorHost) builds[s.Target] = builds["editorhost"];
    bool isProject = !isTsnet && !isEditorHost && Directory.Exists(Path.Combine(Gate.Root, s.Target));
    if (!builds.TryGetValue(s.Target, out var build) && noBuild && PrebuiltDll(s.Target, isProject) is { } pre)
        builds[s.Target] = build = (pre, "");
    if (!builds.TryGetValue(s.Target, out build))
    {
        Console.Write($"  build {s.Target} ... ");
        var b = Gate.Exec("dotnet", ["build", s.Target], Gate.Root, null, BuildTimeout);
        var m = Regex.Match(b.Output, @"-> (.+\.dll)\s*$", RegexOptions.Multiline | RegexOptions.RightToLeft);
        build = (b.Ok && m.Success ? m.Groups[1].Value.Trim() : null, b.Output);
        builds[s.Target] = build;
        Console.WriteLine(build.Dll != null ? $"{b.Seconds:F0} s" : "FAILED");
        if (build.Dll == null) File.WriteAllText(Path.Combine(outDir, "logs", $"{s.Name}.build.log"), b.Output);
    }
    if (build.Dll == null)
    {
        row.Gl = row.Wg = "build failed";
        row.Notes.Add($"build failed: {FirstError(build.Log)}");
        Done(row);
        continue;
    }

    GateRun Shoot(string backend, string png)
    {
        // [wave 3 editor] editor rows start from a fresh editor home (default layout; the user's ~/.bdv-editor untouched)
        var env = new Dictionary<string, string?>(Gate.BackendEnvironment(backend, tmpDirs[backend]));
        bool editorRow = isEditorHost || s.Args.Split(' ').Contains("--editor");
        if (editorRow)
        {
            var home = Path.Combine(tmpDirs[backend], $"editor-home-{Path.GetFileNameWithoutExtension(png)}");
            if (Directory.Exists(home)) Directory.Delete(home, true);
            env["BDV_EDITOR_HOME"] = home;
        }
        if (isEditorHost) return ShootEditorHost(build.Dll!, s, png, env, Math.Max(runTimeout, 300));
        var argv = new List<string>();
        if (isTsnet) argv.AddRange(["run", tsDir!]);
        else argv.Add(build.Dll!);
        argv.AddRange(s.Args.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        argv.AddRange(["--shot", png, "--frames", s.Frames.ToString(), "--size", s.Size, "--offscreen", "--dpr", s.Dpr.ToString(System.Globalization.CultureInfo.InvariantCulture), "--nostats", "--fixed-dt", "0.016667"]);
        if (s.Vt != null) argv.AddRange(["--vt", s.Vt]);
        if (s.App.Length > 0) { argv.Add("--"); argv.AddRange(s.App.Split(' ', StringSplitOptions.RemoveEmptyEntries)); }
        var r = isTsnet
            ? Gate.Exec(Path.Combine(Gate.Root, "tools/tsnet/tsnet"), argv, Gate.Root, env, Math.Max(runTimeout, 600))
            : Gate.Exec("dotnet", argv, isProject ? Path.Combine(Gate.Root, s.Target) : Gate.Root, env, runTimeout);
        File.WriteAllText(Path.Combine(outDir, "logs", $"{s.Name}.{(png.EndsWith(".gl2.png") ? "gl2" : backend)}.log"), r.Output);
        return r;
    }

    // GL
    if (keepGl) { row.GlOk = true; row.Gl = "ok (reused)"; }
    else
    {
        var g = Shoot(Gate.Gl, glPng);
        row.GlSec = g.Seconds;
        row.GlOk = File.Exists(glPng);
        row.Gl = RunCell(g, row.GlOk);
        var ex = Exceptions(g.Output);
        if (ex.Count > 0) row.Notes.Add($"GL: {ex.Count} exception(s): {ex[0]}");
    }
    if (repeatGl && row.GlOk)
    {
        var g2 = Shoot(Gate.Gl, P("gl2.png"));
        if (File.Exists(P("gl2.png"))) row.GlRepeat = GateImage.Compare(GateImage.Load(glPng), GateImage.Load(P("gl2.png")), 0, 8, 24);
        else row.Notes.Add($"GL repeat: {RunCell(g2, false)}");
    }

    // WebGPU
    var w = Shoot(Gate.WebGpu, wgPng);
    row.WgSec = w.Seconds;
    row.WgOk = File.Exists(wgPng);
    row.Wg = RunCell(w, row.WgOk);
    // "[capture] saved x.png (WxH) [webgpu] draws=N unsupported=N [shaders=.. shader_failed=N | ..] errors=N": each field
    // read on its own, so the line can grow
    var cap = w.Output.Split('\n').FirstOrDefault(l => l.StartsWith("[capture] saved ", StringComparison.Ordinal) && l.Contains("[webgpu]"));
    if (cap != null)
    {
        row.Draws = Field(cap, "draws") ?? -1;
        row.Unsupported = Field(cap, "unsupported") ?? 0;
        row.WgpuErrors = Field(cap, "errors") ?? 0;
        if (Field(cap, "shader_failed") is > 0 and var sf) row.Problems.Add($"shader_failed={sf}");
    }
    else if (row.WgOk && !(isEditorHost && w.Output.Contains("hosted (headless device"))) row.Problems.Add("no [webgpu] capture line (not the engine's WebGPU path?)");
    int wgpuLines = w.Output.Split('\n').Count(l => l.StartsWith("[wgpu]", StringComparison.Ordinal));
    if (wgpuLines > 0) { row.WgpuErrors = Math.Max(row.WgpuErrors, wgpuLines); row.Notes.Add($"wgpu: {FirstLine(w.Output, "[wgpu]")}"); }
    int notPorted = Regex.Matches(w.Output, @"(\d+) [^\n]{0,40}not ported").Sum(m => int.Parse(m.Groups[1].Value));
    if (notPorted > row.Unsupported) row.Unsupported = notPorted;
    var wex = Exceptions(w.Output);
    row.Exceptions = wex.Count;
    if (wex.Count > 0) row.Notes.Add($"WebGPU: {wex[0]}");
    if (row.Draws >= 0) row.Problems.Add($"draws={row.Draws}");
    if (row.Unsupported > 0) row.Problems.Add($"unsupported={row.Unsupported}");
    if (row.WgpuErrors > 0) row.Problems.Add($"errors={row.WgpuErrors}");
    if (row.Exceptions > 0) row.Problems.Add($"exceptions={row.Exceptions}");

    // compare
    if (row.GlOk && row.WgOk)
    {
        var a = GateImage.Load(glPng);
        var b = GateImage.Load(wgPng);
        if (s.Ignore != null) { a = Masked(a, s.Ignore); b = Masked(b, s.Ignore); row.Notes.Add($"ignored: {s.Ignore}"); }
        row.Diff = GateImage.WriteComparison(a, b, P("diff.png"), P("compare.png"), $"GL  {s.Name}", "WEBGPU", amplify: 4);
        row.Match = row.Diff.Within(s.Tol8, s.Tol24) && row.WgpuErrors == 0;
        if (row.Diff.SizeMismatch) row.Notes.Add($"size {a.Width}x{a.Height} vs {b.Width}x{b.Height}");
        if (pairsDir != null) File.Copy(P("compare.png"), Path.Combine(pairsDir, $"{s.Name}_gl_vs_webgpu.png"), true);
    }
    row.Status = !row.GlOk ? "GL: no frame" : !row.WgOk ? "WebGPU: no frame" : row.Match ? "match" : row.Diff!.Within(s.Tol8, s.Tol24) ? "wgpu errors" : "differs";
    row.Tolerance = $"{s.Tol8:0.##}/{s.Tol24:0.##}";
    Done(row);
}

// ── gates ─────────────────────────────────────────────────────────────────────────────────────────────────────────────
foreach (var g in selGates)
{
    var row = new Row { Name = g.Name, Kind = "gate", Expect = g.Expect, Needs = g.Needs, Note = g.Note };
    rows.Add(row);
    string file = $"tools/{g.Name}.cs";
    var gateArgs = g.Args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    Console.WriteLine($"  gate {g.Name}: GL ...");
    var gl = Gate.RunGateOn(Gate.Gl, file, gateArgs, GateTimeout, tmpDirs[Gate.Gl]);
    File.WriteAllText(Path.Combine(outDir, "logs", $"{g.Name}.gl.log"), gl.Output);
    var tg = Gate.ParseTally(gl.Output);
    row.GlSec = gl.Seconds;
    row.GlOk = gl.Ok;
    row.Gl = GateCell(gl, tg);
    if (!gl.Ok && tg.FailedChecks.Count > 0) row.Notes.Add($"GL fails: {string.Join(", ", tg.FailedChecks.Take(4))}{(tg.FailedChecks.Count > 4 ? ", ..." : "")}");
    else if (!gl.Ok) row.Notes.Add($"GL: {Abort(gl.Output)}");
    Console.WriteLine($"  gate {g.Name}: WebGPU ...");
    var wg = Gate.RunGateOn(Gate.WebGpu, file, gateArgs, GateTimeout, tmpDirs[Gate.WebGpu]);
    File.WriteAllText(Path.Combine(outDir, "logs", $"{g.Name}.webgpu.log"), wg.Output);
    var tw = Gate.ParseTally(wg.Output);
    row.WgSec = wg.Seconds;
    row.WgOk = wg.Ok;
    row.Wg = GateCell(wg, tw);
    if (!wg.Output.Contains("[gate] backend=webgpu") && !wg.TimedOut) row.Problems.Add("gate did not switch to WebGPU (GateKit without Gate.Backend?)");
    if (tw.FailedChecks.Count > 0) row.Notes.Add($"WebGPU fails: {string.Join(", ", tw.FailedChecks.Take(6))}{(tw.FailedChecks.Count > 6 ? $", ... ({tw.FailedChecks.Count})" : "")}");
    if (!wg.Ok && !wg.TimedOut && !tw.Verdict.Contains("FAIL")) row.Notes.Add($"WebGPU aborted: {Abort(wg.Output)}");
    // gates rarely echo their sketches' output, so these are usually 0: the scene rows are where WebGPU problems show
    var caps = wg.Output.Split('\n').Where(l => l.Contains("[capture] saved ", StringComparison.Ordinal) && l.Contains("[webgpu]")).ToList();
    int wgpuErr = caps.Sum(l => Field(l, "errors") ?? 0) + wg.Output.Split('\n').Count(l => l.StartsWith("[wgpu]", StringComparison.Ordinal));
    int unsup = caps.Sum(l => Field(l, "unsupported") ?? 0);
    if (unsup > 0) row.Problems.Add($"unsupported={unsup} (summed)");
    if (wgpuErr > 0) row.Problems.Add($"errors={wgpuErr}");
    var ex = Exceptions(wg.Output);
    if (ex.Count > 0) row.Problems.Add($"exceptions={ex.Count}");
    row.Match = wg.Ok;
    row.Status = row.Match ? "pass" : wg.TimedOut ? "timeout" : "fails";
    Done(row);
}

// ── verdict ───────────────────────────────────────────────────────────────────────────────────────────────────────────
if (!keepTmp) foreach (var d in tmpDirs.Values) try { Directory.Delete(d, true); } catch { /* a lingering child still holds it */ }
string md = Coverage(final: true);
File.WriteAllText(Path.Combine(outDir, "coverage.md"), md);
Console.WriteLine();
Console.WriteLine(md);
var reqFail = rows.Where(r => r.Failed).ToList();
Console.WriteLine(reqFail.Count == 0
    ? $"BACKENDS PASS — every Required row matches on WebGPU ({rows.Count(r => r.Expect == Required)} required, {rows.Count(r => r.Expect == Tracking)} tracking; {total.Elapsed.TotalMinutes:F1} min)"
    : $"BACKENDS FAIL — Required rows failing: {string.Join(", ", reqFail.Select(r => r.Name))}");
return reqFail.Count == 0 ? 0 : 1;

// ── helpers ───────────────────────────────────────────────────────────────────────────────────────────────────────────
void Done(Row r)
{
    string d = r.Diff == null ? "" : $"  >8 {r.Diff.PercentOver(8):F2}%  >24 {r.Diff.PercentOver(24):F2}%";
    Console.WriteLine($"  {(r.Failed ? "FAIL" : r.Match ? "ok  " : "--  ")} {r.Kind} {r.Name,-20} GL {r.Gl} | WebGPU {r.Wg}{d}  [{r.Status}] {string.Join(" ", r.Problems)}");
    File.WriteAllText(Path.Combine(outDir, "coverage.md"), Coverage(final: false));   // partial results survive an interrupted run
}

string Coverage(bool final)
{
    var sb = new StringBuilder();
    var inv = CultureInfo.InvariantCulture;
    sb.AppendLine("# WebGPU coverage (tools/check_backends.cs)");
    sb.AppendLine();
    sb.AppendLine($"{started:yyyy-MM-dd HH:mm} · root `{Gate.Root}` · {total.Elapsed.TotalMinutes:F1} min{(final ? "" : " · **in progress**")} · " +
                  $"`{string.Join(' ', cli.Skip(1))}`");
    sb.AppendLine();
    sb.AppendLine("Scenes: same sketch/game, same flags (`--size 960x540 --offscreen --dpr 1 --nostats --fixed-dt 0.016667`), " +
                  "rendered on GL and on WebGPU; % of pixels whose largest channel difference is > 8 / > 24. " +
                  "Gates: ok/FAIL check counts with `BDV_GATE_BACKEND` unset vs `=webgpu`. " +
                  "**Required** rows must match (exit code); Tracking rows are reported only.");
    sb.AppendLine();
    var sceneRows = rows.Where(r => r.Kind == "scene").ToList();
    if (sceneRows.Count > 0)
    {
        sb.AppendLine("| Scene | Expect | GL | WebGPU | > 8 | > 24 | max / mean | tol | status | WebGPU run | needs | notes |");
        sb.AppendLine("|---|---|---|---|---:|---:|---:|---|---|---|---|---|");
        foreach (var r in sceneRows)
        {
            string p8 = r.Diff == null ? "—" : r.Diff.PercentOver(8).ToString("F2", inv) + "%";
            string p24 = r.Diff == null ? "—" : r.Diff.PercentOver(24).ToString("F2", inv) + "%";
            string mm = r.Diff == null ? "—" : $"{r.Diff.MaxChannelDiff} / {r.Diff.MeanAbsDiff.ToString("F1", inv)}";
            var notes = new List<string>(r.Notes);
            if (r.GlRepeat != null) notes.Insert(0, $"GL vs GL: >8 {r.GlRepeat.PercentOver(8).ToString("F2", inv)}%, max {r.GlRepeat.MaxChannelDiff}");
            if (!string.IsNullOrEmpty(r.Note)) notes.Add(r.Note);
            string status = r.Failed ? $"**FAIL ({r.Status})**" : r.Expect == Tracking && r.Match ? "match ✓" : r.Status;
            sb.AppendLine($"| {(r.Diff != null ? $"[{r.Name}]({r.Link})" : r.Name)} | {(r.Expect == Required ? "**Required**" : "Tracking")} | {r.Gl} | {r.Wg} | {p8} | {p24} | {mm} | {r.Tolerance} | {status} | {Cell(string.Join(", ", r.Problems))} | {Cell(r.Needs)} | {Cell(string.Join("; ", notes))} |");
        }
        sb.AppendLine();
    }
    var gateRows = rows.Where(r => r.Kind == "gate").ToList();
    if (gateRows.Count > 0)
    {
        sb.AppendLine("| Gate | Expect | GL | WebGPU | status | WebGPU run | needs | notes |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var r in gateRows)
        {
            var notes = new List<string>(r.Notes);
            if (!string.IsNullOrEmpty(r.Note)) notes.Add(r.Note);
            string status = r.Failed ? $"**FAIL ({r.Status})**" : r.Expect == Tracking && r.Match ? "pass ✓" : r.Status;
            sb.AppendLine($"| {r.Name} | {(r.Expect == Required ? "**Required**" : "Tracking")} | {r.Gl} | {r.Wg} | {status} | {Cell(string.Join(", ", r.Problems))} | {Cell(r.Needs)} | {Cell(string.Join("; ", notes))} |");
        }
        sb.AppendLine();
    }

    // summary
    sb.AppendLine("## Summary");
    sb.AppendLine();
    if (sceneRows.Count > 0) sb.AppendLine($"- Scenes matching on WebGPU: **{sceneRows.Count(r => r.Match)} / {sceneRows.Count}**");
    if (gateRows.Count > 0) sb.AppendLine($"- Gates passing on WebGPU: **{gateRows.Count(r => r.Match)} / {gateRows.Count}** (on GL: {gateRows.Count(r => r.GlOk)} / {gateRows.Count})");
    var req = rows.Where(r => r.Expect == Required).ToList();
    sb.AppendLine($"- Required: {req.Count(r => !r.Failed)} / {req.Count} ok{(req.Any(r => r.Failed) ? " — failing: " + string.Join(", ", req.Where(r => r.Failed).Select(r => r.Name)) : "")}");
    var flip = rows.Where(r => r.Expect == Tracking && r.Match).Select(r => r.Name).ToList();
    sb.AppendLine($"- Tracking rows that already match (candidates for Required): {(flip.Count == 0 ? "none" : string.Join(", ", flip))}");
    var noFrame = rows.Where(r => r.Kind == "scene" && r.GlOk && !r.WgOk).Select(r => r.Name).ToList();
    if (noFrame.Count > 0) sb.AppendLine($"- No WebGPU frame at all: {string.Join(", ", noFrame)}");
    var glBroken = rows.Where(r => !r.GlOk).Select(r => r.Name).ToList();
    if (glBroken.Count > 0) sb.AppendLine($"- Broken on GL too (fix before judging WebGPU): {string.Join(", ", glBroken)}");
    sb.AppendLine($"- Run time: GL {rows.Sum(r => r.GlSec) / 60:F1} min, WebGPU {rows.Sum(r => r.WgSec) / 60:F1} min (runs only; builds and comparisons are the rest of the {total.Elapsed.TotalMinutes:F1} min)");
    sb.AppendLine();
    // GL-only features: a feature stays GL-only while any Tracking row needing it does not match yet
    var tags = rows.SelectMany(r => r.Needs.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Distinct().OrderBy(t => t).ToList();
    if (tags.Count > 0)
    {
        sb.AppendLine("Features (from each row's `needs`):");
        sb.AppendLine();
        sb.AppendLine("| feature | status | rows still differing / failing | rows matching |");
        sb.AppendLine("|---|---|---|---|");
        foreach (var t in tags)
        {
            var with = rows.Where(r => r.Needs.Split(' ').Contains(t)).ToList();
            var bad = with.Where(r => !r.Match).Select(r => r.Name).ToList();
            var good = with.Where(r => r.Match).Select(r => r.Name).ToList();
            sb.AppendLine($"| {t} | {(bad.Count == 0 ? "**on WebGPU**" : "GL-only")} | {string.Join(", ", bad)} | {string.Join(", ", good)} |");
        }
        sb.AppendLine();
    }
    sb.AppendLine($"Pictures: `{outDir}/<scene>.gl.png`, `.webgpu.png`, `.diff.png` (|GL − WebGPU| × 4 over dim GL), `.compare.png` (GL | WebGPU | diff); run logs in `logs/`.");
    return sb.ToString();
}

static string? PrebuiltDll(string target, bool isProject)
{
    if (isProject)
    {
        string dir = Path.Combine(Gate.Root, target), name = Path.GetFileName(target.TrimEnd('/'));
        var bin = Path.Combine(dir, "bin", "Debug");
        if (!Directory.Exists(bin)) return null;
        return Directory.GetFiles(bin, name + ".dll", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }
    string stem = Path.GetFileNameWithoutExtension(target);
    var runfile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library/Application Support/dotnet/runfile");
    if (!Directory.Exists(runfile)) return null;
    return Directory.GetDirectories(runfile, stem + "-*").Select(d => Path.Combine(d, "bin", "debug", stem + ".dll"))
                    .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
}

// [wave 3 editor] regions ("x0,y0,x1,y1;…" in fractions) painted a flat grey: left out of a comparison
static GateImage Masked(GateImage img, string rects)
{
    int w = img.Width, h = img.Height;
    var rgb = new byte[w * h * 3];
    for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { var (r, g, b) = img[x, y]; int o = (y * w + x) * 3; rgb[o] = r; rgb[o + 1] = g; rgb[o + 2] = b; }
    foreach (var rect in rects.Split(';', StringSplitOptions.RemoveEmptyEntries))
    {
        var f = rect.Split(',').Select(v => float.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        int x0 = (int)(f[0] * w), y0 = (int)(f[1] * h), x1 = Math.Min(w, (int)MathF.Ceiling(f[2] * w)), y1 = Math.Min(h, (int)MathF.Ceiling(f[3] * h));
        for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++) { int o = (y * w + x) * 3; rgb[o] = rgb[o + 1] = rgb[o + 2] = 64; }
    }
    return GateImage.FromRgb(w, h, rgb);
}

// [wave 3 editor] An editor-host row: start tools/Live --editor --offscreen at the row's size / dpr (no target = the Project
// Manager), wait until the editor answers and has drawn a few frames, save /editor/screenshot?what=editor, stop the host.
static GateRun ShootEditorHost(string live, Scene s, string png, IReadOnlyDictionary<string, string?> env, int timeout)
{
    var sw = Stopwatch.StartNew();
    var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    l.Start(); int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop();
    var psi = new ProcessStartInfo(live) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Gate.Root };
    foreach (var (k, v) in env) { if (v == null) psi.Environment.Remove(k); else psi.Environment[k] = v; }
    var target = s.Target["editorhost:".Length..];
    if (target.Length > 0) psi.ArgumentList.Add(target);
    foreach (var a in new[] { "--editor", "--offscreen", "--size", s.Size, "--dpr", s.Dpr.ToString(CultureInfo.InvariantCulture), "--port", port.ToString(), "--mute" })
        psi.ArgumentList.Add(a);
    if (s.Args.Length > 0) { psi.ArgumentList.Add("--"); foreach (var a in s.Args.Split(' ', StringSplitOptions.RemoveEmptyEntries)) psi.ArgumentList.Add(a); }
    var log = new StringBuilder();
    using var proc = LiveGuard.Start(psi, "live host", maxSeconds: 600);   // [wyrdmark-kernel] bounded
    proc.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
    proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
    proc.BeginOutputReadLine(); proc.BeginErrorReadLine();
    using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    string? Get(string q) { try { return http.GetStringAsync($"http://127.0.0.1:{port}{q}").GetAwaiter().GetResult(); } catch { return null; } }
    bool ok = false, timedOut = true;
    while (sw.Elapsed.TotalSeconds < timeout && !proc.HasExited)
    {
        var st = Get("/editor/state");
        if (st != null && st.Contains("\"ok\":true") && Regex.Match(st, "\"frame\":(\\d+)") is { Success: true } m && int.Parse(m.Groups[1].Value) >= s.Frames)
        {
            var shot = Get($"/editor/screenshot?what=editor&out={Uri.EscapeDataString(png)}");
            lock (log) log.AppendLine($"[editorhost] screenshot: {shot}");
            ok = shot != null && File.Exists(png);
            timedOut = false;
            break;
        }
        Thread.Sleep(500);
    }
    Get("/stop");
    if (!proc.WaitForExit(20_000)) { try { proc.Kill(true); } catch { } }
    proc.WaitForExit();
    string output; lock (log) output = log.ToString();
    return new GateRun(output, ok ? 0 : proc.HasExited ? proc.ExitCode : 1, timedOut, sw.Elapsed.TotalSeconds);
}

// "key=N" in a capture line (the last one: the line ends with errors=N); null when absent
static int? Field(string line, string key)
    => Regex.Matches(line, $@"(?<![\w]){key}=(\d+)") is { Count: > 0 } ms ? int.Parse(ms[^1].Groups[1].Value) : null;

static string Cell(string s) => s.Replace("|", "\\|").Replace("\n", " ");

static string RunCell(GateRun r, bool frame)
    => r.TimedOut ? $"timeout ({r.Seconds:F0} s)"
     : frame ? (r.ExitCode == 0 ? $"ok {r.Seconds:F1} s" : $"frame, exit {r.ExitCode}")
     : $"no frame (exit {r.ExitCode})";

static string GateCell(GateRun r, GateTally t)
    => r.TimedOut ? $"timeout ({r.Seconds / 60:F0} min)"
     : t.Total == 0 ? (r.ExitCode == 0 ? "pass (no checks parsed)" : $"crash (exit {r.ExitCode})")
     : r.ExitCode == 0 ? $"pass {t.Ok}/{t.Total} ({r.Seconds:F0} s)"
     : t.Verdict.Contains("FAIL") ? $"FAIL {t.Ok}/{t.Total} ({r.Seconds:F0} s)"
     : $"aborted after {t.Ok} ok{(t.Failed > 0 ? $", {t.Failed} FAIL" : "")} (exit {r.ExitCode}, {r.Seconds:F0} s)";

// why a gate stopped without a verdict: GateKit's "gate: ..." message (missing number, timeout, build) or the last line
static string Abort(string output)
{
    var l = output.Split('\n').Select(x => x.Trim()).FirstOrDefault(x => x.StartsWith("gate: ", StringComparison.Ordinal)
                                                                       || x.StartsWith("Unhandled exception", StringComparison.Ordinal)) ?? Tail(output);
    return l.Length > 160 ? l[..160] + "…" : l;
}

static List<string> Exceptions(string output)
    => output.Split('\n').Select(l => l.Trim())
             .Where(l => l.StartsWith("Unhandled exception", StringComparison.Ordinal) || Regex.IsMatch(l, @"^[\w.]+Exception(: |$)"))
             .Select(l => l.Length > 160 ? l[..160] + "…" : l).ToList();

static string FirstLine(string output, string prefix)
{
    var l = output.Split('\n').FirstOrDefault(x => x.StartsWith(prefix, StringComparison.Ordinal))?.Trim() ?? "";
    return l.Length > 160 ? l[..160] + "…" : l;
}

static string FirstError(string output)
{
    var l = output.Split('\n').FirstOrDefault(x => x.Contains(": error ", StringComparison.Ordinal))?.Trim() ?? Tail(output);
    return l.Length > 200 ? l[..200] + "…" : l;
}

static string Tail(string output)
{
    var l = output.Split('\n').Select(x => x.Trim()).LastOrDefault(x => x.Length > 0) ?? "";
    return l.Length > 160 ? l[..160] + "…" : l;
}

enum Expect { Required, Tracking }

/// <summary>A picture compared across backends. See the table at the top of the file.</summary>
record Scene(string Name, string Target, string Args, Expect Expect, string Needs, string Note,
             int Frames = 30, double Tol8 = 0.5, double Tol24 = 0.1, bool Quick = false, string Size = "960x540",
             string? Vt = null, string App = "", double Dpr = 1, string? Ignore = null);

/// <summary>A whole gate (tools/&lt;Name&gt;.cs) run on both backends.</summary>
record GateRow(string Name, string Args, Expect Expect, string Needs, string Note, bool Quick = false);

sealed class Row
{
    public string Name = "", Kind = "", Needs = "", Note = "", Link = "", Gl = "—", Wg = "—", Status = "", Tolerance = "";
    public Expect Expect;
    public bool GlOk, WgOk, Match;
    public double GlSec, WgSec;
    public GateDiff? Diff, GlRepeat;
    public int Draws = -1, Unsupported, WgpuErrors, Exceptions;
    public List<string> Problems { get; } = [];
    public List<string> Notes { get; } = [];
    public bool Failed => Expect == Expect.Required && !Match;
}
