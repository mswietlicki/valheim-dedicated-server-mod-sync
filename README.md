# valheim-dedicated-server-mod-sync

Keeps my friends' Valheim mods the same as our dedicated server's: BepInEx, every plugin and the
settings that go with them. The server publishes a **pack**; `valheim-modsync` makes a game folder
match it, on Windows and on Linux (Valheim on Proton, e.g. in VR with [VHVR](https://github.com/brandonmousseau/vhvr-mod)).

Version 2 is a rewrite. Version 1 read an Apache folder listing and copied whatever it found;
version 2 works from a checksummed manifest and can undo itself.

## For players

Download the client from the server's page (`http://SERVER:9002/`) or from this repo's releases.

**Windows:** run `valheim-modsync.exe`. The first time it asks for the server (e.g. `valheim.example.com`);
after that it remembers it. Run it again whenever the pack changes, or let Steam do it: Valheim >
Properties > General > Launch Options:

```
"C:\path\to\valheim-modsync.exe" launch %command%
```

**Linux** (the Windows build of Valheim on Proton; VR with VHVR works the same way). Steam launch options:

```
/home/me/.local/bin/valheim-modsync launch --server valheim.example.com %command%
```

`launch` syncs, then starts the game. It sets `WINEDLLOVERRIDES=winhttp=n,b`, which Proton needs to
load BepInEx, so the launch options don't need it. The game starts even when the server can't be
reached (with the mods from last time), unless you add `--strict`. Nobody sees the console there,
so the output also goes to `Valheim/.modsync/launch.log`.

Other commands:

```
valheim-modsync status            what's installed, whether the server has changes
valheim-modsync sync --dry-run    what a sync would change
valheim-modsync remove            mods out, the game's own files back
```

`--game FOLDER` picks the game folder; by default it's found through Steam's libraries (or from
Steam's launch command). A native Linux Valheim can't load these mods: force a Proton version in
Valheim's Compatibility settings first.

The server address is saved in `%APPDATA%\valheim-modsync\settings.json` (Linux:
`~/.config/valheim-modsync/settings.json`). Version 1's `valheim_server.txt` next to the program is
read once, if it's there.

## How a sync works

1. Get `manifest.json` from the server: every pack file with its size, SHA-256 and mode.
2. Compare with the game folder. A file that already matches isn't downloaded.
3. Download what's missing into `GAME/.modsync/staging` (4 at a time, 3 tries each) and check
   every checksum. Nothing in the game folder changes until all of it is here.
4. Apply:
   - A game file the pack replaces (VHVR replaces two Unity DLLs) is copied to
     `GAME/.modsync/backup` first. After a game update the newer original is backed up again.
   - Files the pack no longer has are taken out (or their backup put back).
   - In the pack's **exclusive** folders (`BepInEx/plugins`, `BepInEx/patchers` by default), files
     the pack doesn't have, like old plugins or ones installed by hand, are moved to
     `GAME/.modsync/disabled`. That way everyone runs exactly the server's set.
5. `GAME/.modsync/state.json` records what was installed, so `remove` can undo it all.

It refuses to change files while Valheim runs, and two copies can't work on one game folder at once.

## For the server admin

The pack is a folder laid out like the game folder. Whatever is in it is what every client gets:

```
pack/
  .modsync.json                 rules (optional)
  winhttp.dll  doorstop_config.ini  .doorstop_version     BepInEx's loader (BepInExPack_Valheim)
  BepInEx/core/...              BepInEx
  BepInEx/config/*.cfg          plugin settings everyone should have
  BepInEx/plugins/...           plugins
  valheim_Data/...              files some mods put next to the game's (VHVR does)
```

Build it from the zips mods come in (Thunderstore packages, BepInExPack_Valheim, VHVR's release zip,
loose `.dll` and `.cfg` files):

```
valheim-modsync pack pack BepInExPack_Valheim.zip vhvr.zip SomeMod.zip MyPlugin.dll
```

Or just copy files in. Changes go live at once: the server reads the folder on every request.

`.modsync.json`:

```json
{
  "name": "Zascianki",
  "exclusive": ["BepInEx/plugins", "BepInEx/patchers"],
  "seed": ["BepInEx/config/org.bepinex.plugins.valheimvrmod.cfg"],
  "keep": ["BepInEx/plugins/*.log"],
  "ignore": ["*.bak"]
}
```

- `seed`: files written only when the player doesn't have them yet. Use it for settings players
  change themselves.
- `keep`: files in exclusive folders that clients keep anyway.
- `ignore`: pack files that aren't sent.
- Patterns are fnmatch-style; `*` also matches `/`.

Keep per-player settings out of the pack. VHVR's config, for example, holds VR or flat-screen mode,
graphics and controls.

### The server

[`server/modsync-server.py`](server/modsync-server.py) uses only Python's standard library and runs
in a stock `python:3-alpine` container next to the game server. It serves:

- `/`: a page for players, with the client downloads from `--client`.
- `/manifest.json` and `/files/...`: the pack.
- `/health`.

The page can be your own, e.g. in your players' language or with your server's rules. Use
`--page FILE`, or put a `page.html` next to `modsync-server.py`. It's HTML in which `$name`, `$files`,
`$size`, `$plugins`, `$clients` and `$host` are filled in (`$plugins` and `$clients` as `<li>` items).
It's read on every request, so an edit shows without a restart.

Compose service (see [`server/compose.example.yml`](server/compose.example.yml)):

```yaml
  mods:
    image: python:3.13-alpine
    command: ["python", "-u", "/srv/modsync-server.py", "--pack", "/srv/pack", "--client", "/srv/client", "--port", "8080"]
    volumes:
      - ./modsync:/srv:ro          # modsync-server.py, pack/, client/
    ports:
      - "9002:8080/tcp"
    user: "65534:65534"
    read_only: true
    restart: unless-stopped
```

It's plain HTTP. The checksums catch broken downloads, but not a server or network that lies.
Over the internet, put it behind an HTTPS reverse proxy and give players the `https://` URL.

## VR players (VHVR)

[VHVR](https://github.com/brandonmousseau/vhvr-mod) goes in the pack like any plugin. Then every
player has it, and flat-screen players see VR players' real head and hand movement. VHVR sends
that movement in the player's own network data (`vr_data` on the player's ZDO), which the vanilla
dedicated server passes on. So the server itself doesn't have to load VHVR.

VHVR's `flatScreenMode` (in `BepInEx/config/org.bepinex.plugins.valheimvrmod.cfg`) decides whether
it starts VR:
- `auto` (the default) uses VR only if SteamVR is already running.
- `true` never uses VR.
- On Proton, pass `-flatScreenMode=false` after `%command%`, because VHVR can't see the
  host's SteamVR from inside Proton.

### Achievements

VHVR, Jotunn and some other mods mark the game as modded (`Game.isModded`), and Valheim 1.0
doesn't count achievements while it's modded. Valheim's own console command
`yesiuseddevcommandsbutiwantmyachievementsanyway 1` turns that check off. It isn't a cheat command
(`isCheat: false`), so it doesn't mark the character as cheated. The setting is saved in the
character (`bypasscheatchecks`), so each player runs it once per character:
add `-console` after `%command%`, press F5 in game, type the command. The player page shows these steps.

## Building

```
dotnet publish src/ValheimModSync -c Release -r win-x64   -o artifacts/win-x64
dotnet publish src/ValheimModSync -c Release -r linux-x64 -o artifacts/linux-x64
```

Each build is one self-contained file (.NET 10, trimmed): players don't need .NET installed.
