# Continuous integration and release verification

This document describes the automated Windows CI pipeline, analyzer policy, x64/ARM64 publish checks, and how opt-in hardware tests are handled.

## Workflow overview

[`.github/workflows/ci.yml`](../.github/workflows/ci.yml) runs on `windows-latest` for pushes to `main`, pull requests targeting `main`, and manual `workflow_dispatch` runs. It uses [`global.json`](../global.json) to pin the .NET SDK and splits validation into two jobs:

1. **`build-and-test`** via [`scripts/Test-CiPipeline.ps1`](../scripts/Test-CiPipeline.ps1):
   - Restores `Dextromethorphan.slnx` with `-p:ContinuousIntegrationBuild=true`.
   - Audits direct and transitive NuGet packages with `dotnet list Dextromethorphan.slnx package --vulnerable --include-transitive --format json`.
   - Builds `Dextromethorphan.slnx` in `Release` with analyzers and CI warning rules active.
   - Runs `dotnet test Dextromethorphan.slnx -c Release --no-build` and uploads the `.trx` report.
2. **`publish-checks`** (`win-x64` and `win-arm64` matrix) via [`scripts/Test-PublishMatrix.ps1`](../scripts/Test-PublishMatrix.ps1):
   - Publishes `src/Dextromethorphan.App/Dextromethorphan.App.csproj` in `Release` with `--self-contained:true` and `-p:PublishReadyToRun=true` into an isolated `artifacts/publish/ci-check/<rid>` directory (never modifying `src/Dextromethorphan.App/bin/latest`).
   - Verifies PE machine headers (`0x8664` for `win-x64`, `0xAA64` for `win-arm64`) on `Dextromethorphan.exe` and `e_sqlite3.dll`.
   - Verifies architecture-specific native dependencies and required license files under `licenses/`.

## Local reproduction

Run the full local validation (restore, NuGet vulnerability audit, Release build, Release tests, and x64/ARM64 publish checks):

```powershell
./scripts/Test-CiPipeline.ps1
```

To enforce the exact CI warning-as-error rules locally:

```powershell
./scripts/Test-CiPipeline.ps1 -ContinuousIntegrationBuild
```

To run only the publish verification matrix without touching `bin/latest`:

```powershell
./scripts/Test-PublishMatrix.ps1
```

Add `-FrameworkDependent` to check framework-dependent ReadyToRun publishes, or `-KeepOutputs` to inspect `artifacts/publish/ci-check/<rid>`.

## Analyzer policy

[`Directory.Build.props`](../Directory.Build.props) and [`Directory.Build.targets`](../Directory.Build.targets) enable:

- `<EnableNETAnalyzers>true</EnableNETAnalyzers>`
- `<AnalysisLevel>latest</AnalysisLevel>`
- `<EnforceCodeStyleInBuild>true</EnforceCodeStyleInBuild>`
- `<NuGetAudit>true</NuGetAudit>`, `<NuGetAuditMode>all</NuGetAuditMode>`, `<NuGetAuditLevel>low</NuGetAuditLevel>`

When `-p:ContinuousIntegrationBuild=true` is passed:

- `<TreatWarningsAsErrors>` is enabled for all non-test projects (`src/*` and `tools/*`).
- `<WarningsAsErrors>` includes `Nullable` across the entire solution, including `tests/Dextromethorphan.Tests`.

This policy avoids suppressing meaningful compiler, nullable, or analyzer diagnostics:

- `AnalysisMode` remains at the .NET SDK default (`latest`) rather than `latest-recommended` or `latest-all`, because stricter modes currently raise hundreds of unaddressed warnings across existing source files (`CA1001`, `CA1305`, `CA1859`, `CA2000`, `CA2007`, `CA2100`, `CA5392`, etc.) that should be fixed directly rather than hidden with `<NoWarn>`.
- `TreatWarningsAsErrors` is not yet enabled on `Dextromethorphan.Tests` because pre-existing meaningful warnings remain in `DatabaseRecoveryServiceTests.cs` (`CS0067`) and `MetadataAndSearchTests.cs` (`xUnit1051`, `xUnit2031`).
- `dotnet format --verify-no-changes` is not gated in CI because existing source and tool files have pre-existing whitespace differences.

## Opt-in hardware and external fixture tests

Hardware playback tests in `tests/Dextromethorphan.Tests` use xunit v3 conditional skipping (`[Fact(Skip = ..., SkipUnless = ..., SkipType = typeof(HardwareTestConditions))]`) defined in [`tests/Dextromethorphan.Tests/HardwareTestConditions.cs`](../tests/Dextromethorphan.Tests/HardwareTestConditions.cs). When disabled, they report explicitly as **Skipped** instead of returning early and looking passed:

| Test class | Category trait | Opt-in environment variable | Local helper |
| --- | --- | --- | --- |
| `AudioHardwareQualificationTests` | `AudioHardware` | `DEXTROMETHORPHAN_RUN_AUDIO_HARDWARE_TESTS=1` | [`scripts/Test-AudioHardware.ps1`](../scripts/Test-AudioHardware.ps1) |
| `CrossfadeOutputHardwareTests` | `AudioHardware` | `DEXTROMETHORPHAN_RUN_CROSSFADE_TEST=1` | — |

The external SACD DST fixture test (`DstDecoderQualificationTests.ExternalCompressedFrameIsBitExactAndSeekableThroughDop`, trait `Category=ExternalAudioFixture`) reports **Skipped** when `DEXTROMETHORPHAN_DST_FIXTURES` is unset. When a fixture directory is configured, missing or invalid files fail the test. Copyrighted SACD reference frames are not committed to the repository.

## Native dependencies and x64 / ARM64 publish compatibility

- **`e_sqlite3.dll` (`SQLitePCLRaw.bundle_e_sqlite3`)**: Ships native binaries for both `win-x64` (`0x8664`) and `win-arm64` (`0xAA64`).
- **`dextromethorphan_dst.dll` (`native/Dextromethorphan.DstDecoder`)**: Currently built and qualified only for `win-x64` (`DstNativeDecoder` throws `PlatformNotSupportedException` on non-x64 architectures). `Dextromethorphan.Infrastructure.csproj` keeps `CopyToPublishDirectory="Never"` on the `win-x64` DLL while `Dextromethorphan.App.csproj` publishes it only when publishing for `win-x64` (or `Platform != ARM64` with empty `RuntimeIdentifier`), preventing the x64 binary from leaking into `win-arm64` publish outputs.
- **Managed audio dependencies (`NAudio`, `BunLabs.NAudio.Flac`, `NAudio.Vorbis`, `Concentus.Oggfile`, `SoundTouch.Net`, `TagLibSharp`)**: Managed assemblies compatible with both x64 and ARM64 (with `NAudio` calling standard Windows audio and Media Foundation system APIs).

## Scope and limitations

- CI does **not** run physical audio hardware playback (`HW-001` through `HW-003`), the 8-hour audio soak (`HW-004`), UI/windowing desktop smoke harnesses, or external SACD DST fixture tests.
- `win-arm64` publish checks cross-compile and validate PE headers/layout on `windows-latest` (x64); they do **not** execute the published binary on physical Windows ARM64 hardware.
- GitHub-hosted runners build with the checked-in `dextromethorphan_dst.dll` rather than rebuilding the Rust crate on every CI run (see [`scripts/build-dst-decoder.ps1`](../scripts/build-dst-decoder.ps1)).
