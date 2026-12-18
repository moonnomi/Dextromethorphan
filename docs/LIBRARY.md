# Library and playlists

## Sources

Settings contains a complete source manager. Each local, removable, mounted, or SMB source can be added, removed, enabled, rescanned, and independently watched. Exclusions apply recursively. Source cards show online state, watcher state, track count, the last successful scan, and any source-level failure.

Removing a source deletes only its rows from Dextromethorphan's SQLite index. It never deletes or edits music files. Disabling a source keeps its index records but removes them from browsing and scanning until it is enabled again.

Folders dropped anywhere on the main window become library sources. Supported audio files dropped together are opened as a temporary queue without implicitly adding their parent directories.

## Scan pipeline

The scanner enumerates supported files without following inaccessible folders, loads the existing path/mtime/size index once, and parses only new or changed files. Metadata readers run concurrently while a bounded single-consumer channel commits groups of 250 tracks in SQLite transactions. This avoids opening a connection and committing a transaction for every file while also applying backpressure on fast disks.

Watch-folder events are debounced. A watcher overflow schedules a full scan of that root. Missing files are removed only beneath roots included in the completed scan; foreign library roots are left untouched.

The scan panel reports discovered, processed, added, updated, and failed counts plus the current source and path. Scans can be paused, resumed, or cancelled. The latest 200 per-file failures are retained in the UI for diagnosis; cancelling retains a checkpoint so the next scan can safely resume.

Scheduled scans default to hourly and are conservative: they wait while the machine is on battery or the active connection is metered. Both protections can be explicitly overridden in Settings. No scheduled scan starts while another scan is active.

Embedded artwork is extracted into `%APPDATA%\Dextromethorphan\artwork`. Cache keys include the canonical media path and file modification time, so changed files receive a new version without stale-image collisions. Recently used art is retained up to the configured cache limit and older entries are pruned by last access time. SQLite stores only the resulting cache path.

### Recover a legacy Unicode filename

New scans preserve the exact Windows filename spelling. Older databases normalized Unicode paths, which could leave an old missing entry beside a playable entry when the actual filename uses combining characters. The old entry keeps its rating and playlist links; a rescan does not guess that the two entries represent the same track, since distinct files can normalize to the same spelling.

If you can confirm which file belongs to the old entry, open **Missing files**, right-click that entry, choose **Locate missing file…**, and select the actual audio file. This restores the old track identity and its playlist links without changing the media. If you cannot distinguish the files, leave the entries separate rather than merging the wrong track.

## Browsing tabs

Use **+** or **Ctrl+T** for a fresh Albums tab. Ordinary library clicks navigate the current tab; Ctrl-click or middle-click a rail view or collection to open it separately. A gallery card also has **Open in new tab** on its context menu. Opening a collection this way includes its whole record, independent of a search in the original tab.

Each open tab remembers its own location, back/forward history, search, sort/filter and scroll position during this session. Playback and the queue are shared. Use the title-bar arrows or **Alt+Left/Right** for history; **Ctrl+Tab** / **Ctrl+Shift+Tab** cycle tabs. **Ctrl+1** through **Ctrl+8** jump by position; **Ctrl+9** jumps to the last. The chevron lists every open tab, including ones beyond the edge of the strip. Right-click a tab to duplicate it.

**Ctrl+W**, the tab’s close button or middle-clicking its header closes just that tab. Closing the final one opens a fresh Albums tab and leaves the player running. Tabs are not reopened after quitting.

## Folder browsing

The Folders tab builds a hierarchy from enabled source roots and indexed track paths. Parent nodes aggregate the tracks beneath them, while child nodes preserve the actual directory structure. Selecting any level updates the track pane, and watcher changes rebuild only the affected library projection.

## Search

`tracks_fts` is an FTS5 external-content index synchronized by insert, update, and delete triggers. It indexes title, artist, album, album artist, genre, path, and comment with Unicode tokenization, diacritic folding, and 2/3/4-character prefix indexes. User input is converted into quoted prefix terms instead of being treated as raw FTS syntax.

Prefix a word or quoted phrase with a minus sign to exclude it: `-live` hides live recordings; `-"live cut"` excludes that phrase but keeps “Live session.” Field exclusions work too, such as `artist:muse -title:live`. Use `compilation:true` to include tagged compilations and albums whose album artist is “Various Artists”; `compilation:false` selects the rest. The boolean filters also accept `1`/`0` and `yes`/`no`.

The FTS index is created and rebuilt once when an existing database is first upgraded. Subsequent application starts do not rebuild it.

## Smart playlists

Smart playlists persist a typed, nested rule tree as JSON. Groups can match all (`AND`) or any (`OR`) child conditions and nest up to eight levels. SQL generation uses an enum-to-column allowlist and bound values; rule input cannot inject column names or SQL fragments.

Supported fields include metadata, rating/love, play count, last played, date added, duration, codec, bitrate, sample rate, and path. Numbers use invariant formatting, duration values are seconds, dates use ISO-8601, and relative date rules use a number of days. Sort columns are also allowlisted, and results can be capped at 5,000 tracks.

Manual playlists retain their explicit order and reject direct track edits on smart playlists. Queue state remains separate and temporary.

## Playlist files

- M3U8 export writes UTF-8 `#EXTM3U` and `#EXTINF` records.
- PLS export writes version 2 ordered entries.
- XSPF export writes version 1 track locations as file URIs with title, creator, album, and duration.

Imports resolve relative paths against the playlist file. XSPF parsing prohibits DTD processing and external XML resolution. The high-level file service maps imported locations to the current library, creates an ordered manual playlist, and safely skips unresolved entries.
