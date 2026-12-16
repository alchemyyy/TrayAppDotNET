namespace TrayAppDotNETCommon.Utils;

/// <summary>
/// Single-source path normalization for install, shortcut, and running-exe comparisons.
/// </summary>
public static class PathNormalization
{
    public static string Normalize(string? path)
    {
        if (path is null or "") return string.Empty;

        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path;
        }
    }
}
