# Native library shell

The main window uses WPF custom chrome: a left rail switches between library views, while the title bar holds an icon-only Now Playing shortcut, the temporary collection tab, search and window controls. The default 1360×800 window fits common desktop work areas and can be resized down to 800×600.

Branding is derived from the supplied open-record and waveform mark. Compact surfaces use the symbol alone, while startup uses the full native-text lockup. The startup presentation runs inside the main window, covers real initialization, and adds only a short 420 ms minimum plus a 220 ms reveal.

## Matte surfaces and playback glass

Album art and library rows stay matte. The floating transport is the main glass layer. Search, the active navigation pill, the collection tab, the smoked queue and menus give quieter echoes without putting blur under large blocks of text. Keyboard focus remains distinct from selection.

The transport is an inset, width-capped overlay inside the current browsing pane. The same album covers and song rows continue all the way behind its rounded body and through the visible gutters. The rail and the queue (on either side) own separate space. Native buttons, labels and sliders render above the lens, not inside the shader. The bar shows only the cover, title, shuffle, previous/play/next, repeat, the timeline, volume, queue, focus view, speed and **More playback options**. Its two sides are equal, so Play sits in the true centre. Volume is a single icon that mutes on click; a vertical glass slider rises from it on hover, wheel or keyboard focus (Up/Down). Ratings sit in Now Playing. Love and rating are under **More playback options**, as are shuffle, repeat and speed in the mini-player and on very narrow shelves. A trailing inset after the final item keeps it reachable; it is not a permanent footer. The mouse wheel passes from the glass to the real scrolling surface below it.

The shader samples a bounded, coordinate-registered live WPF brush of a sibling visual in the same window. Scrolling, navigation and artwork decode update the optical input as they happen. The transport does not capture the desktop or feed its own controls back into the scene. There is no settle delay, stale-frame crossfade or animation clock driving an idle lens. **⋯ → Now Playing modules → Ambience mode** optionally tints the controls and active navigation from the current album; it does not recolor the library.

**Settings → Appearance → Liquid glass** controls the dock, mini-player and navigation. Refraction strength changes how far the surface displaces a backdrop (0% means no geometric bend). Tint density changes the body dye independently; the transport still protects text contrast. **Reset glass** restores 100% refraction and 45% tint without resetting the rest of Appearance.

The dock, mini-player and navigation rail share one shader, `LiquidGlass.hlsl`. Its bezel is computed per pixel from the rounded contour, so the shelf folds inward smoothly in the last few DIPs at any size or DPI. The face reads a second, blurred view of the same live crop. The library beneath is kept in one GPU texture that the screen and the glass share, and the blur is a short chain of shrinking copies rather than a `BlurEffect`; nested effects and a second live copy of the library took longer than a 144 Hz frame. Both are tinted evenly; the lip also catches a directional highlight and passes more light, which fades out before the first label. The rail uses the same lens without the blur, as a clear reading glass, because its backdrop already contains the row's own text. Tabs, the queue, menus and popups sit over a flat matte with nothing to bend, so they carry matching brush lighting (`GlassMaterials`) and no live lens.

Opening, docking and throwing the mini-player follow a damped spring that inherits the pointer's speed. A flick coasts and rebounds; a careful drop stays where it was released. The body swells slightly while held and moves like jelly: its top edge stays level with the pointer while the bottom edge follows late and wobbles into place (`GlassInertia`). The backdrop is turned back by the inverse, so the shelf seen through a leaning lens stays upright. Meanwhile the player's buttons compress when pressed (`PressSpring`). Per-frame work is subscribed only while something is moving. Turning animations off here or in Windows removes all of it.

The rail's faint runout grooves are fixed to the sidebar and visible even in an empty library. At rest a selected row draws its native type above that small refracted inlay. During a drag a single moving plate instead reads the real row scene, so its bevel bends passing letters while its center remains clear. No copied labels or destination-sized outline are drawn. The plate travels on a spring: it stretches with its own speed, runs about 5 DIPs past the row, squashes and settles, and a new choice mid-flight bends the same motion. It does no work once landed. Reduced motion leaves the selected row in place and uses a small drop marker.

The production shader uses a compatible WPF tier-2 hardware surface and a bounded render target. In Windows **Contrast themes**, with **Transparency effects** disabled, in safe mode, or without a compatible renderer, the same floating, keyboard-accessible controls use a solid theme-colored plate.

### What opens from the player

Volume, the speed dials and **⋯** are pages of one sheet of glass, `GlassPopup` (`MainWindow.Popup.cs` decides which page and where). It pours out of the button that was used, and choosing another button makes it flow there and take the next page's shape. Its four edges are separate springs, the leading ones quicker, so it stretches as it travels; it asks for frames only while an edge is moving. Volume follows the pointer. The others open on a click and stay until a press elsewhere, **Esc** or a second click. The sheet sits above the player, below it when the mini-player is near the top, or beside the mini-player when neither has room; notices move to the top of the window meanwhile. Without glass support, and in the classic layout, the sheet is matte. With reduced motion it appears in place.

**⋯** (`MorePanel`) holds the rating, love, and round buttons for a bookmark at this moment, stopping after the song or the queue, and full screen. Chapters and bookmarks appear below them when the song has any, and slide in as a list. In the mini-player it also has volume, queue, focus view, speed, shuffle and repeat. Right-clicking the timeline opens a plain menu with only bookmarks and chapters.

### Speed and pitch

The small dial in the player bar opens `TuningPanel`. Its pointer shows the current speed, it lights up when speed or pitch is not normal, and scrolling over it changes the speed. Each `TuningDial` can be turned by its rim, scrolled, stepped with − and + or the arrow keys, or set by clicking its number and typing; `1.25`, `1,25x` and `125%` all work. Pitch clicks in semitones, and speed has notches at common values. **Shift** gives fine steps, and a double-click returns to normal. The sound follows the hand; the setting is saved once the hand rests. **Only for this song** keeps the values for that song and gives the others back what they had before it. Settings → Playback uses the same dials as a draft for **Apply playback**.

The play and pause icons are drawn shapes in `PrimaryTransportButton`: font glyphs do not sit in the middle of their own boxes.

### Focus view

The focus button in the player bar (a small cover, lyrics and ribbon) and **⋯** in the mini-player open `FocusWindow`: a window of its own over the whole monitor, so the library beneath keeps its size, scroll position and selection. It grows out of the application's rectangle while the cover flies from the player bar to its place, and folds back the same way on Esc. It has no key of its own: **F11** (also in **⋯**) is regular full screen, and the focus view can be opened from there too.

- **Cover:** floats at the top left beside the lyrics, or in the middle when a song has none. Tags such as `[au: instrumental]` do not count as lyrics.
- **Visualizer:** `FocusCommon.hlsli` (shader model 3) melts the cover into a slowly moving backdrop; the chosen style adds its own lights in the cover's three strongest colours. **Ribbons** run bass to treble away from the cover, each hearing the music slightly later than the one before, and sink to the floor beneath lyrics. **Halo** hugs the cover and sends out a ring on every kick. **Particles** drift towards the viewer, each listening to its own band, and surge on a kick. **Calm** is the melted cover alone. The picker sits beside the leave button and appears with the controls; **V** steps through the styles. The choice is kept as `FocusVisualizer` and returns to Ribbons when Appearance is reset. A style fades out before the next fades in. `MusicPulse` analyses the samples being heard at that moment (`IAudioEngine.CopyAudibleSamples`), not the ones just handed to the device. Without shader model 3 a still gradient of the same colours is shown.
- **Lyrics:** `LivingLyrics` enlarges and lights the current line, blurs lines by distance and lets everything drift slightly. Files with word timing light up word by word; files with only line timing light the whole line in a quick ripple rather than guessing. Pauses of three seconds or more show three filling dots. Click a line to jump to it; the wheel browses and returns after a moment.
- **Memory:** WPF gives a shader effect a new scratch picture for every frame. Graphics drivers reuse them up to about a megabyte and let larger ones pile up (some 400 MB at 144 fps), so the backdrop is painted at no more than 250,000 pixels (`FocusBackdrop.LargestPicture`) and enlarged. Do not split it into several effects: each costs a whole refresh.
- **Controls** appear when the pointer moves and hide, with the pointer, after a few seconds. The display stays awake while music plays here.

With reduced motion the scene stands still and lines change without springs. While the view is open the library beneath is not drawn; it opens and closes over a still picture of the window. Shortly after startup, during a pause in input, `MainWindow.Rehearsal.cs` builds this view and Settings once out of sight so the first click does not wait for them. Resting lyric lines are single cached textures, so a frame costs one full-screen draw and a handful of quads.

Regular .NET builds embed the checked-in shader. After editing `LiquidGlass.hlsl`, `Focus/FocusCommon.hlsli` or one of the `Focus/Focus*.hlsl` styles, developers with the Windows SDK can regenerate it with `./scripts/build-transport-optics.ps1` or verify the bytecode with `-Check`. A test-only software render of the same shader can prove pixel displacement in an offscreen WPF capture; it is not a production software fallback.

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

Switching views reuses what is already built. Galleries refill their existing rows, Songs keeps its own rows, and a cover still in memory appears in the first frame. When the app is quiet it decodes the first screen of covers for the galleries that are not open; the rest load as they scroll into view. Rows inherit their size (`RowMetrics`) so the first layout pass builds only what fits, and secondary row controls (`DeferredContent`) follow just after.

Mouse-wheel input is coalesced and eased at render cadence for gallery, track, queue, lyrics, sidebar, and settings scrolling. Track lists retain pixel-based recycling. Gallery rows use pixel scrolling and standard container removal so a recycled custom panel cannot lose card mappings or artwork lifecycles.

Lists build no rows beyond their edge (`CacheLength="0"`): a cache costs a second layout pass after every scrolled frame. Covers for the next two gallery rows are decoded ahead instead. Rows temporarily ignore pointer hover during fast scrolling. WPF continues to deliver accessibility updates throughout motion. Opening and seeking audio files and querying output devices never run on the interface thread. `SmoothMotionTests` covers these.

## Track and queue presentation

Tracks use a recycling `ListBox`, not a `DataGrid`. Each row keeps a consistent information rhythm—track number (replaced by `PlaybackStateGlyph` for the active playing/paused track), artwork, title/artist, album/year, format, loved state, and duration—without cell borders or table headers. `PlaybackStateGlyph` renders a 3-bar active state when playing and a 2-bar state when paused, using a single one-shot transition when animations are enabled and a static high-contrast/reduced-motion state without per-row timers. Double-click plays the row; the context menu supports Play, Play next, and Add to queue.

The right/left-docked `QueueInspectorView` is temporary and independent from playlists. It can be collapsed from the top bar, shows a summary header (`Empty` or upcoming track count and known duration), surfaces a keyboard-accessible **Jump to playing** button whenever the active entry scrolls out of view, exposes undo/redo and clear, distinguishes active, next, selected, focused, and failed rows without relying on color alone, and reconciles sequential playback transitions incrementally without resetting unaffected rows.

The timeline and volume controls support pointer capture: users can press anywhere on the track and continue dragging beyond the thumb. Timeline hover and status announcements (`SeekFeedbackFormatter`) include matching chapter titles and nearby bookmarks alongside the target timestamp. When opt-in `WaveformSeekBarEnabled` (`VIS-002`) is active for supported PCM tracks, `WaveformSeekBar` renders cached peaks behind the seek track and chapter markers. Volume reaches the audio engine continuously while JSON persistence is debounced.

Settings opens as one reusable non-modal window. Its Audio, Playback, Library, Appearance, and Shortcuts sections use application resources directly, so the window shares the main dark theme and no longer depends on a missing navigation style.
