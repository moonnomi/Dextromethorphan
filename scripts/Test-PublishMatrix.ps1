param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string[]]$Runtimes = @('win-x64', 'win-arm64'),
    [switch]$FrameworkDependent,
    [switch]$ContinuousIntegrationBuild,
    [switch]$KeepOutputs
)

$ErrorActionPreference = 'Stop'
$root = [System.IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$project = [System.IO.Path]::GetFullPath((Join-Path $root 'src\Dextromethorphan.App\Dextromethorphan.App.csproj'))
$selfContainedValue = if ($FrameworkDependent) { 'false' } else { 'true' }

function Assert-WorkspaceChild([string]$Path) {
    $prefix = $root.TrimEnd(
        [System.IO.Path]::DirectorySeparatorChar,
        [System.IO.Path]::AltDirectorySeparatorChar) +
        [System.IO.Path]::DirectorySeparatorChar
    if (-not $Path.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to modify a path outside the workspace: $Path"
    }
}

function Get-PeMachine([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Expected PE binary was not found: $Path"
    }
    $stream = [System.IO.File]::OpenRead($Path)
    try {
        $reader = New-Object System.IO.BinaryReader($stream)
        if ($reader.ReadUInt16() -ne 0x5A4D) {
            throw "File is not a valid PE binary (missing MZ signature): $Path"
        }
        $stream.Seek(0x3C, [System.IO.SeekOrigin]::Begin) | Out-Null
        $peOffset = $reader.ReadInt32()
        $stream.Seek($peOffset, [System.IO.SeekOrigin]::Begin) | Out-Null
        if ($reader.ReadUInt32() -ne 0x00004550) {
            throw "File is not a valid PE binary (missing PE signature): $Path"
        }
        return $reader.ReadUInt16()
    }
    finally {
        $stream.Dispose()
    }
}

function Assert-PeMachine([string]$Path, [uint16]$ExpectedMachine, [string]$Runtime) {
    $actual = Get-PeMachine $Path
    if ($actual -ne $ExpectedMachine) {
        throw ("Unexpected PE machine architecture for {0} in {1}: expected 0x{2:X4}, found 0x{3:X4}." -f `
            (Split-Path -Leaf $Path), $Runtime, $ExpectedMachine, $actual)
    }
}

$expectedMachines = @{
    'win-x64'   = [uint16]0x8664
    'win-arm64' = [uint16]0xAA64
}

$ciBuildArg = if ($ContinuousIntegrationBuild) { 'true' } else { 'false' }

foreach ($runtime in $Runtimes) {
    $publishDir = [System.IO.Path]::GetFullPath((Join-Path $root "artifacts\publish\ci-check\$runtime"))
    $intermediateDir = [System.IO.Path]::GetFullPath((Join-Path $root "artifacts\build\ci-publish\$runtime"))
    Assert-WorkspaceChild $publishDir
    Assert-WorkspaceChild $intermediateDir

    if (Test-Path -LiteralPath $publishDir) {
        Remove-Item -LiteralPath $publishDir -Recurse -Force
    }
    if (Test-Path -LiteralPath $intermediateDir) {
        Remove-Item -LiteralPath $intermediateDir -Recurse -Force
    }

    Write-Host "Publishing Release for $runtime (self-contained=$selfContainedValue, ContinuousIntegrationBuild=$ciBuildArg)..."
    try {
        $publishArgs = @(
            'publish', $project,
            '-c', 'Release',
            '-r', $runtime,
            "--self-contained:$selfContainedValue",
            '-p:PublishReadyToRun=true',
            "-p:ContinuousIntegrationBuild=$ciBuildArg",
            '--artifacts-path', $intermediateDir,
            '-o', $publishDir
        )
        & dotnet @publishArgs
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed for $runtime with exit code $LASTEXITCODE."
        }

        $machine = $expectedMachines[$runtime]
        $exePath = Join-Path $publishDir 'Dextromethorphan.exe'
        $sqlitePath = Join-Path $publishDir 'e_sqlite3.dll'
        $dstPath = Join-Path $publishDir 'dextromethorphan_dst.dll'

        Assert-PeMachine -Path $exePath -ExpectedMachine $machine -Runtime $runtime
        Assert-PeMachine -Path $sqlitePath -ExpectedMachine $machine -Runtime $runtime

        foreach ($requiredFile in @(
                'Dextromethorphan.dll',
                'Dextromethorphan.Core.dll',
                'Dextromethorphan.Infrastructure.dll',
                'Dextromethorphan.deps.json',
                'Dextromethorphan.runtimeconfig.json',
                'licenses\THIRD-PARTY-NOTICES.md',
                'licenses\SoundTouch.Net-LGPL-2.1.txt'
            )) {
            $candidate = Join-Path $publishDir $requiredFile
            if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
                throw "Missing expected published file for ${runtime}: $requiredFile"
            }
        }

        if ($runtime -eq 'win-x64') {
            Assert-PeMachine -Path $dstPath -ExpectedMachine ([uint16]0x8664) -Runtime $runtime
            foreach ($dstLicense in @('licenses\dst-decoder-Apache-2.0.txt', 'licenses\dst-decoder-NOTICE.md')) {
                if (-not (Test-Path -LiteralPath (Join-Path $publishDir $dstLicense) -PathType Leaf)) {
                    throw "Missing DST decoder notice for win-x64: $dstLicense"
                }
            }
        }
        else {
            $leakedDst = @(Get-ChildItem -LiteralPath $publishDir -Recurse -Filter 'dextromethorphan_dst.dll' -File)
            if ($leakedDst.Count -gt 0) {
                throw "Found x64-only native library dextromethorphan_dst.dll in $runtime publish output: $($leakedDst[0].FullName)"
            }
        }

        Write-Host ("Publish check PASSED for {0} (PE=0x{1:X4}, output={2})." -f $runtime, $machine, $publishDir)
    }
    finally {
        if (Test-Path -LiteralPath $intermediateDir) {
            Remove-Item -LiteralPath $intermediateDir -Recurse -Force
        }
        if (-not $KeepOutputs -and (Test-Path -LiteralPath $publishDir)) {
            Remove-Item -LiteralPath $publishDir -Recurse -Force
        }
    }
}

if (-not $KeepOutputs) {
    $ciCheckRoot = [System.IO.Path]::GetFullPath((Join-Path $root 'artifacts\publish\ci-check'))
    $ciBuildRoot = [System.IO.Path]::GetFullPath((Join-Path $root 'artifacts\build\ci-publish'))
    Assert-WorkspaceChild $ciCheckRoot
    Assert-WorkspaceChild $ciBuildRoot
    foreach ($emptyRoot in @($ciCheckRoot, $ciBuildRoot)) {
        if ((Test-Path -LiteralPath $emptyRoot) -and @(Get-ChildItem -LiteralPath $emptyRoot -Force).Count -eq 0) {
            Remove-Item -LiteralPath $emptyRoot -Force
        }
    }
}
