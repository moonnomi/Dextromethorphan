# Dextromethorphan implementation brief

You are the implementation agent for Dextromethorphan, an offline-first Windows 10/11 music player built with .NET 10, WPF, SQLite and WASAPI. Implement the following improvements in the existing checkout. Deliver working changes, tests and evidence. Start with the queue and spectrum. Make the player feel noticeably better while someone browses a large library, manages a long queue and listens in a small window.

## Establish the baseline

Read the repository instructions, README, docs/ROADMAP.md, milestone reports (especially both Milestone 7 reports), docs/ARCHITECTURE.md, docs/UI.md, docs/LYRICS.md, docs/SETTINGS.md, docs/AUDIO.md, docs/CI.md and docs/performance/{RELEASE-GATES.md,PERFORMANCE-UPGRADES-2026-11-20.md}. Check git status and the actual sources before editing. Preserve existing tracked and untracked work. The reviewed tree included local playback lifecycle, dispatcher, background task, audio safety, Windows media and CI work beyond commit 4cc50e4. Check which pieces are present. Some roadmap boxes and older engineering notes lag the code.

Run the Release suite and capture a comparable pre-change baseline. Use disposable copies of generated fixtures with an isolated DEXTROMETHORPHAN_DATA_ROOT for interactive checks. Keep the live library, personal media, settings and original fixtures untouched. Use generated audio for playback. Do not change Windows endpoint volume, introduce telemetry, enable online lookups, or require a new runtime. Preserve portable mode, safe mode, existing settings and keyboard mappings.

Keep each section independently testable and reviewable. Complete sections 1–4 in order. Add the waveform in section 5 once the core changes are verified. Keep the follow-up backlog separate. If an environment limitation blocks a measurement, record it and proceed with independent work. Never turn a missing measurement into a pass.

## 1. Make queue work proportional to the change

Trace Core/Playback/PlaybackQueue.cs (PlaybackOrder, TimelineOrder, Capture), App/ViewModels/MainViewModel.cs (QueueOnChanged, StartQueueArtworkResolution), PresentationModels.cs and MainWindow.xaml.cs (QueueCollectionChanged, FollowCurrentQueueEntryAsync). A single change currently builds order snapshots, groups playback indexes, recreates row models and regroups unresolved artwork. The queue view also watches collection changes to follow playback.

- First add a reproducible diagnostic scenario for 100, 1,000 and 10,000 entries. Include duplicate tracks, missing covers and shuffled playback. Time advance, enqueue, move, undo and clear with the panel visible and collapsed. Record dispatcher elapsed p50/p95, allocations, row creations, collection resets, artwork requests and retained memory after repeated edits. Separate Core time from WPF application time. Report sample counts and warm-up.
- Give queue presentation one owner. Reconcile by QueueEntry.Id, including repeated paths. Reuse unchanged rows and notify dependent properties when order, current, next, past, error or reorder eligibility changes. Use a cheap path for ordinary advances and single edits. Allow a measured bulk rebuild for genuinely large reorder operations. Avoid materializing an entire order just to answer a next-item question. Profile undo snapshots before changing history storage.
- Don’t restart resolution for unchanged artwork. Prioritize current, next and realized rows with a bounded look-ahead. When collapsed, retain only demand from active consumers. Use the existing artwork cache, cancellation and UI batching. Reject stale results after replacement, scrolling, invalidation or shutdown. Verify two releases with matching artist/album text and different covers keep their own artwork.
- Preserve selection, scroll anchor, multi-drag insertion, keyboard reorder, follow-current, playback transitions, stop-after, shuffle deck, Previous, repeat, undo/redo, session restore and media-control state. Ensure follow-current still runs when a row changes without a collection reset. Add seeded randomized queue tests and a WPF regression with duplicate paths.
- Acceptance target for an ordinary sequential advance in an unchanged 10k queue: zero collection resets, zero replacement of unaffected rows and no full-queue artwork rescan. Show measured before/after costs. Keep session serialization and audio preparation out of the UI hot path.

## 2. Stop invisible spectrum work

Inspect UI/ResponsiveShellLayout.cs, MainWindow.ApplyResponsiveShellLayout, UI/SpectrumVisualizer.cs, MainViewModel.VisualizerEnabled, WasapiAudioEngine and AudioVisualizationTapWaveProvider. Below 1220 DIPs the shell requests zero spectrum width. IsVisible alone does not imply drawable space. The 33 ms timer and audio tap have different owners.

- Separate saved user preference from live rendering demand. Compute demand from enabled, loaded, drawable size, actual visibility, window state, active playback and supported audio. Respect safe mode and motion settings. Reevaluate on resize, minimize, restore, track/device change, pause, stop, unload and shutdown. Account for any other consumers before disabling capture. Avoid toggling the engine on every size event.
- Stop polling and FFT work when unused. Stop unnecessary sample capture through the existing control path. Clear stale bars and resume cleanly without rewriting preferences or restarting playback. Keep callback code free of new allocations, blocking locks, UI calls and disk I/O. Preserve direct PCM bytes and DoP bypass.
- Add deterministic demand tests and an STA lifecycle check. Count snapshots over a settled interval at 1219 and 1220 DIPs, minimized, paused, disabled and restored. Expect zero hidden snapshots and one capped timer on resume. Compare visible and hidden CPU and callback timing. Keep VIS-003 extended qualification open without sufficient playback evidence.

## 3. Fix lyric provenance and measure library memory

TagLibMetadataReader currently prefers sidecar text over tag lyrics when filling Track.Lyrics. LyricsDocumentService.DiscoverAsync reads sidecars again and can label a stale stored copy as embedded after an edit or deletion. SqliteLibraryRepository bulk reads also materialize lyric strings. The standard generated fixture has lyrics on only one track in 25.

- Write a failing regression with distinct embedded and .lrc text. Scan, edit, reload, remove the sidecar and reopen. The genuine embedded lyrics must remain available and deleted text must never reappear as embedded. Cover sidecar-only, .txt, manual selection, remembered online cache, offline roots, CUE segments and cancellation on rapid skips.
- Keep sources distinguishable. Apply consistent bounded reads before decoding, including scan-time reads. Preserve documented precedence, encoding handling, offsets, alternate sources, duplicate timestamps, translations, word timing and manual-only LRCLIB. Handle ambiguous legacy database values conservatively. Avoid destructive migration, forced rescans on launch and loss of offline content. Explain the repair path.
- Resolve a precedence discrepancy explicitly. docs/LYRICS.md places embedded text before confirmed online results. MainViewModel currently inserts a remembered online result ahead of embedded text. Test both sources together, distinguish an explicit user selection from an automatic fallback, and align the code and documentation without silently discarding a saved choice.
- Generate a separate lyric-heavy synthetic workload and measure startup, managed allocations, settled working set and first lyric display. If material, use a lightweight browse projection with cancellable on-demand detail loading. Protect writes from overwriting unhydrated fields with empty values. Verify search, playlist reads, tag edits, backups, watcher updates, restored playback and the existing 20,000-line seek test. Keep the standard benchmark fixture unchanged.

## 4. Polish the surfaces listeners use most

Preserve the square-cover gallery, clean track rows, persistent transport and quiet dark/light/AMOLED themes. Reuse DesignTokens.xaml, Theme.xaml, SettingsControls.xaml, StatePresenter, existing automation behaviors and MotionPolicy. Extract the queue inspector and Now Playing surface into focused views as you touch them. Maintain bindings, name scopes, drag/drop, focus restoration and test hooks. Avoid a shell-wide rewrite.

- **Queue.** Keep the existing next label and playing state. Replace literal hover, next and error colors around MainWindow.xaml’s queue template with dynamic semantic resources. Distinguish selection, keyboard focus, playing, next and failure concurrently. Add a compact remaining count and duration in the header, computed on queue changes. Define how repeat, shuffle, unknown durations and stop-after affect the summary. Avoid per-tick enumeration. When the current row is offscreen, offer a keyboard-accessible “Jump to playing” action. Avoid pulling the viewport away during manual inspection or dragging.
- **Now Playing.** The artwork host currently asks for 420×420 beside the inspector. Size the square from actual remaining width and height after the dock, transport and text. When two panes no longer fit, switch to a compact artwork/title strip above the selected inspector. Preserve lyric position, inspector selection and keyboard focus across transitions. Keep long Latin, CJK and RTL titles usable and expose full text through automation and tooltips.
- **A small signature detail.** Give the currently playing row a tiny three-bar record-level glyph in an existing icon slot. Use a short settling motion only when state changes, then hold a static mark. Show a distinct paused glyph. Use shared geometry and theme brushes, no extra FFT, per-row timers or layout shifts. Disable motion with reduced motion and provide a system-color static version in High Contrast. Keep the accessible state accurate.
- **Seek feedback.** Extend the existing hover preview and ChapterMarkerBar with the active chapter name and nearby named bookmark when available. Give keyboard users equivalent feedback without constant live announcements. Keep pointer capture, one seek on release and accurate CUE-relative time. Retain a plain timestamp when metadata is absent.

Use populated windowing smoke captures at 800×600, 1366×768, a normal desktop and ultrawide where available. Exercise widths on both sides of 960 and 1220 DIPs, queue left/right/hidden, empty and full queues, missing art, playback errors, fullscreen and long synced lyrics. Verify reachable controls, no overlap, readable focus and no lost scroll position. Record requested and realized sizes separately. Test 100/125/150/200% and mixed-monitor transitions where possible. Run keyboard-only and Narrator checks where available. Do not claim physical coverage from simulated or clamped sizes.

## 5. Optional cached waveform (VIS-002)

Add an opt-in waveform within the existing seek rail, off by default. Keep the normal slider usable immediately and preserve chapter/bookmark markers, pointer preview, keyboard behavior and accessible slider values. Draw a single lightweight geometry with played and unplayed regions. Use the existing ambience color only when contrast permits. No continuous decorative motion.

Use a separate bounded background decoder for supported local PCM sources, with cancellation, concurrency limits and lower priority than playback, scanning and visible artwork. Never seek or share the playback decoder. Cache compact min/max peaks under the existing app-data policy with a versioned key covering file identity, modification, size and CUE bounds. Cap memory and disk, handle corrupt cache entries, support clearing and portable mode. Fall back to the standard rail for offline, unsupported, DoP or expensive network sources. Disable generation when off. Test known impulses, silence, channel extremes, cancellation, stale results, cache invalidation, segment boundaries and rapid track changes. Measure enabled versus disabled and defer shipping the effect if it harms playback or the gates.

## Verification and deliverables

Run from the repository root on Windows. Supply separate disposable fixture paths for each run. If necessary generate them with scripts/New-PerformanceFixture.ps1 as documented. Replace the placeholders below.

```powershell
dotnet test Dextromethorphan.slnx -c Release
./scripts/Measure-PerformanceBaseline.ps1 -Tracks 10000 -Fixture '<10k-copy>'
./scripts/Measure-PerformanceBaseline.ps1 -Tracks 50000 -Fixture '<50k-copy>'
./scripts/Test-PerformanceGates.ps1 -Summary '<10k-report>/summary.json'
./scripts/Test-PerformanceGates.ps1 -Summary '<50k-report>/summary.json'
```

Use the same machine, display refresh, build settings and four-process protocol before and after. Read docs/performance/release-gates.json and the gate script. Preserve cold 10k startup under 3 s, worst cached view median under 100 ms, scroll p95 at most 16.67 ms, no routine frames over 50 ms, reference idle CPU under 6%, settled 50k working set under 300 MiB and uninterrupted concurrent import/playback with tab maximum under 100 ms. Keep failures and outliers in the report. Run gallery completeness and lyric captures separately from timings. Do not weaken gates, force GC, shrink caches blindly or hide failures with retries.

Return implementation changes, regression tests, a before/after table with report locations, populated screenshots, remaining risks and exact skipped checks. Update relevant docs and roadmap evidence, distinguishing implemented, measured and manually verified. Do not commit generated libraries, raw logs or personal data. Leave physical DoP, extended soak, mixed-DPI, accessibility and clean-machine claims open wherever untested.

## Follow-up backlog

After this pass, prioritize bounded playlist/CUE imports and offline-default tests (SEC-001/002), Windows media artwork and track number with stale-update protection (WIN-001), then a compact player sharing the existing session and transport (PLAY-012). Keep detachable panels, new network providers and new audio backends outside this change.
