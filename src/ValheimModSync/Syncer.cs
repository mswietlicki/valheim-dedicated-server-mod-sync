using System.Text.Json;

namespace ValheimModSync;

/// <summary>
/// Makes a game folder match the server's pack. Everything is downloaded and checked first; the
/// game folder only changes once all files are here. Game files the pack replaces are backed up
/// to GAME/.modsync/backup and put back by Remove(). Files in the pack's exclusive folders that
/// the pack doesn't have (old or foreign plugins) are moved to GAME/.modsync/disabled.
/// </summary>
public sealed class Syncer(string game, HttpClient http)
{
    public const string MetaDir = ".modsync";
    string Meta => Path.Combine(game, MetaDir);
    string StateFile => Path.Combine(Meta, "state.json");
    string BackupPath(string rel) => Fs.Local(Path.Combine(Meta, "backup"), rel);
    string DisabledPath(string rel) => Fs.Local(Path.Combine(Meta, "disabled"), rel);
    string StagePath(string rel) => Fs.Local(Path.Combine(Meta, "staging"), rel);
    string Local(string rel) => Fs.Local(game, rel);

    public sealed record Plan(PackManifest Manifest, List<PackFile> Download, List<string> Backup,
        List<string> Remove, List<string> Disable, int UpToDate, int SeedsKept)
    {
        public bool NothingToDo => Download.Count == 0 && Remove.Count == 0 && Disable.Count == 0;
        public long DownloadBytes => Download.Sum(f => f.Size);
    }

    // ---------------------------------------------------------------- state

    public InstallState LoadState()
    {
        if (!File.Exists(StateFile)) return new InstallState();
        var s = JsonSerializer.Deserialize(File.ReadAllText(StateFile), Json.Default.InstallState) ?? new();
        s.Files = new Dictionary<string, string>(s.Files, Fs.PathComparer);
        return s;
    }

    void SaveState(InstallState s)
    {
        Directory.CreateDirectory(Meta);
        Fs.WriteAllTextAtomic(StateFile, JsonSerializer.Serialize(s, Json.Default.InstallState));
    }

    /// <summary>One run at a time per game folder (a second Steam launch, a double click).</summary>
    FileStream Lock()
    {
        Directory.CreateDirectory(Meta);
        try
        {
            return new FileStream(Path.Combine(Meta, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new UserError("another valheim-modsync is working on this game folder");
        }
    }

    // ---------------------------------------------------------------- manifest

    public static Uri ManifestUri(Uri server) => new(server, "manifest.json");

    public async Task<PackManifest> FetchManifestAsync(Uri server, CancellationToken ct)
    {
        string text;
        try
        {
            text = await Retry(() => http.GetStringAsync(ManifestUri(server), ct), ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            throw new UserError($"can't reach the mod server at {server} ({e.Message})");
        }
        PackManifest m;
        try
        {
            m = JsonSerializer.Deserialize(text, Json.Default.PackManifest) ?? throw new InvalidDataException("empty");
        }
        catch (JsonException e)
        {
            throw new UserError($"{ManifestUri(server)} isn't a mod pack manifest ({e.Message})");
        }
        if (m.Format != 1) throw new UserError($"the server's pack format {m.Format} is newer than this program; update it");
        var seen = new HashSet<string>(Fs.PathComparer);
        foreach (var f in m.Files)
        {
            Fs.CheckRelative(f.Path);
            if (!seen.Add(f.Path)) throw new UserError($"the pack lists {f.Path} twice");
            if (f.Sha256.Length != 64) throw new UserError($"the pack has no checksum for {f.Path}");
            f.Sha256 = f.Sha256.ToLowerInvariant();
        }
        m.Exclusive = m.Exclusive.Select(d => Fs.CheckRelative(d.TrimEnd('/'))).ToList();
        return m;
    }

    // ---------------------------------------------------------------- plan

    public Plan MakePlan(PackManifest m, InstallState state)
    {
        var inPack = new HashSet<string>(m.Files.Select(f => f.Path), Fs.PathComparer);
        var download = new List<PackFile>();
        var backup = new List<string>();
        int upToDate = 0, seedsKept = 0;

        foreach (var f in m.Files)
        {
            var dst = Local(f.Path);
            if (File.Exists(dst))
            {
                if (f.IsSeed) { seedsKept++; continue; }
                var cur = Fs.Sha256(dst);
                if (cur == f.Sha256) { upToDate++; continue; }
                // Not the copy we wrote last time: it's the game's own file (or a newer one after a
                // game update) or someone else's. Keep it for Remove().
                if (!(state.Files.TryGetValue(f.Path, out var ours) && ours == cur)) backup.Add(f.Path);
            }
            download.Add(f);
        }

        // Ours, but no longer in the pack.
        var remove = state.Files.Keys.Where(p => !inPack.Contains(p)).OrderBy(p => p, StringComparer.Ordinal).ToList();

        // Foreign files in folders the pack owns.
        var disable = new List<string>();
        foreach (var dir in m.Exclusive)
        {
            var root = Local(dir);
            if (!Directory.Exists(root)) continue;
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var rel = Fs.Relative(game, file);
                if (inPack.Contains(rel) || state.Files.ContainsKey(rel)) continue;
                if (m.Keep.Any(p => Fs.Matches(p, rel))) continue;
                disable.Add(rel);
            }
        }
        disable.Sort(StringComparer.Ordinal);
        return new Plan(m, download, backup, remove, disable, upToDate, seedsKept);
    }

    // ---------------------------------------------------------------- apply

    public async Task<Plan> SyncAsync(Uri server, bool dryRun, CancellationToken ct)
    {
        var m = await FetchManifestAsync(server, ct);
        using var _ = Lock();
        var state = LoadState();
        var plan = MakePlan(m, state);
        Out.Info($"Pack '{m.Name}' from {server}: {m.Files.Count} files, {plan.UpToDate} already up to date" +
                 (plan.SeedsKept > 0 ? $", {plan.SeedsKept} of your own settings kept" : ""));
        foreach (var f in plan.Download) Out.Step($"{(File.Exists(Local(f.Path)) ? "update" : "add"),-8}{f.Path}");
        foreach (var p in plan.Remove) Out.Step($"{"remove",-8}{p}");
        foreach (var p in plan.Disable) Out.Step($"{"disable",-8}{p} (not in the pack; moved to {MetaDir}/disabled)");
        if (dryRun || plan.NothingToDo)
        {
            if (!dryRun) { Record(state, server, m, plan); SaveState(state); }
            return plan;
        }

        // 1. Download and check everything before touching the game folder.
        var staging = Path.Combine(Meta, "staging");
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        if (plan.Download.Count > 0)
        {
            Out.Info($"Downloading {plan.Download.Count} files ({Fs.Size(plan.DownloadBytes)})...");
            await Parallel.ForEachAsync(plan.Download, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (f, ct) => await DownloadAsync(server, f, StagePath(f.Path), ct));
        }

        // 2. Apply. Valheim must not be running: Windows locks its files, and a half-updated
        //    plugin set would load in the running game anyway.
        if (Game.IsRunning()) throw new UserError("Valheim is running; quit it and run this again");
        foreach (var rel in plan.Backup) Fs.CopyFile(Local(rel), BackupPath(rel));
        foreach (var f in plan.Download)
        {
            Fs.MoveFile(StagePath(f.Path), Local(f.Path));
            if (!f.IsSeed) state.Files[f.Path] = f.Sha256;
            SaveStateEvery(state, 25);
        }
        foreach (var rel in plan.Remove)
        {
            var bak = BackupPath(rel);
            if (File.Exists(bak)) Fs.MoveFile(bak, Local(rel));
            else if (File.Exists(Local(rel))) File.Delete(Local(rel));
            Fs.PruneEmptyDirs(game, Local(rel));
            state.Files.Remove(rel);
        }
        foreach (var rel in plan.Disable)
        {
            Fs.MoveFile(Local(rel), DisabledPath(rel));
            Fs.PruneEmptyDirs(game, Local(rel));
            if (!state.Disabled.Contains(rel, Fs.PathComparer)) state.Disabled.Add(rel);
        }
        Record(state, server, m, plan);
        SaveState(state);
        Directory.Delete(staging, recursive: true);
        return plan;
    }

    int _sinceSave;
    void SaveStateEvery(InstallState s, int n)
    {
        if (++_sinceSave < n) return;
        _sinceSave = 0;
        SaveState(s);
    }

    /// <summary>Files that already match count as ours from now on (Remove() takes them out).</summary>
    void Record(InstallState state, Uri server, PackManifest m, Plan plan)
    {
        foreach (var f in m.Files.Where(f => !f.IsSeed))
            if (!state.Files.ContainsKey(f.Path) && File.Exists(Local(f.Path))) state.Files[f.Path] = f.Sha256;
        state.Server = server.ToString();
        state.Pack = m.Name;
        state.Updated = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
    }

    async Task DownloadAsync(Uri server, PackFile f, string dest, CancellationToken ct)
    {
        var url = new Uri(server, "files/" + string.Join('/', f.Path.Split('/').Select(Uri.EscapeDataString)));
        await Retry(async () =>
        {
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            await using (var fs = File.Create(dest))
                await resp.Content.CopyToAsync(fs, ct);
            var size = new FileInfo(dest).Length;
            if (size != f.Size || Fs.Sha256(dest) != f.Sha256)
                throw new HttpRequestException($"{f.Path} arrived damaged ({size} of {f.Size} bytes, or a wrong checksum)");
            return true;
        }, ct);
    }

    static async Task<T> Retry<T>(Func<Task<T>> action, CancellationToken ct, int attempts = 3)
    {
        for (var i = 1; ; i++)
        {
            try { return await action(); }
            catch (Exception e) when (i < attempts && !ct.IsCancellationRequested &&
                                      e is HttpRequestException or IOException or TaskCanceledException)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 * i), ct);
            }
        }
    }

    // ---------------------------------------------------------------- remove

    /// <summary>Takes out everything we installed, puts the game's files back and re-enables what we disabled.</summary>
    public void Remove()
    {
        if (Game.IsRunning()) throw new UserError("Valheim is running; quit it first");
        var state = LoadState();
        if (state.Files.Count == 0 && state.Disabled.Count == 0 && !Directory.Exists(Meta))
            throw new UserError($"nothing was installed by valheim-modsync in {game}");
        using (Lock())
        {
            int restored = 0, deleted = 0, enabled = 0;
            foreach (var rel in state.Files.Keys.ToList())
            {
                var bak = BackupPath(rel);
                if (File.Exists(bak)) { Fs.MoveFile(bak, Local(rel)); restored++; }
                else if (File.Exists(Local(rel))) { File.Delete(Local(rel)); deleted++; Fs.PruneEmptyDirs(game, Local(rel)); }
            }
            foreach (var rel in state.Disabled)
            {
                var from = DisabledPath(rel);
                if (File.Exists(from) && !File.Exists(Local(rel))) { Fs.MoveFile(from, Local(rel)); enabled++; }
            }
            Out.Info($"Removed {deleted} files, put back {restored} game files, re-enabled {enabled} files.");
        }
        Directory.Delete(Meta, recursive: true);
        Out.Info("Left in place: what the game and its mods wrote themselves (settings in BepInEx/config, logs).");
    }
}
