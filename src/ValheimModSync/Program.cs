using System.Reflection;
using System.Text.RegularExpressions;

namespace ValheimModSync;

public static partial class Program
{
    public static readonly string Version =
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?";

    const int DefaultPort = 9002;

    const string Usage = """
        valheim-modsync: install the mods of a Valheim server's pack (BepInEx, plugins, settings).

          valheim-modsync                      sync with the saved server (asks for it the first time)
          valheim-modsync sync   [--server S] [--game DIR] [--dry-run]
          valheim-modsync status [--server S] [--game DIR]
          valheim-modsync remove [--game DIR]  take the mods out, put the game's own files back
          valheim-modsync launch [--server S] [--game DIR] [--strict] [--] COMMAND...
                                               for Steam's launch options: sync, then start the game
          valheim-modsync pack OUTDIR FILE...  (server admins) build a pack folder from mod zips, DLLs, cfgs

        S is the mod server: valheim.example.com (port 9002) or a full http(s):// URL. It's saved
        for next time. Steam launch options:
          Windows:  "C:\path\to\valheim-modsync.exe" launch %command%
          Linux:    /path/to/valheim-modsync launch %command%     (Valheim on Proton; sets WINEDLLOVERRIDES)
        With launch, the game starts even if the sync fails (the mods from last time stay), unless --strict.
        """;

    sealed class Options
    {
        public string? Server, Game;
        public bool DryRun, Strict;
        public List<string> Rest = [];
    }

    public static async Task<int> Main(string[] args)
    {
        var cmd = args.Length > 0 && !args[0].StartsWith('-') ? args[0] : "";
        var rest = cmd == "" ? args : args[1..];
        try
        {
            switch (cmd)
            {
                case "": return args.Contains("--version") ? PrintVersion()
                    : args.Contains("--help") || args.Contains("-h") ? PrintUsage(0)
                    : await Interactive(Parse(rest, allowRest: false));
                case "sync": return await Sync(Parse(rest, allowRest: false));
                case "status": return await Status(Parse(rest, allowRest: false));
                case "remove": return Remove(Parse(rest, allowRest: false));
                case "launch": return await Launch(Parse(rest, allowRest: true));
                case "pack":
                    if (rest.Length < 2) return PrintUsage(2);
                    PackBuilder.Build(rest[0], rest[1..]);
                    return 0;
                case "help": return PrintUsage(0);
                case "version": return PrintVersion();
                default:
                    Out.Error($"unknown command '{cmd}'");
                    return PrintUsage(2);
            }
        }
        catch (UserError e)
        {
            Out.Error(e.Message);
            return 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Out.Error(e.Message);
            return 1;
        }
    }

    static int PrintVersion() { Console.WriteLine($"valheim-modsync {Version}"); return 0; }
    static int PrintUsage(int code) { Console.WriteLine(Usage); return code; }

    static Options Parse(string[] args, bool allowRest)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new UserError($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--server": o.Server = Value(); break;
                case "--game": o.Game = Value(); break;
                case "--dry-run": o.DryRun = true; break;
                case "--strict": o.Strict = true; break;
                case "--": o.Rest.AddRange(args[(i + 1)..]); return o;
                default:
                    if (allowRest && !args[i].StartsWith("--")) { o.Rest.AddRange(args[i..]); return o; }
                    throw new UserError($"unknown option '{args[i]}' (see --help)");
            }
        }
        return o;
    }

    /// <summary>"host", "host:port" or a URL, as a base URI ending in '/'.</summary>
    public static Uri ServerUri(string text)
    {
        text = text.Trim();
        var hadScheme = text.Contains("://");
        if (!Uri.TryCreate(hadScheme ? text : "http://" + text, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
            throw new UserError($"'{text}' isn't a server name or http(s) URL");
        var b = new UriBuilder(u);
        if (!hadScheme && !ExplicitPort().IsMatch(text)) b.Port = DefaultPort;
        if (!b.Path.EndsWith('/')) b.Path += "/";
        return b.Uri;
    }

    [GeneratedRegex(@"^[^/]*:\d+(/|$)")]
    private static partial Regex ExplicitPort();

    static HttpClient Http() => new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) })
    {
        Timeout = TimeSpan.FromMinutes(3),
        DefaultRequestHeaders = { { "User-Agent", $"valheim-modsync/{Version}" } },
    };

    /// <summary>--server (saved for next time), else the saved one, else the one this game folder last used.</summary>
    static Uri? PickServer(Options o, string? game, bool save)
    {
        var settings = Settings.Load();
        if (o.Server != null)
        {
            var uri = ServerUri(o.Server);
            if (save && settings.Server != uri.ToString())
            {
                settings.Server = uri.ToString();
                settings.Save();
            }
            return uri;
        }
        if (!string.IsNullOrWhiteSpace(settings.Server)) return ServerUri(settings.Server);
        if (game != null && new Syncer(game, null!).LoadState().Server is { } last) return ServerUri(last);
        return null;
    }

    static async Task<int> Sync(Options o)
    {
        var game = Game.Find(o.Game);
        var server = PickServer(o, game, save: true) ?? throw new UserError("no server given: use --server valheim.example.com");
        return await RunSync(game, server, o.DryRun);
    }

    static async Task<int> RunSync(string game, Uri server, bool dryRun, CancellationToken ct = default)
    {
        Out.Info($"Valheim: {game}");
        using var http = Http();
        var plan = await new Syncer(game, http).SyncAsync(server, dryRun, ct);
        if (dryRun) Out.Info(plan.NothingToDo ? "Dry run: nothing to change." : "Dry run: nothing was changed.");
        else if (plan.NothingToDo) Out.Ok("Everything is up to date.");
        else Out.Ok($"Done: {plan.Download.Count} files installed, {plan.Remove.Count} removed, {plan.Disable.Count} disabled.");
        return 0;
    }

    /// <summary>Double click on Windows: ask for the server once, sync, and keep the window open.</summary>
    static async Task<int> Interactive(Options o)
    {
        Out.Info($"Valheim mod sync {Version}");
        var pause = ConsoleWindow.IsOwn();
        try
        {
            var game = Game.Find(o.Game);
            var server = PickServer(o, game, save: true);
            while (server == null)
            {
                Console.Write("Address of the Valheim mod server (e.g. valheim.example.com): ");
                var line = Console.ReadLine();
                if (line == null) throw new UserError("no server given");
                try { server = PickServer(new Options { Server = line }, game, save: true); }
                catch (UserError e) { Out.Error(e.Message); }
            }
            return await RunSync(game, server, dryRun: false);
        }
        catch (UserError e)
        {
            Out.Error(e.Message);
            return 1;
        }
        finally
        {
            if (pause)
            {
                Console.Write("Press Enter to close.");
                Console.ReadLine();
            }
        }
    }

    static async Task<int> Status(Options o)
    {
        var game = Game.Find(o.Game);
        var syncer = new Syncer(game, null!);
        var state = syncer.LoadState();
        Out.Info($"Valheim: {game}");
        if (state.Files.Count == 0) Out.Info("No mods installed by valheim-modsync.");
        else Out.Info($"Installed: pack '{state.Pack}' from {state.Server}, {state.Files.Count} files, last sync {state.Updated}");
        if (state.Disabled.Count > 0) Out.Info($"Disabled (not in the pack): {string.Join(", ", state.Disabled)}");
        var wine = Path.Combine(game, "winhttp.dll");
        Out.Info($"BepInEx loader (winhttp.dll): {(File.Exists(wine) ? "present" : "missing")}");
        var log = Path.Combine(game, "BepInEx", "LogOutput.log");
        if (File.Exists(log))
        {
            Out.Info($"Last BepInEx log ({File.GetLastWriteTime(log):yyyy-MM-dd HH:mm}):");
            foreach (var line in File.ReadLines(log).Where(l => l.Contains("Loading [") || l.Contains("Chainloader") || l.Contains("Error")).TakeLast(15))
                Out.Step(line);
        }
        var server = PickServer(o, game, save: false);
        if (server == null) return 0;
        using var http = Http();
        var s = new Syncer(game, http);
        try
        {
            var plan = s.MakePlan(await s.FetchManifestAsync(server, default), state);
            if (plan.NothingToDo) Out.Ok($"Up to date with {server}.");
            else Out.Warn($"{plan.Download.Count + plan.Remove.Count + plan.Disable.Count} changes waiting on {server}: run sync");
        }
        catch (UserError e) { Out.Warn(e.Message); }
        return 0;
    }

    static int Remove(Options o)
    {
        var game = Game.Find(o.Game);
        new Syncer(game, null!).Remove();
        return 0;
    }

    /// <summary>Steam launch options: valheim-modsync launch %command%. The game always starts unless --strict.</summary>
    static async Task<int> Launch(Options o)
    {
        if (o.Rest.Count == 0) throw new UserError("launch needs the game's command line (Steam's %command%)");
        string? game = null;
        try
        {
            game = Game.Find(o.Game, o.Rest);
            Out.OpenLog(Path.Combine(game, Syncer.MetaDir, "launch.log"));
            var server = PickServer(o, game, save: true)
                ?? throw new UserError("no mod server set: add --server valheim.example.com to the launch options");
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            await RunSync(game, server, dryRun: false, cts.Token);
        }
        catch (Exception e) when (e is UserError or IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
        {
            Out.Error($"mod sync failed: {e.Message}");
            if (o.Strict) { Out.Error("not starting the game (--strict)"); return 1; }
            Out.Warn("starting the game with the mods installed last time");
            if (ConsoleWindow.IsOwn()) await Task.Delay(TimeSpan.FromSeconds(8));
        }
        return Launcher.Run(o.Rest);
    }
}
