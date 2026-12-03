# Hodozip MSIX ビルドスクリプト。
#
# Phase 1 の unpackaged publish をそのままステージングし、Windows SDK の
# MakeAppx / SignTool で MSIX を作る。単一プロジェクト MSIX 化は行わないため、
# 通常の zip 配布と publish の挙動は変わらない。
#
# Usage:
#   pwsh -File packaging/build-msix.ps1
#   pwsh -File packaging/build-msix.ps1 -InstallTrustedCertificate
#   pwsh -File packaging/build-msix.ps1 -Store -InstallTrustedCertificate
#
# 署名にはローカルテスト用の自己署名証明書を使う。証明書の Subject は
# Package.appxmanifest.template の Publisher (CN=Ren9618) と一致させる。
#
# -Store は Microsoft Store 提出用のパッケージを生成する。提出用 MSIX は
# 未署名のまま出力し、ローカル インストール検証用に Store の Publisher と
# Subject が一致する開発証明書で署名したコピーも出力する。既定値と引数なし
# の動作は GitHub 配布用のまま変えない。

[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Platform = 'x64',
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\msix'),
    [string]$CertificatePath = (Join-Path $PSScriptRoot '..\artifacts\msix\certs\Hodozip-Test.pfx'),
    [string]$CertificateCerPath = (Join-Path $PSScriptRoot '..\artifacts\msix\certs\Hodozip-Test.cer'),
    [string]$CertificatePassword = 'HodozipTestCert!',
    [switch]$SkipPublish,
    [switch]$RecreateCertificate,
    [switch]$InstallTrustedCertificate,
    [switch]$Store
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$propsPath = Join-Path $repoRoot 'Directory.Build.props'
$templatePath = Join-Path $PSScriptRoot 'Package.appxmanifest.template'
$appProject = Join-Path $repoRoot 'src\Hodozip\Hodozip.csproj'
$comProject = Join-Path $repoRoot 'src\Hodozip.ContextMenu\Hodozip.ContextMenu.vcxproj'
$comDll = Join-Path $repoRoot 'src\Hodozip.ContextMenu\bin\x64\Release\Hodozip.ContextMenu.dll'

# Microsoft Store (Partner Center) で割り当てられた固定値。変更しないこと。
$storeIdentityName = 'EB763167.Hodozip'
$storePublisher = 'CN=4CAB5C97-9FC4-4906-865F-70173DA790F1'
$storePublisherDisplayName = 'レイノワークス'
$storePackageFamilyName = 'EB763167.Hodozip_2c1e9qmba35g0'
$storeRootSubject = 'CN=Hodozip Store Development Root'
$storeId = '9N60RFV2PC85'

if (-not (Test-Path $propsPath)) {
    throw "Directory.Build.props が見つかりません: $propsPath"
}

if (-not (Test-Path $templatePath)) {
    throw "MSIX マニフェストテンプレートが見つかりません: $templatePath"
}

# MSBuild で評価した値を使う。Directory.Build.props の
# HodozipPackageVersion は $(HodozipVersion).0 と定義されているため、
# XML をそのまま読むとプロパティ式が残ってしまう。
$versionJson = (& dotnet msbuild $appProject -getProperty:HodozipVersion,HodozipPackageVersion -nologo | Out-String)
if ($LASTEXITCODE -ne 0) {
    throw "バージョン情報の取得に失敗しました (exit $LASTEXITCODE)。"
}

$versionProperties = $versionJson | ConvertFrom-Json
$version = [string]$versionProperties.Properties.HodozipVersion
$packageVersion = [string]$versionProperties.Properties.HodozipPackageVersion

if ([string]::IsNullOrWhiteSpace($version) -or [string]::IsNullOrWhiteSpace($packageVersion)) {
    throw 'Directory.Build.props に HodozipVersion / HodozipPackageVersion がありません。'
}

$resolvedOutput = [System.IO.Path]::GetFullPath($OutputDirectory)
$publishDirectory = Join-Path $resolvedOutput 'publish'
$stagingDirectory = if ($Store) {
    Join-Path $resolvedOutput 'staging-store'
} else {
    Join-Path $resolvedOutput 'staging'
}
$manifestPath = Join-Path $stagingDirectory 'AppxManifest.xml'
$msixPath = if ($Store) {
    Join-Path $resolvedOutput "Hodozip-$version-store.msix"
} else {
    Join-Path $resolvedOutput "Hodozip-$version.msix"
}
$signedMsixPath = if ($Store) {
    Join-Path $resolvedOutput "Hodozip-$version-store-test-signed.msix"
} else {
    $msixPath
}
$certificatePath = [System.IO.Path]::GetFullPath($CertificatePath)
$certificateCerPath = [System.IO.Path]::GetFullPath($CertificateCerPath)
$certificateDirectory = Split-Path -Parent $certificatePath
$storeCertificatePath = Join-Path $certificateDirectory 'Hodozip-Store-Test.pfx'
$storeCertificateCerPath = Join-Path $certificateDirectory 'Hodozip-Store-Test.cer'
$storeRootCertificateCerPath = Join-Path $certificateDirectory 'Hodozip-Store-Root.cer'

New-Item -ItemType Directory -Path $resolvedOutput -Force | Out-Null
New-Item -ItemType Directory -Path $certificateDirectory -Force | Out-Null

function Find-WindowsSdkTool {
    param([string]$ToolName)

    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (-not (Test-Path $kitsRoot)) {
        throw "Windows SDK の bin フォルダーが見つかりません: $kitsRoot"
    }

    $sdkDirectories = Get-ChildItem -LiteralPath $kitsRoot -Directory |
        Where-Object { $_.Name -match '^10\.\d+' } |
        Sort-Object { [version]$_.Name } -Descending

    foreach ($directory in $sdkDirectories) {
        $candidate = Join-Path $directory.FullName "x64\$ToolName"
        if (Test-Path $candidate) {
            return $candidate
        }
    }

    throw "$ToolName が見つかりません。Windows 10/11 SDK をインストールしてください。"
}

function Find-MSBuild {
    $candidates = @(
        (Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe'),
        (Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe'),
        (Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe'),
        (Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe')
    )

    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $found = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find 'MSBuild\**\Bin\MSBuild.exe'
        if ($LASTEXITCODE -eq 0) {
            $candidates += @($found)
        }
    }

    foreach ($candidate in $candidates) {
        if (-not [string]::IsNullOrWhiteSpace($candidate) -and (Test-Path $candidate)) {
            return $candidate
        }
    }

    throw 'MSBuild.exe が見つかりません。Visual Studio 2022 の C++ ビルドツールをインストールしてください。'
}

function Get-TestCertificate {
    if ($RecreateCertificate) {
        Remove-Item -LiteralPath $certificatePath -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $certificateCerPath -Force -ErrorAction SilentlyContinue
    }

    if (Test-Path $certificatePath) {
        $existingPassword = ConvertTo-SecureString -String $CertificatePassword -Force -AsPlainText
        $existing = Get-PfxCertificate -FilePath $certificatePath -Password $existingPassword
        if ($existing.Subject -ne 'CN=Ren9618') {
            throw "既存の PFX の Subject が CN=Ren9618 ではありません: $($existing.Subject)"
        }

        Export-Certificate -Cert $existing -FilePath $certificateCerPath -Type CERT -Force | Out-Null
        return $existing
    }

    $certificate = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object {
            $_.Subject -eq 'CN=Ren9618' -and
            $_.HasPrivateKey -and
            $_.NotAfter -gt (Get-Date).AddDays(30)
        } |
        Sort-Object NotAfter -Descending |
        Select-Object -First 1

    if ($null -eq $certificate) {
        Write-Host '自己署名テスト証明書を作成しています (CN=Ren9618)...'
        $certificate = New-SelfSignedCertificate `
            -Type Custom `
            -Subject 'CN=Ren9618' `
            -KeyUsage DigitalSignature `
            -FriendlyName 'Hodozip Local Test Code Signing' `
            -CertStoreLocation 'Cert:\CurrentUser\My' `
            -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}') `
            -NotAfter (Get-Date).AddYears(3)
    }

    $securePassword = ConvertTo-SecureString -String $CertificatePassword -Force -AsPlainText
    Export-PfxCertificate -Cert $certificate -FilePath $certificatePath -Password $securePassword -Force | Out-Null
    Export-Certificate -Cert $certificate -FilePath $certificateCerPath -Type CERT -Force | Out-Null
    return $certificate
}

function Get-PublisherHash {
    param([Parameter(Mandatory = $true)][string]$Publisher)

    # PackageFamilyName の 13 文字は、Publisher (UTF-16LE) の SHA-256 先頭
    # 8 バイトを 1 ビット右パディングして Crockford Base32 で符号化したもの。
    $encodingTable = '0123456789ABCDEFGHJKMNPQRSTVWXYZ'
    $bytes = [System.Text.Encoding]::Unicode.GetBytes($Publisher)
    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha256.ComputeHash($bytes)
    } finally {
        $sha256.Dispose()
    }

    $binary = [System.Text.StringBuilder]::new()
    foreach ($value in $hash[0..7]) {
        [void]$binary.Append([Convert]::ToString($value, 2).PadLeft(8, '0'))
    }
    [void]$binary.Append('0')

    $binaryText = $binary.ToString()
    $result = [System.Text.StringBuilder]::new()
    for ($index = 0; $index -lt $binaryText.Length; $index += 5) {
        $value = [Convert]::ToInt32($binaryText.Substring($index, 5), 2)
        [void]$result.Append($encodingTable[$value])
    }

    return $result.ToString().ToLowerInvariant()
}

function Get-StoreTestCertificates {
    if ($RecreateCertificate) {
        Remove-Item -LiteralPath $storeCertificatePath -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $storeCertificateCerPath -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $storeRootCertificateCerPath -Force -ErrorAction SilentlyContinue

        Get-ChildItem Cert:\CurrentUser\My |
            Where-Object {
                $_.Subject -eq $storeRootSubject -or
                ($_.Subject -eq $storePublisher -and $_.Issuer -eq $storeRootSubject)
            } |
            Remove-Item -Force
    }

    $root = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object {
            $_.Subject -eq $storeRootSubject -and
            $_.HasPrivateKey -and
            $_.NotAfter -gt (Get-Date).AddDays(30)
        } |
        Sort-Object NotAfter -Descending |
        Select-Object -First 1

    if ($null -eq $root) {
        Write-Host "Store 検証用の開発ルート証明書を作成しています ($storeRootSubject)..."
        $root = New-SelfSignedCertificate `
            -Type Custom `
            -Subject $storeRootSubject `
            -FriendlyName 'Hodozip Store Development Root (not for production)' `
            -CertStoreLocation 'Cert:\CurrentUser\My' `
            -HashAlgorithm SHA256 `
            -KeyAlgorithm RSA `
            -KeyLength 2048 `
            -KeyUsage CertSign,CRLSign `
            -KeyExportPolicy Exportable `
            -TextExtension @('2.5.29.19={text}ca=true&pathlength=1') `
            -NotAfter (Get-Date).AddYears(3)
    }

    $certificate = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object {
            $_.Subject -eq $storePublisher -and
            $_.Issuer -eq $root.Subject -and
            $_.HasPrivateKey -and
            $_.NotAfter -gt (Get-Date).AddDays(30) -and
            ($_.EnhancedKeyUsageList.ObjectId -contains '1.3.6.1.5.5.7.3.3')
        } |
        Sort-Object NotAfter -Descending |
        Select-Object -First 1

    if ($null -eq $certificate) {
        Write-Host "Store 検証用の署名証明書を作成しています ($storePublisher)..."
        $certificate = New-SelfSignedCertificate `
            -Type CodeSigningCert `
            -Subject $storePublisher `
            -FriendlyName 'Hodozip Store Development Signing (not for production)' `
            -Signer $root `
            -CertStoreLocation 'Cert:\CurrentUser\My' `
            -HashAlgorithm SHA256 `
            -KeyAlgorithm RSA `
            -KeyLength 2048 `
            -KeyUsage DigitalSignature `
            -KeyExportPolicy Exportable `
            -NotAfter (Get-Date).AddYears(3)
    }

    if ($certificate.Subject -ne $storePublisher) {
        throw "Store 検証用証明書の Subject が Store Publisher と一致しません: $($certificate.Subject)"
    }
    if ($certificate.Issuer -ne $root.Subject) {
        throw "Store 検証用証明書が開発ルート証明書から発行されていません: $($certificate.Issuer)"
    }

    $securePassword = ConvertTo-SecureString -String $CertificatePassword -Force -AsPlainText
    Export-PfxCertificate -Cert $certificate -FilePath $storeCertificatePath -Password $securePassword -Force | Out-Null
    Export-Certificate -Cert $certificate -FilePath $storeCertificateCerPath -Type CERT -Force | Out-Null
    Export-Certificate -Cert $root -FilePath $storeRootCertificateCerPath -Type CERT -Force | Out-Null

    return [pscustomobject]@{
        Certificate = $certificate
        Root = $root
    }
}

function Replace-ManifestValue {
    param(
        [Parameter(Mandatory = $true)][string]$Text,
        [Parameter(Mandatory = $true)][string]$OldValue,
        [Parameter(Mandatory = $true)][string]$NewValue,
        [Parameter(Mandatory = $true)][string]$Label
    )

    $count = ([regex]::Matches($Text, [regex]::Escape($OldValue))).Count
    if ($count -ne 1) {
        throw "MSIX マニフェストの $Label を一意に置換できませんでした (検出数: $count)。"
    }

    return $Text.Replace($OldValue, $NewValue)
}

$makeAppx = Find-WindowsSdkTool -ToolName 'makeappx.exe'
$signTool = Find-WindowsSdkTool -ToolName 'signtool.exe'
$msbuild = Find-MSBuild

Write-Host "Hodozip $version (MSIX $packageVersion) をビルドします。"
Write-Host "  MakeAppx: $makeAppx"
Write-Host "  SignTool: $signTool"
Write-Host "  MSBuild:  $msbuild"

if (-not $SkipPublish) {
    Write-Host ''
    Write-Host '=== unpackaged publish ==='
    Remove-Item -LiteralPath $publishDirectory -Recurse -Force -ErrorAction SilentlyContinue
    & dotnet publish $appProject -c $Configuration -p:Platform=$Platform -r win-x64 --self-contained true -o $publishDirectory
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish が失敗しました (exit $LASTEXITCODE)。"
    }
}

$requiredPublishFiles = @(
    (Join-Path $publishDirectory 'Hodozip.exe'),
    (Join-Path $publishDirectory 'Hodozip.dll'),
    (Join-Path $publishDirectory 'Hodozip.pri'),
    (Join-Path $publishDirectory 'AboutWindow.xbf')
)

foreach ($required in $requiredPublishFiles) {
    if (-not (Test-Path $required)) {
        throw "publish 出力に必要なファイルがありません: $required"
    }
}

Write-Host ''
Write-Host '=== Windows 11 コンテキストメニュー COM DLL ==='
& $msbuild $comProject /p:Configuration=Release /p:Platform=x64 /m /v:minimal
if ($LASTEXITCODE -ne 0) {
    throw "COM DLL のビルドが失敗しました (exit $LASTEXITCODE)。"
}

if (-not (Test-Path $comDll)) {
    throw "COM DLL が見つかりません: $comDll"
}

# unpackaged zip 版でも従来型メニューを登録できるよう、publish 出力へ同梱する。
Copy-Item -LiteralPath $comDll -Destination (Join-Path $publishDirectory 'Hodozip.ContextMenu.dll') -Force

Write-Host ''
Write-Host '=== MSIX ステージング ==='
Remove-Item -LiteralPath $stagingDirectory -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Path $stagingDirectory -Force | Out-Null
Copy-Item -Path (Join-Path $publishDirectory '*') -Destination $stagingDirectory -Recurse -Force
Copy-Item -LiteralPath $comDll -Destination $stagingDirectory -Force

# パッケージ化された WinUI 3 アプリはルートの resources.pri を読み込む。
# unpackaged publish は Hodozip.pri を出力するため、MSIX ステージングでは
# 同じ内容を resources.pri としても配置する（Hodozip.pri はそのまま残す）。
$appPriPath = Join-Path $stagingDirectory 'Hodozip.pri'
if (-not (Test-Path -LiteralPath $appPriPath)) {
    throw "publish 出力に Hodozip.pri がありません: $appPriPath"
}
Copy-Item -LiteralPath $appPriPath -Destination (Join-Path $stagingDirectory 'resources.pri') -Force

& (Join-Path $PSScriptRoot 'generate-assets.ps1') -OutputDirectory (Join-Path $stagingDirectory 'Assets')
if ($LASTEXITCODE -ne 0) {
    throw "MSIX アセットの生成が失敗しました (exit $LASTEXITCODE)。"
}

$manifestText = Get-Content -LiteralPath $templatePath -Raw
$manifestText = $manifestText.Replace('{{PACKAGE_VERSION}}', $packageVersion)

if ($Store) {
    $manifestText = Replace-ManifestValue `
        -Text $manifestText `
        -OldValue 'Name="Ren9618.Hodozip"' `
        -NewValue "Name=`"$storeIdentityName`"" `
        -Label 'Identity Name'
    $manifestText = Replace-ManifestValue `
        -Text $manifestText `
        -OldValue 'Publisher="CN=Ren9618"' `
        -NewValue "Publisher=`"$storePublisher`"" `
        -Label 'Publisher'
    $manifestText = Replace-ManifestValue `
        -Text $manifestText `
        -OldValue '<PublisherDisplayName>Ren9618</PublisherDisplayName>' `
        -NewValue "<PublisherDisplayName>$storePublisherDisplayName</PublisherDisplayName>" `
        -Label 'PublisherDisplayName'
}

if ($manifestText -match '\{\{') {
    throw 'MSIX マニフェストに未置換のプレースホルダーが残っています。'
}

[xml]$manifest = $manifestText
if ($Store) {
    $identity = $manifest.Package.Identity
    if ($identity.Name -ne $storeIdentityName) {
        throw "Store 用マニフェストの Identity Name が一致しません: $($identity.Name)"
    }
    if ($identity.Publisher -ne $storePublisher) {
        throw "Store 用マニフェストの Publisher が一致しません: $($identity.Publisher)"
    }
    if ($manifest.Package.Properties.PublisherDisplayName -ne $storePublisherDisplayName) {
        throw "Store 用マニフェストの PublisherDisplayName が一致しません: $($manifest.Package.Properties.PublisherDisplayName)"
    }

    $computedPackageFamilyName = "${storeIdentityName}_$(Get-PublisherHash -Publisher $storePublisher)"
    if ($computedPackageFamilyName -ne $storePackageFamilyName) {
        throw "Store 用マニフェストから算出した PFN が割り当て値と一致しません: $computedPackageFamilyName (期待値: $storePackageFamilyName)"
    }

    Write-Host "  Store Identity: $storeIdentityName / $storePublisher / $storePublisherDisplayName"
    Write-Host "  Store PFN:      $storePackageFamilyName"
}
[System.IO.File]::WriteAllText($manifestPath, $manifestText, [System.Text.UTF8Encoding]::new($false))

Write-Host ''
Write-Host '=== MakeAppx ==='
Remove-Item -LiteralPath $msixPath -Force -ErrorAction SilentlyContinue
& $makeAppx pack /d $stagingDirectory /p $msixPath /o
if ($LASTEXITCODE -ne 0) {
    throw "MakeAppx が失敗しました (exit $LASTEXITCODE)。"
}

if (-not (Test-Path $msixPath)) {
    throw "MSIX が生成されませんでした: $msixPath"
}

if ($Store) {
    $unsignedSignature = Get-AuthenticodeSignature -LiteralPath $msixPath
    if ($unsignedSignature.Status -ne 'NotSigned') {
        throw "Store 提出用 MSIX が未署名ではありません: $($unsignedSignature.Status)"
    }
    Write-Host '  提出用 MSIX は未署名です。'
}

Write-Host ''
Write-Host '=== 署名証明書 ==='
if ($Store) {
    $storeCertificates = Get-StoreTestCertificates
    $certificate = $storeCertificates.Certificate
    $storeRootCertificate = $storeCertificates.Root
    Write-Host "  Subject:    $($certificate.Subject)"
    Write-Host "  Issuer:     $($certificate.Issuer)"
    Write-Host "  Thumbprint: $($certificate.Thumbprint)"
    Write-Host "  CER:        $storeCertificateCerPath"
    Write-Host "  Root CER:   $storeRootCertificateCerPath"
} else {
    $certificate = Get-TestCertificate
    Write-Host "  Subject:    $($certificate.Subject)"
    Write-Host "  Thumbprint: $($certificate.Thumbprint)"
    Write-Host "  CER:        $certificateCerPath"
}

if ($InstallTrustedCertificate) {
    $certutilPath = Join-Path $env:SystemRoot 'System32\certutil.exe'
    if ($Store) {
        # Store 検証用は開発ルート証明書を信頼する。AppX Deployment Service は
        # SYSTEM で動作するため、LocalMachine\Root と TrustedPeople の両方に登録する。
        $temporaryCerPath = Join-Path ([System.IO.Path]::GetTempPath()) ('Hodozip-Store-Root-' + [Guid]::NewGuid().ToString('N') + '.cer')
        Copy-Item -LiteralPath $storeRootCertificateCerPath -Destination $temporaryCerPath -Force
        try {
            foreach ($storeName in @('Root', 'TrustedPeople')) {
                $elevated = Start-Process -FilePath $certutilPath `
                    -ArgumentList @('-addstore', '-f', $storeName, $temporaryCerPath) `
                    -Verb RunAs -Wait -PassThru
                if ($elevated.ExitCode -ne 0) {
                    throw "証明書のインポートに失敗しました ($storeName, exit $($elevated.ExitCode))。管理者権限で次を実行してください: certutil -addstore -f $storeName `"$temporaryCerPath`""
                }
            }
        } finally {
            Remove-Item -LiteralPath $temporaryCerPath -Force -ErrorAction SilentlyContinue
        }

        Write-Host '  Store 検証用ルート証明書を LocalMachine\Root と LocalMachine\TrustedPeople にインポートしました。'
    } else {
        # AppX Deployment Service は SYSTEM で動作するため、CurrentUser ではなく
        # LocalMachine\TrustedPeople への登録が必要。管理者権限で certutil を実行する。
        $temporaryCerPath = Join-Path ([System.IO.Path]::GetTempPath()) 'Hodozip-Test.cer'
        Copy-Item -LiteralPath $certificateCerPath -Destination $temporaryCerPath -Force

        $elevated = Start-Process -FilePath $certutilPath `
            -ArgumentList @('-addstore', '-f', 'TrustedPeople', $temporaryCerPath) `
            -Verb RunAs -Wait -PassThru

        if ($elevated.ExitCode -ne 0) {
            throw "証明書のインポートに失敗しました (exit $($elevated.ExitCode))。管理者権限のコマンドプロンプトで次を実行してください: certutil -addstore -f TrustedPeople `"$temporaryCerPath`""
        }

        Write-Host '  証明書を LocalMachine\TrustedPeople にインポートしました。'
    }
}

Write-Host ''
Write-Host '=== SignTool ==='
$signedTarget = if ($Store) { $signedMsixPath } else { $msixPath }

if ($Store) {
    # 提出用の未署名 MSIX はそのまま残し、検証用コピーだけに署名する。
    Remove-Item -LiteralPath $signedMsixPath -Force -ErrorAction SilentlyContinue
    Copy-Item -LiteralPath $msixPath -Destination $signedMsixPath -Force
    & $signTool sign /fd SHA256 /sha1 $certificate.Thumbprint /d 'Hodozip' $signedMsixPath
} else {
    & $signTool sign /fd SHA256 /f $certificatePath /p $CertificatePassword /d 'Hodozip' $msixPath
}

if ($LASTEXITCODE -ne 0) {
    throw "SignTool の署名が失敗しました (exit $LASTEXITCODE)。"
}

$signature = Get-AuthenticodeSignature -LiteralPath $signedTarget
Write-Host "  署名状態: $($signature.Status)"
if ($signature.Status -ne 'Valid' -and $signature.Status -ne 'UnknownError') {
    throw "MSIX の署名状態が不正です: $($signature.Status)"
}

$hash = (Get-FileHash -LiteralPath $msixPath -Algorithm SHA256).Hash
$size = (Get-Item -LiteralPath $msixPath).Length

if ($Store) {
    $signedHash = (Get-FileHash -LiteralPath $signedMsixPath -Algorithm SHA256).Hash
    $signedSize = (Get-Item -LiteralPath $signedMsixPath).Length

    Write-Host ''
    Write-Host 'Store 用 MSIX のビルドが完了しました。'
    Write-Host "  提出用 (未署名):       $msixPath"
    Write-Host "    Size:   $size bytes"
    Write-Host "    SHA256: $hash"
    Write-Host "  検証用 (test-signed): $signedMsixPath"
    Write-Host "    Size:   $signedSize bytes"
    Write-Host "    SHA256: $signedHash"
    Write-Host "  Identity: Name=$storeIdentityName Publisher=$storePublisher Version=$packageVersion"
    Write-Host "  PublisherDisplayName: $storePublisherDisplayName"
    Write-Host "  PFN:      $storePackageFamilyName"
    Write-Host "  Store ID: $storeId"
    Write-Host "  CER:      $storeCertificateCerPath"
    Write-Host "  RootCER:  $storeRootCertificateCerPath"
} else {
    Write-Host ''
    Write-Host 'MSIX のビルドが完了しました。'
    Write-Host "  Path:    $msixPath"
    Write-Host "  Size:    $size bytes"
    Write-Host "  SHA256:  $hash"
    Write-Host "  Identity: Name=Ren9618.Hodozip Publisher=CN=Ren9618 Version=$packageVersion"
    Write-Host "  CER:     $certificateCerPath"
}
