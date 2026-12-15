#:project GateKit/GateKit.csproj
// Scene-framework gate (src/BdvEngine/Framework, src/BdvEngine.WebCompat/Framework): BdvGame + GameScene work end to
// end.
//
//   dotnet run tools/check_framework.cs
//
// 1. src/Examples/HelloScenes --selftest framework: lifecycle, scene stacking, cleanup, events, timers, tweens, the
//    fluent SimObject API (headless), then real frames with injected keys (pause overlay, input capture, fade,
//    shake).
// 2. sketches/framework_web.cs: this.UseThree() and this.UseDom() inside scenes, released when the scenes stop.
// 3. Pictures: the HelloScenes yard (lit ground, HUD scene's panel) and the web sketch (three.js cube, native road
//    under an engine light, the DOM HUD bar).
using GateKit;

const string HelloProject = "src/Examples/HelloScenes";
const string WebSketch = "sketches/framework_web.cs";
var env = Gate.BackendEnvironment(Gate.Backend);

string[] selftestArgs = { "run", "--project", HelloProject, "--", "--selftest", "framework", "--hidden" };
var selftest = Gate.Exec("dotnet", selftestArgs, env: env, timeoutSeconds: 900);
var selftestTally = Gate.Text(selftest.Output, @"framework selftest: (\d+/\d+) passed") ?? "no summary";
Gate.Info("selftest: " + selftestTally);
foreach (var line in selftest.Output.Split('\n').Where(line => line.StartsWith("FAIL ")))
    Gate.Info(line.Trim());

var web = Gate.RunSketch(WebSketch, "--hidden", "--exit-after", "90");
var webTally = Gate.Text(web, @"framework web: (\d+/\d+) passed") ?? "no summary";
Gate.Info("web: " + webTally);
foreach (var line in web.Split('\n').Where(line => line.StartsWith("FAIL ")))
    Gate.Info(line.Trim());

string yardPng = Gate.TempFile("framework_yard.png");
var yardRun = Gate.Exec("dotnet",
    new[] { "run", "--project", HelloProject, "--", "--hidden", "--nostats", "--shot", yardPng, "--frames", "120" },
    env: env, timeoutSeconds: 900);
var yard = GateImage.Load(yardPng);
int hudText = BrightPixels(yard, 0.015f, 0.025f, 0.35f, 0.12f);
int skyBright = BrightPixels(yard, 0.4f, 0.15f, 0.6f, 0.25f);
double ground = yard.Crop(0.3f, 0.75f, 0.7f, 0.95f).MeanBrightness();
double sky = yard.Crop(0.4f, 0.15f, 0.6f, 0.25f).MeanBrightness();
Gate.Info($"yard: ground {ground:F0}, sky {sky:F0} (mean brightness); HUD text {hudText} px, sky {skyBright} px");

string webPng = Gate.TempFile("framework_web.png");
Gate.RunSketch(WebSketch, "--hidden", "--shot", webPng, "--frames", "20");
var webShot = GateImage.Load(webPng);
var hudBar = webShot[(int)(webShot.Width * 0.25f), (int)(webShot.Height * 0.09f)];
var cube = webShot[webShot.Width / 2, (int)(webShot.Height * 0.5f)];
var road = webShot[(int)(webShot.Width * 0.5f), (int)(webShot.Height * 0.8f)];
Gate.Info($"web: HUD bar rgb{hudBar}, cube rgb{cube}, road rgb{road}");
Gate.Blank();

bool selftestPassed = selftest.Ok && selftestTally.Split('/') is [var got, var all] && got == all;
Gate.Check("framework selftest passes", selftestPassed, $"{selftestTally}, exit {selftest.ExitCode}");
bool webPassed = webTally.Split('/') is [var webGot, var webAll] && webGot == webAll;
Gate.Check("UseThree / UseDom inside scenes", webPassed, webTally);
Gate.Check("HelloScenes draws its yard", yardRun.Ok && ground > 120 && ground > sky + 60,
    $"ground {ground:F0} vs sky {sky:F0}");
Gate.Check("the HUD scene draws its panel text", hudText > 500 && skyBright < 10,
    $"{hudText} px vs sky {skyBright} px");
Gate.Check("the DOM HUD bar draws", hudBar.R > 150 && hudBar.G < 90 && hudBar.B < 90, $"rgb{hudBar}");
Gate.Check("the three.js cube draws", cube.R > 80 && cube.R > cube.B * 2, $"rgb{cube}");
Gate.Check("native objects draw beside it", road.R > 120 && road.B >= road.R, $"rgb{road}");

return Gate.Report("FRAMEWORK PASS — BdvGame, GameScene and the web plugin's scenes work", "FRAMEWORK FAIL");

// pixels brighter than the scene's own colours (white UI text) in a region given in fractions of the image
static int BrightPixels(GateImage image, float x0, float y0, float x1, float y1)
{
    int count = 0;
    for (int y = (int)(image.Height * y0); y < (int)(image.Height * y1); y++)
    {
        for (int x = (int)(image.Width * x0); x < (int)(image.Width * x1); x++)
        {
            var (r, g, b) = image[x, y];
            if (r > 200 && g > 200 && b > 200)
                count++;
        }
    }
    return count;
}
