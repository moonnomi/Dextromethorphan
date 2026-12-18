# Performance re-audit: 2026-10-30

Scope: startup, all primary tabs, navigation restoration, gallery rendering/scrolling, memory, idle CPU, scanning, and playback during scanning. Branch: `demo/crossfade-demo`, based on `3f8a2fe` with the changes described below.

## Changes delivered

- Track lists explicitly enable WPF content scrolling with pixel virtualization. The benchmark now counts realized row containers; the final 10k and real-library runs realize 16 rows after materializing the second page.
- Hidden track views detach their item sources, avoiding duplicate row presentations reacting to the shared browse collection.
- Cached track views avoid sorting/filtering a second time before discovering the existing presentation cache entry. Sort/filter changes already invalidate this cache.
- Plain and unmatched search text uses `TextBlock.Text` directly; highlighted runs are created only for actual matches.
- Lyrics find adjacent timestamps without allocating, sorting, and deduplicating a new timestamp array every playback tick. Neighbor flags change once per update instead of being reset and immediately restored.
- Crossfade curves are evaluated once per frame and shared across channels. Squared signal energy uses multiplication. FFT window coefficients are calculated once rather than on every spectrum refresh.
- The Songs pagination assertion now accepts the actual remaining number of tracks for libraries between 501 and 999 tracks.
- `scripts/snapshot-performance-library.py` provides a read-only SQLite backup into a new isolated data root. Automatic scan sources are cleared only in that copy.

## Comparable 10k measurements

Same fixture/hash and machine. Before has one cold-labeled and one warm process; final has one cold-labeled and two warm processes. Windows filesystem caches are not flushed, and these small samples are directional measurements rather than statistical guarantees.

| Metric | Before | Final |
| --- | ---: | ---: |
| Cold-labeled interactive startup | 3,456 ms | 2,643 ms |
| Warm interactive startup | 3,335 ms | 2,868 ms median |
| Cached Songs median | 344 ms | 193 ms |
| Concurrent scan/navigation maximum | 358 ms | 177 ms |
| Settled phase working set maximum | 308.7 MiB | 301.0 MiB |
| Scroll p95 | 16.57 ms | 23.01 ms |
| Scroll worst frame | 36.53 ms | 53.51 ms |
| Idle CPU | 5.57% | 5.54% |

The scroll measurements worsened in this sample; do not describe this as an across-the-board win. The current 10k gate report passes startup, navigation-state restoration, hidden artwork release, pagination, and idle CPU, but fails cached tabs, concurrent navigation latency, and the three scroll checks. Thresholds have not changed.

Raw local outputs:

- `performance-results/reround-20261030-before-10k/`
- `performance-results/reround-20261030-after-10k/` (intermediate experiment)
- `performance-results/reround-20261030-final-10k/`
- `performance-results/reround-20261030-after-50k/`
- `performance-results/reround-20261030-final-100k/`

The 50k run recorded a 159 ms worst-view cached median, 16.23 ms scroll p95, and 367.5 MiB maximum working set. The 100k run recorded 301 ms, 32.49 ms, and 435.2 MiB respectively. They still need optimization. Startup timing at 100k varied considerably between processes (2.48 s cold-labeled versus 7.71 s warm); more runs and phase traces are needed before drawing a startup conclusion at that scale.

## Real-library safety and artwork verification

The app ran against a SQLite backup and copied artwork, with `DEXTROMETHORPHAN_DATA_ROOT` selecting the isolated directory. The source database was opened read-only for backup. Music files were not edited and normal app settings were not used as a writable benchmark root.

The current library contains 678 tracks and 342 albums. Gallery verification traversed 24 checkpoints, checked 1,368 realized cards, and rendered all 1,364 expected artwork instances. There were zero mapping failures or missing images. Navigation identity, selection, page count, and scroll restoration passed. Four screenshots are under `artifacts/screenshots/perf-20261030/`; the middle screenshot was visually inspected.

Real-library idle CPU was 0.094%. The synthetic Dark-theme fixture remains around 5.5%, dominated by the native composition thread with no active UI animations. This matches the earlier [idle-resource investigation](IDLE-RESOURCE-LIFETIME-2026-07-28.md); it must be profiled separately from viewmodel/dispatcher work. Do not generalize one theme's idle result to every configuration.

## Verification and preview

- Release suite: 518 tests passed.
- Opt-in real WASAPI fixed/dynamic crossfade smoke: 2 tests passed.
- Release preview: `src/Dextromethorphan.App/bin/performance-preview/Dextromethorphan.exe`.
- Existing stable/demo binaries are separate from this preview.

## Remaining performance priorities before features

1. Capture native/managed CPU stacks during Songs and gallery switches; distinguish WPF layout/template realization from bitmap preparation and driver work.
2. Reduce first-frame Songs layout below the existing 100 ms worst-view median gate. Keep rendered-row count bounded and preserve multi-selection, keyboard interaction, and navigation restoration.
3. Repeat identical full-gallery workloads across 10k/50k/100k and eliminate the observed >50 ms frame. Any artwork scheduling changes must retain the 24-checkpoint completeness test.
4. Reduce 50k working set below 300 MiB using allocation/retention evidence, particularly card metadata, folder projections, and duplicate image variants.
5. Profile the synthetic Dark-theme composition thread against the low-idle current user theme, including display-refresh and driver context.
6. Re-run the standard four-process release gates after these changes. The older July qualification does not qualify the current branch.
