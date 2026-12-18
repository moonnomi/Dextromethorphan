# Library grouping and gallery timing — 2026-12-17

## What changed

A full `LibraryGroupingIndex.Reset` now accumulates album, artist, genre and folder memberships in four ordinal-ignore-case maps. The group kind no longer has to be hashed for every track membership. Before sorting an album or folder, it checks adjacent members with the *same* comparer, including the stable slot tie-break. The first inversion falls back to the original full sort. Artist and genre sort rules, watcher slot identity, representative tracks, and the presentation API are unchanged.

This is a full-library refresh optimization (e.g. loading the library or applying a new search result), **not** a measured tab-switch or audio-latency gain. The prior `4cc50e4` already retained hidden track rows, recycled gallery card slots and deferred cover requests. See [the historical tab and gallery qualification](PERFORMANCE-UPGRADES-2026-11-20.md); it is not a before/after benchmark of the new shell.

## Full grouping, before → after (median ms)

| Fixture and input order | Paired process 1 | Paired process 2 |
|---|---:|---:|
| 10,000, SQLite browse order | 20.53 → 18.38 | 21.50 → 17.30 |
| 50,000, SQLite browse order | 131.16 → 112.26 | 120.55 → 109.51 |
| 10,000, shuffled | 28.95 → 26.96 | 28.35 → 26.96 |
| 50,000, shuffled | 192.13 → 188.68 | 189.84 → 188.57 |

The original synthetic `library-10k-seed-20260725` and `library-50k-seed-20260725` SQLite databases were copied to an isolated profile and opened with the production repository. SQL loading and migration were **outside** the timer. All 500/2,500 album and folder groups respectively arrived in their exact display order; none of the artist/genre groups did. Each process used the before and after grouping sources side-by-side in the same Release executable (.NET 10, tiered compilation disabled). Each size/order had four warmups, then 14 alternating paired samples per version; shuffled input used `Random(297).Shuffle`. Each size/order compared all cards, their order, labels, artwork path, representative track identity and every member index against baseline. These are local microbenchmark medians, not release gates.

For regression coverage, run `dotnet test tests/Dextromethorphan.Tests -c Release --filter FullyQualifiedName~LibraryGroupingIndexTests`. The new case covers case variants, different group kinds with the same name, equal track-sort keys, missing tracks, and a watcher update that changes the representative.

## The separate gallery hitch is still open

A diagnostic used the current shell's unchanged `MeasureAlbumScrollPerformanceAsync` on a verified **noninteractive** Windows desktop, fake audio and synthetic SQLite data, 1280×720 DIPs. No playback or scanning was started. This is a Debug diagnostic, not a physical display, hardware or end-to-end qualification.

| Fixture | Production sampling: p95 | Production sampling: maximum | Maximum with an extra continuous render listener |
|---|---:|---:|---:|
| 10k | 6.638 ms | 212.635 ms | 17.205 ms |
| 50k | 7.023 ms | 209.029 ms | 24.091 ms |

One interval per 180 samples exceeded 50 ms in each uninstrumented pass. A separate offset probe (same steps, no continuous listener) saw a 209.97 ms interval in the 10k run and 210.59 ms at 50k. Both advanced to the requested offset; **none of the 180 requests were already at the destination**. The next scroll command took ~0.03 ms in either slow sample, and the observed next render callback arrived 1.05/3.67 ms after that command. Most elapsed time accumulated after the preceding render callback and before the subsequent command. The extra listener changed the measurements, so these data do not distinguish dispatcher work from composition scheduling and are not proof that users never see a hitch. Do not leave a render listener running in production to make the benchmark pass. No change to gallery sampling, targets, or continuous rendering was made.
