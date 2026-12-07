using System.Text.Json;
using System.Text.Json.Serialization;

namespace ValheimModSync;

/// <summary>What the server says the pack is (GET /manifest.json).</summary>
public sealed class PackManifest
{
    public int Format { get; set; }
    public string Name { get; set; } = "";
    public string? Generated { get; set; }
    /// <summary>Folders the pack owns: files there that aren't in the pack are moved aside.</summary>
    public List<string> Exclusive { get; set; } = [];
    /// <summary>Patterns of files in exclusive folders that stay even though the pack doesn't have them.</summary>
    public List<string> Keep { get; set; } = [];
    public List<PackFile> Files { get; set; } = [];
}

public sealed class PackFile
{
    /// <summary>Relative to the game folder, with forward slashes.</summary>
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    /// <summary>"sync": kept identical to the pack. "seed": written only when missing.</summary>
    public string Mode { get; set; } = "sync";

    [JsonIgnore] public bool IsSeed => Mode == "seed";
}

/// <summary>What this program put in a game folder (GAME/.modsync/state.json).</summary>
public sealed class InstallState
{
    public int Format { get; set; } = 1;
    public string? Server { get; set; }
    public string? Pack { get; set; }
    public string? Updated { get; set; }
    /// <summary>Files we installed, with the SHA-256 of the copy we wrote.</summary>
    public Dictionary<string, string> Files { get; set; } = [];
    /// <summary>Files we moved to .modsync/disabled because the pack doesn't have them.</summary>
    public List<string> Disabled { get; set; } = [];
}

/// <summary>Saved choices (%APPDATA%\valheim-modsync\settings.json, ~/.config/valheim-modsync/settings.json).</summary>
public sealed class Settings
{
    public string? Server { get; set; }

    static string Dir => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "valheim-modsync");
    static string File => System.IO.Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (System.IO.File.Exists(File))
                return JsonSerializer.Deserialize(System.IO.File.ReadAllText(File), Json.Default.Settings) ?? new();
        }
        catch (Exception e) { Out.Warn($"ignoring {File}: {e.Message}"); }
        var s = new Settings();
        // Version 1 saved the server's host name next to the program.
        var old = System.IO.Path.Combine(AppContext.BaseDirectory, "valheim_server.txt");
        if (System.IO.File.Exists(old)) s.Server = System.IO.File.ReadAllText(old).Trim();
        return s;
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        Fs.WriteAllTextAtomic(File, JsonSerializer.Serialize(this, Json.Default.Settings));
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(PackManifest))]
[JsonSerializable(typeof(InstallState))]
[JsonSerializable(typeof(Settings))]
internal partial class Json : JsonSerializerContext;
