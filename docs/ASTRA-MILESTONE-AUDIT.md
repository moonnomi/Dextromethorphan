# Redesign baseline: documentary and milestone audit

**17 December 2026 · Author worktree `main@4cc50e4`, including 114 tracked/untracked status entries.** This review describes the starting tree, **not** the redesigned branch's measured results. It uses the working tree deliberately: reviewing only the commit loses the existing Queue and Now Playing implementation.

## What changes the design decision

1. **Keep the record shelf; fix its labels and hierarchy.** The artist, album and genre galleries are fast local indexes; folders are actual sources and playlists are persisted separately from the transient queue. The existing shell already has browse history, temporary collection details, drag-to-queue, full-text search and live transport. An attractive new homepage that hides those jobs would be a regression. `docs/UI.md:9–29`, `docs/LIBRARY.md:5–13`, `docs/SETTINGS.md:102–108`. The original artwork placeholder uses a fixed translucent white even in light mode, and gallery labels ellipsize without an explicit full-title tooltip (`MainWindow.xaml:37–63` in the author checkout). Preserve the title's existing automation name, add full-title/artist access, retain touch and keyboard access to Play, and use a theme-aware no-art placeholder.
2. **The current scroll problem is a hitch, not a uniformly slow gallery.** After the Dec 12 work, album-scroll median p95 was 7.904 ms (10k) and 7.954 ms (50k); worst frames were **220.314 ms** and **212.945 ms**, both well outside the 50 ms gate. All 16 source runs (4 processes × 2 sizes × before/after) recorded exactly two >50 ms frames per 180. That pattern merits tracing the offset and frame sequence; it is neither proof of an album-art bug nor benchmark noise one may discard. The benchmark times rendered frames before running its separate container/traversal checks (`MainWindow.xaml.cs:2412–2448`). Keep virtualization, visible-artwork priority, thumbnail reuse and fixed image sizes; avoid shadows/blur/timers on every card.
3. **Don't reimplement the December prompt.** `docs/REVIEW-2026-12-12.md` and `docs/NEXT-AGENT-PROMPT.md` describe the pre-change state. The working copy already has `QueueInspectorView` and `NowPlayingView` in the shell (XAML lines 276/281); keyed queue reconciliation and demand-based artwork (`QueuePresentationController.cs:142,230,812`); actual spectrum demand (`SpectrumRenderingPolicy.cs:17`, `SpectrumDemandAndLifecycleTests.cs:68`); lyric provenance and explicit source choices (`LyricProvenanceAndMemoryTests.cs:27,89,123,176`); adaptable Now Playing and chapter feedback (`UiPolishAndLayoutTests.cs:180,208,293`); and disabled-by-default, separately decoded PCM waveform (`WaveformPeakService.cs:32`). Their presence is source evidence, not fresh proof of performance or hardware quality. Do not replace them with a second control or a new playback session.
4. **“Ultrawide.png” was not an ultrawide test.** Dec 12's 14 layout cases at 125% include populated Songs, Now Playing and an Albums case. 12 reached the requested physical size; the nominal 1920×1080 and 3440×1440 cases both realized **1553.6×881.6 DIPs** on the available display. Snap hit-testing, native maximize, and taskbar-safe fullscreen passed in that historical run. No evidence here of 100/150/200% actual displays, cross-monitor moves or a human Narrator pass. Preserve mounted lyrics, focus, queue choice and scroll when crossing 959/960 and 1219/1220 DIPs. Use requested *and* realized widths in later evidence.
5. **Read the version labels on the evidence.** November's 10/10 reference qualification is real, but not the last result. `docs/ROADMAP.md:446` and archived summaries show Dec 12's 8/10 (10k) and 7/10 (50k); 50k working set **318,713,856 bytes (303.95 MiB)** vs **314,572,800 bytes (300 MiB)**. 10k cold start 2,125.789 ms; the concurrent 1,000-file scan passed with no playback interruption for both sizes. July's completed M1 and stored regression references do not override the absolute release gates. No new benchmark was run for this document.

## Roadmap ledger

Checkbox counts are mechanical (not independent verification). Source: `docs/ROADMAP.md` in the author working tree. Consumer release gates are separate; **none of the ten are checked**.

| Milestone | Checked | How to interpret it now |
|---|---:|---|
| 1. Responsiveness | 53/53 | Historical delivery; current performance gate fails. Carry forward parallel absolute gates **and** regression comparison. |
| 2. Reliability and recovery | 22/22 | Preserve offline media indices, identity on rename/relink, safe mode, transactional state and backups. A mock UI is not a recovery qualification. |
| 3. Audio | 27/30 | Software/onboard evidence exists. Physical DoP and eight observed playing hours remain open; ASIO/native DSD is a deferred decision, not a committed feature. |
| 4. Library and metadata | 37/37 | Preserve typed search, local/filter state, source management, manual and smart playlists, file import/export, and undo. Do not change media files on browse. |
| 5. Playback and lyrics | 21/23 | The old M5 report calls waveform deferred; the later working tree delivers it. Compact mini-player and extended spectrum callback qualification remain open. Fullscreen already exists. |
| 6. Settings | 10/10 | Preserve per-view density, ordered/visible columns, sort and cover size; live previews must not silently apply staged changes. |
| 7. UX/accessibility | 11/21 | Still open: reusable shell/Settings extraction; populated-window and mixed-DPI qualification; keyboard coverage; UIA/focus; Narrator; contrast/state redundancy; physical input matrix; localization/RTL; dependency-gated detachable UI. |
| 8. Windows integration | 0/9 | Not zero implementation: shortcuts, HWND-based SMTC, forwarding and throttled timeline exist. The SMTC updater only sets title, artist and album (`SystemMediaTransportService.cs:297–299`); artwork/track number are genuinely missing there. |
| 9. Engineering | 0/36 | Not 36 greenfield tasks. There is a CI workflow and x64/ARM64 publish check, playback and task coordinators, STA tests, random queue tests, and many storage/decoder tests. Reconcile covered subcriteria before marking complete; don't infer a hosted run, physical ARM64 result, or complete flow from files alone. |
| 10. Packaging | 0/10 | Build scripts and archive/installer support exist; signed, clean-machine upgrade/uninstall and reproducibility remain separate release claims. |
| 11. Opt-in online services | 1/6 | Local-first; manual LRCLIB remains the opt-in exception. A redesign must not introduce remote cover fetching, recommendation calls or telemetry. |
| 12. Stretch | 0/6 | Extensions, remote sync and modular dashboards are explicitly later, not prerequisites for the new shell. |

## Acceptance checklist for this branch

- **Navigation:** show a fully populated, missing-art and empty gallery; open and close an album, go Back/Forward, search via keyboard, switch a persisted playlist, open a folder and return to the same scroll and selection. Test long Latin/CJK/RTL text and exposed full track/artist/album names. Do not replace six existing navigation paths with six decorative labels.
- **Playback:** keep one transport and one session; play/pause, seek on release, drag volume, queue a duplicate track twice, reorder/undo, distinguish playing vs next vs selected vs failed while focus stays visible. Exercise open/closed/left/right inspector, lyrics click-to-seek and keyboard access to inspector selection. Also test no current track.
- **Access and motion:** keyboard-only at actual 800×600, pointer-free context actions, visible non-color-only playback state and focus, Dark/Light/AMOLED/system High Contrast, Windows/app reduced motion, automation names and Narrator traversal separately. Equalizer or animated delights must not wake extra per-row timers or hidden FFT sampling.
- **Measurement:** generated isolated fixtures, original app data untouched; same four-process benchmark protocol (both sizes), current percentages/bytes and explicit skips. Watch idle CPU (limit 6%), 10k cold start (<3s), worst cached-tab median (<100ms), scroll p95 (≤16.67ms), max (≤50ms), >50ms count (0), concurrent scan+playback+navigation and 50k settled working set (<300MiB). Use exact comparisons in `scripts/Test-PerformanceGates.ps1` for machine verdicts. Do not count screen captures as benchmarks or a local unit test as an accessibility sign-off.
- **Release scope:** keep the consumer-release boxes open when only a UI slice is proven. Backup/restore, eight-hour soak, physical USB DAC, hardware media keys, real mixed-DPI and install/uninstall each have separate gates.

## Documentation corrections at integration time

- Add dated Dec 12/current-run summaries beside the current November pointer in `docs/PERFORMANCE.md:3` and the M1 introduction in `docs/ROADMAP.md:33`. Retain the dated green reports; don't rewrite them. Label the December implementation prompt historical and point readers to the current implementation/evidence.
- Align `docs/UI.md:3,11,19` and README screenshots with whichever shell ships. Gallery text already exists in the old source: “cover-only” means no track table, not “hide all text”. Document the actual route to Now Playing, back behavior, queue placement, Keyboard Play affordance and compact windows.
- `docs/APP-DATA.md:11–18` omits the lyric cache, waveform cache and scan checkpoint although `AppPaths.cs:25,29–30` creates them. Keep diagnostics language precise: a local opt-in debug report may include local paths; the support bundle excludes the database/audio but has an explicit review-before-sharing caveat. No upload or personal-data sample is needed.
- M8/M9 are inventories of unfinished **requirements**, not evidence that existing code is absent. Fresh source checks and independently reproduced tests should drive specific checkmarks.

## Review scope and inventory

74 repository text documents (320,494 bytes as scanned; 73 Markdown, one third-party license), including non-ignored untracked files, plus current gate/policy and baseline JSON, the generated December performance measurements and windowing **metadata**. 156 repository-relative Markdown link targets/file paths resolve on the author checkout (file presence, not external or heading-anchor validation). Full document contents were read programmatically for inventory, headings, obligations and references; evidence-bearing sections and representative current code/tests were compared directly. This is a source/document audit, not a claim that all software lines were manually inspected or that the UI was run. No private media/fixture DB, hardware playback, production app or network publishing was used for the audit.


### Root, product and milestone documents

- `docs/APP-DATA.md`: Data root, uninstall and retention. Add the caches/checkpoint named above.
- `docs/ARCHITECTURE.md`: Core vs Infrastructure vs WPF; preserve thread ownership, offline media, cancellable work and cache boundaries.
- `docs/AUDIO.md`: Separate byte-preserving Direct and processing/DSP modes. UI must not restart, modify the endpoint scalar or promise native DSD.
- `docs/CI.md`: Windows CI, conditional hardware/external fixture tests and x64/ARM64 publishing. Cross-publishing is not native ARM64 execution.
- `docs/DEBUG-ACTIONS.md`: Opt-in context actions must stay local and discoverable; decoder checks do not edit tags or guarantee whole-file integrity.
- `docs/DIAGNOSTICS.md`: Opt-in local traces and overlay, redacted support bundle; warns about local paths and excludes library media.
- `docs/DYNAMIC-CROSSFADE-DEMO.md`: Existing adaptive cue/overlap and its bounded analysis worker, fallbacks and generated-signal evidence; not a new redesign requirement.
- `docs/ENGINEERING-REVIEW-2026-11-15.md`: November's branch, retained output cleanup and engineering risks; do not apply its older performance figures to today.
- `docs/LIBRARY.md`: Per-source scanning/indexing, folder/track drag distinction, smart rules and playlist import/export, local typed search.
- `docs/LYRICS.md`: User-explicit selection precedes fallback; local discovery, enhanced LRC, word timing, no silent network calls or tag edits.
- `docs/MILESTONE-4-STATUS-2026-08-02.md`: Dated library/metadata/search/playlist verification; durable browsing behavior is part of the UI contract.
- `docs/MILESTONE-5-STATUS-2026-08-09.md`: Dated queue/transport/lyrics/spectrum; historical waveform deferral superseded by current implementation.
- `docs/MILESTONE-6-STATUS-2026-08-24.md`: Complete consumer settings surface; staged changes, recovery, reports and per-view state.
- `docs/MILESTONE-7-STATUS-2026-08-24.md`: Original control, keyboard, contrast, DPI and physical input qualification matrix; manual gates deliberately not signed off.
- `docs/MILESTONE-7-STATUS-2026-09-05.md`: Incremental follow-up at 125% with an empty library; later populated metadata supplements but does not replace the manual matrix.
- `docs/NEXT-AGENT-PROMPT.md`: Historical December work order, acceptance and rejected shortcuts. Reconcile against code, not a fresh assignment.
- `docs/PERFORMANCE.md`: Isolated fixture generation, four fresh processes, profiling, comparison, retention/cleanup. Top reference is dated November.
- `docs/PORTABLE-MODE.md`: Portable data beside binary, explicit test root wins; no copying or modification of music files.
- `docs/RELIABILITY.md`: Transactions, single-instance activation, backup/restore, offline root recovery, non-destructive duplicate analysis.
- `docs/REVIEW-2026-12-12.md`: Dated source risks, 627 passed/4 skipped at review time, no blanket manual/current build qualification.
- `docs/ROADMAP.md`: Twelve milestones and ten release gates; chronology and checked-vs-proven distinction above.
- `docs/SETTINGS.md`: Real controls for theme, accent, density, per-view columns, source policy, shortcuts; preview/apply scopes matter.
- `docs/THIRD-PARTY-NOTICES.md`: Distribution notices for managed dependencies and the native decoder; keep existing license material.
- `docs/UI.md`: Custom chrome, library history, square artwork, group detail, recycling rows, queue and Now Playing/lyrics interactions.
- `docs/WINDOWS-INTEGRATION.md`: HWND-mediated SMTC, throttled timeline and rebindable hooks; system metadata currently title/artist/album.
- `README.md`: User-facing capabilities, gallery screenshots, platforms, build and release status; update imagery only from the verified new build.

### Audio evidence

- `docs/audio/AUDIO-SOAK-QUALIFICATION-2026-07-31.md`: Generated silent sources, private temp data, schema-3 observed-playing-duration conditions; short smoke is not eight hours.
- `docs/audio/CHAPTER-SUPPORT-2026-07-31.md`: Metadata chapter extraction, visible markers/menus and timeline behavior; preserve named seek feedback.
- `docs/audio/CUE-SHEET-SUPPORT-2026-07-31.md`: CUE segment identity and timing, not multiple independent audio files; preserve relative seek/lyrics semantics.
- `docs/audio/DAC-QUALIFICATION-MATRIX.md`: Physical DAC matrix and evidence boundaries, not signed off by simulated framing.
- `docs/audio/DECODER-CORPUS-AND-COVERAGE-2026-07-31.md`: Legal, generated coverage of supported formats and platform-dependent components; decoder evidence is not hardware audio proof.
- `docs/audio/DOP-FRAMING-QUALIFICATION-2026-07-31.md`: Generated bit/framing/marker and seek proof vs physical device DSD indication.
- `docs/audio/DST-DFF-QUALIFICATION-2026-07-31.md`: Native x64 compressed DST path, external fixture and Apache notice; software qualification distinct from physical DoP.
- `docs/audio/GAPLESS-AND-CROSSFADE-QUALIFICATION-2026-07-31.md`: Gapless/equal-power transition continuity at callback boundaries.
- `docs/audio/MILESTONE-3-STATUS-2026-07-31.md`: Software/onboard qualification vs open physical DoP, observed eight-hour soak, and ASIO/native-DSD decision.
- `docs/audio/OUTPUT-PROFILES-AND-RECOVERY-2026-07-31.md`: Persist per-device preferences and explicit fallback diagnostics, preserve device-loss/recovery UI.
- `docs/audio/PCM-OUTPUT-QUALIFICATION-2026-07-31.md`: Deterministic conversion plus opt-in endpoint results; not USB DAC or soak coverage.
- `docs/audio/REPLAYGAIN-ANALYSIS-AND-CONTROLS-2026-07-31.md`: Album/track controls, safety, analysis cancellation and playback-aware throttling.
- `docs/audio/TEMPO-PITCH-AND-TIMELINE-QUALIFICATION-2026-07-31.md`: SoundTouch timeline and lyric alignment; do not couple visual time to cached elapsed wall-clock values.

### Performance history and measurement contracts

- `docs/performance/ARTWORK-ACTIVE-VIEW-2026-07-26.md`: Avoid firing artwork for every inactive tab whenever the library refreshes.
- `docs/performance/ARTWORK-CACHE-MANAGEMENT-2026-07-28.md`: User-visible cache measurement/clearing, bounded disk behavior.
- `docs/performance/ARTWORK-DISPATCH-BATCHING-2026-07-28.md`: Coalesce visible updates; no per-card dispatcher flood.
- `docs/performance/ARTWORK-EXTERNAL-COVERS-2026-07-28.md`: Deterministic external-folder cover discovery/precedence; do not invent replacement art.
- `docs/performance/ARTWORK-FORMAT-SAFETY-2026-07-28.md`: Validate image bytes/limits before WPF decode, respect actual format.
- `docs/performance/ARTWORK-INVALIDATION-2026-07-28.md`: Invalidate RAM and disk entries on change; stale art should not reappear after reload.
- `docs/performance/ARTWORK-LOADING-STATES-2026-07-28.md`: Loading/empty/failure and a bounded one-shot reveal for realized artwork; no permanent glow clocks.
- `docs/performance/ARTWORK-PERSISTENT-VARIANTS-2026-07-28.md`: Disk variants layer ahead of full-resolution re-decode; keep sizing stable.
- `docs/performance/ARTWORK-PRIORITY-2026-07-26.md`: Bounded priority-aware thumbnail workload; visible first.
- `docs/performance/ARTWORK-VIRTUALIZATION-2026-07-25.md`: Async/off-thread artwork + virtualized presentation were foundational optimizations.
- `docs/performance/BASELINE-2026-07-25.md`: July before-optimization baseline for deterministic 10k/50k fixtures, not today's gate score.
- `docs/performance/BATCHED-COLLECTION-APPLICATION-2026-07-28.md`: Avoid clear + per-item notification storms or losing anchor/selection.
- `docs/performance/CONCURRENT-WORKLOAD-2026-07-28.md`: Concurrent generated playback, import and navigation exercise; independent of idle-only timings.
- `docs/performance/GALLERY-RENDERING-REGRESSION-2026-07-28.md`: Empty/duplicated/misbound realized cover cards were a real regression. Check bottom, middle, return-to-top and identity, not count alone.
- `docs/performance/GATE-REPORT-2026-07-28.md`: Historical July green qualification with four processes per fixture.
- `docs/performance/HIDDEN-VIEW-RESOURCE-LIFETIME-2026-07-28.md`: Hidden pages retain navigation state, not rendered bitmap surfaces.
- `docs/performance/IDLE-RESOURCE-LIFETIME-2026-07-28.md`: Completed clocks, event lifetimes and idle cleanup; keep animated surfaces bounded.
- `docs/performance/LARGE-LIBRARY-MEMORY-2026-07-28.md`: 50k settled-memory work and historical limits; not the same as startup allocation or peak memory.
- `docs/performance/LIGHTWEIGHT-GROUP-INDEXES-2026-07-28.md`: Stable group indices rather than retained per-card full Track arrays.
- `docs/performance/MILESTONE-1-COMPLETION-2026-07-29.md`: Historical implementation and scale coverage; do not let M1 completion override the current performance gate.
- `docs/performance/NAVIGATION-STATE-RETENTION-2026-07-28.md`: Scroll position, selection and history are per-view; preserve when changing navigation chrome.
- `docs/performance/PAGED-SIDEBAR-PRESENTATION-2026-07-28.md`: A sidebar with thousands of folders must not eagerly materialize them all.
- `docs/performance/PAGED-SONGS-PRESENTATION-2026-07-28.md`: 500-track initial Songs page over ordered data; avoid wrapping in a nonvirtualizing scroll surface.
- `docs/performance/PERF-003-TRACE-2026-07-25.md`: Why tab/UI projection/artwork, not blind SQLite tuning, were the first targets.
- `docs/performance/PERFORMANCE-REROUND-2026-10-30.md`: October's superseding trace/review; older July qualification did not automatically carry forward.
- `docs/performance/PERFORMANCE-UPGRADES-2026-11-20.md`: November navigation/art/memory changes and subsequent 10/10 run; follow chronology to the December raw measures.
- `docs/performance/PLAYLIST-QUERY-BOUNDS-2026-07-28.md`: Avoid startup N+1 queries/materializing every playlist's member tracks.
- `docs/performance/PRESENTATION-COLLECTION-REUSE-2026-07-28.md`: Reuse stable projections on return instead of re-creating full UI collections.
- `docs/performance/REGRESSION-TESTING.md`: Relative thresholds vs historical reference and absolute gate; do not rebase out a failure.
- `docs/performance/RELEASE-GATES.md`: Absolute release criteria for startup, tabs, scroll, idle, concurrent activity and memory; numbers are machine-readable.
- `docs/performance/SCROLL-PIPELINE-2026-07-28.md`: Bounded rendering callbacks/input coalescing and correct release of clocks/handlers after scrolling.

### Decoder, notices and test-fixture guidance

- `native/Dextromethorphan.DstDecoder/licenses/dst-decoder-Apache-2.0.txt`: Complete third-party Apache 2.0 license for the DST decoder.
- `native/Dextromethorphan.DstDecoder/NOTICE.md`: Vendor attribution/repository notice retained in distribution.
- `native/Dextromethorphan.DstDecoder/README.md`: Native decoder wrapper/build layout and attribution.
- `tests/Fixtures/AudioFormats/README.md`: Legal and generated fixture construction; no distribution of personal recordings.

