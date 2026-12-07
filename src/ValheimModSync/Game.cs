using System.Diagnostics;
using System.Text.RegularExpressions;

namespace ValheimModSync;

/// <summary>Finds Valheim's game folder: the Windows build, which Linux runs through Proton.</summary>
public static partial class Game
{
    public const string Exe = "valheim.exe";

    public static bool IsGameDir(string dir) => File.Exists(Path.Combine(dir, Exe));

    /// <summary>From --game, from Steam's launch command, or from Steam's libraries.</summary>
    public static string Find(string? hint, IEnumerable<string>? launchCommand = null)
    {
        if (hint != null)
        {
            var dir = Path.GetFullPath(hint);
            if (File.Exists(dir) && Path.GetFileName(dir).Equals(Exe, StringComparison.OrdinalIgnoreCase))
                dir = Path.GetDirectoryName(dir)!;
            if (IsGameDir(dir)) return dir;
            throw new UserError($"no {Exe} in {dir}");
        }
        foreach (var arg in launchCommand ?? [])
        {
            if (arg.EndsWith(Exe, StringComparison.OrdinalIgnoreCase) && File.Exists(arg))
                return Path.GetDirectoryName(Path.GetFullPath(arg))!;
        }
        var compat = Environment.GetEnvironmentVariable("STEAM_COMPAT_INSTALL_PATH");
        if (compat != null && IsGameDir(compat)) return Path.GetFullPath(compat);

        var native = (string?)null;
        foreach (var lib in SteamLibraries())
        {
            var dir = Path.Combine(lib, "steamapps", "common", "Valheim");
            if (IsGameDir(dir)) return dir;
            if (File.Exists(Path.Combine(dir, "valheim.x86_64"))) native = dir;
        }
        if (native != null)
            throw new UserError($"{native} has the native Linux build of Valheim. The mods need the Windows build: " +
                                "in Steam, Valheim > Properties > Compatibility, force a Proton version, let Steam " +
                                "download the game again, then run this again.");
        throw new UserError("Valheim isn't installed in any Steam library here (or give --game FOLDER)");
    }

    static IEnumerable<string> SteamLibraries()
    {
        var roots = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            if (Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) is string p)
                roots.Add(p);
            roots.Add(@"C:\Program Files (x86)\Steam");
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
            roots.AddRange([
                Path.Combine(home, ".local/share/Steam"),
                Path.Combine(home, ".steam/steam"),
                Path.Combine(home, ".steam/root"),
                Path.Combine(home, ".var/app/com.valvesoftware.Steam/.local/share/Steam"),
            ]);
        }
        var seen = new HashSet<string>(Fs.PathComparer);
        foreach (var root in roots.Where(Directory.Exists))
        {
            var libs = new List<string> { root };
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdf))
                libs.AddRange(LibraryPath().Matches(File.ReadAllText(vdf)).Select(m => m.Groups[1].Value.Replace(@"\\", @"\")));
            foreach (var lib in libs)
            {
                if (!Directory.Exists(lib)) continue;
                var full = Path.GetFullPath(lib);
                // ~/.steam/steam is usually a link to ~/.local/share/Steam
                var real = new DirectoryInfo(full).ResolveLinkTarget(true)?.FullName ?? full;
                if (seen.Add(real)) yield return full;
            }
        }
    }

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"")]
    private static partial Regex LibraryPath();

    /// <summary>Is Valheim running? (Then its files are in use.)</summary>
    public static bool IsRunning()
    {
        string[] names = ["valheim", "valheim.exe", "valheim.x86_64"];
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (names.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase)) return true;
            }
            catch { /* gone or not ours */ }
            finally { p.Dispose(); }
        }
        return false;
    }
}

/// <summary>An error the user can fix; printed without a stack trace.</summary>
public sealed class UserError(string message) : Exception(message);
