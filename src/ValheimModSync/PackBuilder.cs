using System.IO.Compression;
using System.Text.Json;

namespace ValheimModSync;

/// <summary>
/// Builds or extends a pack folder (laid out like the game folder) from the files mods come in:
///   BepInExPack_Valheim zip (Thunderstore)    -> winhttp.dll, doorstop_config.ini, .doorstop_version, BepInEx/
///   zips with BepInEx/ or Valheim_Data/ inside -> copied as they are (Valheim_Data becomes valheim_Data)
///   other Thunderstore packages (manifest.json) -> plugins/ and loose DLLs into BepInEx/plugins/NAME/,
///                                                  config/ into BepInEx/config/, patchers/ into BepInEx/patchers/NAME/
///   a .dll                                     -> BepInEx/plugins/
///   a .cfg                                     -> BepInEx/config/
/// </summary>
public static class PackBuilder
{
    static readonly HashSet<string> ThunderstoreMeta = new(StringComparer.OrdinalIgnoreCase)
        { "manifest.json", "icon.png", "README.md", "CHANGELOG.md", "LICENSE", "LICENSE.md", "LICENSE.txt" };

    static readonly string[] BepInExPackRoot = ["winhttp.dll", "doorstop_config.ini", ".doorstop_version"];

    public static void Build(string outDir, IEnumerable<string> inputs)
    {
        Directory.CreateDirectory(outDir);
        foreach (var input in inputs)
        {
            var name = Path.GetFileName(input);
            var ext = Path.GetExtension(input).ToLowerInvariant();
            int n;
            if (ext == ".zip") n = AddZip(outDir, input);
            else if (ext == ".dll") n = Put(outDir, "BepInEx/plugins/" + name, s => { using var f = File.OpenRead(input); f.CopyTo(s); });
            else if (ext == ".cfg") n = Put(outDir, "BepInEx/config/" + name, s => { using var f = File.OpenRead(input); f.CopyTo(s); });
            else throw new UserError($"don't know what to do with {input} (want .zip, .dll or .cfg)");
            Out.Info($"{name}: {n} files");
        }
        var rules = Path.Combine(outDir, ".modsync.json");
        if (!File.Exists(rules))
        {
            File.WriteAllText(rules, """
                {
                  "name": "Valheim mod pack",
                  "exclusive": ["BepInEx/plugins", "BepInEx/patchers"],
                  "seed": [],
                  "keep": [],
                  "ignore": []
                }

                """);
            Out.Info($"wrote {rules}; set the pack's name there");
        }
    }

    static int AddZip(string outDir, string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        // Some zips made on Windows use backslashes.
        var entries = zip.Entries.Where(e => !e.FullName.EndsWith('/') && !e.FullName.EndsWith('\\') && e.Length >= 0)
            .Select(e => (Entry: e, Name: e.FullName.Replace('\\', '/').TrimStart('/'))).ToList();
        bool Has(string prefix) => entries.Any(e => e.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        int n = 0;

        if (Has("BepInExPack_Valheim/"))
        {
            foreach (var (e, name) in entries)
            {
                if (!name.StartsWith("BepInExPack_Valheim/", StringComparison.OrdinalIgnoreCase)) continue;
                var rel = name["BepInExPack_Valheim/".Length..];
                if (rel.StartsWith("BepInEx/", StringComparison.OrdinalIgnoreCase) ||
                    BepInExPackRoot.Contains(rel, StringComparer.OrdinalIgnoreCase))
                    n += Put(outDir, rel, s => { using var z = e.Open(); z.CopyTo(s); });
            }
            return n;
        }
        if (Has("BepInEx/") || Has("Valheim_Data/"))
        {
            foreach (var (e, name) in entries)
            {
                string rel;
                if (name.StartsWith("BepInEx/", StringComparison.OrdinalIgnoreCase)) rel = "BepInEx/" + name["BepInEx/".Length..];
                else if (name.StartsWith("Valheim_Data/", StringComparison.OrdinalIgnoreCase)) rel = "valheim_Data/" + name["Valheim_Data/".Length..];
                else continue;
                n += Put(outDir, rel, s => { using var z = e.Open(); z.CopyTo(s); });
            }
            return n;
        }
        var manifest = entries.FirstOrDefault(e => e.Name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase));
        if (manifest.Entry == null)
            throw new UserError($"{zipPath}: not a Thunderstore package and no BepInEx/ folder inside; unpack it into the pack by hand");
        var pkg = Path.GetFileNameWithoutExtension(zipPath);
        using (var s = manifest.Entry.Open())
        {
            using var doc = JsonDocument.Parse(s);
            if (doc.RootElement.TryGetProperty("name", out var nm) && nm.GetString() is { Length: > 0 } v) pkg = v;
        }
        foreach (var (e, name) in entries)
        {
            string? rel = null;
            var top = name.Split('/')[0];
            var rest = name.Contains('/') ? name[(top.Length + 1)..] : name;
            if (top.Equals("plugins", StringComparison.OrdinalIgnoreCase)) rel = $"BepInEx/plugins/{pkg}/{rest}";
            else if (top.Equals("patchers", StringComparison.OrdinalIgnoreCase)) rel = $"BepInEx/patchers/{pkg}/{rest}";
            else if (top.Equals("config", StringComparison.OrdinalIgnoreCase)) rel = $"BepInEx/config/{rest}";
            else if (!name.Contains('/') && !ThunderstoreMeta.Contains(name)) rel = $"BepInEx/plugins/{pkg}/{name}";
            if (rel != null) n += Put(outDir, rel, s => { using var z = e.Open(); z.CopyTo(s); });
        }
        return n;
    }

    static int Put(string outDir, string rel, Action<Stream> write)
    {
        var dst = Fs.Local(outDir, Fs.CheckRelative(rel));
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        using (var s = File.Create(dst)) write(s);
        return 1;
    }
}
