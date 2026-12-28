# Scrolling with WPF accessibility active

Three warm Release runs per variant used the same copy of the synthetic
10,000-track library (500 albums, seed 20260725). Each run sampled 180
album scroll intervals. Times below are medians of the three run statistics
in milliseconds. The last column counts intervals across all 540 samples.

| Version | Median tab switch | Mean scroll | Median scroll | Scroll p95 | Scroll p99 | Above 16.67 ms |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| main 4dcb9e6 | 127.47 | 5.603 | 3.755 | 14.224 | 20.075 | 10 |
| demo ab4d4fc with pause | 22.77 | 3.188 | 1.670 | 9.211 | 18.372 | 5 |
| demo with pause removed | 36.49 | 6.331 | 3.365 | 15.787 | 24.608 | 24 |
| perf/perf-check with direct panel scrolling | 46.71 | 5.249 | 2.844 | 14.900 | 25.130 | 12 |

The stock benchmark bypasses wheel handling. In an isolated demo copy,
the timed loop called AccessibilityPause.Hold before each offset request
to reproduce the demo wheel behavior. The branch benchmark uses the same
public offset helper as wheel scrolling. The baseline without the pause
kept the original ScrollViewer commands. Other demo optimizations stayed on.

An external UI Automation client enumerated each window's descendants once
near startup. One pilot without enumeration and one empty enumeration were
excluded. The first three configurations ran in rotating order. The direct
panel experiment ran later with a replacement main run. Cache state, timing
of enumeration and machine load can affect the results. The tab workload
precedes scrolling, so differences between the two accessible variants in
tab latency cannot be attributed to the change in the timed scroll loop.

The branch recovered some typical scrolling performance, with slower tail
intervals than main. It did not match the paused demo. WPF rendering callback
intervals do not measure displayed FPS. This workload does not verify
continuous screen reader notifications, real wheel input or focus transitions.
