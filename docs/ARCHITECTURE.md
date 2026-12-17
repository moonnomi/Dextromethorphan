# Architecture and production roadmap

## Project boundaries

- `Dextromethorphan.Core`: immutable media models, service contracts, queue, ReplayGain math, sleep timer, and LRC parser.
- `Dextromethorphan.Infrastructure`: WASAPI engine, direct/DSP pipelines, decoders/DoP, SQLite, JSON settings, metadata, scanner/watchers.
- `Dextromethorphan.App`: WPF composition root and presentation state.
- `Dextromethorphan.Tests`: deterministic audio, parser, queue, settings, and SQLite tests.

## Audio pipeline

```text
Decoder/DoP packer -> output-mode decision -> endpoint format probe
                    |-> Direct: byte stream -> gapless join -> event-driven WASAPI
                    `-> DSP: normalize -> rate/pitch -> per-track gain -> transition -> fades -> volume/guard -> WASAPI
```

The engine chooses the path from observable settings. Direct mode has same-format two-track preloading, exclusive-format probing, DSF/DoP framing, and device-loss recovery. DSP mode normalizes each decoder to a stable float format and performs variable-rate/pitch correction. Track-specific ReplayGain is applied before the transition mixer, which performs gapless joins or fixed/waveform-planned crossfades inside one callback stream. Session fades, software volume, double-precision accumulation, and the final clipping guard follow the mix.

## Ownership and execution

- The app owns WPF controls, view collections, and UI navigation on the dispatcher. `QueuePresentationController` maintains queue row containers, O(1) sequential advance/enqueue/remove transitions, incremental duration sums, and offscreen active-row tracking with demand-driven artwork keyed by `EffectiveMediaPath`. `SpectrumRenderingPolicy` and `SpectrumVisualizer` enforce edge-triggered FFT activation so hidden, minimized, paused, reduced-motion, and DSD/DoP states incur zero FFT snapshot or timer cost.
- Library scans use bounded decode and write queues. The grouping index retains stable slots across watcher deltas; filter/group invalidation must not publish old results after a newer library generation. Browse queries (`SqliteLibraryRepository.GetAllAsync` and playlist reads) project lightweight metadata (`HasLoadedLyrics = false`) and load full lyric payloads lazily via `GetLyricsAsync`. SQLite schema v9 records `lyrics_source` provenance so automatic resolution ranks embedded tags before remembered `online_cache` entries while preserving explicit per-track choices and leaving sidecar save/remove operations read-only toward the database and audio files.
- The library repository, scanner, waveform peak worker, and artwork workers own disk access. `WaveformPeakService` decodes opt-in PCM/CUE peak envelopes sequentially offline (excluding DSD/DoP) and stores versioned binary entries in `WaveformCacheStore` (`waveform-cache`) under bounded memory LRU and disk eviction limits. Artwork results cross to WPF as frozen images and are applied in batches.
- The engine serializes control operations with a gate, and the transition provider protects render state separately. Keep decoder preparation and slow I/O outside the render lock. The current dynamic seek and source-change callback paths still need review against this rule.
- SQLite uses WAL and transactional writes. Settings are serialized under a gate and replaced atomically. Separate fixture roots isolate benchmarks from the user's database and preferences.
- Generated performance data and distributions are ignored workspace outputs; reproducible reports belong under `docs/`. See [workspace cleanup](PERFORMANCE.md#reclaim-workspace-storage).

For current implementation risks and qualification priorities, see the [November engineering review](ENGINEERING-REVIEW-2026-11-15.md) and [the roadmap](ROADMAP.md). SoundTouch, DST decompression, scan checkpoints, and settings/editing views are already implemented; older roadmap notes proposing them as new work are historical.

## Privacy

The application performs no telemetry and makes no network request by default. LRCLIB lyric lookup is independently opt-in and runs only after a manual search; requests are attributed, throttled, cached, and require confirmation before use. Future metadata, scrobble, and sync providers must follow the same explicit-consent boundary.
