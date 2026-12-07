using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ValheimModSync;

/// <summary>
/// Starts the game from Steam's launch command (%command%) after a sync.
/// Linux: the game replaces this process (exec), with WINEDLLOVERRIDES set so Proton loads
/// BepInEx's winhttp.dll. Windows: the game runs as a child; this window hides and waits, so
/// Steam still sees the game running.
/// </summary>
public static partial class Launcher
{
    public const string WineOverride = "winhttp=n,b";

    public static int Run(IReadOnlyList<string> cmd)
    {
        if (OperatingSystem.IsWindows()) return RunWindows(cmd);
        return RunUnix(cmd);
    }

    static int RunWindows(IReadOnlyList<string> cmd)
    {
        var psi = new ProcessStartInfo(cmd[0]) { UseShellExecute = false };
        foreach (var a in cmd.Skip(1)) psi.ArgumentList.Add(a);
        var ownWindow = ConsoleWindow.IsOwn();
        Out.Info($"Starting the game: {string.Join(' ', cmd)}");
        using var p = Process.Start(psi) ?? throw new UserError($"couldn't start {cmd[0]}");
        if (ownWindow) ConsoleWindow.Hide();
        p.WaitForExit();
        return p.ExitCode;
    }

    /// <summary>The WINEDLLOVERRIDES a Proton game needs for BepInEx, keeping what was set.</summary>
    public static string? WineDllOverrides(IReadOnlyList<string> cmd, string? current)
    {
        if (!cmd.Any(a => a.EndsWith(Game.Exe, StringComparison.OrdinalIgnoreCase))) return current;
        if (string.IsNullOrEmpty(current)) return WineOverride;
        if (current.Split(';').Any(x => x.Trim().StartsWith("winhttp=", StringComparison.OrdinalIgnoreCase)))
        {
            if (!current.Contains(WineOverride)) Out.Warn($"WINEDLLOVERRIDES has its own winhttp setting ({current}); BepInEx needs {WineOverride}");
            return current;
        }
        return WineOverride + ";" + current;
    }

    static int RunUnix(IReadOnlyList<string> cmd)
    {
        var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "");
        var wine = WineDllOverrides(cmd, env.GetValueOrDefault("WINEDLLOVERRIDES"));
        if (wine != null) env["WINEDLLOVERRIDES"] = wine;
        Out.Info($"Starting the game{(wine != null ? $" (WINEDLLOVERRIDES={wine})" : "")}: {string.Join(' ', cmd)}");
        Out.CloseLog();

        var argv = ToNative([.. cmd]);
        var envp = ToNative([.. env.Select(kv => $"{kv.Key}={kv.Value}")]);
        execvpe(argv[0], argv, envp);
        // Only comes back if exec failed.
        var err = Marshal.GetLastPInvokeError();
        Out.Warn($"exec {cmd[0]} failed (errno {err}); starting it as a child process instead");
        var psi = new ProcessStartInfo(cmd[0]) { UseShellExecute = false };
        foreach (var a in cmd.Skip(1)) psi.ArgumentList.Add(a);
        if (wine != null) psi.Environment["WINEDLLOVERRIDES"] = wine;
        using var p = Process.Start(psi) ?? throw new UserError($"couldn't start {cmd[0]}");
        p.WaitForExit();
        return p.ExitCode;
    }

    /// <summary>A NULL-terminated char*[] (never freed: exec replaces the process, or we're about to exit).</summary>
    static nint[] ToNative(string[] items) => [.. items.Select(Marshal.StringToCoTaskMemUTF8), 0];

    [LibraryImport("libc.so.6", SetLastError = true)]
    private static partial int execvpe(nint file, nint[] argv, nint[] envp);
}

/// <summary>The console window on Windows: whether it's ours alone, and hiding it.</summary>
public static partial class ConsoleWindow
{
    /// <summary>True when Windows made this window for us (double click, Steam), not a terminal we run in.</summary>
    public static bool IsOwn()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var list = new uint[4];
        return GetConsoleProcessList(list, (uint)list.Length) == 1;
    }

    public static void Hide()
    {
        if (OperatingSystem.IsWindows()) ShowWindow(GetConsoleWindow(), 0);
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetConsoleProcessList([Out] uint[] list, uint count);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetConsoleWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint hwnd, int cmd);
}
