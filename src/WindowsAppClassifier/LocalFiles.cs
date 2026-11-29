using System.Security;
using System.Text.RegularExpressions;

namespace WindowsAppClassifier;

internal static class LocalFiles
{
    internal static T? TryLocal<T>(Func<T?> action) where T : class
    {
        try
        {
            return action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                                  or SecurityException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static string Validate(string path, bool directory)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\'
            || path.AsSpan(2).Contains(':'))
        {
            throw new IOException("Expected a drive-letter path on a local fixed volume.");
        }

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.GetPathRoot(fullPath)!;
        if (new DriveInfo(root).DriveType != DriveType.Fixed)
        {
            throw new IOException("Expected a local fixed volume.");
        }

        var parent = root;
        foreach (var part in fullPath[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(?:\.|$)",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) || part.EndsWith(' ') || part.EndsWith('.'))
            {
                throw new IOException("Reserved path segment.");
            }

            parent = Path.Combine(parent, part);
            if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("Reparse points are unsupported.");
            }
        }

        if (directory ? !Directory.Exists(fullPath) : !File.Exists(fullPath))
        {
            throw new IOException("Expected an existing local file or directory.");
        }
        return fullPath;
    }
}
