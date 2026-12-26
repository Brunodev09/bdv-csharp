#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
// Security gate (docs/SECURITY.md): what someone outside this computer, or a web page open on it, can reach.
//   ports    the live host and the editor run code on request, so they must answer programs here and refuse web pages
//   link     the Rewind link of a running game: a web page's request to it does nothing
//   network  a UDP session seen by someone on its path: no password, no text; a forged join gets no answer to grow
//   files    a server's key and settings are for its owner's eyes; a data file cannot name any class it likes
//
//   dotnet run tools/check_security.cs
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using BdvEngine;
using BdvEngine.Net;
using BdvEngine.Server;
using GateKit;

const string Password = "open sesame 4711";
const string Secret = "the treasure is under the oak";
const ushort Chat = 16;

Gate.TimeoutSeconds = 600;
int exit = 1;
Process? host = null;
try
{
    CheckNetwork(encrypt: true);
    CheckNetwork(encrypt: false);
    CheckForgedJoin();
    CheckFiles();
    int port = FreePort();
    int linkPort = FreePort();
    host = StartHost(port, linkPort);
    await CheckPorts(port);
    CheckLink(linkPort);
}
catch (Exception problem)
{
    Gate.Check("the gate ran to its end", false, problem.ToString());
}
finally
{
    if (host is { HasExited: false })
        host.Kill(entireProcessTree: true);
    exit = Gate.Report("SECURITY PASS", "SECURITY FAIL");
}
return exit;

// ── the ports that run code ──────────────────────────────────────────────

async Task CheckPorts(int port)
{
    string proof = Gate.TempFile("taken-over.txt");
    File.Delete(proof);
    string attack = $"System.IO.File.WriteAllText(@\"{proof}\", \"x\")";
    var pages = new (string Header, string Value)[]
    {
        ("Origin", "https://evil.example"),
        ("Origin", "null"),
        ("Referer", "https://evil.example/game.html"),
        ("Sec-Fetch-Site", "cross-site"),
        ("Sec-Fetch-Site", "same-site"),
        ("User-Agent", "Mozilla/5.0 (Macintosh)"),
        ("Host", $"evil.example:{port}"),
    };
    foreach (var (header, value) in pages)
    {
        int post = await Ask(port, "eval", attack, header, value);
        int get = await Ask(port, "status", null, header, value);
        Gate.Check($"a page is refused ({header}: {value})", post >= 400
            && get >= 400, $"POST /eval {post}, GET /status {get}");
    }
    foreach (string path in new[] { "run?target=/tmp", "shot?out=" + proof, "editor/state" })
    {
        int answer = await Ask(port, path, null, "Origin", "https://evil.example");
        Gate.Check($"a page cannot use /{path.Split('?')[0]}", answer >= 400, $"{answer}");
    }
    Gate.Check("and nothing a page sent ran", !File.Exists(proof), proof);
    int own = await Ask(port, "eval", attack, null, null);
    Gate.Check("a program on this computer is answered", own == 200 && File.Exists(proof), $"{own}");
    int typed = await Ask(port, "status", null, "Sec-Fetch-Site", "none");
    Gate.Check("so is an address typed in a browser", typed == 200, $"{typed}");
}

static async Task<int> Ask(int port, string path, string? body, string? header, string? value)
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    using var request = new HttpRequestMessage(body == null ? HttpMethod.Get
        : HttpMethod.Post, $"http://127.0.0.1:{port}/{path}");
    if (body != null)
        request.Content = new StringContent(body, Encoding.UTF8, "text/plain");
    if (header != null)
        request.Headers.TryAddWithoutValidation(header, value);
    using var answer = await http.SendAsync(request);
    return (int)answer.StatusCode;
}

// ── the Rewind link ──────────────────────────────────────────────────────

void CheckLink(int port)
{
    const string Pause = "{\"cmd\":\"pause\"}";
    using (var page = Connect(port))
    {
        string request = $"POST / HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n"
            + $"Content-Length: {Pause.Length + 1}\r\n\r\n{Pause}\n";
        page.GetStream().Write(Encoding.UTF8.GetBytes(request));
        Thread.Sleep(1500);
    }
    using var app = Connect(port);
    app.ReceiveTimeout = 20000;
    using var reader = new StreamReader(app.GetStream(), Encoding.UTF8);
    var hello = JsonNode.Parse(reader.ReadLine()!)!;
    Gate.Check("a page cannot pause a game over the Rewind link", !hello["paused"]!.GetValue<bool>(),
        hello["ev"]!.ToString());
    app.GetStream().Write(Encoding.UTF8.GetBytes(Pause + "\n"));
    bool paused = false;
    for (int i = 0; i < 20 && !paused; i++)
        paused = JsonNode.Parse(reader.ReadLine()!)!["ev"]!.ToString() is "pausing" or "captured";
    Gate.Check("the app can", paused, "pause");
}

/// <summary>The link opens with the game's first frame.</summary>
static TcpClient Connect(int port)
{
    for (int attempt = 0; ; attempt++)
    {
        try
        {
            return new TcpClient("127.0.0.1", port);
        }
        catch (SocketException) when (attempt < 40)
        {
            Thread.Sleep(500);
        }
    }
}

// ── the network ──────────────────────────────────────────────────────────

void CheckNetwork(bool encrypt)
{
    using var hostSocket = UdpTransport.Bind(0, IPAddress.Loopback);
    using var clientSocket = UdpTransport.Bind(0, IPAddress.Loopback);
    using var wire = new Wire(hostSocket.LocalAddress.Port);
    using var server = new NetSession(hostSocket, Messages(), Config(encrypt, Password));
    using var client = new NetSession(clientSocket, Messages(), Config(encrypt, null));
    string heard = "";
    server.OnRaw(Chat, (NetPlayer _, ref NetReader reader) => heard = reader.ReadString() ?? "");
    server.StartHost("Host");
    client.Connect(NetAddress.Parse($"127.0.0.1:{wire.Port}"), "Ann", Password);
    Pump(() => client.IsConnected, server, client);
    if (client.IsConnected)
    {
        var line = NetWriter.Rent(64);
        line.WriteString(Secret);
        client.SendRawToHost(Chat, line.WrittenSpan);
        line.Dispose();
        Pump(() => heard.Length > 0, server, client);
    }
    byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes("bdvnet|" + server.Config.GameId + "|" + Password));
    bool seesHash = wire.Saw(hash);
    bool seesText = wire.Saw(Encoding.UTF8.GetBytes(Secret));
    string detail = $"joined {client.IsConnected}, {wire.Count} datagrams, password {seesHash}, text {seesText}";
    if (encrypt)
        Gate.Check("someone on the path reads neither password nor text", heard == Secret && !seesHash
            && !seesText, detail);
    else
        Gate.Check("(and the test would see them: a plain session shows both)", heard == Secret && seesHash
            && seesText, detail);
}

void CheckForgedJoin()
{
    using var hostSocket = UdpTransport.Bind(0, IPAddress.Loopback);
    using var server = new NetSession(hostSocket, Messages(), Config(true, null));
    server.StartHost("Host");
    byte[] join = PlainJoin(server.Config.GameId);
    using var stranger = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var at = new IPEndPoint(IPAddress.Loopback, hostSocket.LocalAddress.Port);
    int answered = 0;
    var clock = Stopwatch.StartNew();
    stranger.Send(join, at);
    while (clock.Elapsed.TotalSeconds < 1.5)
    {
        server.Update();
        server.Flush();
        while (stranger.Available > 0)
        {
            IPEndPoint? from = null;
            answered += stranger.Receive(ref from).Length;
        }
        Thread.Sleep(5);
    }
    bool ignored = server.PeopleCount == 1 && answered <= join.Length;
    Gate.Check("a forged join adds no one and gets no big answer", ignored,
        $"{join.Length} bytes in, {answered} out, {server.PeopleCount} here");
}

/// <summary>The first datagram of a client that does not encrypt: a join, as anyone could send it in another's
/// name.</summary>
byte[] PlainJoin(string gameId)
{
    using var catcher = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    using var socket = UdpTransport.Bind(0, IPAddress.Loopback);
    var config = Config(false, null);
    config.GameId = gameId;
    using var client = new NetSession(socket, Messages(), config);
    client.Connect(NetAddress.Parse($"127.0.0.1:{((IPEndPoint)catcher.Client.LocalEndPoint!).Port}"), "Eve");
    client.Update();
    client.Flush();
    catcher.Client.ReceiveTimeout = 5000;
    IPEndPoint? from = null;
    return catcher.Receive(ref from);
}

static void Pump(Func<bool> until, params NetSession[] sessions)
{
    var clock = Stopwatch.StartNew();
    while (!until() && clock.Elapsed.TotalSeconds < 8)
    {
        foreach (var session in sessions)
        {
            session.Update();
            session.Flush();
        }
        Thread.Sleep(5);
    }
}

static NetMessageRegistry Messages() => new NetMessageRegistry().RegisterRaw(Chat, "chat");

static NetConfig Config(bool encrypt, string? password)
    => new() { GameId = "security-gate", MaxPlayers = 4, Encrypt = encrypt, Password = password };

// ── files ────────────────────────────────────────────────────────────────

void CheckFiles()
{
    string folder = Gate.TempFile("server");
    Directory.CreateDirectory(folder);
    ServerConfig.Load(new[] { "--data", folder, "--password", Password }, "Gate");
    string key = Path.Combine(folder, "server.key");
    NetSecurity.LoadOrCreateIdentity(key).Dispose();
    using (var again = NetSecurity.LoadOrCreateIdentity(key))
        Gate.Check("a server keeps its identity", again.KeySize == 256, key);
    if (!OperatingSystem.IsWindows())
    {
        const UnixFileMode Others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;
        foreach (string file in new[] { key, Path.Combine(folder, "server.json") })
        {
            var mode = File.GetUnixFileMode(file);
            Gate.Check($"only its owner reads {Path.GetFileName(file)}", (mode & Others) == 0, mode.ToString());
        }
    }
    string? refusal = null;
    try
    {
        ResourceJson.Read(new JsonObject { ["type"] = "System.Diagnostics.Process" }, null, "evil.json");
    }
    catch (InvalidDataException why)
    {
        refusal = why.Message;
    }
    Gate.Check("a data file cannot make an object that is no Resource", refusal != null, refusal ?? "it was made");
}

// ── the host ─────────────────────────────────────────────────────────────

static Process StartHost(int port, int linkPort)
{
    string project = Path.Combine(Gate.Root, "tools", "Live");
    var built = Gate.Exec("dotnet", new[] { "build", project, "-c", "Release", "-v", "q", "--nologo" });
    if (built.ExitCode != 0)
        throw new InvalidOperationException(built.Output);
    var start = new ProcessStartInfo(Path.Combine(project, "bin", "Release", "net10.0",
        "Live")) { WorkingDirectory = Gate.Root };
    string game = Path.Combine(Gate.Root, "tools", "EditorSceneRig");
    foreach (string argument in new[] { game, "--editor", "--offscreen", "--port", port.ToString() })
        start.ArgumentList.Add(argument);
    start.Environment["BDV_EDITOR_HOME"] = Gate.TempFile("editor-home");
    start.Environment["BDV_BACKEND"] = "webgpu";   // (Rewind records on WebGPU only)
    start.Environment["BDV_REWIND"] = $"port={linkPort};dir={Gate.TempFile("rewind")};session=gate";
    start.RedirectStandardOutput = true;
    start.RedirectStandardError = true;
    var process = LiveGuard.Start(start, "live host", maxSeconds: 500);
    var linked = new ManualResetEventSlim();
    process.OutputDataReceived += (_, line) =>
    {
        if (line.Data?.Contains("loaded in") == true)
            linked.Set();
    };
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    if (!linked.Wait(TimeSpan.FromSeconds(120)))
        throw new TimeoutException("the live host did not load the game");
    Thread.Sleep(1000);
    return process;
}

static int FreePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int free = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return free;
}

/// <summary>The path between a client and the host, with someone on it: passes every datagram on and keeps a
/// copy.</summary>
sealed class Wire : IDisposable
{
    private readonly UdpClient _near = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly UdpClient _far = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly List<byte[]> _seen = new();
    private readonly List<Thread> _carriers = new();
    private volatile bool _closed;
    private IPEndPoint? _client;

    public Wire(int hostPort)
    {
        var host = new IPEndPoint(IPAddress.Loopback, hostPort);
        Carry(_near, from =>
        {
            _client = from;
            return (_far, host);
        });
        Carry(_far, _ => (_near, _client!));
    }

    public int Port => ((IPEndPoint)_near.Client.LocalEndPoint!).Port;

    public int Count
    {
        get
        {
            lock (_seen)
                return _seen.Count;
        }
    }

    public bool Saw(byte[] what)
    {
        lock (_seen)
            return _seen.Any(datagram => datagram.AsSpan().IndexOf(what) >= 0);
    }

    // (it polls: closing a socket another thread waits on never returns on macOS)
    private void Carry(UdpClient from, Func<IPEndPoint, (UdpClient Socket, IPEndPoint To)> onward)
    {
        var thread = new Thread(() =>
        {
            while (!_closed)
            {
                if (from.Available == 0)
                {
                    Thread.Sleep(1);
                    continue;
                }
                IPEndPoint? sender = null;
                byte[] datagram = from.Receive(ref sender);
                lock (_seen)
                    _seen.Add(datagram);
                var (socket, to) = onward(sender);
                socket.Send(datagram, to);
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        _carriers.Add(thread);
    }

    public void Dispose()
    {
        _closed = true;
        foreach (var thread in _carriers)
            thread.Join();
        _near.Dispose();
        _far.Dispose();
    }
}
