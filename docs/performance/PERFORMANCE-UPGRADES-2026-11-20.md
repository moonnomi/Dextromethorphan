# Tab, gallery, and library performance

The first change is the audio checkpoint, `1dddb0c` on `demo/crossfade-demo`. The performance work is separate. Release qualification is still open.

## What changed

- Songs and the last collection detail keep their realized text rows when hidden. Only the visible track view accepts a new presentation or updates the selection.
- History restoration uses the first visible row and its pixel offset when available. Gallery anchor lookup visits realized rows instead of walking the full library. The benchmark checks the restored scroll position and selection separately.
- Artwork identity checks run in the same priority queue as decoding. A decode reuses its already-read source identity. If the source is invalidated during the request, the old result cannot repopulate the memory cache.
- The gallery uses a smaller offscreen buffer. Its row containers retain card slots while WPF recycles rows. The card context menu looks up its current collection when it opens.
- The library batches watcher reads and updates cards by group. Metadata-only edits that leave paths, missing state, and artwork unchanged no longer rebuild the folder tree. Structured queries push supported number and loved filters to SQLite and preserve the remaining document filters. Playlist filters read IDs from matching playlists instead of loading every member's metadata.

## Four-process comparison

Each fixture ran in four separate Release app processes before and after the changes. The runner does not flush the filesystem cache. The first process measures startup with the current OS cache state and runs the generated scan and playback workload.

| Metric | Before | After |
| --- | ---: | ---: |
| 10k cached tab, worst per-view median | 166.45 ms | 70.11 ms |
| 50k cached tab, worst per-view median | 140.60 ms | 85.62 ms |
| 10k album-scroll p95, median | 15.73 ms | 5.27 ms |
| 50k album-scroll p95, median | 14.81 ms | 5.27 ms |
| 10k concurrent navigation, worst sample | 128.72 ms | 81.15 ms |
| 50k maximum settled working set | 369.7 MiB | 338.8 MiB |

The 10k fixture passed all 10 release checks. The 50k fixture passed nine of 10; its settled working set exceeded the 300 MiB budget. Neither suite recorded a scroll interval over 50 ms or an interruption during concurrent playback and scanning. Back restored the gallery and track navigation checks on all eight processes.

The gallery regression test checked 24 checkpoints on both the generated 2,500-album fixture and the isolated 342-album snapshot. It rendered all 475 and 777 expected cover instances respectively. Neither run found a mismatched container or missing cover, and both runs verified all four menu actions against two different collections. The snapshot test used the copied library, not the live database or settings.

An additional 50k run started with no generated thumbnail files. It measured a 5.61 ms p95 scroll interval and a 14.91 ms maximum over 180 samples. The artwork service checked 369 source identities for 595 requests and canceled 225 requests before they started. See `performance-results/perf-upgrade-20261120-cold-artwork-50k/`.

The Release suite passed 533 tests with the two opt-in shared WASAPI transition tests enabled. Raw reports are in `perf-upgrade-before-10k`, `perf-upgrade-before-50k`, `perf-upgrade-20261120-10k`, `perf-upgrade-20261120-50k`, `perf-upgrade-20261120-gallery-50k`, and `perf-upgrade-20261120-gallery-snapshot` under `performance-results/`.

## Remaining qualification

The `trackNavigation` report records the intended and restored scroll offsets and anchor indices for Songs and an artist collection. `allocations` records private bytes, cumulative managed allocations, and the last GC's committed bytes after startup, navigation, and scrolling. These measurements supplement the existing working-set gate. They do not change it.

In a separate two-process experiment, the .NET memory-conservation setting at level 5 reduced the working-set maximum from 340.8 MiB to 330.4 MiB on an intermediate build. The [runtime documentation](https://learn.microsoft.com/en-us/dotnet/core/runtime-config/garbage-collector#conserve-memory) notes that this option can increase collections and pauses. The app still uses the default setting. This intermediate build did not meet the 300 MiB gate.

## Grouping follow-up, 2026-11-21

Library cards now hold the only persistent copy of their track indexes. A watcher batch creates mutable index sets only for the groups it touches. A full refresh reuses names for repeated metadata, shares folder keys, and sorts track indexes directly.

Across four Release processes, the 50k fixture allocated about 122 MiB of managed memory by startup, down from about 155 MiB. Its maximum settled working set fell from 338.8 MiB to 319.8 MiB. The worst cached tab median was 76.53 ms and the worst album scroll frame was 26.55 ms. Playback did not interrupt while the scanner imported 1,000 files.

The 10k fixture passed all 10 release checks, with a 2.33 s startup. The gallery regression used the isolated 342-album snapshot and rendered all 777 expected cover instances across 24 checks. The Release suite passed 534 tests, including both opt-in shared WASAPI tests.

A separate four-process run with an 8 MiB decoded-artwork cache and .NET memory conservation at level 9 reached 313.0 MiB, but recorded three scroll frames over 50 ms. The app keeps the 16 MiB cache, the default .NET settings, and the 300 MiB gate.

Raw reports: `perf-memory-20261121-50k`, `perf-memory-20261121-10k`, `perf-memory-20261121-gallery-snapshot`, and `perf-memory-cache8-gc9-50k` under `performance-results/`.

## Startup and session restore

Windows [working-set page samples](https://learn.microsoft.com/en-us/windows/win32/api/psapi/nf-psapi-queryworkingset) showed more private data in the 50k process than in the 10k process. Both loaded about 84 MiB of executable-image pages by the end of the sampled browse run. The profiles are diagnostic runs and do not score the release gates.

The app now applies the saved theme before creating the main window and uses its dependency injection container directly. Restoring a saved session looks up only queue and history paths; an empty queue skips the lookup entirely. Bulk SQLite reads check the string pool before allocating short metadata strings.

On four 50k runs with the default .NET policy, startup allocated about 78 MiB of managed memory, down from 122 MiB in the grouping follow-up. Maximum settled working set fell to 309.5 MiB. The 50k fixture passed nine of ten gates. The 10k fixture passed all ten and started in 2.18 s. Neither fixture recorded an album scroll frame over 50 ms.

Two more four-process experiments kept the 16 MiB artwork cache and changed only the .NET memory policy. Level 5 reached 312.6 MiB. Level 9 reached 317.1 MiB and recorded an 80.59 ms scroll frame. The app keeps the default policy.

A SQLite index removed the bulk track query's temporary sort, but the 50k run reached a 317.6 MiB settled working set and failed the cached-tab and concurrent navigation gates. On the first warm run, that query took 962 ms with the index versus 599 ms without it. The app keeps the original query plan.

The retained build passed all 536 Release tests, including shared WASAPI playback tests. The isolated 342-album snapshot rendered all 777 expected cover instances, and the separate windowing check passed native maximize and taskbar-safe fullscreen.

Raw reports under `performance-results/`: `perf-resident-10k`, `perf-resident-50k`, `perf-memory-startup-10k`, `perf-memory-startup-50k`, `perf-memory-startup-gc5-50k`, `perf-memory-startup-gc9-50k`, and `perf-memory-indexed-50k`.

## Enhanced lyrics and artwork probes

The lyric timeline groups equal timestamps so translated and romanized lines highlight alongside the primary line. Playback within a group updates its words and leaves the rest of the document alone. A seek looks up the destination by timestamp and updates the lines it crosses. The player skips auto-scrolling while the lyric list is hidden.

The Windows app passed two runs with a generated 20,000-line enhanced-LRC sidecar. Playback advanced, the lyric command sought to a distant line and back, and the active row was in view with the matching partial word highlight. WPF realized eight rows in each run. The seek completion uses the engine's actual position for both the playhead and the lyric timeline. Unit tests also check duplicate timestamps, offset clamping, reduced motion, and backward seeks.

To repeat the Windows check, use a **copy** of a generated 10k library fixture. The check opens a generated silent WAV and saves that track to the copy's playback session. Build the app in Release, set `DEXTROMETHORPHAN_DATA_ROOT` to the copied fixture's absolute path, and pass these arguments to `Dextromethorphan.exe`:

```text
--performance-benchmark <report.json> --benchmark-kind warm --lyrics-capture-directory <output-directory>
```

Check `lyricsVisualRegression.passed` in the report and open `enhanced-lyrics.png` in the output directory. This is a separate playback and rendering check, not a release-gate timing run.

Artwork repair now checks a shared cover once per pass and touches the corresponding media path only when the cover is missing. Two other SQLite experiments did not qualify. Using the [default temporary storage policy](https://www.sqlite.org/pragma.html#pragma_temp_store) reached 302.4 MiB in a two-process run, with a 53.24 ms scroll frame. Sorting IDs first and then loading full rows reached 322.6 MiB in four runs. The app retains the original SQLite policy and query.

The Release suite passed 541 tests. The 10k fixture passed all ten release gates and started in 2.32 s. The final 50k run passed eight gates: its settled working set reached 321.6 MiB, and the cached Genres tab took 109.57 ms at the median. Concurrent scanning did not interrupt playback, and no album scroll frame exceeded 50 ms.

Raw reports under `performance-results/`: `perf-lyrics-artwork-10k`, `perf-lyrics-artwork-50k`, `perf-lyrics-synchronized-50k`, `perf-lyrics-synchronized-a`, `perf-lyrics-synchronized-b`, `perf-memory-file-sort-50k`, and `perf-memory-id-sort-50k`.

## Gallery and memory requalification

The gallery queues artwork after layout and drops requests for cards recycled before their turn. It keeps a quarter-page buffer below the viewport. Tab changes prepare the destination pane before showing it and refresh sizing and density bindings only when those settings change. The top-bar indicator still animates; the cover grid no longer slides on entry. Ordinary tracks no longer carry four unused CUE fields. Virtual CUE tracks keep the same playback bounds and serialized properties.

| 50k fixture, four Release processes | Before | After | Gate |
|---|---:|---:|---:|
| Maximum settled working set | 321.6 MiB | 293.6 MiB | < 300 MiB |
| Slowest cached tab median | 109.57 ms | 83.31 ms | < 100 ms |
| Worst album-scroll frame | 25.43 ms | 21.36 ms | ≤ 50 ms |

The 50k fixture passed all ten gates. Genres fell from 109.57 ms to 68.59 ms. Albums was the slowest cached tab in the final run. The scanner imported all 1,000 files while playback continued without interruption.

The 10k fixture passed all ten gates on the repeat. It reached the interactive window in 1.91 s, and its slowest cached tab median was 76.22 ms. In the first run, one concurrent tab switch reached 101.14 ms against the strict 100 ms limit. The repeat reached 75.73 ms. Both runs imported all 1,000 files without interrupting playback.

The final gallery build rendered all 390 expected cover instances on the generated fixture and all 624 on the isolated 342-album snapshot. Each run checked 24 positions, including rapid jumps and a return to the top. No realized row showed the wrong card. The tests used the copied library, and did not modify the live library or its settings. The Release suite passed 542 tests, including the two shared WASAPI transition tests and a CUE serialization and copy regression test. No physical DAC was used.

Raw reports under `performance-results/`: `perf-view-setting-deltas-50k`, `perf-view-setting-deltas-10k`, `perf-view-setting-deltas-10k-repeat`, `perf-view-setting-deltas-gallery-50k`, and `perf-view-setting-deltas-gallery-snapshot`.
