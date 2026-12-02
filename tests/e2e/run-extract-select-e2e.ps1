# Hodozip v0.8.1 extraction selection E2E.
# Usage: pwsh -File tests/e2e/run-extract-select-e2e.ps1 [-ExePath <Hodozip.exe>]
#
# Verifies that a single top-level extracted file is selected in Explorer, that an
# existing Explorer window for the destination is reused, and that multi-item /
# Hodozip-created-folder results still open the folder without selecting a file.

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
$workRoot = Join-Path $env:TEMP 'HodozipSelectE2E'
$settingsDirectory = Join-Path $env:LOCALAPPDATA 'Hodozip'
$settingsPath = Join-Path $settingsDirectory 'settings.json'

if (-not (Test-Path -LiteralPath $exePath)) {
    throw "Hodozip.exe が見つかりません。先に Release x64 ビルドを実行してください: $exePath"
}

Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class HodozipE2EWin32 {
    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
}
"@

function Get-ExplorerWindows {
    param([string]$FolderPath)

    $normalized = [System.IO.Path]::TrimEndingDirectorySeparator([System.IO.Path]::GetFullPath($FolderPath))
    $shell = New-Object -ComObject Shell.Application
    $matches = @()
    try {
        foreach ($window in $shell.Windows()) {
            try {
                $location = $window.Document.Folder.Self.Path
                if ([string]::IsNullOrEmpty($location)) {
                    continue
                }

                $windowPath = [System.IO.Path]::TrimEndingDirectorySeparator([System.IO.Path]::GetFullPath($location))
                if ([string]::Equals($windowPath, $normalized, [System.StringComparison]::OrdinalIgnoreCase)) {
                    $matches += $window
                }
            }
            catch {
                # エクスプローラー以外のシェル ウィンドウは対象外。
            }
        }
    }
    finally {
        [void][System.Runtime.InteropServices.Marshal]::ReleaseComObject($shell)
    }

    return $matches
}

function Get-SelectedFileNames {
    param($Window)

    $names = @()
    try {
        foreach ($item in $Window.Document.SelectedItems()) {
            $names += [string]$item.Path
        }
    }
    catch {
        return @()
    }

    return $names
}

function Close-TestExplorerWindows {
    param([string]$FolderPath)

    foreach ($window in Get-ExplorerWindows -FolderPath $FolderPath) {
        try {
            $handle = [IntPtr]([int]$window.HWND)
            # WM_CLOSE
            [HodozipE2EWin32]::PostMessage($handle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
        }
        catch {
        }
    }
}

function Wait-ExplorerWindow {
    param(
        [string]$FolderPath,
        [int]$TimeoutSeconds = 20
    )

    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        $windows = @(Get-ExplorerWindows -FolderPath $FolderPath)
        if ($windows.Count -gt 0) {
            return $windows
        }

        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)

    throw "E2E 失敗: エクスプローラー ウィンドウが見つかりません: $FolderPath"
}

function Invoke-ExtractionAndWait {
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

function Set-Settings {
    New-Item -ItemType Directory -Path $settingsDirectory -Force | Out-Null
    @{
        DestinationRule = 'SameAsArchive'
        OpenFolderAfterExtraction = $true
        CloseAfterAutoExtract = $true
        FolderCollisionPolicy = 'Merge'
        OverwritePolicy = 'Overwrite'
        CheckForUpdatesOnStartup = $false
    } | ConvertTo-Json | Set-Content -LiteralPath $settingsPath -Encoding utf8
}

$settingsBackup = $null
$hadSettings = $false
if (Test-Path -LiteralPath $settingsPath) {
    $settingsBackup = Get-Content -LiteralPath $settingsPath -Raw
    $hadSettings = $true
}

$openFolderLog = Join-Path $workRoot 'open-folder.log'
$oldOpenFolderLog = $env:HODOZIP_OPEN_FOLDER_LOG

try {
    Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Path $workRoot | Out-Null
    Set-Settings
    $env:HODOZIP_OPEN_FOLDER_LOG = $openFolderLog

    Write-Host '=== S1: 単一ファイルは選択した状態でフォルダを開く ==='
    $case1 = Join-Path $workRoot 'single'
    $payload1 = Join-Path $workRoot 'payload-single'
    New-Item -ItemType Directory -Path $case1, $payload1 -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $payload1 'sample.exe') -Value 'single file' -Encoding utf8
    Compress-Archive -LiteralPath (Join-Path $payload1 'sample.exe') -DestinationPath (Join-Path $case1 'single.zip') -CompressionLevel Optimal
    Close-TestExplorerWindows -FolderPath $case1
    Invoke-ExtractionAndWait -ArchivePath (Join-Path $case1 'single.zip')
    $windows1 = @(Wait-ExplorerWindow -FolderPath $case1)
    if ($windows1.Count -ne 1) {
        throw "E2E 失敗: 単一ファイル解凍後のウィンドウ数が 1 ではありません: $($windows1.Count)"
    }

    $selected1 = @(Get-SelectedFileNames -Window $windows1[0])
    $expected1 = [System.IO.Path]::GetFullPath((Join-Path $case1 'sample.exe'))
    if ($selected1.Count -ne 1 -or -not [string]::Equals($selected1[0], $expected1, [System.StringComparison]::OrdinalIgnoreCase)) {
        $branchLog = if (Test-Path -LiteralPath $openFolderLog) { Get-Content -LiteralPath $openFolderLog -Raw } else { '(no log)' }
        throw "E2E 失敗: 単一ファイルが選択されていません: '$($selected1 -join ', ')' / log: $branchLog"
    }
    Write-Host "  OK: $($windows1[0].Document.Folder.Self.Path) で $($selected1[0]) を選択"
    Close-TestExplorerWindows -FolderPath $case1

    Write-Host '=== S2: 既存ウィンドウを増やさず選択する ==='
    $case2 = Join-Path $workRoot 'reuse'
    $payload2 = Join-Path $workRoot 'payload-reuse'
    New-Item -ItemType Directory -Path $case2, $payload2 -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $payload2 'reuse.exe') -Value 'reuse file' -Encoding utf8
    Compress-Archive -LiteralPath (Join-Path $payload2 'reuse.exe') -DestinationPath (Join-Path $case2 'reuse.zip') -CompressionLevel Optimal
    Close-TestExplorerWindows -FolderPath $case2
    Start-Process -FilePath explorer.exe -ArgumentList ('"' + $case2 + '"')
    $beforeWindows = @(Wait-ExplorerWindow -FolderPath $case2)
    if ($beforeWindows.Count -ne 1) {
        throw "E2E 失敗: 事前に開いたウィンドウ数が 1 ではありません: $($beforeWindows.Count)"
    }

    Invoke-ExtractionAndWait -ArchivePath (Join-Path $case2 'reuse.zip')
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    $selected2 = @()
    $expected2 = [System.IO.Path]::GetFullPath((Join-Path $case2 'reuse.exe'))
    do {
        $windows2 = @(Get-ExplorerWindows -FolderPath $case2)
        if ($windows2.Count -gt 0) {
            $selected2 = @(Get-SelectedFileNames -Window $windows2[0])
        }
        if ($selected2.Count -eq 1 -and [string]::Equals($selected2[0], $expected2, [System.StringComparison]::OrdinalIgnoreCase)) {
            break
        }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)

    if ($windows2.Count -ne 1) {
        throw "E2E 失敗: 既存ウィンドウがあるのにウィンドウ数が $($windows2.Count) になりました。"
    }
    if ($selected2.Count -ne 1 -or -not [string]::Equals($selected2[0], $expected2, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "E2E 失敗: 既存ウィンドウでファイルが選択されていません: '$($selected2 -join ', ')'"
    }
    Write-Host '  OK: 既存ウィンドウ 1 枚のまま reuse.exe を選択'
    Close-TestExplorerWindows -FolderPath $case2

    Write-Host '=== S3: 最上位が複数ファイルならフォルダだけ開く ==='
    $case3 = Join-Path $workRoot 'multi'
    $payload3 = Join-Path $workRoot 'payload-multi'
    New-Item -ItemType Directory -Path $case3, $payload3 -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $payload3 'a.txt') -Value 'A' -Encoding utf8
    Set-Content -LiteralPath (Join-Path $payload3 'b.txt') -Value 'B' -Encoding utf8
    Compress-Archive -Path (Join-Path $payload3 '*') -DestinationPath (Join-Path $case3 'multi.zip') -CompressionLevel Optimal
    $multiDestination = Join-Path $case3 'multi'
    Close-TestExplorerWindows -FolderPath $multiDestination
    Invoke-ExtractionAndWait -ArchivePath (Join-Path $case3 'multi.zip')
    $windows3 = @(Wait-ExplorerWindow -FolderPath $multiDestination)
    $selected3 = @(Get-SelectedFileNames -Window $windows3[0])
    if ($selected3.Count -ne 0) {
        throw "E2E 失敗: 複数ファイルなのに選択されています: '$($selected3 -join ', ')'"
    }
    Write-Host "  OK: $multiDestination を選択なしで表示"
    Close-TestExplorerWindows -FolderPath $multiDestination

    Write-Host '=== S4: 単一トップ フォルダはそのフォルダを開く ==='
    $case4 = Join-Path $workRoot 'folder'
    $payload4 = Join-Path $workRoot 'payload-folder'
    New-Item -ItemType Directory -Path (Join-Path $payload4 'Top'), $case4 -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $payload4 'Top\a.txt') -Value 'A' -Encoding utf8
    Set-Content -LiteralPath (Join-Path $payload4 'Top\b.txt') -Value 'B' -Encoding utf8
    Compress-Archive -LiteralPath (Join-Path $payload4 'Top') -DestinationPath (Join-Path $case4 'folder.zip') -CompressionLevel Optimal
    $folderDestination = Join-Path $case4 'Top'
    Close-TestExplorerWindows -FolderPath $folderDestination
    Invoke-ExtractionAndWait -ArchivePath (Join-Path $case4 'folder.zip')
    $windows4 = @(Wait-ExplorerWindow -FolderPath $folderDestination)
    $selected4 = @(Get-SelectedFileNames -Window $windows4[0])
    if ($selected4.Count -ne 0) {
        throw "E2E 失敗: 単一トップ フォルダなのに選択されています: '$($selected4 -join ', ')'"
    }
    Write-Host "  OK: $folderDestination を選択なしで表示"
    Close-TestExplorerWindows -FolderPath $folderDestination

    Write-Host ''
    Write-Host '抽選選択 E2E: すべて成功しました。'
}
finally {
    foreach ($path in @(
        (Join-Path $workRoot 'single'),
        (Join-Path $workRoot 'reuse'),
        (Join-Path $workRoot 'multi\multi'),
        (Join-Path $workRoot 'folder\Top'))) {
        try { Close-TestExplorerWindows -FolderPath $path } catch { }
    }

    if ($null -eq $oldOpenFolderLog) {
        Remove-Item Env:HODOZIP_OPEN_FOLDER_LOG -ErrorAction SilentlyContinue
    }
    else {
        $env:HODOZIP_OPEN_FOLDER_LOG = $oldOpenFolderLog
    }

    if ($hadSettings) {
        Set-Content -LiteralPath $settingsPath -Value $settingsBackup -Encoding utf8 -NoNewline
    }
    elseif (Test-Path -LiteralPath $settingsPath) {
        Remove-Item -LiteralPath $settingsPath -Force
    }
}
