namespace BdvEngine;

/// <summary>Files with a secret in them (a server's identity key, its password): only the account that made them can
/// read them.
/// </summary>
internal static class PrivateFile
{
    /// <summary>Creates or replaces <paramref name="path"/>. On Windows the folder's own rules apply, which keep other
    /// accounts out of a user's files.</summary>
    public static FileStream Create(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            // the mode given at creation does not change a file that is there already
            if (File.Exists(path))
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        return new FileStream(path, options);
    }
}
