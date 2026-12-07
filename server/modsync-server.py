#!/usr/bin/env python3
"""valheim-modsync server: hands a Valheim mod pack to valheim-modsync clients.

The pack is a folder laid out like Valheim's game folder (BepInEx/, valheim_Data/, winhttp.dll,
...). Whatever is in it is what every client gets: drop a plugin into pack/BepInEx/plugins/ and
the next sync installs it everywhere. Optional rules live in pack/.modsync.json (see README).

GET /                a page for people: what's in the pack and how to get the client
GET /manifest.json   every file with its size, SHA-256 and mode (sync or seed)
GET /files/<path>    one file of the pack
GET /client/<name>   the client programs, if --client points at a folder of them
GET /health          "ok"

The page can be your own (another language, your server's rules): --page FILE, or a page.html next
to this script. It's HTML in which $name, $files, $size, $plugins, $clients and $host are filled in
($plugins and $clients as <li> items). It's read on every request, so edits show without a restart.

Read-only and standard library only, so it runs in a stock python:3-alpine container.
"""
import argparse
import fnmatch
import hashlib
import html
import json
import os
import posixpath
import string
import sys
import threading
import time
import urllib.parse
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

FORMAT = 1
RULES_FILE = ".modsync.json"
DEFAULT_RULES = {
    "name": "Valheim mod pack",
    # Folders the pack owns on clients: files there that the pack doesn't have are moved aside.
    "exclusive": ["BepInEx/plugins", "BepInEx/patchers"],
    # Files written only when missing on the client (settings players change themselves).
    "seed": [],
    # Files in exclusive folders that clients keep even though the pack doesn't have them.
    "keep": [],
    # Pack files that aren't sent at all.
    "ignore": [],
}


def log(msg):
    print(time.strftime("%Y-%m-%d %H:%M:%S"), msg, flush=True)


class Pack:
    def __init__(self, root):
        self.root = os.path.realpath(root)
        self._hashes = {}  # rel -> (size, mtime_ns, sha256)
        self._lock = threading.Lock()

    def rules(self):
        rules = dict(DEFAULT_RULES)
        path = os.path.join(self.root, RULES_FILE)
        if os.path.isfile(path):
            with open(path, encoding="utf-8") as f:
                data = json.load(f)
            unknown = set(data) - set(DEFAULT_RULES)
            if unknown:
                log(f"warning: unknown keys in {RULES_FILE}: {', '.join(sorted(unknown))}")
            rules.update({k: v for k, v in data.items() if k in DEFAULT_RULES})
        return rules

    def _sha256(self, rel, full, st):
        key = (st.st_size, st.st_mtime_ns)
        with self._lock:
            hit = self._hashes.get(rel)
        if hit and hit[:2] == key:
            return hit[2]
        h = hashlib.sha256()
        with open(full, "rb") as f:
            for chunk in iter(lambda: f.read(1 << 20), b""):
                h.update(chunk)
        sha = h.hexdigest()
        with self._lock:
            self._hashes[rel] = (*key, sha)
        return sha

    def manifest(self):
        rules = self.rules()
        files = []
        for dirpath, dirnames, filenames in os.walk(self.root):
            dirnames[:] = sorted(d for d in dirnames if d not in (".git", ".modsync"))
            for name in sorted(filenames):
                full = os.path.join(dirpath, name)
                rel = os.path.relpath(full, self.root).replace(os.sep, "/")
                if rel == RULES_FILE or any(fnmatch.fnmatchcase(rel, p) for p in rules["ignore"]):
                    continue
                st = os.stat(full)
                files.append({
                    "path": rel,
                    "size": st.st_size,
                    "sha256": self._sha256(rel, full, st),
                    "mode": "seed" if any(fnmatch.fnmatchcase(rel, p) for p in rules["seed"]) else "sync",
                })
        return {
            "format": FORMAT,
            "name": rules["name"],
            "generated": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
            "exclusive": rules["exclusive"],
            "keep": rules["keep"],
            "files": files,
        }

    def resolve(self, rel):
        """The pack file for a URL path, or None. Never anything outside the pack."""
        return safe_join(self.root, rel, hidden=(RULES_FILE,))


def safe_join(root, rel, hidden=()):
    rel = posixpath.normpath("/" + rel).lstrip("/")
    if not rel or rel in hidden or rel.split("/")[0] in (".git", ".modsync"):
        return None
    full = os.path.realpath(os.path.join(root, *rel.split("/")))
    if not full.startswith(root + os.sep) or not os.path.isfile(full):
        return None
    return full


def plugin_names(manifest):
    names = set()
    for f in manifest["files"]:
        parts = f["path"].split("/")
        if len(parts) >= 3 and parts[0] == "BepInEx" and parts[1] == "plugins":
            names.add(parts[2])
    return sorted(names)


class Handler(BaseHTTPRequestHandler):
    server_version = "valheim-modsync"
    pack: Pack = None
    client_dir = None
    page_file = None

    def log_message(self, fmt, *args):
        log(f"{self.address_string()} {fmt % args}")

    def do_HEAD(self):
        self.do_GET(body=False)

    def do_GET(self, body=True):
        path = urllib.parse.unquote(urllib.parse.urlsplit(self.path).path)
        try:
            if path in ("/", "/index.html"):
                self.send_bytes(self.index_page().encode(), "text/html; charset=utf-8", body)
            elif path == "/manifest.json":
                data = json.dumps(self.pack.manifest(), indent=1).encode()
                self.send_bytes(data, "application/json", body, cache="no-store")
            elif path == "/health":
                self.send_bytes(b"ok\n", "text/plain", body)
            elif path.startswith("/files/"):
                self.send_file(self.pack.resolve(path[len("/files/"):]), body)
            elif path.startswith("/client/") and self.client_dir:
                self.send_file(safe_join(self.client_dir, path[len("/client/"):]), body, attachment=True)
            else:
                self.send_error(HTTPStatus.NOT_FOUND)
        except (BrokenPipeError, ConnectionResetError):
            pass
        except Exception as e:  # keep serving; tell the client and the log
            log(f"error serving {path}: {e!r}")
            try:
                self.send_error(HTTPStatus.INTERNAL_SERVER_ERROR, str(e))
            except Exception:
                pass

    def send_bytes(self, data, ctype, body, cache=None):
        self.send_response(HTTPStatus.OK)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(data)))
        if cache:
            self.send_header("Cache-Control", cache)
        self.end_headers()
        if body:
            self.wfile.write(data)

    def send_file(self, full, body, attachment=False):
        if not full:
            self.send_error(HTTPStatus.NOT_FOUND)
            return
        size = os.path.getsize(full)
        self.send_response(HTTPStatus.OK)
        self.send_header("Content-Type", "application/octet-stream")
        self.send_header("Content-Length", str(size))
        if attachment:
            self.send_header("Content-Disposition", f'attachment; filename="{os.path.basename(full)}"')
        self.end_headers()
        if body:
            with open(full, "rb") as f:
                while chunk := f.read(1 << 16):
                    self.wfile.write(chunk)

    def index_page(self):
        m = self.pack.manifest()
        size = sum(f["size"] for f in m["files"]) / 1e6
        host = self.headers.get("Host", "this-server:9002")
        esc = html.escape
        plugins = "".join(f"<li>{esc(p)}</li>" for p in plugin_names(m)) or "<li>(none)</li>"
        clients = ""
        if self.client_dir and os.path.isdir(self.client_dir):
            names = sorted(n for n in os.listdir(self.client_dir) if os.path.isfile(os.path.join(self.client_dir, n)))
            clients = "".join(f'<li><a href="/client/{urllib.parse.quote(n)}">{esc(n)}</a></li>' for n in names)
        if self.page_file:
            try:
                with open(self.page_file, encoding="utf-8") as f:
                    page = f.read()
                return string.Template(page).safe_substitute(
                    name=esc(m["name"]), files=len(m["files"]), size=f"{size:.1f}",
                    plugins=plugins, clients=clients, host=esc(host))
            except OSError as e:  # fall back to the built-in page
                log(f"warning: page {self.page_file}: {e}")
        return f"""<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8"><title>{esc(m['name'])}</title>
<style>body{{font:16px/1.5 system-ui,sans-serif;max-width:46rem;margin:2rem auto;padding:0 1rem}}
code{{background:#8882;padding:0 .3em;border-radius:3px}}</style></head><body>
<h1>{esc(m['name'])}</h1>
<p>{len(m['files'])} files, {size:.1f} MB. Plugins:</p><ul>{plugins}</ul>
<h2>Get the mods</h2>
<ol><li>Download the client{': ' if clients else ''}</li>{f'<ul>{clients}</ul>' if clients else ''}
<li>Windows: run <code>valheim-modsync.exe</code> and enter <code>{esc(host)}</code> when it asks for the server.
Run it again whenever the pack changes, or put it in Valheim's Steam launch options:
<code>"C:\\path\\to\\valheim-modsync.exe" launch --server {esc(host)} %command%</code></li>
<li>Linux (Valheim on Proton): Steam launch options
<code>/path/to/valheim-modsync launch --server {esc(host)} %command%</code></li></ol>
<h2>Achievements</h2>
<p>Some mods (VHVR, Jotunn and others) mark the game as modded, and Valheim 1.0 doesn't count
achievements while it's modded. Valheim's own console command turns that check off. It isn't a
cheat command and doesn't mark the character as cheated. Each player does this once per character:</p>
<ol><li>Add <code>-console</code> to the end of the launch options:
<code>... launch --server {esc(host)} %command% -console</code></li>
<li>Play with the character and press <b>F5</b>.</li>
<li>Type <code>yesiuseddevcommandsbutiwantmyachievementsanyway 1</code> and press Enter.</li>
<li>You can take <code>-console</code> out again: the setting is saved in the character.
<code>... 0</code> turns it off.</li></ol>
<p>Machine-readable: <a href="/manifest.json">manifest.json</a></p>
</body></html>
"""


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--pack", required=True, help="the pack folder (laid out like the game folder)")
    ap.add_argument("--client", help="a folder of client programs to offer for download")
    ap.add_argument("--page", help="your own page for / (default: page.html next to this script, if it's there)")
    ap.add_argument("--host", default="0.0.0.0")
    ap.add_argument("--port", type=int, default=8080)
    args = ap.parse_args()
    if not os.path.isdir(args.pack):
        sys.exit(f"no pack folder at {args.pack}")
    Handler.pack = Pack(args.pack)
    Handler.client_dir = os.path.realpath(args.client) if args.client else None
    page = args.page or os.path.join(os.path.dirname(os.path.realpath(__file__)), "page.html")
    if args.page or os.path.isfile(page):
        Handler.page_file = page
        log(f"page: {page}")
    m = Handler.pack.manifest()  # hash everything once and fail early on a broken rules file
    log(f"pack '{m['name']}': {len(m['files'])} files, plugins: {', '.join(plugin_names(m)) or 'none'}")
    httpd = ThreadingHTTPServer((args.host, args.port), Handler)
    httpd.daemon_threads = True
    log(f"listening on {args.host}:{args.port}")
    httpd.serve_forever()


if __name__ == "__main__":
    main()
