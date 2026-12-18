param(
    [switch]$ContinuousIntegrationBuild,
    [switch]$NoRestore,
    [switch]$SkipVulnerabilityCheck,
    [switch]$SkipPublishCheck,
    [ValidateSet('win-x64', 'win-arm64')]
    [string[]]$PublishRuntimes = @('win-x64', 'win-arm64'),
    [string]$ResultsDirectory = ''
)

$ErrorActionPreference = 'Stop'
$root = [System.IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$solution = [System.IO.Path]::GetFullPath((Join-Path $root 'Dextromethorphan.slnx'))
$ciBuildArg = if ($ContinuousIntegrationBuild) { 'true' } else { 'false' }

if ([string]::IsNullOrWhiteSpace($ResultsDirectory)) {
    $ResultsDirectory = Join-Path $root 'artifacts\test-results'
}
$ResultsDirectory = [System.IO.Path]::GetFullPath($ResultsDirectory)

if (-not $NoRestore) {
    Write-Host "Restoring $solution (ContinuousIntegrationBuild=$ciBuildArg)..."
    & dotnet restore $solution "-p:ContinuousIntegrationBuild=$ciBuildArg"
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet restore failed with exit code $LASTEXITCODE."
    }
}

if (-not $SkipVulnerabilityCheck) {
    Write-Host 'Checking NuGet dependency vulnerabilities...'
    $auditRaw = & dotnet list $solution package --vulnerable --include-transitive --format json
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet list package --vulnerable failed with exit code $LASTEXITCODE."
    }
    $audit = ($auditRaw | Out-String) | ConvertFrom-Json
    if ($audit.PSObject.Properties['problems'] -and @($audit.problems).Count -gt 0) {
        $problemText = (@($audit.problems | ForEach-Object { $_.text }) -join '; ')
        throw "NuGet vulnerability audit reported source/restore problems: $problemText"
    }
    $vulnerable = [System.Collections.Generic.List[string]]::new()
    foreach ($proj in @($audit.projects)) {
        if (-not $proj.PSObject.Properties['frameworks']) { continue }
        foreach ($fw in @($proj.frameworks)) {
            foreach ($pkg in @($fw.topLevelPackages) + @($fw.transitivePackages)) {
                if ($null -ne $pkg) {
                    $vulnerable.Add("$($proj.path): $($pkg.id) $($pkg.resolvedVersion)")
                }
            }
        }
    }
    if ($vulnerable.Count -gt 0) {
        throw ("Vulnerable NuGet packages detected:`n- " + ($vulnerable -join "`n- "))
    }
    Write-Host 'NuGet vulnerability audit PASSED (0 vulnerable packages).'
}

Write-Host "Building Release solution (ContinuousIntegrationBuild=$ciBuildArg)..."
& dotnet build $solution -c Release --no-restore "-p:ContinuousIntegrationBuild=$ciBuildArg"
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE."
}

New-Item -ItemType Directory -Path $ResultsDirectory -Force | Out-Null
$trxName = 'ci-release.trx'
$trxPath = Join-Path $ResultsDirectory $trxName
if (Test-Path -LiteralPath $trxPath) {
    Remove-Item -LiteralPath $trxPath -Force
}

Write-Host 'Running Release test suite...'
& dotnet test $solution -c Release --no-build --logger "trx;LogFileName=$trxName" --results-directory $ResultsDirectory
$testExitCode = $LASTEXITCODE

if (Test-Path -LiteralPath $trxPath) {
    [xml]$trx = Get-Content -LiteralPath $trxPath -Raw
    $counters = $trx.TestRun.ResultSummary.Counters
    $total = [int]$counters.total
    $passed = [int]$counters.passed
    $failed = [int]$counters.failed
    $skipped = @($trx.TestRun.Results.UnitTestResult | Where-Object { $_.outcome -eq 'NotExecuted' }).Count
    if ($skipped -eq 0 -and ($total - $passed - $failed) -gt 0) {
        $skipped = $total - $passed - $failed
    }
    Write-Host ("Test summary: total={0}, passed={1}, failed={2}, skipped={3} (trx={4})" -f `
        $total, $passed, $failed, $skipped, $trxPath)
}

if ($testExitCode -ne 0) {
    throw "dotnet test failed with exit code $testExitCode."
}

if (-not $SkipPublishCheck) {
    $publishScript = Join-Path $PSScriptRoot 'Test-PublishMatrix.ps1'
    & $publishScript -Runtimes $PublishRuntimes -ContinuousIntegrationBuild:$ContinuousIntegrationBuild
    if ($LASTEXITCODE -ne 0) {
        throw "Publish matrix validation failed with exit code $LASTEXITCODE."
    }
}

Write-Host 'CI validation pipeline PASSED.'
