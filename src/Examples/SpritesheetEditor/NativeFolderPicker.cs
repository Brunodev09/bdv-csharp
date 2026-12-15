using System.Diagnostics;

namespace SpritesheetEditorApp;

/// <summary>
/// Opens the OS-native "choose folder" dialog by shelling out to the
/// platform's standard tool — no extra NuGet dependency, no engine support
/// needed. macOS uses AppleScript (Finder), Windows uses a WinForms
/// FolderBrowserDialog via PowerShell (Explorer), Linux tries zenity then
/// kdialog.
///
/// <see cref="PickAsync"/> runs the (blocking, modal) dialog on a background
/// thread so the editor's render loop keeps pumping. The caller polls/awaits
/// the task and must apply the result on its own main thread — GPU/texture
/// work (e.g. reloading the sheet) can't happen on the picker thread.
/// Returns the chosen absolute path, or null if the user cancelled or no
/// picker tool is available.
/// </summary>
public static class NativeFolderPicker
{
    public static Task<string?> PickAsync(string title = "Select folder")
        => Task.Run(() => Pick(title));

    private static string? Pick(string title)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                // `choose folder` returns an alias; coerce to a POSIX path.
                // Cancel → osascript exits 1 (handled as null by RunCapture).
                string script =
                    $"POSIX path of (choose folder with prompt \"{title.Replace("\"", "'")}\")";
                return RunCapture("osascript", new[] { "-e", script });
            }

            if (OperatingSystem.IsWindows())
            {
                // -STA is required for the WinForms dialog. Write only the
                // selected path to stdout so RunCapture gets a clean value.
                string ps =
                    "Add-Type -AssemblyName System.Windows.Forms;" +
                    "$d = New-Object System.Windows.Forms.FolderBrowserDialog;" +
                    $"$d.Description = '{title.Replace("'", " ")}';" +
                    "if ($d.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK)" +
                    " { [Console]::Out.Write($d.SelectedPath) }";
                return RunCapture("powershell",
                    new[] { "-NoProfile", "-STA", "-Command", ps });
            }

            // Linux — GNOME first, then KDE. Either may be absent; RunCapture
            // returns null on a failed launch so we fall through.
            var z = RunCapture("zenity",
                new[] { "--file-selection", "--directory", "--title", title });
            if (z != null) return z;
            return RunCapture("kdialog", new[] { "--getexistingdirectory" });
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Run a process, capture stdout, and return it trimmed — or null
    /// if the process couldn't start, exited non-zero (cancel), or produced no
    /// path.</summary>
    private static string? RunCapture(string exe, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var p = Process.Start(psi);
            if (p == null) return null;
            string outp = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd(); // drain so the pipe never blocks
            p.WaitForExit();
            if (p.ExitCode != 0) return null; // cancelled / error
            outp = outp.Trim();
            return outp.Length == 0 ? null : outp;
        }
        catch
        {
            return null; // tool not installed / not on PATH
        }
    }
}
