# Hodozip compression benchmark (release gate).
# Usage: pwsh -File tests/tools/run-compression-benchmark.ps1 [-Iterations 3] [-Warmup 1] [-ForceCorpus] [-Only a,b,c]
#
# Generates corpora (a)-(d), extracts and builds the v0.7.4 baseline from git,
# measures both versions on the same inputs, and evaluates the release gates:
#   (a) small files: at least 1.5x faster
#   (b) mixed sizes: faster than baseline
#   (c) single large file: within +/-10%
# Exits non-zero when a gate fails, so the release must not proceed.

param(
    [string]$BaselineTag = 'v0.7.4',
    [int]$Iterations = 3,
    [int]$Warmup = 1,
    [string]$Only = '',
    [switch]$ForceCorpus
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$artifactRoot = Join-Path $repoRoot 'artifacts\compression-perf'
$corpusRoot = Join-Path $artifactRoot 'corpora'
$resultRoot = Join-Path $artifactRoot 'results'
$baselineRoot = Join-Path $artifactRoot 'baseline-src'
$harnessRoot = Join-Path $repoRoot 'tests\compression-perf'
$currentProject = Join-Path $harnessRoot 'Hodozip.CompressionPerf.csproj'
$currentDll = Join-Path $harnessRoot 'bin\Release\net8.0\Hodozip.CompressionPerf.dll'

New-Item -ItemType Directory -Path $artifactRoot, $resultRoot -Force | Out-Null

function Invoke-Dotnet {
    param(
        [string[]]$Arguments,
        [string]$Description
    )

    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Description が終了コード $LASTEXITCODE で失敗しました。"
    }
}

function Invoke-Harness {
    param(
        [string]$Dll,
        [string[]]$Arguments,
        [string]$Description
    )

    & dotnet $Dll @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Description が終了コード $LASTEXITCODE で失敗しました。"
    }
}

Write-Host "== Hodozip compression benchmark =="
Write-Host "repo:      $repoRoot"
Write-Host "baseline:  $BaselineTag"
Write-Host "corpora:   $corpusRoot"
Write-Host "results:   $resultRoot"
Write-Host ""

Write-Host "== build current harness =="
Invoke-Dotnet @('build', $currentProject, '-c', 'Release', '--nologo', '-v', 'q') '現行ベンチマークのビルド'

Write-Host "== generate corpora =="
$generateArguments = @('--generate', '--root', $corpusRoot)
if ($ForceCorpus) {
    $generateArguments += '--force'
}
if (-not [string]::IsNullOrWhiteSpace($Only)) {
    $generateArguments += @('--only', $Only)
}
Invoke-Harness $currentDll $generateArguments 'コーパス生成'

Write-Host ""
Write-Host "== prepare $BaselineTag baseline =="
if (Test-Path -LiteralPath $baselineRoot) {
    Remove-Item -LiteralPath $baselineRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $baselineRoot -Force | Out-Null

$baselineArchive = Join-Path $artifactRoot 'baseline-src.zip'
& git -C $repoRoot archive --format=zip --output=$baselineArchive $BaselineTag
if ($LASTEXITCODE -ne 0) {
    throw "git archive $BaselineTag が終了コード $LASTEXITCODE で失敗しました。"
}
Expand-Archive -LiteralPath $baselineArchive -DestinationPath $baselineRoot -Force
Remove-Item -LiteralPath $baselineArchive -Force

$baselineHarness = Join-Path $baselineRoot 'tests\compression-perf'
New-Item -ItemType Directory -Path $baselineHarness -Force | Out-Null
Copy-Item -Path (Join-Path $harnessRoot '*.cs'), (Join-Path $harnessRoot '*.csproj') -Destination $baselineHarness -Force

$baselineProject = Join-Path $baselineHarness 'Hodozip.CompressionPerf.csproj'
$baselineDll = Join-Path $baselineHarness 'bin\Release\net8.0\Hodozip.CompressionPerf.dll'

Write-Host "== build $BaselineTag harness =="
Invoke-Dotnet @('build', $baselineProject, '-c', 'Release', '--nologo', '-v', 'q') 'ベースライン ベンチマークのビルド'

$commonArguments = @(
    '--root', $corpusRoot,
    '--iterations', $Iterations.ToString(),
    '--warmup', $Warmup.ToString()
)
if (-not [string]::IsNullOrWhiteSpace($Only)) {
    $commonArguments += @('--only', $Only)
}

$baselineJson = Join-Path $resultRoot "baseline-$BaselineTag.json"
$currentJson = Join-Path $resultRoot 'current.json'
$comparisonPath = Join-Path $resultRoot 'comparison.md'

Write-Host ""
Write-Host "== measure $BaselineTag =="
Invoke-Harness $baselineDll (@('--label', "baseline-$BaselineTag", '--out', $baselineJson) + $commonArguments) 'ベースライン計測'

Write-Host ""
Write-Host "== measure current =="
Invoke-Harness $currentDll (@('--label', 'current-worktree', '--out', $currentJson) + $commonArguments) '現行計測'

Write-Host ""
Write-Host "== compare and evaluate gates =="
& dotnet $currentDll --compare $baselineJson $currentJson --out $comparisonPath
$gateExit = $LASTEXITCODE

Write-Host ""
Write-Host "baseline report:   $baselineJson"
Write-Host "current report:    $currentJson"
Write-Host "comparison report: $comparisonPath"
if ($gateExit -ne 0) {
    Write-Host "RESULT: gates FAILED - do not release." -ForegroundColor Red
    exit $gateExit
}

Write-Host "RESULT: all gates passed." -ForegroundColor Green
exit 0
