# Hodozip update E2E (main window + extraction / compression launch paths).
# Usage: pwsh -File tests/e2e/run-update-e2e.ps1 [-ExePath <Hodozip.exe>]
#
# Verifies the daily throttle, the startup-check toggle, and the default ON
# behaviour using the real settings file and a normal unpackaged app launch.
# Also verifies that extraction / compression launches perform the shared daily
# check, show the update toast at most once per version per day, and respect the
# skipped version and the disabled setting. A loopback mock API keeps the test
# independent of GitHub. Version detection, skip policy and digest verification
# are also covered by the mocked unit tests in Hodozip.Core.Tests.

param(
    [string]$ExePath
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $ExePath = Join-Path $repoRoot 'src\Hodozip\bin\x64\Release\net8.0-windows10.0.19041.0\win-x64\Hodozip.exe'
}

$exePath = [System.IO.Path]::GetFullPath($ExePath)
$workRoot = Join-Path $env:TEMP 'HodozipUpdateE2E'
$settingsDirectory = Join-Path $env:LOCALAPPDATA 'Hodozip'
$settingsPath = Join-Path $settingsDirectory 'settings.json'
$toastLogPath = Join-Path $workRoot 'toast.log'
$serverScript = Join-Path $PSScriptRoot 'mock-update-server.ps1'
$mockTag = 'v99.0.0'

if (-not (Test-Path -LiteralPath $exePath)) {
    throw "Hodozip.exe が見つかりません。先に Release x64 ビルドを実行してください: $exePath"
}

$settingsBackup = $null
$hadSettings = $false
if (Test-Path -LiteralPath $settingsPath) {
    $settingsBackup = Get-Content -LiteralPath $settingsPath -Raw
    $hadSettings = $true
}

function Write-SettingsJson {
    param([string]$Json)
    New-Item -ItemType Directory -Path $settingsDirectory -Force | Out-Null
    Set-Content -LiteralPath $settingsPath -Value $Json -Encoding utf8 -NoNewline
}

function New-SettingsJson {
    param(
        [bool]$CheckForUpdates = $true,
        $LastUpdateCheckUtc = $null,
        $LastUpdateToastDate = $null,
        $LastUpdateToastVersion = $null,
        $SkippedUpdateVersion = $null
    )

    @{
        DestinationRule = 'SameAsArchive'
        OpenFolderAfterExtraction = $false
        CloseAfterAutoExtract = $true
        FolderCollisionPolicy = 'Merge'
        OverwritePolicy = 'Overwrite'
        CheckForUpdatesOnStartup = $CheckForUpdates
        LastUpdateCheckUtc = $LastUpdateCheckUtc
        LastUpdateToastDate = $LastUpdateToastDate
        LastUpdateToastVersion = $LastUpdateToastVersion
        SkippedUpdateVersion = $SkippedUpdateVersion
    } | ConvertTo-Json
}

function Start-And-CloseHodozip {
    param([int]$HoldSeconds = 4)

    $process = Start-Process -FilePath $exePath -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while (-not $process.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        $process.Refresh()
        if ($process.MainWindowTitle -eq 'Hodozip') {
            break
        }
        Start-Sleep -Milliseconds 200
    }

    if ($process.HasExited -or $process.MainWindowTitle -ne 'Hodozip') {
        try { $process.Kill($true) } catch { }
        throw "E2E 失敗: Hodozip ウィンドウを確認できませんでした（タイトル: '$($process.MainWindowTitle)'）。"
    }

    Start-Sleep -Seconds $HoldSeconds
    $null = $process.CloseMainWindow()
    if (-not $process.WaitForExit(15000)) {
        try { $process.Kill($true) } catch { }
        throw 'E2E 失敗: Hodozip のウィンドウを閉じてもプロセスが終了しませんでした。'
    }
}

function Invoke-ExtractionForUpdate {
    param([string]$ArchivePath)

    $process = Start-Process -FilePath $exePath -ArgumentList ('"' + $ArchivePath + '"') -PassThru
    if (-not $process.WaitForExit(30000)) {
        try { $process.Kill($true) } catch { }
        throw "E2E 失敗: 解凍が 30 秒以内に完了しませんでした: $ArchivePath"
    }

    if ($process.ExitCode -ne 0) {
        throw "E2E 失敗: 解凍の終了コードが $($process.ExitCode) でした: $ArchivePath"
    }
}

function Read-ToastLog {
    if (-not (Test-Path -LiteralPath $toastLogPath)) {
        return ''
    }

    return (Get-Content -LiteralPath $toastLogPath -Raw -ErrorAction SilentlyContinue)
}

$server = $null
$readyFile = Join-Path $workRoot 'mock-server.ready'
$oldUpdateApiUrl = $env:HODOZIP_UPDATE_API_URL
$oldToastLog = $env:HODOZIP_UPDATE_TOAST_LOG

try {
    Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Path $workRoot | Out-Null

    $probe = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
    $probe.Start()
    $port = ([System.Net.IPEndPoint]$probe.LocalEndpoint).Port
    $probe.Stop()

    $server = Start-Process -FilePath (Get-Command pwsh).Source -ArgumentList @(
        '-NoLogo',
        '-NoProfile',
        '-NonInteractive',
        '-File',
        ('"' + $serverScript + '"'),
        '-Port',
        $port,
        '-ReadyFile',
        ('"' + $readyFile + '"'),
        '-TagName',
        $mockTag
    ) -PassThru -WindowStyle Hidden

    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while (-not (Test-Path -LiteralPath $readyFile) -and [DateTime]::UtcNow -lt $deadline) {
        if ($server.HasExited) {
            throw "E2E 失敗: モック更新 API が起動しませんでした (exit $($server.ExitCode))。"
        }
        Start-Sleep -Milliseconds 100
    }
    if (-not (Test-Path -LiteralPath $readyFile)) {
        throw 'E2E 失敗: モック更新 API の準備ができませんでした。'
    }

    $env:HODOZIP_UPDATE_API_URL = "http://127.0.0.1:$port/latest"
    $env:HODOZIP_UPDATE_TOAST_LOG = $toastLogPath

    Write-Host '=== U1: 前回チェックから 1 日未満なら再チェックしない ==='
    $recent = [DateTimeOffset]::UtcNow.AddHours(-1).ToString('o')
    Write-SettingsJson -Json (New-SettingsJson -LastUpdateCheckUtc $recent)
    $before = Get-Content -LiteralPath $settingsPath -Raw
    Start-And-CloseHodozip -HoldSeconds 4
    $after = Get-Content -LiteralPath $settingsPath -Raw
    if ($before -ne $after) {
        throw 'E2E 失敗: 1 日以内の起動で settings.json が変更されました（更新確認が間引きされていません）。'
    }
    Write-Host '  OK: 1 日以内の起動では LastUpdateCheckUtc が変更されない'

    Write-Host '=== U2: 設定トグル OFF なら更新確認しない ==='
    Write-SettingsJson -Json (New-SettingsJson -CheckForUpdates $false)
    $before = Get-Content -LiteralPath $settingsPath -Raw
    Start-And-CloseHodozip -HoldSeconds 4
    $after = Get-Content -LiteralPath $settingsPath -Raw
    if ($before -ne $after) {
        throw 'E2E 失敗: 更新確認が OFF なのに settings.json が変更されました。'
    }
    Write-Host '  OK: トグル OFF では LastUpdateCheckUtc が書き込まれない'

    Write-Host '=== U3: 未設定時は既定で更新確認が ON ==='
    Write-SettingsJson -Json (New-SettingsJson)
    Start-And-CloseHodozip -HoldSeconds 6
    $saved = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    if ($saved.CheckForUpdatesOnStartup -ne $true) {
        throw "E2E 失敗: 未設定時の既定値が ON ではありません: '$($saved.CheckForUpdatesOnStartup)'"
    }
    if ($null -eq $saved.LastUpdateCheckUtc) {
        throw 'E2E 失敗: 既定 ON の初回起動で更新確認が記録されませんでした。'
    }
    Write-Host "  OK: 既定 ON で LastUpdateCheckUtc = $($saved.LastUpdateCheckUtc)"

    $archiveDirectory = Join-Path $workRoot 'archive'
    New-Item -ItemType Directory -Path $archiveDirectory | Out-Null
    Set-Content -LiteralPath (Join-Path $archiveDirectory 'hello.txt') -Value 'update toast' -Encoding utf8
    $archivePath = Join-Path $workRoot 'update.zip'
    Compress-Archive -LiteralPath (Join-Path $archiveDirectory 'hello.txt') -DestinationPath $archivePath -CompressionLevel Optimal
    $today = (Get-Date).ToString('yyyy-MM-dd')

    Write-Host '=== U4: 解凍起動でも更新確認し、トーストを 1 回記録する ==='
    Remove-Item -LiteralPath $toastLogPath -Force -ErrorAction SilentlyContinue
    Write-SettingsJson -Json (New-SettingsJson -CheckForUpdates $true)
    Invoke-ExtractionForUpdate -ArchivePath $archivePath
    $saved = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    if ($null -eq $saved.LastUpdateCheckUtc) {
        throw 'E2E 失敗: 解凍起動で更新確認が記録されませんでした。'
    }
    if ($saved.LastUpdateToastDate -ne $today) {
        throw "E2E 失敗: トースト日付が $today ではありません: '$($saved.LastUpdateToastDate)'"
    }
    if ($saved.LastUpdateToastVersion -ne '99.0.0') {
        throw "E2E 失敗: トースト バージョンが 99.0.0 ではありません: '$($saved.LastUpdateToastVersion)'"
    }
    $toastLog = Read-ToastLog
    if ([string]::IsNullOrWhiteSpace($toastLog) -or -not $toastLog.Contains('99.0.0')) {
        throw 'E2E 失敗: 解凍起動で更新トーストが記録されませんでした。'
    }
    Write-Host "  OK: 解凍起動で確認 + トースト記録 ($today / 99.0.0)"

    Write-Host '=== U5: 同じバージョンは同じ日に再度トーストしない ==='
    Remove-Item -LiteralPath $toastLogPath -Force -ErrorAction SilentlyContinue
    Write-SettingsJson -Json (New-SettingsJson -LastUpdateToastDate $today -LastUpdateToastVersion '99.0.0')
    Invoke-ExtractionForUpdate -ArchivePath $archivePath
    $saved = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    if ($null -eq $saved.LastUpdateCheckUtc) {
        throw 'E2E 失敗: 2 回目の解凍起動で更新確認が実行されていません。'
    }
    if (-not [string]::IsNullOrWhiteSpace((Read-ToastLog))) {
        throw 'E2E 失敗: 同じバージョンなのに同じ日へトーストが再記録されました。'
    }
    Write-Host '  OK: 確認は実行されたがトーストは再記録されない'

    Write-Host '=== U6: スキップしたバージョンはトーストしない ==='
    Remove-Item -LiteralPath $toastLogPath -Force -ErrorAction SilentlyContinue
    Write-SettingsJson -Json (New-SettingsJson -SkippedUpdateVersion '99.0.0')
    Invoke-ExtractionForUpdate -ArchivePath $archivePath
    $saved = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    if ($null -eq $saved.LastUpdateCheckUtc) {
        throw 'E2E 失敗: スキップ設定でも更新確認自体が実行されていません。'
    }
    if (-not [string]::IsNullOrWhiteSpace((Read-ToastLog))) {
        throw 'E2E 失敗: スキップしたバージョンのトーストが記録されました。'
    }
    Write-Host '  OK: スキップ済みバージョンはトーストされない'

    Write-Host '=== U7: 更新確認 OFF は解凍起動でも確認しない ==='
    Remove-Item -LiteralPath $toastLogPath -Force -ErrorAction SilentlyContinue
    Write-SettingsJson -Json (New-SettingsJson -CheckForUpdates $false)
    Invoke-ExtractionForUpdate -ArchivePath $archivePath
    $saved = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    if ($null -ne $saved.LastUpdateCheckUtc) {
        throw 'E2E 失敗: 更新確認 OFF なのに解凍起動で LastUpdateCheckUtc が書き込まれました。'
    }
    if (-not [string]::IsNullOrWhiteSpace((Read-ToastLog))) {
        throw 'E2E 失敗: 更新確認 OFF なのにトーストが記録されました。'
    }
    Write-Host '  OK: 更新確認 OFF は解凍起動でも尊重される'

    Write-Host '=== U8: ヘッドレス圧縮起動でも更新確認とトーストを行う ==='
    Remove-Item -LiteralPath $toastLogPath -Force -ErrorAction SilentlyContinue
    Write-SettingsJson -Json (New-SettingsJson)
    $compressSource = Join-Path $workRoot 'compress-source.txt'
    $compressOutput = Join-Path $workRoot 'compress-output.zip'
    Set-Content -LiteralPath $compressSource -Value 'compress update toast' -Encoding utf8
    $process = Start-Process -FilePath $exePath -ArgumentList @(
        '--compress',
        ('"' + $compressSource + '"'),
        '--output',
        ('"' + $compressOutput + '"'),
        '--overwrite'
    ) -PassThru
    if (-not $process.WaitForExit(60000)) {
        try { $process.Kill($true) } catch { }
        throw 'E2E 失敗: ヘッドレス圧縮が 60 秒以内に完了しませんでした。'
    }
    if ($process.ExitCode -ne 0) {
        throw "E2E 失敗: ヘッドレス圧縮の終了コードが $($process.ExitCode) でした。"
    }
    if (-not (Test-Path -LiteralPath $compressOutput)) {
        throw "E2E 失敗: 圧縮ファイルが作成されませんでした: $compressOutput"
    }
    $saved = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    if ($null -eq $saved.LastUpdateCheckUtc) {
        throw 'E2E 失敗: 圧縮起動で更新確認が記録されませんでした。'
    }
    $toastLog = Read-ToastLog
    if ([string]::IsNullOrWhiteSpace($toastLog) -or -not $toastLog.Contains('99.0.0')) {
        throw 'E2E 失敗: 圧縮起動で更新トーストが記録されませんでした。'
    }
    Write-Host '  OK: 圧縮起動で確認 + トースト記録'

    Write-Host ''
    Write-Host 'アップデート E2E: すべて成功しました。'
}
finally {
    if ($server -and -not $server.HasExited) {
        Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue
    }

    if ($null -eq $oldUpdateApiUrl) {
        Remove-Item Env:HODOZIP_UPDATE_API_URL -ErrorAction SilentlyContinue
    }
    else {
        $env:HODOZIP_UPDATE_API_URL = $oldUpdateApiUrl
    }

    if ($null -eq $oldToastLog) {
        Remove-Item Env:HODOZIP_UPDATE_TOAST_LOG -ErrorAction SilentlyContinue
    }
    else {
        $env:HODOZIP_UPDATE_TOAST_LOG = $oldToastLog
    }

    if ($hadSettings) {
        Set-Content -LiteralPath $settingsPath -Value $settingsBackup -Encoding utf8 -NoNewline
    }
    elseif (Test-Path -LiteralPath $settingsPath) {
        Remove-Item -LiteralPath $settingsPath -Force
    }
}
