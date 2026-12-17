# Native library shell

The main window uses WPF custom chrome: a left rail switches between library views, while the title bar holds an icon-only Now Playing shortcut, the temporary collection tab, search and window controls. The default 1360×800 window fits common desktop work areas and can be resized down to 800×600.

Branding is derived from the supplied open-record and waveform mark. Compact surfaces use the symbol alone, while startup uses the full native-text lockup. The startup presentation runs inside the main window, covers real initialization, and adds only a short 420 ms minimum plus a 220 ms reveal.

## Matte surfaces and playback glass

Album art and library rows stay matte. The floating transport is the main glass layer. Search, the active navigation pill, the collection tab, the smoked queue and menus give quieter echoes without putting blur under large blocks of text. Keyboard focus remains distinct from selection.

The transport's upper lip overlaps a narrow strip of the actual browsing surface. The shader bends those registered pixels at the glass edge with a small whole-pane magnification, low blur and subtle channel separation. The center under the controls stays matte. The library rail and queue footer stay outside the transmitted region. **⋯ → Now Playing modules → Ambience mode** optionally tints the controls and active navigation from the current album; it does not change what the lens samples or recolor the library.

The only capture source is an opted-in sibling inside the WPF window. Resize, artwork and scroll updates coalesce into a small (up to 768×88) frozen texture after the view settles. During movement the old texture stops contributing, and the lip lets the moving shelf show through without a new capture on each scroll frame. The geometry and controls themselves are never captured. There is no desktop capture, live framebuffer readback, texture persistence, or idle render loop.

The production HLSL `ShaderEffect` is hardware-only on compatible WPF tier-2 surfaces with a bounded render target. In Windows **Contrast themes**, with **Transparency effects** disabled, in safe mode, or without a compatible renderer/visible sample, the original control positions use a plain native plate.

Regular .NET builds embed the checked-in shader. After editing `TransportOptics.hlsl`, developers with the Windows SDK can regenerate it with `./scripts/build-transport-optics.ps1` or verify the bytecode with `-Check`. A test-only software render of the same shader can prove pixel displacement in an offscreen WPF capture; it is not a production software fallback.

## Navigation

The primary tabs are real views rather than decorative labels:

- Albums, Artists, and Genres are cover-only gallery pages. Covers remain square at every size.
- Songs presents the complete library; Favorites filters it to loved tracks.
- Folders presents the filesystem-derived library tree as a compact sidebar.
- Playlists loads persisted manual and smart playlists and their ordered tracks.
- **The logo and mini-player open Now Playing** via `NowPlayingView` with responsive square artwork (`NowPlayingLayoutMetrics`), a theme-aware scrim (`NowPlayingScrimBrush`), and timed lyrics. Below compact height/width thresholds, Now Playing collapses to an artwork/title strip while keeping the `LyricsList` and inspector tabs mounted so scroll position and active tabs survive resizes. Tooltips and automation names preserve full titles across Latin, CJK, and RTL scripts.

Search rebuilds the active groups from matching tracks. Galleries expose the complete lightweight card index, then pack it into responsive rows. WPF's built-in vertical virtualization creates only the visible and nearby rows, while artwork bindings decode fixed-size frozen thumbnails and reuse them instead of repeatedly decoding full-resolution embedded art.

Clicking an album, artist, or genre adds a temporary context tab to the top bar. Its focused page contains real artwork when one exists, collection metadata, and the track list. Closing that tab returns to the cover grid. Missing art is left neutral; the UI does not synthesize a gradient cover.

Navigation keeps browser-style history. Mouse4 goes back through primary tabs, sidebar selections, and collection-detail tabs; Mouse5 goes forward. Opening a new destination after going back clears the forward branch.

Selected top-bar tabs animate their accent marker with opacity and transform clocks; view content uses a short fade-and-rise transition. These animations do not trigger layout and create no per-frame application timer. They can be disabled from Settings > Appearance.

Mouse-wheel input is coalesced and eased at render cadence for gallery, track, queue, lyrics, sidebar, and settings scrolling. Track lists retain pixel-based recycling. Gallery rows use pixel scrolling, bounded ahead/behind caching, and standard container removal so a recycled custom panel cannot lose card mappings or artwork lifecycles.

## Track and queue presentation

Tracks use a recycling `ListBox`, not a `DataGrid`. Each row keeps a consistent information rhythm—track number (replaced by `PlaybackStateGlyph` for the active playing/paused track), artwork, title/artist, album/year, format, loved state, and duration—without cell borders or table headers. `PlaybackStateGlyph` renders a 3-bar active state when playing and a 2-bar state when paused, using a single one-shot transition when animations are enabled and a static high-contrast/reduced-motion state without per-row timers. Double-click plays the row; the context menu supports Play, Play next, and Add to queue.

The right/left-docked `QueueInspectorView` is temporary and independent from playlists. It can be collapsed from the top bar, shows a summary header (`Empty` or upcoming track count and known duration), surfaces a keyboard-accessible **Jump to playing** button whenever the active entry scrolls out of view, exposes undo/redo and clear, distinguishes active, next, selected, focused, and failed rows without relying on color alone, and reconciles sequential playback transitions incrementally without resetting unaffected rows.

The timeline and volume controls support pointer capture: users can press anywhere on the track and continue dragging beyond the thumb. Timeline hover and status announcements (`SeekFeedbackFormatter`) include matching chapter titles and nearby bookmarks alongside the target timestamp. When opt-in `WaveformSeekBarEnabled` (`VIS-002`) is active for supported PCM tracks, `WaveformSeekBar` renders cached peaks behind the seek track and chapter markers. Volume reaches the audio engine continuously while JSON persistence is debounced.

Settings opens as one reusable non-modal window. Its Audio, Playback, Library, Appearance, and Shortcuts sections use application resources directly, so the window shares the main dark theme and no longer depends on a missing navigation style.
