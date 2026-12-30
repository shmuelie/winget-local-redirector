<#
.SYNOPSIS
    Packages published WingetRedirector binaries into MSIX packages, .appxsym symbol archives,
    an .msixbundle, and/or a Partner Center .msixupload package.
#>
param(
    [string]$Version,
    [ValidateSet('x64', 'arm64', 'both')]
    [string]$Architecture = 'x64',
    [string]$InputDirectory,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\msix'),
    [string]$Publisher = 'CN=B6D01DFD-4799-4299-9BB8-DC2EB384E18C',
    [switch]$LayoutOnly,
    [switch]$Bundle,
    [switch]$Symbols,
    [switch]$StoreUpload,
    [switch]$Sign,
    [string]$CertificatePath,
    [string]$CertificatePassword
)

$ErrorActionPreference = 'Stop'

if ($StoreUpload) {
    $Bundle = $true
    $Symbols = $true
}

function Resolve-MsixVersion {
    param([string]$SemVer)

    $core = ($SemVer -split '\+', 2)[0]
    $parts = $core -split '-', 2
    $nums = $parts[0] -split '\.'
    if ($nums.Count -lt 3) {
        throw "Version '$SemVer' must have Major.Minor.Patch components."
    }

    $major = [int]$nums[0]
    $minor = [int]$nums[1]
    $patch = [int]$nums[2]
    $revision = 0
    if ($parts.Count -gt 1) {
        $preMatch = [regex]::Match($parts[1], '(\d+)$')
        $revision = if ($preMatch.Success) { [Math]::Max(1, [int]$preMatch.Groups[1].Value) } else { 1 }
    }

    foreach ($component in @($major, $minor, $patch, $revision)) {
        if ($component -lt 0 -or $component -gt 65535) {
            throw "MSIX version component '$component' in '$SemVer' is outside 0..65535."
        }
    }

    return "$major.$minor.$patch.$revision"
}

function Find-SdkTool {
    param([string]$ToolName)

    $kitsRoot = "${env:ProgramFiles(x86)}\Windows Kits\10\bin"
    if (-not (Test-Path $kitsRoot)) {
        throw "Windows 10/11 SDK not found at '$kitsRoot'."
    }

    $hostArch = if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'arm64' } else { 'x64' }
    $sdkVersions = Get-ChildItem -Path $kitsRoot -Directory -Filter '10.*' | Sort-Object Name -Descending
    foreach ($verDir in $sdkVersions) {
        $candidate = Join-Path $verDir.FullName "$hostArch\$ToolName"
        if (Test-Path $candidate) { return $candidate }
        $fallback = Join-Path $verDir.FullName "x64\$ToolName"
        if (Test-Path $fallback) { return $fallback }
    }

    throw "Windows SDK tool '$ToolName' not found under '$kitsRoot'."
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$props = Get-Content (Join-Path $PSScriptRoot '..\Directory.Build.props')
    $Version = ($props.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
}

$msixVersion = Resolve-MsixVersion -SemVer $Version
$manifestTemplatePath = Join-Path $PSScriptRoot 'Package.appxmanifest.in'
$assetsDir = Join-Path $PSScriptRoot 'Assets'
if (-not (Test-Path $assetsDir) -or (Get-ChildItem $assetsDir -Filter '*.png').Count -eq 0) {
    & (Join-Path $PSScriptRoot '..\scripts\New-StoreAssets.ps1') -Scope Msix
}

$makepri = Find-SdkTool 'makepri.exe'
$makeappx = Find-SdkTool 'makeappx.exe'
$signtool = if ($Sign -or $CertificatePath) { Find-SdkTool 'signtool.exe' } else { $null }

$archs = if ($Architecture -eq 'both') { @('x64', 'arm64') } else { @($Architecture) }
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$resolvedOutput = (Resolve-Path $OutputDirectory).Path

$effectivePublisher = $Publisher
if ($CertificatePath -and (Test-Path $CertificatePath)) {
    $certObj = if ($CertificatePassword) {
        [System.Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadPkcs12FromFile($CertificatePath, $CertificatePassword)
    } else {
        [System.Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadPkcs12FromFile($CertificatePath, $null)
    }
    $effectivePublisher = $certObj.Subject
    $certObj.Dispose()
}

$builtMsixPaths = @()
$builtSymbolPaths = @()
$noticesPath = Join-Path $PSScriptRoot '..\THIRD-PARTY-NOTICES.txt'
foreach ($arch in $archs) {
    $rid = "win-$arch"
    $publishDir = if ($InputDirectory) {
        $archSub = Join-Path $InputDirectory $rid
        if (Test-Path $archSub) { $archSub } else { $InputDirectory }
    } else {
        $autoOut = Join-Path $resolvedOutput "publish\$rid"
        dotnet publish (Join-Path $PSScriptRoot '..\src\WingetRedirector.Server\WingetRedirector.Server.csproj') `
            -c Release -r $rid -o $autoOut | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for Server ($rid)" }

        dotnet publish (Join-Path $PSScriptRoot '..\src\WingetRedirector.Tray\WingetRedirector.Tray.csproj') `
            -c Release -r $rid -o $autoOut | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for Tray ($rid)" }
        $autoOut
    }

    $layoutDir = Join-Path $resolvedOutput "layout-$arch"
    Remove-Item $layoutDir -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Path (Join-Path $layoutDir 'Assets') -Force | Out-Null

    foreach ($requiredFile in @('WingetRedirector.Server.exe', 'WingetRedirector.Tray.exe', 'appsettings.json')) {
        $src = Join-Path $publishDir $requiredFile
        if (-not (Test-Path $src)) {
            throw "Required published file '$src' not found."
        }
        Copy-Item -LiteralPath $src -Destination (Join-Path $layoutDir $requiredFile) -Force
    }

    if (-not (Test-Path -LiteralPath $noticesPath)) {
        throw "Required attribution file '$noticesPath' not found."
    }
    Copy-Item -LiteralPath $noticesPath -Destination (Join-Path $layoutDir 'THIRD-PARTY-NOTICES.txt') -Force

    # Copy self-contained native DLLs, WinUI PRI/XBF payloads, and runtime subdirectories (excluding PDBs/manifests staged separately).
    $resolvedPublishDir = (Resolve-Path -LiteralPath $publishDir).Path.TrimEnd('\', '/')
    foreach ($file in (Get-ChildItem -Path $resolvedPublishDir -Recurse -File)) {
        if ($file.Extension -eq '.pdb' -or $file.Name -like '*.dsc.resource.json' -or $file.Name -in @('resources.pri', 'AppxManifest.xml', 'THIRD-PARTY-NOTICES.txt', 'WingetRedirector.Server.exe', 'WingetRedirector.Tray.exe', 'appsettings.json')) {
            continue
        }
        $relativePath = $file.FullName.Substring($resolvedPublishDir.Length + 1)
        $destPath = Join-Path $layoutDir $relativePath
        $destParent = Split-Path -Parent $destPath
        if (-not (Test-Path -LiteralPath $destParent)) {
            New-Item -ItemType Directory -Path $destParent -Force | Out-Null
        }
        Copy-Item -LiteralPath $file.FullName -Destination $destPath -Force
    }

    $hostArch = if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'arm64' } else { 'x64' }
    $stageArgs = @{
        OutputDirectory = $layoutDir
        Version = $Version
        Executable = 'wlr.exe'
    }
    if ($arch -eq $hostArch) {
        $stageArgs['GeneratorExecutable'] = Join-Path $publishDir 'WingetRedirector.Server.exe'
    }
    & (Join-Path $PSScriptRoot 'Stage-DscManifests.ps1') @stageArgs

    Copy-Item -Path (Join-Path $assetsDir '*.png') -Destination (Join-Path $layoutDir 'Assets') -Force

    $manifestText = (Get-Content -LiteralPath $manifestTemplatePath -Raw) `
        -replace '\{\{PUBLISHER\}\}', [System.Security.SecurityElement]::Escape($effectivePublisher) `
        -replace '\{\{VERSION\}\}', $msixVersion `
        -replace '\{\{ARCH\}\}', $arch
    Set-Content -Path (Join-Path $layoutDir 'AppxManifest.xml') -Value $manifestText -Encoding UTF8

    $priConfig = Join-Path $resolvedOutput "priconfig-$arch.xml"
    $priOut = Join-Path $layoutDir 'resources.pri'
    $priConfigXml = @'
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<resources targetOsVersion="10.0.0" majorVersion="1">
  <packaging>
    <autoResourcePackage qualifier="Language"/>
    <autoResourcePackage qualifier="Scale"/>
    <autoResourcePackage qualifier="DXFeatureLevel"/>
  </packaging>
  <index root="\" startIndexAt="Assets">
    <default>
      <qualifier name="Language" value="en-US"/>
      <qualifier name="Contrast" value="standard"/>
      <qualifier name="Scale" value="100"/>
      <qualifier name="HomeRegion" value="001"/>
      <qualifier name="TargetSize" value="256"/>
      <qualifier name="LayoutDirection" value="LTR"/>
      <qualifier name="Theme" value="dark"/>
      <qualifier name="AlternateForm" value=""/>
      <qualifier name="DXFeatureLevel" value="DX9"/>
      <qualifier name="Configuration" value=""/>
      <qualifier name="DeviceFamily" value="Universal"/>
      <qualifier name="Custom" value=""/>
    </default>
    <indexer-config type="folder" foldernameAsQualifier="true" filenameAsQualifier="true" qualifierDelimiter="."/>
  </index>
  <index root="\" startIndexAt="\">
    <default>
      <qualifier name="Language" value="en-US"/>
      <qualifier name="Contrast" value="standard"/>
      <qualifier name="Scale" value="100"/>
      <qualifier name="HomeRegion" value="001"/>
      <qualifier name="TargetSize" value="256"/>
      <qualifier name="LayoutDirection" value="LTR"/>
      <qualifier name="Theme" value="dark"/>
      <qualifier name="AlternateForm" value=""/>
      <qualifier name="DXFeatureLevel" value="DX9"/>
      <qualifier name="Configuration" value=""/>
      <qualifier name="DeviceFamily" value="Universal"/>
      <qualifier name="Custom" value=""/>
    </default>
    <indexer-config type="PRI"/>
  </index>
</resources>
'@
    Set-Content -Path $priConfig -Value $priConfigXml -Encoding UTF8
    & $makepri new /pr $layoutDir /cf $priConfig /mn (Join-Path $layoutDir 'AppxManifest.xml') /of $priOut /o | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "makepri new failed for $arch" }
    Remove-Item $priConfig -Force -ErrorAction SilentlyContinue

    if ($LayoutOnly) {
        Write-Host "Staged loose MSIX layout at: $layoutDir"
        continue
    }

    $msixPath = Join-Path $resolvedOutput "winget-local-redirector-v$Version-$rid.msix"
    Remove-Item $msixPath -Force -ErrorAction SilentlyContinue
    & $makeappx pack /d $layoutDir /p $msixPath /nv /o | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "makeappx pack failed for $arch" }
    $builtMsixPaths += $msixPath

    if ($Symbols) {
        $requiredPdbs = @('WingetRedirector.Server.pdb', 'WingetRedirector.Tray.pdb')
        $pdbInputs = @()
        foreach ($pdbName in $requiredPdbs) {
            $pdbPath = Join-Path $publishDir $pdbName
            if (-not (Test-Path -LiteralPath $pdbPath)) {
                throw "Required Native AOT publish PDB '$pdbPath' not found for .appxsym packaging."
            }
            $pdbInputs += $pdbPath
        }

        $appxSymPath = Join-Path $resolvedOutput "winget-local-redirector-v$Version-$rid.appxsym"
        $tempSymZip = Join-Path $resolvedOutput "winget-local-redirector-v$Version-$rid.appxsym.zip"
        Remove-Item $appxSymPath, $tempSymZip -Force -ErrorAction SilentlyContinue
        Compress-Archive -LiteralPath $pdbInputs -DestinationPath $tempSymZip -Force
        Move-Item -LiteralPath $tempSymZip -Destination $appxSymPath -Force
        $builtSymbolPaths += $appxSymPath
    }
}

if ($LayoutOnly) {
    return
}

$outputsToSign = @($builtMsixPaths)
$bundlePath = $null
if ($Bundle) {
    $bundleStaging = Join-Path $resolvedOutput ("bundle-stage-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $bundleStaging -Force | Out-Null
    try {
        foreach ($msix in $builtMsixPaths) {
            # Stage as .appx in an isolated directory so makeappx bundle avoids recursion collisions and 0x80080215.
            $appxName = [System.IO.Path]::ChangeExtension((Split-Path $msix -Leaf), '.appx')
            Copy-Item -LiteralPath $msix -Destination (Join-Path $bundleStaging $appxName) -Force
        }

        $bundlePath = Join-Path $resolvedOutput "winget-local-redirector-v$Version.msixbundle"
        Remove-Item $bundlePath -Force -ErrorAction SilentlyContinue
        & $makeappx bundle /d $bundleStaging /p $bundlePath /bv $msixVersion /o | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "makeappx bundle failed" }
        $outputsToSign += $bundlePath
    }
    finally {
        Remove-Item $bundleStaging -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$msixUploadPath = $null
if ($StoreUpload) {
    # Pack unsigned .msixbundle + per-architecture .appxsym before any local signing step.
    $msixUploadPath = Join-Path $resolvedOutput "winget-local-redirector-v$Version.msixupload"
    $tempUploadZip = Join-Path $resolvedOutput "winget-local-redirector-v$Version.msixupload.zip"
    Remove-Item $msixUploadPath, $tempUploadZip -Force -ErrorAction SilentlyContinue
    $uploadInputs = @($bundlePath) + $builtSymbolPaths
    Compress-Archive -LiteralPath $uploadInputs -DestinationPath $tempUploadZip -Force
    Move-Item -LiteralPath $tempUploadZip -Destination $msixUploadPath -Force
}

if ($Sign -or $CertificatePath) {
    $cleanupTempPfx = $false
    $pfxToUse = $CertificatePath
    $pfxPass = $CertificatePassword
    if (-not $pfxToUse) {
        $cert = New-SelfSignedCertificate `
            -Type Custom `
            -Subject $effectivePublisher `
            -KeyUsage DigitalSignature `
            -FriendlyName 'WinGet Local Redirector Dev Signing' `
            -CertStoreLocation 'Cert:\CurrentUser\My' `
            -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
        $pfxToUse = Join-Path $resolvedOutput 'dev-signing.pfx'
        $pfxPass = [guid]::NewGuid().ToString('N')
        $secPwd = ConvertTo-SecureString -String $pfxPass -Force -AsPlainText
        Export-PfxCertificate -Cert $cert -FilePath $pfxToUse -Password $secPwd | Out-Null
        Export-Certificate -Cert $cert -FilePath (Join-Path $resolvedOutput 'dev-signing.cer') | Out-Null
        $cleanupTempPfx = $true
    }

    try {
        foreach ($file in $outputsToSign) {
            $signArgs = @('sign', '/fd', 'SHA256', '/f', $pfxToUse)
            if ($pfxPass) { $signArgs += @('/p', $pfxPass) }
            $signArgs += $file
            & $signtool @signArgs | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "signtool failed for '$file'" }
        }
    }
    finally {
        if ($cleanupTempPfx) {
            Remove-Item $pfxToUse -Force -ErrorAction SilentlyContinue
        }
    }
}

Write-Host "MSIX packaging complete:"
$outputsToSign | ForEach-Object { Write-Host "  $_" }
$builtSymbolPaths | ForEach-Object { Write-Host "  $_" }
if ($msixUploadPath) {
    Write-Host "  $msixUploadPath"
}
