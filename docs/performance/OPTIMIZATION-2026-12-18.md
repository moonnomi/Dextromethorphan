# December 18, 2026: playback memory pass

## Changes

- The startup scrim and compact brand now fade separately. The whole-window overlay no longer needs group opacity, and the startup mark is decoded at 256 px instead of the source's 888 px. The live optical dock, navigation lens, and normal window and track controls use their existing paths.
- Artwork keeps only the last 512 distinct failed requests (least-recently-used eviction), tied to the source identity. Successful requests do not keep a separate long-lived path index. The existing bitmap cache limit, persistent thumbnails, source-change invalidation, and recent retry/backoff policy are unchanged. A regression covers eviction, renewed use of recent failures, and invalidation.

## Ordinary playback

Windows Release, same machine/display (125% DPI, 1700×1000 device-pixel window), glass and animations enabled, isolated clean profiles, no UI automation attached. The two generated, muted 48 kHz stereo WAVs ran on real shared Windows audio, verified from increasing submitted frames and one gapless change in each run. New processes were interleaved baseline/candidate, approximately one memory sample per second, mean sampled from 10–22 seconds. Private resident size is Windows PrivateWorkingSetSize, not total working set or private committed bytes. Absolute values are sensitive to display, driver, library and OS state.

| Run | Private resident (MiB) | Total working set (MiB) | Private committed (MiB) |
|---|---:|---:|---:|
| Audited baseline 2b09738 #1 | 158.87 | 285.82 | 189.63 |
| Candidate #1 | 144.17 | 265.97 | 187.17 |
| Audited baseline 2b09738 #2 | 145.58 | 267.51 | 185.77 |
| Candidate #2 | 147.16 | 270.54 | 183.47 |
| Baseline mean | 152.23 | 276.67 | 187.70 |
| Candidate mean | 145.67 | 268.26 | 185.32 |

The resident means were lower by 6.56 MiB private and about 8.4 MiB total, but runs overlapped. This is a small directional improvement, not evidence of a reliable ~100 MB everyday footprint. The artwork history change provides a separate bounded-retention guarantee independently of this short fixture. Turning off glass was measured only as a control and is not part of the change. A GC-conserve setting and deferred Now Playing prototype did not show a repeatable win and were discarded. No forced GC, working-set trimming, or loss of visual detail during playback was used to hit a counter.

## Regression and large-library checks

Windows Release suite: 987 passed, zero failed, four audio-hardware/external-corpus skips, using a controlled real Windows temporary directory. The first scratch extraction mangled the Unicode ALAC fixture name; its byte-identical qualified copy fixed both corpus failures. An interim run under virtualized Temp saw one SQLite backup-lock error; it did not recur in the controlled run.

Separate from ordinary playback: on the repository’s 50,000-track synthetic library, one cold workload run and one warm run per build (candidate first, same fixture, 100 scan files), baseline passed 7/10 present gates and candidate 9/10. The baseline settled peak was 406.25 MiB and candidate 412.21 MiB. Both exceed the existing strict 300 MiB limit; this change does not qualify the branch for release. The cold/warm sample pair is diagnostic, not an established large-library performance improvement. Baseline worst scroll frame was 68.20 ms, candidate 47.93 ms; the candidate passed other measured gates, but repeat testing is needed to judge stable latency. The 10k cold-start gate was not run.
