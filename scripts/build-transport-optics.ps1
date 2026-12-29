[CmdletBinding()]
param(
    [string]$Fxc,
    [switch]$Check
)
$ErrorActionPreference = 'Stop'

# The regular WPF build embeds the tiny checked-in shader. Only maintainers
# changing the HLSL need the Windows SDK compiler.
if ([string]::IsNullOrWhiteSpace($Fxc)) {
    $Fxc = (Get-Command fxc.exe -ErrorAction SilentlyContinue).Source
}
if ([string]::IsNullOrWhiteSpace($Fxc)) {
    $sdkBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $Fxc = Get-ChildItem -LiteralPath $sdkBin -Directory -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending |
        ForEach-Object { Join-Path $_.FullName 'x64\fxc.exe' } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
        Select-Object -First 1
}
if ([string]::IsNullOrWhiteSpace($Fxc)) {
    throw 'fxc.exe not found. Pass -Fxc or install the Windows SDK to recompile the shader.'
}
$repo = Split-Path -Parent $PSScriptRoot
$ui = Join-Path $repo 'src\Dextromethorphan.App\UI'
# One lens serves the player and the navigation rail; the others paint the full-screen player.
foreach ($shader in @(@('LiquidGlass', 'ps_2_0'), @('Focus\FocusRibbons', 'ps_3_0'),
        @('Focus\FocusHalo', 'ps_3_0'), @('Focus\FocusParticles', 'ps_3_0'), @('Focus\FocusCalm', 'ps_3_0'))) {
    $name, $model = $shader
    $source = Join-Path $ui "$name.hlsl"
    $binary = Join-Path $ui "$name.ps"
    $temp = [IO.Path]::GetTempFileName()
    try {
        & $Fxc /nologo /T $model /E main /O3 /Fo $temp $source
        if ($LASTEXITCODE -ne 0) { throw "fxc.exe failed for $name ($LASTEXITCODE)." }
        if ($Check) {
            if ((Get-FileHash -LiteralPath $temp).Hash -ne (Get-FileHash -LiteralPath $binary).Hash) {
                throw "Compiled $name shader differs from checked-in resource. Compare SDK version and shader edits."
            }
            Write-Output "$name.ps matches compiled source."
        } else {
            Copy-Item -LiteralPath $temp -Destination $binary
            Get-FileHash -LiteralPath $binary
        }
    } finally {
        Remove-Item -LiteralPath $temp
    }
}
