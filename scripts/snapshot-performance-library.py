"""Create a read-only-source SQLite snapshot for isolated UI benchmarking."""
import argparse
import hashlib
import json
import shutil
import sqlite3
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("source", type=Path)
parser.add_argument("destination", type=Path)
args = parser.parse_args()
source = args.source.resolve()
destination = args.destination.resolve()
if destination == source or source in destination.parents:
    raise SystemExit("Snapshot destination must be outside the live app-data directory")
if destination.exists():
    raise SystemExit("Choose a new, empty snapshot destination")
destination.mkdir(parents=True)
with sqlite3.connect((source / "library-v2.db").as_uri() + "?mode=ro", uri=True) as original:
    with sqlite3.connect(destination / "library-v2.db") as copied:
        original.backup(copied)
        tables = {row[0] for row in copied.execute("SELECT name FROM sqlite_master WHERE type='table'")}
        track_table = next(name for name in tables if name.lower() == "tracks")
        count = copied.execute(f'SELECT COUNT(*) FROM "{track_table}"').fetchone()[0]
settings = json.loads((source / "settings.json").read_text(encoding="utf-8-sig"))
# Keep normal view/audio preferences, but disable every automatic write-to-media path.
settings["LibrarySources"] = []
settings["LibraryFolders"] = []
settings["ResumeOnStartup"] = False
settings["ResumeOnStart"] = False
(destination / "settings.json").write_text(json.dumps(settings, indent=2), encoding="utf-8")
if (source / "artwork").exists():
    shutil.copytree(source / "artwork", destination / "artwork")
manifest = {
    "FixtureKind": "isolated-user-library",
    "TrackCount": count,
    "AlbumCount": 0,
    "ArtworkCount": sum(1 for path in (destination / "artwork").rglob("*") if path.is_file()),
    "ContentSha256": hashlib.sha256((destination / "library-v2.db").read_bytes()).hexdigest(),
}
(destination / "fixture.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
print(json.dumps({"destination": str(destination), "tracks": count, "artwork": manifest["ArtworkCount"]}))
