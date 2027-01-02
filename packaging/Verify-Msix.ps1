<#
.SYNOPSIS
    Verifies MSIX, .appxsym, .msixbundle, and .msixupload packages for Microsoft Store
    identity compliance, payload completeness, PDB parity, and zero leaked local paths.
#>
param(
    [string[]]$MsixPath = @(),
    [string[]]$AppxSymPath = @(),
    [string]$BundlePath,
    [string]$MsixUploadPath,
    [string]$ExpectedName = '56889Shmuelie.LocalRedirectorforWinGet',
    [string]$ExpectedPublisher = 'CN=B6D01DFD-4799-4299-9BB8-DC2EB384E18C',
    [string]$ExpectedDisplayName = 'Local Redirector for WinGet',
    [string]$ExpectedPublisherDisplayName = 'Shmuelie',
    [string]$ExpectedVersion,
    [switch]$RequireStoreVersion
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$unsignedOid = 'OID.2.25.311729368913984317654407730594956997722'
$exeLeakedPathPatterns = @(
    'C:\Users\',
    'C:/Users/',
    'D:\source\',
    'D:/source/',
    'D:\a\',
    'D:/a/',
    'C:\a\',
    'C:/a/',
    '/Users/'
)
$pdbSourcePrefixes = @(
    'C:\Users\',
    'C:/Users/',
    'D:\source\',
    'D:/source/',
    'D:\a\',
    'D:/a/',
    '/Users/'
)
$pdbUserPrefixes = @(
    'C:\Users\',
    'C:/Users/',
    '/Users/'
)

$failures = New-Object 'System.Collections.Generic.List[string]'

function Add-Failure {
    param([string]$Message)
    $failures.Add($Message)
}

function Find-LeakedPathsInExeBytes {
    param(
        [byte[]]$Bytes,
        [string]$Label
    )

    $ascii = [System.Text.Encoding]::ASCII.GetString($Bytes)
    $utf16 = [System.Text.Encoding]::Unicode.GetString($Bytes)
    foreach ($pattern in $exeLeakedPathPatterns) {
        if ($ascii.IndexOf($pattern, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
            Add-Failure "Leaked local path pattern '$pattern' (ASCII) found in $Label."
        }
        if ($utf16.IndexOf($pattern, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
            Add-Failure "Leaked local path pattern '$pattern' (UTF-16) found in $Label."
        }
    }
}

function Find-LeakedPathsInPdbBytes {
    param(
        [byte[]]$Bytes,
        [string]$Label
    )

    $ascii = [System.Text.Encoding]::ASCII.GetString($Bytes)
    foreach ($prefix in $pdbSourcePrefixes) {
        $pos = 0
        while ($pos -lt $ascii.Length) {
            $idx = $ascii.IndexOf($prefix, $pos, [System.StringComparison]::OrdinalIgnoreCase)
            if ($idx -lt 0) { break }
            $maxLen = [Math]::Min(260, $ascii.Length - $idx)
            $slice = $ascii.Substring($idx, $maxLen)
            $end = $slice.IndexOfAny([char[]]@([char]0, "`r", "`n", '"', "'"))
            if ($end -gt 0) { $slice = $slice.Substring(0, $end) }
            if ($slice -match '\.(?:cs|fs|vb)(?:$|[^a-zA-Z0-9_])') {
                Add-Failure "Leaked private source file path '$slice' found in $Label."
                break
            }
            $pos = $idx + $prefix.Length
        }
    }
    foreach ($prefix in $pdbUserPrefixes) {
        $pos = 0
        while ($pos -lt $ascii.Length) {
            $idx = $ascii.IndexOf($prefix, $pos, [System.StringComparison]::OrdinalIgnoreCase)
            if ($idx -lt 0) { break }
            $maxLen = [Math]::Min(200, $ascii.Length - $idx)
            $slice = $ascii.Substring($idx, $maxLen)
            $end = $slice.IndexOfAny([char[]]@([char]0, "`r", "`n", '"', "'"))
            if ($end -gt 0) { $slice = $slice.Substring(0, $end) }
            if ($slice -notmatch '(?i)(?:runneradmin|runner~1)[\\/](?:\.nuget[\\/]|AppData[\\/]Local[\\/]Temp[\\/]lnk\{)') {
                Add-Failure "Leaked user-profile path '$slice' found in $Label."
                break
            }
            $pos = $idx + $prefix.Length
        }
    }
}

function Read-ZipEntryBytes {
    param([System.IO.Compression.ZipArchiveEntry]$Entry)
    $stream = $Entry.Open()
    try {
        $ms = New-Object System.IO.MemoryStream
        try {
            $stream.CopyTo($ms)
            return $ms.ToArray()
        }
        finally {
            $ms.Dispose()
        }
    }
    finally {
        $stream.Dispose()
    }
}

function Test-MsixArchive {
    param(
        [string]$Path,
        [string]$Label
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        Add-Failure "MSIX file not found: $Path"
        return $null
    }

    $resolvedPath = (Resolve-Path -LiteralPath $Path).Path
    $zip = [System.IO.Compression.ZipFile]::OpenRead($resolvedPath)
    try {
        $entryNames = @($zip.Entries | ForEach-Object { $_.FullName -replace '\\', '/' })

        $requiredFiles = @(
            'AppxManifest.xml',
            'resources.pri',
            'WingetRedirector.Server.exe',
            'WingetRedirector.Tray.exe',
            'appsettings.json',
            'THIRD-PARTY-NOTICES.txt',
            'Assets/StoreLogo.png',
            'Assets/Square44x44Logo.png',
            'Assets/Square150x150Logo.png',
            'Assets/Wide310x150Logo.png'
        )
        foreach ($req in $requiredFiles) {
            if ($entryNames -notcontains $req) {
                Add-Failure "${Label}: missing required file '$req'."
            }
        }

        $dscManifests = @($entryNames | Where-Object { $_ -like '*.dsc.resource.json' -and $_ -notlike '*/*' })
        if ($dscManifests.Count -lt 8) {
            Add-Failure "${Label}: expected at least 8 root *.dsc.resource.json manifests, found $($dscManifests.Count)."
        }

        $manifestEntry = $zip.GetEntry('AppxManifest.xml')
        $detectedArch = $null
        if ($manifestEntry) {
            $manifestBytes = Read-ZipEntryBytes -Entry $manifestEntry
            $manifestText = [System.Text.Encoding]::UTF8.GetString($manifestBytes).TrimStart([char]0xFEFF)
            [xml]$doc = $manifestText
            $ns = New-Object System.Xml.XmlNamespaceManager($doc.NameTable)
            $ns.AddNamespace('m', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
            $ns.AddNamespace('uap', 'http://schemas.microsoft.com/appx/manifest/uap/windows10')
            $ns.AddNamespace('uap5', 'http://schemas.microsoft.com/appx/manifest/uap/windows10/5')
            $ns.AddNamespace('uap10', 'http://schemas.microsoft.com/appx/manifest/uap/windows10/10')
            $ns.AddNamespace('uap17', 'http://schemas.microsoft.com/appx/manifest/uap/windows10/17')
            $ns.AddNamespace('desktop', 'http://schemas.microsoft.com/appx/manifest/desktop/windows10')
            $ns.AddNamespace('rescap', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities')

            $identity = $doc.SelectSingleNode('/m:Package/m:Identity', $ns)
            if (-not $identity) {
                Add-Failure "${Label}: AppxManifest.xml missing <Identity>."
            }
            else {
                $name = $identity.GetAttribute('Name')
                $pub = $identity.GetAttribute('Publisher')
                $ver = $identity.GetAttribute('Version')
                $detectedArch = $identity.GetAttribute('ProcessorArchitecture')

                if ($name -ne $ExpectedName) {
                    Add-Failure "${Label}: Identity Name '$name' does not match expected '$ExpectedName'."
                }
                if ($pub -like "*$unsignedOid*") {
                    Add-Failure "${Label}: Identity Publisher must not contain unsigned OID ($unsignedOid)."
                }
                if ($pub -ne $ExpectedPublisher) {
                    Add-Failure "${Label}: Identity Publisher '$pub' does not match expected '$ExpectedPublisher'."
                }
                if ($ver -notmatch '^\d+\.\d+\.\d+\.\d+$') {
                    Add-Failure "${Label}: Identity Version '$ver' is not a 4-part version."
                }
                elseif ($RequireStoreVersion -and -not $ver.EndsWith('.0')) {
                    Add-Failure "${Label}: Store MSIX Identity Version '$ver' must end with '.0'."
                }
                if ($ExpectedVersion -and $ver -ne $ExpectedVersion) {
                    Add-Failure "${Label}: Identity Version '$ver' does not match expected '$ExpectedVersion'."
                }
                if ($detectedArch -notin @('x64', 'arm64')) {
                    Add-Failure "${Label}: unexpected ProcessorArchitecture '$detectedArch'."
                }
            }

            $dispNode = $doc.SelectSingleNode('/m:Package/m:Properties/m:DisplayName', $ns)
            if (-not $dispNode -or $dispNode.InnerText -ne $ExpectedDisplayName) {
                Add-Failure "${Label}: Properties/DisplayName '$($dispNode.InnerText)' != '$ExpectedDisplayName'."
            }
            $pubDispNode = $doc.SelectSingleNode('/m:Package/m:Properties/m:PublisherDisplayName', $ns)
            if (-not $pubDispNode -or $pubDispNode.InnerText -ne $ExpectedPublisherDisplayName) {
                Add-Failure "${Label}: Properties/PublisherDisplayName '$($pubDispNode.InnerText)' != '$ExpectedPublisherDisplayName'."
            }
            $updateNode = $doc.SelectSingleNode('/m:Package/m:Properties/uap17:UpdateWhileInUse', $ns)
            if (-not $updateNode -or $updateNode.InnerText -ne 'defer') {
                Add-Failure "${Label}: Properties/uap17:UpdateWhileInUse must be 'defer'."
            }
            $appNode = $doc.SelectSingleNode('/m:Package/m:Applications/m:Application', $ns)
            if (-not $appNode -or $appNode.GetAttribute('TrustLevel', 'http://schemas.microsoft.com/appx/manifest/uap/windows10/10') -ne 'mediumIL' -or $appNode.GetAttribute('RuntimeBehavior', 'http://schemas.microsoft.com/appx/manifest/uap/windows10/10') -ne 'packagedClassicApp') {
                Add-Failure "${Label}: Application must declare uap10:TrustLevel='mediumIL' and uap10:RuntimeBehavior='packagedClassicApp'."
            }
            $aliasNode = $doc.SelectSingleNode('//uap5:ExecutionAlias', $ns)
            if (-not $aliasNode -or $aliasNode.GetAttribute('Alias') -ne 'wlr.exe') {
                Add-Failure "${Label}: missing wlr.exe AppExecutionAlias."
            }
            $startupNode = $doc.SelectSingleNode('//desktop:StartupTask', $ns)
            if (-not $startupNode -or $startupNode.GetAttribute('Enabled') -ne 'false') {
                Add-Failure "${Label}: StartupTask must be present with Enabled='false'."
            }
            $capNode = $doc.SelectSingleNode("//rescap:Capability[@Name='runFullTrust']", $ns)
            if (-not $capNode) {
                Add-Failure "${Label}: missing runFullTrust capability."
            }
        }

        foreach ($exeName in @('WingetRedirector.Server.exe', 'WingetRedirector.Tray.exe')) {
            $exeEntry = $zip.GetEntry($exeName)
            if ($exeEntry) {
                $exeBytes = Read-ZipEntryBytes -Entry $exeEntry
                Find-LeakedPathsInExeBytes -Bytes $exeBytes -Label "${Label}!${exeName}"
            }
        }

        return $detectedArch
    }
    finally {
        $zip.Dispose()
    }
}

function Test-AppxSymArchive {
    param(
        [string]$Path,
        [string]$Label
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        Add-Failure "Symbol archive not found: $Path"
        return
    }

    $resolvedPath = (Resolve-Path -LiteralPath $Path).Path
    $zip = [System.IO.Compression.ZipFile]::OpenRead($resolvedPath)
    try {
        $entryNames = @($zip.Entries | ForEach-Object { $_.FullName -replace '\\', '/' })
        foreach ($reqPdb in @('WingetRedirector.Server.pdb', 'WingetRedirector.Tray.pdb')) {
            $pdbEntry = $zip.GetEntry($reqPdb)
            if (-not $pdbEntry) {
                Add-Failure "${Label}: missing Native AOT symbol '$reqPdb'."
                continue
            }
            if ($pdbEntry.Length -le 0) {
                Add-Failure "${Label}: '$reqPdb' is empty."
                continue
            }
            $pdbBytes = Read-ZipEntryBytes -Entry $pdbEntry
            Find-LeakedPathsInPdbBytes -Bytes $pdbBytes -Label "${Label}!${reqPdb}"
        }
    }
    finally {
        $zip.Dispose()
    }
}

function Test-MsixBundleArchive {
    param(
        [string]$Path,
        [string]$Label
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        Add-Failure "Bundle file not found: $Path"
        return @()
    }

    $tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-verify-bundle-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
    $foundArchs = New-Object 'System.Collections.Generic.List[string]'
    try {
        $resolvedPath = (Resolve-Path -LiteralPath $Path).Path
        $zip = [System.IO.Compression.ZipFile]::OpenRead($resolvedPath)
        try {
            $bundleManifest = $zip.GetEntry('AppxMetadata/AppxBundleManifest.xml')
            if (-not $bundleManifest) {
                Add-Failure "${Label}: missing AppxMetadata/AppxBundleManifest.xml."
            }

            $pkgEntries = @($zip.Entries | Where-Object {
                ($_.FullName -like '*.appx' -or $_.FullName -like '*.msix') -and $_.FullName -notlike '*/*'
            })
            if ($pkgEntries.Count -eq 0) {
                Add-Failure "${Label}: bundle contains no .appx/.msix packages."
            }

            foreach ($pkg in $pkgEntries) {
                $dest = Join-Path $tempDir $pkg.Name
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($pkg, $dest, $true)
                $arch = Test-MsixArchive -Path $dest -Label "${Label}!$($pkg.Name)"
                if ($arch) { $foundArchs.Add($arch) }
            }
        }
        finally {
            $zip.Dispose()
        }
    }
    finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    return @($foundArchs)
}

foreach ($m in $MsixPath) {
    [void](Test-MsixArchive -Path $m -Label (Split-Path -Leaf $m))
}

foreach ($s in $AppxSymPath) {
    Test-AppxSymArchive -Path $s -Label (Split-Path -Leaf $s)
}

if ($BundlePath) {
    $bundleArchs = Test-MsixBundleArchive -Path $BundlePath -Label (Split-Path -Leaf $BundlePath)
    foreach ($reqArch in @('x64', 'arm64')) {
        if ($bundleArchs -notcontains $reqArch) {
            Add-Failure "$(Split-Path -Leaf $BundlePath): missing expected architecture '$reqArch' (found: $($bundleArchs -join ', '))."
        }
    }
}

if ($MsixUploadPath) {
    if (-not (Test-Path -LiteralPath $MsixUploadPath)) {
        Add-Failure "MSIX upload package not found: $MsixUploadPath"
    }
    else {
        $tempUpload = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-verify-upload-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $tempUpload -Force | Out-Null
        try {
            $resolvedUpload = (Resolve-Path -LiteralPath $MsixUploadPath).Path
            $zip = [System.IO.Compression.ZipFile]::OpenRead($resolvedUpload)
            try {
                $bundles = @($zip.Entries | Where-Object { $_.FullName -like '*.msixbundle' -and $_.FullName -notlike '*/*' })
                $syms = @($zip.Entries | Where-Object { $_.FullName -like '*.appxsym' -and $_.FullName -notlike '*/*' })

                if ($bundles.Count -ne 1) {
                    Add-Failure "$(Split-Path -Leaf $MsixUploadPath): expected exactly 1 .msixbundle entry, found $($bundles.Count)."
                }
                else {
                    $bundleDest = Join-Path $tempUpload $bundles[0].Name
                    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($bundles[0], $bundleDest, $true)
                    $uploadArchs = Test-MsixBundleArchive -Path $bundleDest -Label "$(Split-Path -Leaf $MsixUploadPath)!$($bundles[0].Name)"
                    foreach ($reqArch in @('x64', 'arm64')) {
                        if ($uploadArchs -notcontains $reqArch) {
                            Add-Failure "$(Split-Path -Leaf $MsixUploadPath): bundle missing architecture '$reqArch'."
                        }
                    }
                }

                foreach ($reqArch in @('x64', 'arm64')) {
                    $matchingSym = @($syms | Where-Object { $_.Name -like "*win-$reqArch.appxsym" })
                    if ($matchingSym.Count -ne 1) {
                        Add-Failure "$(Split-Path -Leaf $MsixUploadPath): expected exactly 1 win-$reqArch .appxsym, found $($matchingSym.Count)."
                    }
                    else {
                        $symDest = Join-Path $tempUpload $matchingSym[0].Name
                        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($matchingSym[0], $symDest, $true)
                        Test-AppxSymArchive -Path $symDest -Label "$(Split-Path -Leaf $MsixUploadPath)!$($matchingSym[0].Name)"
                    }
                }
            }
            finally {
                $zip.Dispose()
            }
        }
        finally {
            Remove-Item -LiteralPath $tempUpload -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

if ($failures.Count -gt 0) {
    Write-Error ("MSIX verification failed with $($failures.Count) issue(s):`n - " + ($failures -join "`n - "))
    exit 1
}

Write-Host 'MSIX verification passed.'
