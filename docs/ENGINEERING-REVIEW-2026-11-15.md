# Workspace and engineering review — 2026-11-15

Scope: the current `demo/crossfade-demo` worktree, including the local Space shortcut and October performance changes. This was a source and runtime review for performance, resource ownership, and maintainability. It is not release certification or a security assessment.

## Storage

The checkout started at approximately 5.38 GiB of logical file data. The cleanup removed **3,894.9 MiB (3.80 GiB)** in its first pass, including 1,428 MiB of marked synthetic fixtures and a mix of reproducible benchmark workloads and build/publish outputs. Git object data was about 11 MiB; Git history was not the cause.

Cleanup preserved the source, tests and their audio corpus, backup data, real-library snapshots, benchmark reports/traces, screenshots, packaged ZIP, and runnable `bin/latest` and `bin/performance-preview`. The cleanup command works only inside the checkout and leaves live AppData, media files, and global caches alone. [Preview and run it again](PERFORMANCE.md#reclaim-workspace-storage).

After validation, the cleanup also removed the regenerated build intermediates and smoke fixture. The final checkout was **1.59 GiB** (about **3.8 GiB less** than at the start). Hashes verified that the retained executables/library snapshot, release archive, and smoke reports were unchanged by the final cleanup.

The benchmark now uses a fresh scratch subdirectory per process and releases it after the host and SQLite pools close. The new 10k run retained its reports and diagnostics without either a legacy `workload` folder or a new scratch directory. Reusing a report destination no longer triggers deletion of its pre-existing `workload` directory.

## Source review

| Area | Verified improvement or existing protection | Next work and acceptance evidence |
| --- | --- | --- |
| WPF shell, navigation, track rows | Track layout now resolves once per view/settings version. Changes visit only realized containers instead of probing every materialized item, and the obsolete duplicate library grouping path was removed. The UI benchmark observed 16 rendered rows in the 10k fixture. | **PERF-007:** Capture time inside Songs switches and history restoration (layout, bindings, row templates, and first render). Meet the existing <100 ms median gate without breaking selection, keyboard, or restored viewport state. |
| Artwork, animation and diagnostics | Visible/deferred artwork is scheduled separately, bitmap decoding is off the dispatcher, sources are released on hide, and the LRU has a byte limit. The October real-library run checked all 342 albums and 1,364 expected cover instances without omissions. | **PERF-008:** Move source-identity I/O into bounded artwork work and measure duplicate file probes and allocation churn before changing invalidation. Validate cold scroll and the 24-checkpoint artwork completeness gate on the same builds. |
| Search, grouping, scanning, SQLite, playlists | Scans already use bounded incoming/write channels and batched writes; SQLite recovery/integrity protections remain in place. | **PERF-009:** `RefreshLibraryAsync` loads all tracks for structured search, and playlist terms fetch membership for every playlist. `ApplyLibraryChangesAsync` does a separate path lookup per change and may rebuild the full folder tree. Batch lookups, compile eligible filter clauses to parameterized queries, and verify document-equivalent query results and large-library allocation traces before changing these paths. |
| Playback, queue, audio formats and output | Shuffle history, session order and undo restore now use hash lookups instead of repeated linear searches. Queue entries are reallocated only when their playing flag changes. Trailing-only analysis no longer opens the incoming decoder. Crossfade duration is limited to the available incoming frames and rejects invalid plans. Generated fixed/dynamic WASAPI output checks were exercised with the Release suite. | **DSP-009:** `TrySetPlannedCrossfade` and `RestoreFullEnding` call a decoder seek while holding the same lock as `Read`; failed seeks can leave the queued reader at an untracked offset. Prepare a replacement reader off-lock and atomically install it by identity/deadline. Add slow/failing seek and queue replacement scenarios. Physical exclusive/DoP work still requires compatible hardware. |
| Lyrics and local/online providers | LRC now caps expanded lines and timed words in addition to raw file/input limits; duplicate timestamps get their next boundary in one sweep. When the word budget runs out, line timing and plain text are preserved. | **PERF-010:** `UpdateLyricsPosition` still walks all lines and words on playback ticks. Build a timeline index and update only affected line ranges/active words, including backwards seeks and duplicate starts. |
| Settings, Windows controls and lifecycle | Settings writes are serialized and atomic. Shortcut registrations avoid rebuilding on unrelated settings changes. Space uses the local shortcut map ahead of focused buttons and preserves text input. WinRT timeline updates are already throttled. | **ENG-004/005/009:** Review callback ownership across WPF dispatch, audio timers and source changes. `AudioOnStateChanged` still raises all output diagnostics on every tick and media controls receive repeated unchanged state. Separate fast position updates from metadata/state notifications; validate no stale UI on load, pause, seek or device switch. |
| Build, fixtures, tests and packaging | Release solution restore/build/tests run cleanly from deleted intermediates. Scratch and cleanup behavior were exercised locally. Release, format, and hardware tooling are separate from the app runtime. | **CI-006 / DIST-005:** Move final packaging output out of source `bin` while retaining one convenient runnable directory; compare framework-dependent and self-contained package size and clean-machine startup before changing runtime/package settings. |

## Current 10k smoke and milestone handoff

The November run regenerated the same canonical 10k fixture (identical manifest hash), with one cold-labeled and one warm process. The filesystem cache was not flushed. It verified report generation, scratch removal, row and artwork lifetime checks, a 1,000-file scan, and playback during the scan. These are smoke measurements; do not substitute them for the four-process release gates.

| Metric | November smoke | Current limit |
| --- | ---: | ---: |
| Cold-labeled process to interactive | 3,301 ms | <3,000 ms |
| Worst median cached tab (Songs) | 172 ms | <100 ms |
| Gallery scroll p95 / worst | 21.40 / 43.81 ms | ≤16.67 / ≤50 ms |
| Concurrent navigation maximum | 255 ms | <100 ms |
| Synthetic idle CPU | 5.14% | <6% |
| Scan / playback | 1,000 imported, zero interruptions | All imported, zero interruptions |

Raw evidence: `performance-results/review-20261115-10k/`. The [October re-round](performance/PERFORMANCE-REROUND-2026-10-30.md) contains the larger 50k/100k and real-library results. A 50k production memory pass, real cold-start requalification, and native WPF profiling are still outstanding. This review did not change thresholds or start a feature milestone.

Validation: 520 Release tests passed with the opt-in fixed and dynamic WASAPI tests enabled. The published preview independently passed paging (500 → 1,000 records, 16 realized rows), navigation restoration, and the hidden-artwork release smoke. The 10k workload passed six of ten release gates, so it does not qualify this version for release.
