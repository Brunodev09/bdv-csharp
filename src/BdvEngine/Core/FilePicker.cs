// FilePicker — the operating system's own "open a file" and "save as" choosers (Finder on macOS, Explorer on Windows, GTK / KDE on Linux),
// for games and tools that let the player bring in a file of their own. Each platform's standard tool runs in its own
// process on a background thread (macOS: osascript `choose file`; Windows: PowerShell + WinForms OpenFileDialog; Linux:
// zenity, then kdialog), so the game keeps rendering while the dialog is open and nothing new ships with the engine.
// Apply the result on the main thread (poll the task from a timer or the frame loop): DOM, GPU and game state are not
// thread-safe.
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace BdvEngine;

public static class FilePicker
{
    /// <summary>Picture files most engines and the DOM's image loader read.</summary>
    public static readonly string[] Pictures = ["png", "jpg", "jpeg", "gif", "webp", "bmp"];

    /// <summary>Tests and headless runs: answer instead of opening a dialog (null = the real dialog).</summary>
    public static Func<string, string[]?, string?>? Override;

    /// <summary>The same for <see cref="SaveAsync"/>: it gets the title and the suggested name.</summary>
    public static Func<string, string, string?>? SaveOverride;

    private static int _open;
    /// <summary>A chooser is open now (one at a time: a second call while one is open returns null at once).</summary>
    public static bool Busy => Volatile.Read(ref _open) != 0;

    /// <summary>Open the system's file chooser. <paramref name="extensions"/> (without dots) limits what can be picked;
    /// <paramref name="startDir"/> is where it opens (default: the user's Pictures folder for pictures, else home).
    /// Returns the chosen file's absolute path, or null if the player cancelled or this system has no chooser.</summary>
    public static Task<string?> OpenAsync(string title = "Choose a file", string[]? extensions = null, string? startDir = null)
    {
        if (Override is { } o)
            return Task.FromResult(o(title, extensions));
        if (Interlocked.CompareExchange(ref _open, 1, 0) != 0)
            return Task.FromResult<string?>(null);
        return Task.Run(() =>
        {
            try
            {
                return Pick(title, extensions, startDir);
            }
            catch { return null; }
            finally { Volatile.Write(ref _open, 0); }
        });
    }

    /// <summary>Ask the player where to save a file, with the system's own dialog; it also asks before a file is replaced.
    /// Nothing is written here.</summary>
    /// <param name="suggestedName">The name that is filled in, with its extension.</param>
    /// <param name="startDir">Where it opens; without it the Downloads folder, as in a browser, or else the home folder.</param>
    /// <returns>The absolute path, or null: the player cancelled, a chooser is open already, or this system has none.</returns>
    public static Task<string?> SaveAsync(string title, string suggestedName, string? startDir = null)
    {
        if (SaveOverride is { } answer)
            return Task.FromResult(answer(title, suggestedName));
        if (Interlocked.CompareExchange(ref _open, 1, 0) != 0)
            return Task.FromResult<string?>(null);
        return Task.Run(() =>
        {
            try
            {
                return AskWhereToSave(title, Path.GetFileName(suggestedName), startDir);
            }
            catch
            {
                return null;
            }
            finally
            {
                Volatile.Write(ref _open, 0);
            }
        });
    }

    private static string? AskWhereToSave(string title, string name, string? startDir)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string downloads = Path.Combine(home, "Downloads");
        string folder = Directory.Exists(startDir) ? startDir : Directory.Exists(downloads) ? downloads : home;
        string? path;
        if (OperatingSystem.IsMacOS())
        {
            path = Run("osascript", "-e", "activate",
                "-e", $"POSIX path of (choose file name with prompt {AppleText(title)} default name {AppleText(name)}"
                    + $" default location (POSIX file {AppleText(folder)}))");
        }
        else if (OperatingSystem.IsWindows())
        {
            path = Run("powershell", "-NoProfile", "-STA", "-Command",
                "Add-Type -AssemblyName System.Windows.Forms;" +
                "$d = New-Object System.Windows.Forms.SaveFileDialog;" +
                $"$d.Title = {PowerShellText(title)}; $d.FileName = {PowerShellText(name)};" +
                $"$d.InitialDirectory = {PowerShellText(folder)};" +
                "if ($d.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) { [Console]::Out.Write($d.FileName) }");
        }
        else
        {
            string suggestion = Path.Combine(folder, name);
            path = Run("zenity", "--file-selection", "--save", "--confirm-overwrite", "--title", title, "--filename", suggestion)
                ?? Run("kdialog", "--title", title, "--getsavefilename", suggestion);
        }
        return path == null ? null : Path.GetFullPath(path);
    }

    /// <summary>Text as an AppleScript string: nothing in it can end the string and go on as script.</summary>
    internal static string AppleText(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>The same for PowerShell, which takes the curly quotes ‘ ’ ‚ ‛ for a straight one.</summary>
    private static string PowerShellText(string text) => "'" + Regex.Replace(text, "['\u2018-\u201B]", "$0$0") + "'";

    private static string? Pick(string title, string[]? ext, string? startDir)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dir = startDir is { Length: > 0 } && Directory.Exists(startDir) ? startDir
            : ext != null && ext.All(e => Pictures.Contains(e.ToLowerInvariant())) && Directory.Exists(Path.Combine(home, "Pictures")) ? Path.Combine(home, "Pictures")
            : home;
        var exts = (ext ?? []).Select(e => e.TrimStart('.').ToLowerInvariant()).Where(e => e.Length > 0 && e.All(char.IsAsciiLetterOrDigit)).Distinct().ToArray();
        string? path;
        if (OperatingSystem.IsMacOS())
        {
            // `activate` brings osascript's dialog in front of the game window; `of type` takes extensions; cancel = exit 1
            var type = exts.Length > 0 ? " of type {" + string.Join(", ", exts.Select(AppleText)) + "}" : "";
            path = Run("osascript", "-e", "activate",
                "-e", $"POSIX path of (choose file with prompt {AppleText(title)}{type} default location (POSIX file {AppleText(dir)}))");
        }
        else if (OperatingSystem.IsWindows())
        {
            var filter = exts.Length > 0 ? $"Files|{string.Join(";", exts.Select(e => "*." + e))}|All files|*.*" : "All files|*.*";
            path = Run("powershell", "-NoProfile", "-STA", "-Command",
                "Add-Type -AssemblyName System.Windows.Forms;" +
                "$d = New-Object System.Windows.Forms.OpenFileDialog;" +
                $"$d.Title = {PowerShellText(title)}; $d.Filter = {PowerShellText(filter)}; $d.InitialDirectory = {PowerShellText(dir)};" +
                "if ($d.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) { [Console]::Out.Write($d.FileName) }");
        }
        else
        {
            var pattern = string.Join(" ", exts.Select(e => "*." + e));
            path = exts.Length > 0
                ? Run("zenity", "--file-selection", "--title", title, "--filename", dir + "/", "--file-filter", $"{title} | {pattern}")
                : Run("zenity", "--file-selection", "--title", title, "--filename", dir + "/");
            path ??= Run("kdialog", "--title", title, "--getopenfilename", dir, exts.Length > 0 ? pattern : "*");
        }
        return path != null && File.Exists(path) ? Path.GetFullPath(path) : null;
    }

    /// <summary>Run a chooser; its trimmed stdout, or null (could not start, cancelled, nothing written).</summary>
    private static string? Run(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo { FileName = exe, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in args)
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null)
                return null;
            var err = p.StandardError.ReadToEndAsync();
            var o = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            _ = err.Result;
            return p.ExitCode == 0 && o.Length > 0 ? o : null;
        }
        catch { return null; }
    }
}
