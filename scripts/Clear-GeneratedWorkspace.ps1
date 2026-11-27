param(
    [switch]$Apply,
    [switch]$IncludeSyntheticFixtures
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path -LiteralPath (Split-Path -Parent $PSScriptRoot)).ProviderPath.TrimEnd('\')
$prefix = $repoRoot + '\'
$tracked = @(git -C $repoRoot -c core.quotepath=false ls-files)
if ($LASTEXITCODE -ne 0) { throw 'Cannot verify tracked files.' }
if ((Get-Item -LiteralPath $repoRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw 'Run cleanup from the real checkout, not a redirected directory.'
}

# Keep separately runnable builds, evidence, real-library snapshots and exports.
$candidates = @('artifacts/build', 'artifacts/publish')
foreach ($area in 'src', 'tests', 'tools') {
    foreach ($project in Get-ChildItem -LiteralPath (Join-Path $repoRoot $area) -Directory) {
        if (-not (Test-Path -LiteralPath (Join-Path $project.FullName ($project.Name + '.csproj')))) { continue }
        $relative = "$area/$($project.Name)"
        $candidates += "$relative/obj"
        if ($project.Name -eq 'Dextromethorphan.App') {
            foreach ($name in 'Debug', 'Release', 'spacebar-fix', 'dynamic-crossfade-demo') {
                $candidates += "$relative/bin/$name"
            }
        } else {
            $candidates += "$relative/bin"
        }
    }
}
foreach ($run in Get-ChildItem -LiteralPath (Join-Path $repoRoot 'performance-results') -Directory -ErrorAction SilentlyContinue) {
    $workload = Join-Path $run.FullName 'workload'
    if ((Test-Path -LiteralPath (Join-Path $workload 'playback-silence.wav') -PathType Leaf) -and
        (Get-ChildItem -LiteralPath $run.FullName -File -Filter 'run-*.json' | Select-Object -First 1)) {
        $candidates += "performance-results/$($run.Name)/workload"
    }
}
if ($IncludeSyntheticFixtures) {
    foreach ($fixture in Get-ChildItem -LiteralPath (Join-Path $repoRoot 'performance-fixtures') -Directory -ErrorAction SilentlyContinue) {
        if ($fixture.Name -match '^library-(10k|50k|100k)(-art\d+)?-seed-\d+$' -and
            (Test-Path -LiteralPath (Join-Path $fixture.FullName '.dextromethorphan-performance-fixture') -PathType Leaf)) {
            $candidates += "performance-fixtures/$($fixture.Name)"
        }
    }
}

if ($Apply -and (Get-Process -Name Dextromethorphan,dotnet,testhost -ErrorAction SilentlyContinue)) {
    throw 'Close running app, benchmark and .NET build processes before applying cleanup.'
}

$total = 0L
foreach ($relative in $candidates) {
    $path = [IO.Path]::GetFullPath((Join-Path $repoRoot $relative))
    if (-not $path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw "Outside checkout: $path" }
    if (-not (Test-Path -LiteralPath $path -PathType Container)) { continue }
    $resolved = (Resolve-Path -LiteralPath $path).ProviderPath
    if (-not $resolved.Equals($path, [StringComparison]::OrdinalIgnoreCase)) { throw "Unexpected resolution: $resolved" }
    for ($parent = $path; -not $parent.Equals($repoRoot, [StringComparison]::OrdinalIgnoreCase); $parent = Split-Path -Parent $parent) {
        if ((Get-Item -LiteralPath $parent -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Refusing redirected directory: $parent"
        }
    }
    if ($tracked | Where-Object { $_ -eq $relative -or $_.StartsWith($relative + '/', [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1) {
        throw "Refusing directory containing tracked files: $relative"
    }
    git -C $repoRoot check-ignore -q -- ($relative + '/')
    if ($LASTEXITCODE -ne 0) { throw "Refusing non-ignored directory: $relative" }
    $entries = @(Get-ChildItem -LiteralPath $path -Force -Recurse)
    if ($entries | Where-Object {
        ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $_.Name -eq 'portable.mode' -or
        ($relative -notlike 'performance-*' -and (
            ($_.PSIsContainer -and $_.Name -eq 'data') -or
            $_.Name -in 'settings.json', 'library-v2.db', 'library.db'
        ))
    } | Select-Object -First 1) {
        Write-Warning "Preserving $relative because it contains a link or possible portable app data."
        continue
    }
    $bytes = [long](($entries | Where-Object { -not $_.PSIsContainer } | Measure-Object Length -Sum).Sum)
    if ($Apply) { Remove-Item -LiteralPath $path -Recurse -Force }
    $total += $bytes
    $verb = if ($Apply) { 'Removed' } else { 'Would remove' }
    Write-Output ('{0} {1,8:N1} MiB  {2}' -f $verb, ($bytes / 1MB), $relative)
}
Write-Output ('Total: {0:N1} MiB ({1:N2} GiB)' -f ($total / 1MB), ($total / 1GB))
