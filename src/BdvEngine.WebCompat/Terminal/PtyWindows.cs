using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace BdvEngine.Terminal;

// [lx-term] Windows: ConPTY (CreatePseudoConsole, Windows 10 1809+) behind the same Pty API. The child is started with
// CreateProcessW + PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE; output is read from the console's output pipe, input written to its
// input pipe, ResizePseudoConsole for the size. Compiles everywhere; NOT exercised by the gate (no Windows machine on this
// job) — treat as untested until a Windows run checks `cmd /c echo` and a resize.
internal sealed unsafe class PtyWindows
{
    private nint _hpc, _inWrite, _outRead, _process, _thread;
    private readonly Pty _owner;
    public int Pid
    {
        get; private set;
    }

    private PtyWindows(Pty owner)
    {
        _owner = owner;
    }

    internal static bool Available
    {
        get
        {
            if (!OperatingSystem.IsWindows())
                return false;
            try
            {
                return NativeLibrary.TryLoad("kernel32.dll", out var h) && NativeLibrary.TryGetExport(h, "CreatePseudoConsole", out _);
            }
            catch { return false; }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD
    {
        public short X, Y;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength; public nint lpSecurityDescriptor; public int bInheritHandle;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb; public nint lpReserved, lpDesktop, lpTitle; public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars,
            dwFillAttribute, dwFlags; public short wShowWindow, cbReserved2; public nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEXW
    {
        public STARTUPINFOW StartupInfo; public nint lpAttributeList;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint hProcess, hThread; public int dwProcessId, dwThreadId;
    }

    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000, CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const int STARTF_USESTDHANDLES = 0x00000100;
    private static readonly nint PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
    private const uint INFINITE = 0xFFFFFFFF;

    [DllImport("kernel32.dll", SetLastError = true)] private static extern int CreatePipe(out nint read, out nint write, SECURITY_ATTRIBUTES* sa, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int CreatePseudoConsole(COORD size, nint input, nint output, uint flags, out nint hpc);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int ResizePseudoConsole(nint hpc, COORD size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern void ClosePseudoConsole(nint hpc);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int UpdateProcThreadAttribute(nint list, uint flags, nint attr, nint value, nint size, nint prev, nint retSize);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int CreateProcessW(string? app, char* cmdLine, nint pa, nint ta, int inherit, uint flags, char* env, string? cwd, STARTUPINFOEXW* si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int ReadFile(nint h, byte* buf, int n, out int read, nint ov);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int WriteFile(nint h, byte* buf, int n, out int written, nint ov);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(nint h, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int GetExitCodeProcess(nint h, out uint code);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int TerminateProcess(nint h, uint code);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int CloseHandle(nint h);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int CancelIoEx(nint h, nint ov);

    internal static PtyWindows Start(Pty owner, string path, PtyOptions o, Dictionary<string, string> env)
    {
        var w = new PtyWindows(owner);
        if (CreatePipe(out var inRead, out var inWrite, null, 0) == 0 || CreatePipe(out var outRead, out var outWrite, null, 0) == 0)
            throw new IOException("Pty: CreatePipe failed: " + new Win32Exception(Marshal.GetLastPInvokeError()).Message);
        var size = new COORD { X = (short)Math.Clamp(o.Cols, 1, short.MaxValue), Y = (short)Math.Clamp(o.Rows, 1, short.MaxValue) };
        int hr = CreatePseudoConsole(size, inRead, outWrite, 0, out w._hpc);
        CloseHandle(inRead);
        CloseHandle(outWrite);   // the console holds its own references
        if (hr != 0)
        {
            CloseHandle(inWrite);
            CloseHandle(outRead);
            throw new IOException($"Pty: CreatePseudoConsole failed (0x{hr:x8})");
        }
        w._inWrite = inWrite;
        w._outRead = outRead;

        nint attrSize = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref attrSize);
        nint list = Marshal.AllocHGlobal(attrSize);
        try
        {
            if (InitializeProcThreadAttributeList(list, 1, 0, ref attrSize) == 0)
                throw new IOException("Pty: InitializeProcThreadAttributeList failed");
            if (UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, w._hpc, sizeof(nint), 0, 0) == 0)
                throw new IOException("Pty: UpdateProcThreadAttribute failed");
            var si = new STARTUPINFOEXW();
            si.StartupInfo.cb = sizeof(STARTUPINFOEXW);
            si.StartupInfo.dwFlags = STARTF_USESTDHANDLES;   // no inherited std handles: the pseudo console provides them
            si.lpAttributeList = list;
            var cmd = new StringBuilder(Quote(path));
            if (o.Args != null)
            foreach (var a in o.Args)
                cmd.Append(' ').Append(Quote(a));
            cmd.Append('\0');
            var envBlock = new StringBuilder();
            foreach (var (k, v) in env.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
                envBlock.Append(k).Append('=').Append(v).Append('\0');
            envBlock.Append('\0');
            var cmdChars = cmd.ToString().ToCharArray();
            var envChars = envBlock.ToString().ToCharArray();
            PROCESS_INFORMATION pi;
            fixed (char* pc = cmdChars)
            fixed (char* pe = envChars)
                if (CreateProcessW(null, pc, 0, 0, 0, EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT, pe, o.Cwd, &si, out pi) == 0)
                    throw new IOException($"Pty: CreateProcess '{path}' failed: " + new Win32Exception(Marshal.GetLastPInvokeError()).Message);
            w._process = pi.hProcess;
            w._thread = pi.hThread;
            w.Pid = pi.dwProcessId;
        }
        finally { DeleteProcThreadAttributeList(list); Marshal.FreeHGlobal(list); }
        return w;
    }

    private static string Quote(string a) => a.Length > 0 && !a.Any(c => c is ' ' or '\t' or '"') ? a : "\"" + a.Replace("\\\"", "\\\\\"").Replace("\"", "\\\"") + "\"";

    internal void ReadLoop()
    {
        var buf = new byte[65536];
        try
        {
            while (true)
            {
                int n;
                fixed (byte* p = buf)
                if (ReadFile(_outRead, p, buf.Length, out n, 0) == 0 || n <= 0)
                    break;
                _owner.Append(buf.AsSpan(0, n));
            }
        }
        catch (Exception e) { Console.Error.WriteLine("[pty] reader: " + e.Message); }
        _owner.ReaderFinished();
    }

    internal void WaitLoop()
    {
        WaitForSingleObject(_process, INFINITE);
        GetExitCodeProcess(_process, out uint code);
        _owner.SetExited((int)code, 0);
        // ConPTY keeps its output pipe open until the console closes: close it so the reader sees EOF
        if (_hpc != 0)
        {
            ClosePseudoConsole(_hpc);
            _hpc = 0;
        }
    }

    internal bool Write(byte[] data)
    {
        fixed (byte* p = data)
            return WriteFile(_inWrite, p, data.Length, out _, 0) != 0;
    }

    internal void Resize(int cols, int rows)
    {
        if (_hpc != 0)
            ResizePseudoConsole(_hpc, new COORD { X = (short)cols, Y = (short)rows });
    }
    internal void Kill()
    {
        if (_process != 0)
            TerminateProcess(_process, 1);
    }
    internal void Shutdown()
    {
        if (_outRead != 0)
            CancelIoEx(_outRead, 0);
    }

    internal void Close()
    {
        if (_hpc != 0)
        {
            ClosePseudoConsole(_hpc);
            _hpc = 0;
        }
        foreach (var h in new[] { _inWrite, _outRead, _thread, _process })
        if (h != 0)
            CloseHandle(h);
        _inWrite = _outRead = _thread = _process = 0;
    }
}
