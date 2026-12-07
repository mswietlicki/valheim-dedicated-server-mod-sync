using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace ValheimModSync;

/// <summary>File and path helpers. Pack paths are relative, with forward slashes.</summary>
public static class Fs
{
    /// <summary>Windows folders are case-insensitive; Linux ones (Heimdall's Steam library) are not.</summary>
    public static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static string Sha256(string file)
    {
        using var s = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(s));
    }

    /// <summary>Rejects anything that could point outside the game folder.</summary>
    public static string CheckRelative(string rel)
    {
        if (string.IsNullOrWhiteSpace(rel) || rel.Contains('\\') || rel.Contains(':') || rel.StartsWith('/') ||
            rel.Split('/').Any(s => s is "" or "." or "..") ||
            rel.Split('/')[0].Equals(Syncer.MetaDir, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"unsafe path in the pack: '{rel}'");
        return rel;
    }

    public static string Local(string root, string rel)
    {
        var full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException($"path escapes {root}: '{rel}'");
        return full;
    }

    public static string Relative(string root, string full) =>
        Path.GetRelativePath(root, full).Replace(Path.DirectorySeparatorChar, '/');

    public static void WriteAllTextAtomic(string file, string text)
    {
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, file, overwrite: true);
    }

    /// <summary>Moves a file, creating the target folder; replaces what's there.</summary>
    public static void MoveFile(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to, overwrite: true);
    }

    public static void CopyFile(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Copy(from, to, overwrite: true);
    }

    /// <summary>Removes empty folders from the file's folder up to (not including) root.</summary>
    public static void PruneEmptyDirs(string root, string file)
    {
        var stop = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for (var dir = Path.GetDirectoryName(file); dir != null && dir.Length > stop.Length; dir = Path.GetDirectoryName(dir))
        {
            if (!Directory.Exists(dir) || Directory.EnumerateFileSystemEntries(dir).Any()) return;
            Directory.Delete(dir);
        }
    }

    /// <summary>fnmatch-style pattern (* and ?; * also matches /), as the server uses.</summary>
    public static bool Matches(string pattern, string rel) =>
        Regex.IsMatch(rel, "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
            OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None);

    public static string Size(long bytes) => bytes switch
    {
        >= 1_000_000 => $"{bytes / 1e6:0.0} MB",
        >= 1_000 => $"{bytes / 1e3:0} kB",
        _ => $"{bytes} B",
    };
}

/// <summary>Console output, also copied to a log file when one is open (launch mode: nobody sees the console).</summary>
public static class Out
{
    static StreamWriter? _log;

    public static void Info(string msg) => Write(null, msg);
    public static void Step(string msg) => Write(null, "  " + msg);
    public static void Warn(string msg) => Write(ConsoleColor.Yellow, "warning: " + msg);
    public static void Error(string msg) => Write(ConsoleColor.Red, "error: " + msg);
    public static void Ok(string msg) => Write(ConsoleColor.Green, msg);

    public static void OpenLog(string file)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            _log = new StreamWriter(file, append: false) { AutoFlush = true };
            _log.WriteLine($"valheim-modsync {Program.Version} {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        }
        catch (Exception e) { Warn($"no log file {file}: {e.Message}"); }
    }

    public static void CloseLog()
    {
        _log?.Dispose();
        _log = null;
        Console.Out.Flush();
    }

    static readonly Lock Gate = new();

    static void Write(ConsoleColor? color, string msg)
    {
        lock (Gate)
        {
            var colored = color != null && !Console.IsOutputRedirected;
            if (colored) Console.ForegroundColor = color!.Value;
            Console.WriteLine(msg);
            if (colored) Console.ResetColor();
            _log?.WriteLine(msg);
        }
    }
}
