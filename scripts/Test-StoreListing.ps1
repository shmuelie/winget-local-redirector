<#
.SYNOPSIS
    Offline validator for Microsoft Store Partner Center listing metadata,
    release notes, privacy policy parity, artwork, screenshots, MP4 trailers,
    WebVTT captions, MSIX icons, and Package.appxmanifest.in alignment.

.DESCRIPTION
    Enforces all Partner Center text, binary PNG/ICO/MP4/VTT, path-safety, and
    manifest parity rules without requiring network access. Uses binary PNG
    IHDR, ICO ICONDIR, and MP4 atom readers (plus optional ffprobe verification)
    so it runs identically on PowerShell 7 and Windows PowerShell 5.1 with no
    GDI+ file locks.

.PARAMETER RepoRoot
    Repository root path. Defaults to the parent of scripts/.

.PARAMETER ListingPath
    Optional path to store/listing.json.

.PARAMETER Version
    Expected SemVer version (e.g. '0.7.0'). Defaults to <Version> in
    Directory.Build.props.

.PARAMETER ReleaseNotesPath
    Optional explicit path to release notes (overrides convention
    store/release-notes/v<Version>.txt).

.PARAMETER NoReleaseNotes
    Skip release notes validation.

.PARAMETER SkipFfprobe
    Skip optional ffprobe codec/profile/audio inspection for MP4 trailers.

.PARAMETER SelfTest
    Run offline regression self-tests covering valid and invalid fixtures.

.EXAMPLE
    pwsh .\scripts\Test-StoreListing.ps1

.EXAMPLE
    pwsh .\scripts\Test-StoreListing.ps1 -SelfTest
#>
[CmdletBinding()]
param(
    [string] $RepoRoot,
    [string] $ListingPath,
    [string] $Version,
    [string] $ReleaseNotesPath,
    [switch] $NoReleaseNotes,
    [switch] $SkipFfprobe,
    [switch] $SelfTest
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Read-PngDimensions {
    param([Parameter(Mandatory)][string] $Path)
    $info = Get-Item -LiteralPath $Path
    if ($info.Length -lt 24) {
        throw "PNG '$Path' is truncated ($($info.Length) bytes)."
    }
    $fs = [System.IO.File]::OpenRead($Path)
    try {
        $buf = New-Object byte[] 24
        $read = $fs.Read($buf, 0, 24)
        if ($read -lt 24) {
            throw "PNG '$Path' header could not be read."
        }
        $sig = @(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)
        for ($i = 0; $i -lt 8; $i++) {
            if ($buf[$i] -ne $sig[$i]) {
                throw "File '$Path' is not a valid PNG (invalid signature)."
            }
        }
        $chunkType = [System.Text.Encoding]::ASCII.GetString($buf, 12, 4)
        if ($chunkType -cne 'IHDR') {
            throw "PNG '$Path' missing IHDR chunk (found '$chunkType')."
        }
        $w = ([int]$buf[16] -shl 24) -bor ([int]$buf[17] -shl 16) -bor ([int]$buf[18] -shl 8) -bor [int]$buf[19]
        $h = ([int]$buf[20] -shl 24) -bor ([int]$buf[21] -shl 16) -bor ([int]$buf[22] -shl 8) -bor [int]$buf[23]
        return [pscustomobject]@{ Width = $w; Height = $h; Bytes = [long]$info.Length }
    }
    finally {
        $fs.Dispose()
    }
}

function Test-IcoHeader {
    param([Parameter(Mandatory)][string] $Path)
    $info = Get-Item -LiteralPath $Path
    if ($info.Length -lt 22) {
        throw "ICO '$Path' is too small ($($info.Length) bytes)."
    }
    $fs = [System.IO.File]::OpenRead($Path)
    try {
        $buf = New-Object byte[] 6
        [void]$fs.Read($buf, 0, 6)
        $reserved = [BitConverter]::ToUInt16($buf, 0)
        $type = [BitConverter]::ToUInt16($buf, 2)
        $count = [BitConverter]::ToUInt16($buf, 4)
        if ($reserved -ne 0 -or $type -ne 1 -or $count -lt 1) {
            throw "ICO '$Path' has invalid ICONDIR header (reserved=$reserved, type=$type, count=$count)."
        }
        return [pscustomobject]@{ ImageCount = [int]$count; Bytes = [long]$info.Length }
    }
    finally {
        $fs.Dispose()
    }
}

function Read-Mp4TopLevelAtoms {
    param([Parameter(Mandatory)][string] $Path)
    $info = Get-Item -LiteralPath $Path
    $atoms = New-Object 'System.Collections.Generic.List[string]'
    $fs = [System.IO.File]::OpenRead($Path)
    try {
        $hdr = New-Object byte[] 8
        $ext = New-Object byte[] 8
        while ($fs.Position + 8 -le $fs.Length) {
            $pos = $fs.Position
            if ($fs.Read($hdr, 0, 8) -lt 8) { break }
            $size32 = ([uint64]$hdr[0] -shl 24) -bor ([uint64]$hdr[1] -shl 16) -bor ([uint64]$hdr[2] -shl 8) -bor [uint64]$hdr[3]
            $atomType = [System.Text.Encoding]::ASCII.GetString($hdr, 4, 4)
            $atoms.Add($atomType)

            $atomSize = [int64]$size32
            if ($size32 -eq 0) {
                break
            } elseif ($size32 -eq 1) {
                if ($fs.Read($ext, 0, 8) -lt 8) { break }
                $size64 = [uint64]0
                for ($i = 0; $i -lt 8; $i++) {
                    $size64 = ($size64 -shl 8) -bor [uint64]$ext[$i]
                }
                $atomSize = [int64]$size64
            }
            if ($atomSize -lt 8) { break }
            $nextPos = $pos + $atomSize
            if ($nextPos -le $pos -or $nextPos -gt $fs.Length) { break }
            $fs.Position = $nextPos
        }
    }
    finally {
        $fs.Dispose()
    }
    return [pscustomobject]@{ Atoms = @($atoms); Bytes = [long]$info.Length }
}

function Resolve-RepoRelativePath {
    param(
        [Parameter(Mandatory)][string] $Root,
        [Parameter(Mandatory)][string] $RelativePath
    )
    if ([string]::IsNullOrWhiteSpace($RelativePath)) {
        throw 'Empty relative path.'
    }
    if ([System.IO.Path]::IsPathRooted($RelativePath)) {
        throw "Path '$RelativePath' must be repository-relative, not rooted."
    }
    $normalized = $RelativePath -replace '/', '\'
    $fullRoot = [System.IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'
    $fullTarget = [System.IO.Path]::GetFullPath((Join-Path $Root $normalized))
    if (-not $fullTarget.StartsWith($fullRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Path '$RelativePath' escapes the repository root."
    }
    return $fullTarget
}

function Normalize-PolicyTokens {
    param([string] $Text)
    $s = $Text -replace "`r`n", "`n"
    $s = $s -replace '\[([^\]]+)\]\((https?://[^\)]+)\)', '$1 $2'
    $s = $s -replace '(?m)^\s*#{1,6}\s*', ''
    $s = $s -replace '(?m)^\s*>\s*', ''
    $s = $s -replace '(?m)^\s*\|[-:\s\|]+\|\s*$', ''
    $s = $s -replace '[\*`_\|]', ' '
    $s = $s -replace '[^a-zA-Z0-9\.\-/:\\_%]+', ' '
    $s = ($s -replace '\s+', ' ').Trim().ToLowerInvariant()
    return $s
}

function Get-ImplementationJargonRules {
    return @(
        # Compilation, runtime, and framework internals (never allowlistable)
        @{ Label = 'Native AOT';          Pattern = '(?i)(?<!\w)native[\s-]+aot(?!\w)';                               Allowlistable = $false },
        @{ Label = 'NAOT';                Pattern = '(?i)(?<!\w)naot(?!\w)';                                          Allowlistable = $false },
        @{ Label = 'PublishAot';          Pattern = '(?i)(?<!\w)publishaot(?!\w)';                                    Allowlistable = $false },
        @{ Label = 'AOT-compiled';        Pattern = '(?i)(?<!\w)aot[\s-]+compiled(?!\w)';                             Allowlistable = $false },
        @{ Label = 'IL trimming';         Pattern = '(?i)(?<!\w)il[\s-]+trimm(?:ing|ed)(?!\w)';                       Allowlistable = $false },
        @{ Label = 'ReadyToRun';          Pattern = '(?i)(?<!\w)(?:readytorun|r2r)(?!\w)';                            Allowlistable = $false },
        @{ Label = 'self-contained';      Pattern = '(?i)(?<!\w)self[\s-]+contained(?!\w)';                           Allowlistable = $false },
        @{ Label = '.NET SDK';            Pattern = '(?i)(?<!\w)\.net\s+sdk(?!\w)';                                   Allowlistable = $false },
        @{ Label = '.NET version';        Pattern = '(?i)(?<!\w)\.net\s+(?:framework\s+)?\d+(?:\.\d+)?(?!\w)';        Allowlistable = $false },
        @{ Label = 'WinUI';               Pattern = '(?i)(?<!\w)winui(?:\s*\d+)?(?!\w)';                              Allowlistable = $false },
        @{ Label = 'Windows App SDK';     Pattern = '(?i)(?<!\w)windows\s+app\s+sdk(?!\w)';                           Allowlistable = $false },
        @{ Label = 'WPF';                 Pattern = '(?i)(?<!\w)wpf(?!\w)';                                           Allowlistable = $false },
        @{ Label = 'Electron';            Pattern = '(?i)(?<!\w)electron(?!\w)';                                      Allowlistable = $false },
        @{ Label = 'source generator';    Pattern = '(?i)(?<!\w)source[\s-]+generat(?:or|ors|ed)(?!\w)';              Allowlistable = $false },
        @{ Label = 'P/Invoke';            Pattern = '(?i)(?<!\w)p/invoke(?!\w)';                                      Allowlistable = $false },
        @{ Label = 'msixupload';          Pattern = '(?i)(?<!\w)\.?msixupload(?!\w)';                                 Allowlistable = $false },
        @{ Label = '.appxsym';            Pattern = '(?i)(?<!\w)\.?appxsym(?!\w)';                                    Allowlistable = $false },
        @{ Label = 'Package.appxmanifest'; Pattern = '(?i)(?<!\w)package\.appxmanifest(?:\.in)?(?!\w)';               Allowlistable = $false },
        @{ Label = 'PerMonitorV2';        Pattern = '(?i)(?<!\w)permonitorv2(?!\w)';                                  Allowlistable = $false },
        @{ Label = 'PDB';                 Pattern = '(?i)(?<!\w)\.?pdbs?(?!\w)';                                      Allowlistable = $false },
        @{ Label = 'GitHub Actions';      Pattern = '(?i)(?<!\w)github\s+actions(?!\w)';                              Allowlistable = $false },
        # Supported installer package formats (explicitly allowlistable per app domain)
        @{ Label = 'MSIX';                Pattern = '(?i)(?<!\w)msix(?!\w)';                                          Allowlistable = $true },
        @{ Label = 'APPX';                Pattern = '(?i)(?<!\w)appx(?!\w)';                                          Allowlistable = $true },
        @{ Label = 'MSIXBundle';          Pattern = '(?i)(?<!\w)msixbundle(?!\w)';                                    Allowlistable = $true }
    )
}

function Find-ImplementationJargonMatches {
    param(
        [AllowEmptyString()][string] $Text,
        [AllowEmptyCollection()][string[]] $AllowedDomainTerms = @('MSIX', 'APPX', 'MSIXBundle')
    )
    if ([string]::IsNullOrWhiteSpace($Text)) {
        return @()
    }
    $allowSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($term in @($AllowedDomainTerms)) {
        if (-not [string]::IsNullOrWhiteSpace($term)) {
            [void]$allowSet.Add($term.Trim())
        }
    }
    $hits = New-Object 'System.Collections.Generic.List[object]'
    foreach ($rule in (Get-ImplementationJargonRules)) {
        if ($rule.Allowlistable -and $allowSet.Contains([string]$rule.Label)) {
            continue
        }
        $m = [regex]::Match($Text, [string]$rule.Pattern)
        if ($m.Success) {
            $hits.Add([pscustomobject]@{
                Label = [string]$rule.Label
                Match = $m.Value
            })
        }
    }
    return $hits.ToArray()
}

function Invoke-StoreListingValidation {
    param(
        [Parameter(Mandatory)][string] $Root,
        [Parameter(Mandatory)][string] $ListingFile,
        [string] $ExpectedVersion,
        [string] $ExplicitReleaseNotesPath,
        [switch] $NoReleaseNotes,
        [switch] $SkipFfprobe,
        [AllowEmptyCollection()][string[]] $AllowedDomainTerms = @('MSIX', 'APPX', 'MSIXBundle')
    )

    $errors = New-Object 'System.Collections.Generic.List[string]'
    $warnings = New-Object 'System.Collections.Generic.List[string]'

    function Add-Failure([string] $Msg) { $errors.Add($Msg) }
    function Add-Warn([string] $Msg) { $warnings.Add($Msg) }
    function Test-ShopperCopy([string] $FieldLabel, [string] $Text) {
        $jargonHits = @(Find-ImplementationJargonMatches -Text $Text -AllowedDomainTerms $AllowedDomainTerms)
        foreach ($hit in $jargonHits) {
            Add-Failure "$FieldLabel contains disallowed implementation jargon '$($hit.Label)' (matched '$($hit.Match)'). Remove internal build/runtime details from shopper-facing Store copy."
        }
    }

    if (-not (Test-Path -LiteralPath $ListingFile -PathType Leaf)) {
        throw "Store listing file not found at '$ListingFile'."
    }

    $listing = [System.IO.File]::ReadAllText($ListingFile, [System.Text.Encoding]::UTF8) | ConvertFrom-Json

    if ($listing.schemaVersion -ne 1) {
        Add-Failure "listing.json schemaVersion must be 1 (got '$($listing.schemaVersion)')."
    }

    # --- Project version & Package.appxmanifest.in parity ---------------------
    $propsPath = Join-Path $Root 'Directory.Build.props'
    $manifestPath = Join-Path $Root 'packaging\Package.appxmanifest.in'
    $newMsixPath = Join-Path $Root 'packaging\New-MsixPackage.ps1'

    if (-not (Test-Path -LiteralPath $propsPath -PathType Leaf)) {
        Add-Failure "Project properties file not found: $propsPath"
    } else {
        [xml]$propsXml = Get-Content -LiteralPath $propsPath
        $propsVersion = ($propsXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
        if (-not $propsVersion) {
            Add-Failure "Could not read <Version> from $propsPath."
        } else {
            $propsVersion = $propsVersion.Trim()
            if ([string]::IsNullOrWhiteSpace($ExpectedVersion)) {
                $ExpectedVersion = $propsVersion
            } elseif ($ExpectedVersion -cne $propsVersion) {
                Add-Failure "Expected version '$ExpectedVersion' does not match Directory.Build.props <Version>$propsVersion</Version>."
            }
        }
    }

    $prod = $listing.product
    if (-not $prod) {
        Add-Failure 'listing.json is missing required object product.'
    } else {
        if ($prod.storeProductId -notmatch '^9[A-Z0-9]{11}$') {
            Add-Failure "product.storeProductId '$($prod.storeProductId)' must match Microsoft Store ID format ^9[A-Z0-9]{11}$."
        }
        if ($prod.publisher -notmatch '^CN=') {
            Add-Failure "product.publisher '$($prod.publisher)' must start with 'CN='."
        }
        if ($prod.publisher -match 'OID\.2\.25\.311729368913984317654407730594956997722') {
            Add-Failure 'product.publisher must not contain the unsigned MSIX OID.'
        }
        if ($prod.targetDeviceFamily -cne 'Windows.Desktop') {
            Add-Failure "product.targetDeviceFamily must be 'Windows.Desktop' (got '$($prod.targetDeviceFamily)')."
        }
    }

    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        Add-Failure "Manifest template not found: $manifestPath"
    } elseif ($prod) {
        $ns = @{
            m       = 'http://schemas.microsoft.com/appx/manifest/foundation/windows10'
            uap     = 'http://schemas.microsoft.com/appx/manifest/uap/windows10'
            uap5    = 'http://schemas.microsoft.com/appx/manifest/uap/windows10/5'
            uap10   = 'http://schemas.microsoft.com/appx/manifest/uap/windows10/10'
            uap17   = 'http://schemas.microsoft.com/appx/manifest/uap/windows10/17'
            desktop = 'http://schemas.microsoft.com/appx/manifest/desktop/windows10'
            rescap  = 'http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities'
            mp      = 'http://schemas.microsoft.com/appx/2014/phone/manifest'
        }
        $identityNode = Select-Xml -Path $manifestPath -Namespace $ns -XPath '/m:Package/m:Identity' | Select-Object -First 1
        $dnNode = Select-Xml -Path $manifestPath -Namespace $ns -XPath '/m:Package/m:Properties/m:DisplayName' | Select-Object -First 1
        $pdnNode = Select-Xml -Path $manifestPath -Namespace $ns -XPath '/m:Package/m:Properties/m:PublisherDisplayName' | Select-Object -First 1
        $updateNode = Select-Xml -Path $manifestPath -Namespace $ns -XPath '/m:Package/m:Properties/uap17:UpdateWhileInUse' | Select-Object -First 1
        $appNode = Select-Xml -Path $manifestPath -Namespace $ns -XPath '/m:Package/m:Applications/m:Application' | Select-Object -First 1
        $tdfNode = Select-Xml -Path $manifestPath -Namespace $ns -XPath '/m:Package/m:Dependencies/m:TargetDeviceFamily' | Select-Object -First 1
        $aliasNode = Select-Xml -Path $manifestPath -Namespace $ns -XPath '//uap5:ExecutionAlias' | Select-Object -First 1
        $startupNode = Select-Xml -Path $manifestPath -Namespace $ns -XPath '//desktop:StartupTask' | Select-Object -First 1
        $capNode = Select-Xml -Path $manifestPath -Namespace $ns -XPath "//rescap:Capability[@Name='runFullTrust']" | Select-Object -First 1
        $phoneNode = Select-Xml -Path $manifestPath -Namespace $ns -XPath '/m:Package/mp:PhoneIdentity' | Select-Object -First 1

        if (-not $identityNode) {
            Add-Failure 'Package.appxmanifest.in is missing <Identity>.'
        } else {
            $mName = $identityNode.Node.GetAttribute('Name')
            $mPub = $identityNode.Node.GetAttribute('Publisher')
            if ($mName -cne $prod.packageIdentityName) {
                Add-Failure "Package.appxmanifest.in Identity Name '$mName' does not match listing.json '$($prod.packageIdentityName)'."
            }
            if ($mPub -cne '{{PUBLISHER}}' -and $mPub -cne $prod.publisher) {
                Add-Failure "Package.appxmanifest.in Identity Publisher '$mPub' does not match listing.json '$($prod.publisher)'."
            }
        }

        if (-not $dnNode -or $dnNode.Node.InnerText.Trim() -cne $prod.manifestDisplayName) {
            Add-Failure "Package.appxmanifest.in DisplayName does not match listing.json '$($prod.manifestDisplayName)'."
        }
        if (-not $pdnNode -or $pdnNode.Node.InnerText.Trim() -cne $prod.publisherDisplayName) {
            Add-Failure "Package.appxmanifest.in PublisherDisplayName does not match listing.json '$($prod.publisherDisplayName)'."
        }
        if (-not $updateNode -or $updateNode.Node.InnerText.Trim() -cne 'defer') {
            Add-Failure "Package.appxmanifest.in must declare <uap17:UpdateWhileInUse>defer</uap17:UpdateWhileInUse>."
        }
        if (-not $appNode -or $appNode.Node.GetAttribute('TrustLevel', $ns.uap10) -cne 'mediumIL' -or $appNode.Node.GetAttribute('RuntimeBehavior', $ns.uap10) -cne 'packagedClassicApp') {
            Add-Failure "Package.appxmanifest.in <Application> must set uap10:TrustLevel='mediumIL' and uap10:RuntimeBehavior='packagedClassicApp'."
        }
        if (-not $tdfNode -or $tdfNode.Node.GetAttribute('Name') -cne $prod.targetDeviceFamily -or $tdfNode.Node.GetAttribute('MinVersion') -cne $prod.minOsVersion) {
            Add-Failure "Package.appxmanifest.in TargetDeviceFamily/MinVersion does not match listing.json ($($prod.targetDeviceFamily) / $($prod.minOsVersion))."
        }
        if ($prod.PSObject.Properties['executionAlias'] -and -not [string]::IsNullOrWhiteSpace($prod.executionAlias)) {
            if (-not $aliasNode -or $aliasNode.Node.GetAttribute('Alias') -cne $prod.executionAlias) {
                Add-Failure "Package.appxmanifest.in ExecutionAlias does not match listing.json '$($prod.executionAlias)'."
            }
        }
        if (-not $startupNode -or $startupNode.Node.GetAttribute('Enabled') -cne 'false') {
            Add-Failure "Package.appxmanifest.in StartupTask must be present with Enabled='false'."
        }
        if (-not $capNode) {
            Add-Failure 'Package.appxmanifest.in is missing runFullTrust capability.'
        }
        if ($phoneNode) {
            if ($prod.PSObject.Properties['phoneProductId'] -and $phoneNode.Node.GetAttribute('PhoneProductId') -cne $prod.phoneProductId) {
                Add-Failure 'Package.appxmanifest.in PhoneProductId does not match listing.json.'
            }
            if ($prod.PSObject.Properties['phonePublisherId'] -and $phoneNode.Node.GetAttribute('PhonePublisherId') -cne $prod.phonePublisherId) {
                Add-Failure 'Package.appxmanifest.in PhonePublisherId does not match listing.json.'
            }
        }

        if (Test-Path -LiteralPath $newMsixPath -PathType Leaf) {
            $newMsixText = [System.IO.File]::ReadAllText($newMsixPath, [System.Text.Encoding]::UTF8)
            $pubPattern = [regex]::Escape($prod.publisher)
            if ($newMsixText -notmatch $pubPattern) {
                Add-Failure "packaging/New-MsixPackage.ps1 default Publisher does not match listing.json '$($prod.publisher)'."
            }
        }
    }

    # --- Validate MSIX package icons, app.ico, and SVG master -----------------
    $msixAssetsDir = Join-Path $Root 'packaging\Assets'
    $expectedMsixPngs = @(
        @{ File = 'StoreLogo.png';                 W = 50;   H = 50 },
        @{ File = 'StoreLogo.scale-125.png';       W = 63;   H = 63 },
        @{ File = 'StoreLogo.scale-150.png';       W = 75;   H = 75 },
        @{ File = 'StoreLogo.scale-200.png';       W = 100;  H = 100 },
        @{ File = 'StoreLogo.scale-400.png';       W = 200;  H = 200 },
        @{ File = 'Square44x44Logo.png';           W = 44;   H = 44 },
        @{ File = 'Square44x44Logo.scale-125.png'; W = 55;   H = 55 },
        @{ File = 'Square44x44Logo.scale-150.png'; W = 66;   H = 66 },
        @{ File = 'Square44x44Logo.scale-200.png'; W = 88;   H = 88 },
        @{ File = 'Square44x44Logo.scale-400.png'; W = 176;  H = 176 },
        @{ File = 'Square150x150Logo.png';           W = 150; H = 150 },
        @{ File = 'Square150x150Logo.scale-125.png'; W = 188; H = 188 },
        @{ File = 'Square150x150Logo.scale-150.png'; W = 225; H = 225 },
        @{ File = 'Square150x150Logo.scale-200.png'; W = 300; H = 300 },
        @{ File = 'Square150x150Logo.scale-400.png'; W = 600; H = 600 },
        @{ File = 'Wide310x150Logo.png';           W = 310;  H = 150 },
        @{ File = 'Wide310x150Logo.scale-125.png'; W = 388;  H = 188 },
        @{ File = 'Wide310x150Logo.scale-150.png'; W = 465;  H = 225 },
        @{ File = 'Wide310x150Logo.scale-200.png'; W = 620;  H = 300 },
        @{ File = 'Wide310x150Logo.scale-400.png'; W = 1240; H = 600 }
    )
    foreach ($ts in @(16, 24, 32, 48, 256)) {
        $expectedMsixPngs += @{ File = "Square44x44Logo.targetsize-$ts.png"; W = $ts; H = $ts }
        $expectedMsixPngs += @{ File = "Square44x44Logo.targetsize-${ts}_altform-unplated.png"; W = $ts; H = $ts }
        $expectedMsixPngs += @{ File = "Square44x44Logo.targetsize-${ts}_altform-lightunplated.png"; W = $ts; H = $ts }
    }
    foreach ($spec in $expectedMsixPngs) {
        $p = Join-Path $msixAssetsDir $spec.File
        if (-not (Test-Path -LiteralPath $p -PathType Leaf)) {
            Add-Failure "Missing MSIX package image: packaging/Assets/$($spec.File)"
            continue
        }
        try {
            $dim = Read-PngDimensions -Path $p
            if ($dim.Width -ne $spec.W -or $dim.Height -ne $spec.H) {
                Add-Failure "MSIX image '$($spec.File)' is $($dim.Width)x$($dim.Height); expected $($spec.W)x$($spec.H)."
            }
        } catch {
            Add-Failure $_.Exception.Message
        }
    }

    # Ensure no duplicate .scale-100 MakePri collision files exist
    foreach ($dup in @('StoreLogo.scale-100.png', 'Square44x44Logo.scale-100.png', 'Square150x150Logo.scale-100.png', 'Wide310x150Logo.scale-100.png')) {
        if (Test-Path -LiteralPath (Join-Path $msixAssetsDir $dup) -PathType Leaf) {
            Add-Failure "Unexpected duplicate MakePri asset 'packaging/Assets/$dup' (keep unsuffixed base filename as scale-100)."
        }
    }

    $icoPath = Join-Path $Root 'src\WingetRedirector.Server\Assets\app.ico'
    if (-not (Test-Path -LiteralPath $icoPath -PathType Leaf)) {
        Add-Failure 'Missing application icon: src/WingetRedirector.Server/Assets/app.ico'
    } else {
        try { [void](Test-IcoHeader -Path $icoPath) } catch { Add-Failure $_.Exception.Message }
    }

    $logoSvgPath = Join-Path $Root 'assets\logo.svg'
    if (-not (Test-Path -LiteralPath $logoSvgPath -PathType Leaf)) {
        Add-Failure 'Missing vector icon master: assets/logo.svg'
    }

    # --- Properties & Privacy Policy parity -----------------------------------
    $props = $listing.properties
    if (-not $props) {
        Add-Failure 'listing.json is missing required object properties.'
    } else {
        if ([string]::IsNullOrWhiteSpace($props.applicationCategory)) {
            Add-Failure 'properties.applicationCategory is required.'
        }
        foreach ($urlField in @('websiteUrl', 'supportUrl', 'privacyPolicyUrl')) {
            $u = $props.$urlField
            if ([string]::IsNullOrWhiteSpace($u) -or $u -notmatch '^https://') {
                Add-Failure "properties.$urlField must be a valid https:// URL (got '$u')."
            }
        }
        $ppText = $null
        if (-not [string]::IsNullOrWhiteSpace($props.privacyPolicyFile)) {
            try {
                $ppFull = Resolve-RepoRelativePath -Root $Root -RelativePath ([string]$props.privacyPolicyFile)
                if (-not (Test-Path -LiteralPath $ppFull -PathType Leaf)) {
                    Add-Failure "Privacy policy file not found: $($props.privacyPolicyFile)"
                } else {
                    $ppText = [System.IO.File]::ReadAllText($ppFull, [System.Text.Encoding]::UTF8)
                    if ([string]::IsNullOrWhiteSpace($ppText)) {
                        Add-Failure "Privacy policy file '$($props.privacyPolicyFile)' is empty."
                    }
                }
            } catch {
                Add-Failure $_.Exception.Message
            }
        } else {
            Add-Failure 'properties.privacyPolicyFile is required.'
        }

        $rootPrivacy = Join-Path $Root 'PRIVACY.md'
        if (-not (Test-Path -LiteralPath $rootPrivacy -PathType Leaf)) {
            Add-Failure 'Public privacy policy page PRIVACY.md is missing.'
        } elseif ($ppText) {
            $mdText = [System.IO.File]::ReadAllText($rootPrivacy, [System.Text.Encoding]::UTF8)
            if ([string]::IsNullOrWhiteSpace($mdText)) {
                Add-Failure 'PRIVACY.md is empty.'
            } else {
                $normMd = Normalize-PolicyTokens -Text $mdText
                $normTxt = Normalize-PolicyTokens -Text $ppText
                $mdWords = @($normMd -split ' ' | Where-Object { $_.Length -ge 4 })
                $txtSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
                foreach ($w in ($normTxt -split ' ')) { [void]$txtSet.Add($w) }
                $matched = 0
                foreach ($w in $mdWords) {
                    if ($txtSet.Contains($w)) { $matched++ }
                }
                $ratio = if ($mdWords.Count -gt 0) { $matched / [double]$mdWords.Count } else { 0.0 }
                if ($ratio -lt 0.90) {
                    Add-Failure ("Privacy policy parity drift between PRIVACY.md and $($props.privacyPolicyFile) (token overlap: {0:P1}, minimum 90%)." -f $ratio)
                }
            }
        }
    }

    # --- Notes for Certification ----------------------------------------------
    if ([string]::IsNullOrWhiteSpace($listing.notesForCertification)) {
        Add-Failure 'notesForCertification is required.'
    } else {
        if ($listing.notesForCertification -notmatch 'runFullTrust') {
            Add-Failure 'notesForCertification must justify the runFullTrust capability.'
        }
        if ($listing.notesForCertification -notmatch '\bwlr\b') {
            Add-Failure 'notesForCertification must include tester launch instructions referencing wlr.'
        }
    }

    # --- Convention-resolved Release Notes ("What's new") ---------------------
    $releaseNotesText = $null
    if (-not $NoReleaseNotes) {
        $rnPath = if ($ExplicitReleaseNotesPath) {
            $ExplicitReleaseNotesPath
        } elseif ($ExpectedVersion) {
            Join-Path $Root "store\release-notes\v$ExpectedVersion.txt"
        } else {
            $null
        }
        if (-not $rnPath -or -not (Test-Path -LiteralPath $rnPath -PathType Leaf)) {
            Add-Failure "Store release notes file not found for version '$ExpectedVersion': $rnPath"
        } else {
            $releaseNotesText = (([System.IO.File]::ReadAllText($rnPath, [System.Text.Encoding]::UTF8)) -replace "`r`n", "`n" -replace "`r", "`n").TrimEnd("`n")
            if ([string]::IsNullOrWhiteSpace($releaseNotesText)) {
                Add-Failure "Store release notes '$rnPath' are empty."
            } elseif ($releaseNotesText.Length -gt 1500) {
                Add-Failure "Store release notes '$rnPath' are $($releaseNotesText.Length) chars (Partner Center limit: 1500)."
            }
            if ($releaseNotesText -match '(?m)^#{1,6}\s+' -or $releaseNotesText -match '\[[^\]]+\]\(https?://') {
                Add-Failure "Store release notes '$rnPath' must be plain text without Markdown headings or links."
            }
            Test-ShopperCopy -FieldLabel "Store release notes '$rnPath'" -Text $releaseNotesText
        }
    }

    # --- Localized Listings ---------------------------------------------------
    $localeProps = @($listing.listings.PSObject.Properties)
    if ($localeProps.Count -lt 1) {
        Add-Failure 'listings must contain at least one locale entry (e.g. en-US).'
    }

    $maxImageBytes = 50 * 1024 * 1024
    $maxTrailerBytes = [long]2 * 1024 * 1024 * 1024
    $maxVttBytes = 50 * 1024 * 1024
    $ffprobeCmd = if (-not $SkipFfprobe) { Get-Command ffprobe -ErrorAction SilentlyContinue } else { $null }
    $bulletChar = [char]0x2022
    $bulletRegex = "^\s*[-*$bulletChar]\s+"

    $exactDims = @{
        'Icon'                      = @('300x300')
        'StoreLogo9x16'             = @('720x1080', '1440x2160')
        'StoreLogoSquare'           = @('1080x1080', '2160x2160')
        'PromotionalArt16x9'        = @('1920x1080', '3840x2160')
        'SquareIcon358X358'         = @('358x358')
        'BackgroundImage1000X800'   = @('1000x800')
        'PromotionalArtwork414X180' = @('414x180')
    }

    foreach ($locProp in $localeProps) {
        $loc = $locProp.Name
        $entry = $locProp.Value

        if ([string]::IsNullOrWhiteSpace($entry.title) -or $entry.title.Length -gt 200) {
            Add-Failure "[$loc] title must be 1..200 characters."
        }
        if ($entry.shortTitle -and $entry.shortTitle.Length -gt 50) {
            Add-Failure "[$loc] shortTitle is $($entry.shortTitle.Length) chars (limit: 50)."
        }
        if ($entry.sortTitle -and $entry.sortTitle.Length -gt 255) {
            Add-Failure "[$loc] sortTitle is $($entry.sortTitle.Length) chars (limit: 255)."
        }
        if ($entry.PSObject.Properties['voiceTitle'] -and $entry.voiceTitle -and $entry.voiceTitle.Length -gt 255) {
            Add-Failure "[$loc] voiceTitle is $($entry.voiceTitle.Length) chars (limit: 255)."
        }

        if ($entry.shortDescription) {
            if ($entry.shortDescription.Length -gt 1000) {
                Add-Failure "[$loc] shortDescription is $($entry.shortDescription.Length) chars (limit: 1000)."
            } elseif ($entry.shortDescription.Length -gt 270) {
                Add-Warn "[$loc] shortDescription is $($entry.shortDescription.Length) chars (Partner Center recommends <= 270)."
            }
            Test-ShopperCopy -FieldLabel "[$loc] shortDescription" -Text ([string]$entry.shortDescription)
        }

        if ([string]::IsNullOrWhiteSpace($entry.description)) {
            Add-Failure "[$loc] description is required."
        } else {
            if ($entry.description.Length -gt 10000) {
                Add-Failure "[$loc] description is $($entry.description.Length) chars (limit: 10000)."
            }
            if ($entry.description -match '<[a-zA-Z/][^>]*>') {
                Add-Failure "[$loc] description must be plain text without HTML tags."
            }
            if ($entry.description -match '(?i)(https?://|\bwww\.)') {
                Add-Failure "[$loc] description must not contain URLs (use properties website/support/privacy URL fields instead)."
            }
            Test-ShopperCopy -FieldLabel "[$loc] description" -Text ([string]$entry.description)
        }

        # Features: 1..20, <= 200 chars, no leading bullets
        $features = @($entry.features)
        if ($features.Count -lt 1 -or $features.Count -gt 20) {
            Add-Failure "[$loc] features must have 1..20 items (got $($features.Count))."
        }
        for ($i = 0; $i -lt $features.Count; $i++) {
            $f = [string]$features[$i]
            if ([string]::IsNullOrWhiteSpace($f)) {
                Add-Failure "[$loc] features[$i] cannot be empty."
            } elseif ($f.Length -gt 200) {
                Add-Failure "[$loc] features[$i] is $($f.Length) chars (limit: 200)."
            }
            if ($f -match $bulletRegex) {
                Add-Failure "[$loc] features[$i] must not include a leading bullet character."
            }
            Test-ShopperCopy -FieldLabel "[$loc] features[$i]" -Text $f
        }

        # Keywords: 1..7 unique, <= 40 chars each, <= 21 total separate words
        $keywords = @($entry.keywords)
        if ($keywords.Count -lt 1 -or $keywords.Count -gt 7) {
            Add-Failure "[$loc] keywords must have 1..7 items (got $($keywords.Count))."
        }
        $totalKeywordWords = 0
        $seenKeywords = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        for ($i = 0; $i -lt $keywords.Count; $i++) {
            $kw = ([string]$keywords[$i]).Trim()
            if ([string]::IsNullOrWhiteSpace($kw)) {
                Add-Failure "[$loc] keywords[$i] cannot be empty."
                continue
            }
            if ($kw.Length -gt 40) {
                Add-Failure "[$loc] keywords[$i] '$kw' is $($kw.Length) chars (limit: 40)."
            }
            if (-not $seenKeywords.Add($kw)) {
                Add-Failure "[$loc] Duplicate keyword '$kw'."
            }
            Test-ShopperCopy -FieldLabel "[$loc] keywords[$i]" -Text $kw
            $words = @($kw -split '\s+' | Where-Object { $_ -ne '' })
            $totalKeywordWords += $words.Count
        }
        if ($totalKeywordWords -gt 21) {
            Add-Failure "[$loc] keywords use $totalKeywordWords separate words across all entries (Partner Center limit: 21)."
        }

        if ($entry.copyrightAndTrademarkInfo -and $entry.copyrightAndTrademarkInfo.Length -gt 200) {
            Add-Failure "[$loc] copyrightAndTrademarkInfo is $($entry.copyrightAndTrademarkInfo.Length) chars (limit: 200)."
        }
        if ($entry.licenseTerms -and $entry.licenseTerms.Length -gt 10000) {
            Add-Failure "[$loc] licenseTerms is $($entry.licenseTerms.Length) chars (limit: 10000)."
        }

        foreach ($hwField in @('minimumHardware', 'recommendedHardware')) {
            $hwItems = @($entry.$hwField)
            if ($hwItems.Count -gt 11) {
                Add-Failure "[$loc] $hwField has $($hwItems.Count) items (limit: 11)."
            }
            for ($i = 0; $i -lt $hwItems.Count; $i++) {
                $h = [string]$hwItems[$i]
                if ([string]::IsNullOrWhiteSpace($h)) {
                    Add-Failure "[$loc] ${hwField}[$i] cannot be empty."
                } elseif ($h.Length -gt 200) {
                    Add-Failure "[$loc] ${hwField}[$i] is $($h.Length) chars (limit: 200)."
                }
                if ($h -match $bulletRegex) {
                    Add-Failure "[$loc] ${hwField}[$i] must not include a leading bullet."
                }
            }
        }

        # Images
        $images = @($entry.images)
        $screenshotCount = 0
        $hasSuperHero = $false
        $seenImageKeys = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

        foreach ($img in $images) {
            $imgType = [string]$img.imageType
            $imgRel = [string]$img.file
            $imgKey = "${imgType}|${imgRel}"
            if (-not $seenImageKeys.Add($imgKey)) {
                Add-Failure "[$loc] Duplicate image entry for type '$imgType' and file '$imgRel'."
            }
            if ($img.description -and $img.description.Length -gt 200) {
                Add-Failure "[$loc] Image caption for '$imgRel' is $($img.description.Length) chars (limit: 200)."
            }
            if ($img.description) {
                Test-ShopperCopy -FieldLabel "[$loc] Image caption ('$imgRel')" -Text ([string]$img.description)
            }
            try {
                $imgPath = Resolve-RepoRelativePath -Root $Root -RelativePath $imgRel
            } catch {
                Add-Failure "[$loc] $($_.Exception.Message)"
                continue
            }
            if (-not (Test-Path -LiteralPath $imgPath -PathType Leaf)) {
                Add-Failure "[$loc] Missing image asset '$imgRel' ($imgType)."
                continue
            }
            try {
                $dim = Read-PngDimensions -Path $imgPath
            } catch {
                Add-Failure "[$loc] $($_.Exception.Message)"
                continue
            }
            if ($dim.Bytes -gt $maxImageBytes) {
                Add-Failure "[$loc] Image '$imgRel' exceeds 50 MB Partner Center limit ($($dim.Bytes) bytes)."
            }

            if ($imgType -ceq 'Screenshot') {
                $screenshotCount++
                $landscapeOk = ($dim.Width -ge 1366 -and $dim.Height -ge 768 -and $dim.Width -le 3840 -and $dim.Height -le 2160)
                $portraitOk = ($dim.Width -ge 768 -and $dim.Height -ge 1366 -and $dim.Width -le 2160 -and $dim.Height -le 3840)
                if (-not ($landscapeOk -or $portraitOk)) {
                    Add-Failure "[$loc] Desktop screenshot '$imgRel' is $($dim.Width)x$($dim.Height); must be >= 1366x768 and <= 3840x2160."
                }
            } elseif ($exactDims.ContainsKey($imgType)) {
                $actual = "$($dim.Width)x$($dim.Height)"
                if ($actual -notin $exactDims[$imgType]) {
                    Add-Failure "[$loc] Image '$imgRel' ($imgType) is $actual; expected one of: $($exactDims[$imgType] -join ', ')."
                }
                if ($imgType -ceq 'PromotionalArt16x9') {
                    $hasSuperHero = $true
                }
            } else {
                Add-Failure "[$loc] Unsupported imageType '$imgType' for '$imgRel'."
            }
        }

        if ($screenshotCount -lt 1 -or $screenshotCount -gt 10) {
            Add-Failure "[$loc] Desktop screenshots count must be 1..10 (got $screenshotCount)."
        }

        # Trailers
        $trailers = @($entry.trailers)
        if ($trailers.Count -gt 15) {
            Add-Failure "[$loc] trailers count is $($trailers.Count) (limit: 15)."
        }
        if ($trailers.Count -gt 0 -and -not $hasSuperHero) {
            Add-Failure "[$loc] Trailers require a 16:9 Super Hero Art image (PromotionalArt16x9)."
        }
        $seenThumbnails = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

        foreach ($tr in $trailers) {
            if ([string]::IsNullOrWhiteSpace($tr.title) -or $tr.title.Length -gt 255) {
                Add-Failure "[$loc] Trailer title must be 1..255 characters."
            } else {
                Test-ShopperCopy -FieldLabel "[$loc] Trailer title ('$($tr.videoFile)')" -Text ([string]$tr.title)
            }
            if ($tr.thumbnailDescription -and $tr.thumbnailDescription.Length -gt 200) {
                Add-Failure "[$loc] Trailer thumbnailDescription exceeds 200 characters."
            }
            if ($tr.thumbnailDescription) {
                Test-ShopperCopy -FieldLabel "[$loc] Trailer thumbnailDescription ('$($tr.videoFile)')" -Text ([string]$tr.thumbnailDescription)
            }
            if (-not $seenThumbnails.Add([string]$tr.thumbnailFile)) {
                Add-Failure "[$loc] Each trailer must use a distinct thumbnail image ('$($tr.thumbnailFile)' reused)."
            }

            try {
                $thumbPath = Resolve-RepoRelativePath -Root $Root -RelativePath ([string]$tr.thumbnailFile)
                if (-not (Test-Path -LiteralPath $thumbPath -PathType Leaf)) {
                    Add-Failure "[$loc] Missing trailer thumbnail '$($tr.thumbnailFile)'."
                } else {
                    $tdim = Read-PngDimensions -Path $thumbPath
                    if ($tdim.Width -ne 1920 -or $tdim.Height -ne 1080) {
                        Add-Failure "[$loc] Trailer thumbnail '$($tr.thumbnailFile)' is $($tdim.Width)x$($tdim.Height); must be 1920x1080."
                    }
                    if ($tdim.Bytes -gt $maxImageBytes) {
                        Add-Failure "[$loc] Trailer thumbnail '$($tr.thumbnailFile)' exceeds 50 MB."
                    }
                }
            } catch {
                Add-Failure "[$loc] $($_.Exception.Message)"
            }

            try {
                $vidPath = Resolve-RepoRelativePath -Root $Root -RelativePath ([string]$tr.videoFile)
                if (-not (Test-Path -LiteralPath $vidPath -PathType Leaf)) {
                    Add-Failure "[$loc] Missing trailer video '$($tr.videoFile)'."
                } else {
                    $ext = [System.IO.Path]::GetExtension($vidPath).ToLowerInvariant()
                    if ($ext -notin @('.mp4', '.mov')) {
                        Add-Failure "[$loc] Trailer video '$($tr.videoFile)' must be .mp4 or .mov."
                    }
                    $mp4 = Read-Mp4TopLevelAtoms -Path $vidPath
                    if ($mp4.Bytes -gt $maxTrailerBytes) {
                        Add-Failure "[$loc] Trailer video '$($tr.videoFile)' exceeds 2 GB."
                    }
                    if ($ext -eq '.mp4') {
                        if ('ftyp' -notin $mp4.Atoms) {
                            Add-Failure "[$loc] Trailer MP4 '$($tr.videoFile)' is missing 'ftyp' container atom."
                        }
                        $moovIdx = [Array]::IndexOf($mp4.Atoms, 'moov')
                        $mdatIdx = [Array]::IndexOf($mp4.Atoms, 'mdat')
                        if ($moovIdx -lt 0) {
                            Add-Failure "[$loc] Trailer MP4 '$($tr.videoFile)' is missing 'moov' atom."
                        } elseif ($mdatIdx -ge 0 -and $moovIdx -gt $mdatIdx) {
                            Add-Failure "[$loc] Trailer MP4 '$($tr.videoFile)' is not Fast Start (moov atom must precede mdat)."
                        }
                    }

                    if ($ffprobeCmd) {
                        $probeJson = & $ffprobeCmd.Source -v error -show_entries stream=codec_type,codec_name,codec_tag_string,profile,width,height,pix_fmt,field_order,sample_rate,channels -of json $vidPath
                        if ($LASTEXITCODE -ne 0) {
                            Add-Failure "[$loc] ffprobe failed inspecting '$($tr.videoFile)'."
                        } else {
                            $probe = $probeJson | ConvertFrom-Json
                            $vStream = @($probe.streams | Where-Object { $_.codec_type -eq 'video' }) | Select-Object -First 1
                            $aStream = @($probe.streams | Where-Object { $_.codec_type -eq 'audio' }) | Select-Object -First 1
                            if (-not $vStream) {
                                Add-Failure "[$loc] Trailer '$($tr.videoFile)' has no video stream."
                            } else {
                                if ($vStream.width -ne 1920 -or $vStream.height -ne 1080) {
                                    Add-Failure "[$loc] Trailer '$($tr.videoFile)' video resolution is $($vStream.width)x$($vStream.height); must be 1920x1080."
                                }
                                if ($ext -eq '.mp4') {
                                    if ($vStream.codec_name -ne 'h264' -or $vStream.codec_tag_string -ne 'avc1') {
                                        Add-Failure "[$loc] Trailer '$($tr.videoFile)' must use H.264 (avc1); got $($vStream.codec_name)/$($vStream.codec_tag_string)."
                                    }
                                    if ($vStream.profile -ne 'High') {
                                        Add-Failure "[$loc] Trailer '$($tr.videoFile)' H.264 profile must be High; got '$($vStream.profile)'."
                                    }
                                    if ($vStream.pix_fmt -ne 'yuv420p') {
                                        Add-Failure "[$loc] Trailer '$($tr.videoFile)' pixel format must be yuv420p; got '$($vStream.pix_fmt)'."
                                    }
                                    if ($vStream.field_order -and $vStream.field_order -notin @('progressive', 'unknown')) {
                                        Add-Failure "[$loc] Trailer '$($tr.videoFile)' must be progressive scan; got '$($vStream.field_order)'."
                                    }
                                }
                            }
                            if (-not $aStream) {
                                Add-Failure "[$loc] Trailer '$($tr.videoFile)' is missing an audio stream (AAC-LC stereo 48kHz required)."
                            } elseif ($ext -eq '.mp4') {
                                if ($aStream.codec_name -ne 'aac' -or $aStream.profile -ne 'LC') {
                                    Add-Failure "[$loc] Trailer '$($tr.videoFile)' audio must be AAC-LC; got $($aStream.codec_name)/$($aStream.profile)."
                                }
                                if ([int]$aStream.sample_rate -ne 48000) {
                                    Add-Failure "[$loc] Trailer '$($tr.videoFile)' audio sample rate must be 48000 Hz; got $($aStream.sample_rate)."
                                }
                                if ([int]$aStream.channels -lt 2) {
                                    Add-Failure "[$loc] Trailer '$($tr.videoFile)' audio must be stereo (>= 2 channels); got $($aStream.channels)."
                                }
                            }
                        }
                    }
                }
            } catch {
                Add-Failure "[$loc] $($_.Exception.Message)"
            }

            if ($tr.PSObject.Properties['closedCaptionsFile'] -and -not [string]::IsNullOrWhiteSpace($tr.closedCaptionsFile)) {
                try {
                    $vttPath = Resolve-RepoRelativePath -Root $Root -RelativePath ([string]$tr.closedCaptionsFile)
                    if (-not (Test-Path -LiteralPath $vttPath -PathType Leaf)) {
                        Add-Failure "[$loc] Missing trailer closed captions file '$($tr.closedCaptionsFile)'."
                    } else {
                        $vttInfo = Get-Item -LiteralPath $vttPath
                        if ($vttInfo.Extension.ToLowerInvariant() -ne '.vtt') {
                            Add-Failure "[$loc] Trailer captions '$($tr.closedCaptionsFile)' must have .vtt extension."
                        }
                        if ($vttInfo.Length -gt $maxVttBytes) {
                            Add-Failure "[$loc] Trailer captions '$($tr.closedCaptionsFile)' exceed 50 MB."
                        }
                        $firstLine = (Get-Content -LiteralPath $vttPath -Encoding UTF8 -TotalCount 1)
                        if ($firstLine -notmatch '^WEBVTT(\s|$)') {
                            Add-Failure "[$loc] Trailer captions '$($tr.closedCaptionsFile)' must begin with WEBVTT header."
                        }
                        $vttText = [System.IO.File]::ReadAllText($vttPath, [System.Text.Encoding]::UTF8)
                        Test-ShopperCopy -FieldLabel "[$loc] Trailer captions ('$($tr.closedCaptionsFile)')" -Text $vttText
                    }
                } catch {
                    Add-Failure "[$loc] $($_.Exception.Message)"
                }
            }
        }
    }

    return [pscustomobject]@{
        Passed       = ($errors.Count -eq 0)
        Version      = $ExpectedVersion
        Errors       = @($errors)
        Warnings     = @($warnings)
        Listing      = $listing
        ReleaseNotes = $releaseNotesText
    }
}

# ==============================================================================
# Self-Test Suite (fast offline regression checks)
# ==============================================================================
function New-MinimalPng {
    param([string] $Path, [int] $Width, [int] $Height)
    $parent = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
    $bytes = New-Object byte[] 33
    $sig = [byte[]]@(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)
    [Array]::Copy($sig, 0, $bytes, 0, 8)
    $bytes[11] = 13
    [Array]::Copy([System.Text.Encoding]::ASCII.GetBytes('IHDR'), 0, $bytes, 12, 4)
    $bytes[16] = [byte](($Width -shr 24) -band 0xFF)
    $bytes[17] = [byte](($Width -shr 16) -band 0xFF)
    $bytes[18] = [byte](($Width -shr 8) -band 0xFF)
    $bytes[19] = [byte]($Width -band 0xFF)
    $bytes[20] = [byte](($Height -shr 24) -band 0xFF)
    $bytes[21] = [byte](($Height -shr 16) -band 0xFF)
    $bytes[22] = [byte](($Height -shr 8) -band 0xFF)
    $bytes[23] = [byte]($Height -band 0xFF)
    [System.IO.File]::WriteAllBytes($Path, $bytes)
}

function New-MinimalIco {
    param([string] $Path)
    $parent = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
    $bytes = New-Object byte[] 22
    $bytes[2] = 1; $bytes[4] = 1
    [System.IO.File]::WriteAllBytes($Path, $bytes)
}

function New-MinimalMp4 {
    param([string] $Path, [string[]] $AtomOrder)
    $parent = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
    $ms = New-Object System.IO.MemoryStream
    try {
        foreach ($atom in $AtomOrder) {
            $block = New-Object byte[] 12
            $block[3] = 12
            [Array]::Copy([System.Text.Encoding]::ASCII.GetBytes($atom), 0, $block, 4, 4)
            $ms.Write($block, 0, $block.Length)
        }
        [System.IO.File]::WriteAllBytes($Path, $ms.ToArray())
    }
    finally { $ms.Dispose() }
}

function Invoke-StoreListingSelfTests {
    $temp = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-validate-test-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $temp -Force | Out-Null
    try {
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText((Join-Path $temp 'Directory.Build.props'), '<Project><PropertyGroup><Version>1.0.0</Version></PropertyGroup></Project>', $utf8)

        $manifestText = @'
<?xml version="1.0" encoding="utf-8"?>
<Package
  xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
  xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
  xmlns:uap5="http://schemas.microsoft.com/appx/manifest/uap/windows10/5"
  xmlns:uap10="http://schemas.microsoft.com/appx/manifest/uap/windows10/10"
  xmlns:uap17="http://schemas.microsoft.com/appx/manifest/uap/windows10/17"
  xmlns:desktop="http://schemas.microsoft.com/appx/manifest/desktop/windows10"
  xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities">
  <Identity Name="56889Shmuelie.LocalRedirectorforWinGet" Publisher="{{PUBLISHER}}" Version="{{VERSION}}" ProcessorArchitecture="{{ARCH}}" />
  <Properties>
    <DisplayName>Local Redirector for WinGet</DisplayName>
    <PublisherDisplayName>Shmuelie</PublisherDisplayName>
    <Logo>Assets\StoreLogo.png</Logo>
    <uap17:UpdateWhileInUse>defer</uap17:UpdateWhileInUse>
  </Properties>
  <Dependencies><TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.19041.0" MaxVersionTested="10.0.26100.0" /></Dependencies>
  <Applications>
    <Application Id="App" Executable="WingetRedirector.Tray.exe" EntryPoint="Windows.FullTrustApplication" uap10:TrustLevel="mediumIL" uap10:RuntimeBehavior="packagedClassicApp">
      <Extensions>
        <desktop:Extension Category="windows.startupTask"><desktop:StartupTask TaskId="T" Enabled="false" DisplayName="Local Redirector for WinGet" /></desktop:Extension>
        <uap5:Extension Category="windows.appExecutionAlias"><uap5:AppExecutionAlias><uap5:ExecutionAlias Alias="wlr.exe" /></uap5:AppExecutionAlias></uap5:Extension>
      </Extensions>
    </Application>
  </Applications>
  <Capabilities><rescap:Capability Name="runFullTrust" /></Capabilities>
</Package>
'@
        New-Item -ItemType Directory -Path (Join-Path $temp 'packaging\Assets') -Force | Out-Null
        [System.IO.File]::WriteAllText((Join-Path $temp 'packaging\Package.appxmanifest.in'), $manifestText, $utf8)
        [System.IO.File]::WriteAllText((Join-Path $temp 'packaging\New-MsixPackage.ps1'), 'param([string]$Publisher = ''CN=B6D01DFD-4799-4299-9BB8-DC2EB384E18C'')', $utf8)

        $msixSpecs = @(
            @('StoreLogo.png', 50, 50), @('StoreLogo.scale-125.png', 63, 63), @('StoreLogo.scale-150.png', 75, 75), @('StoreLogo.scale-200.png', 100, 100), @('StoreLogo.scale-400.png', 200, 200),
            @('Square44x44Logo.png', 44, 44), @('Square44x44Logo.scale-125.png', 55, 55), @('Square44x44Logo.scale-150.png', 66, 66), @('Square44x44Logo.scale-200.png', 88, 88), @('Square44x44Logo.scale-400.png', 176, 176),
            @('Square150x150Logo.png', 150, 150), @('Square150x150Logo.scale-125.png', 188, 188), @('Square150x150Logo.scale-150.png', 225, 225), @('Square150x150Logo.scale-200.png', 300, 300), @('Square150x150Logo.scale-400.png', 600, 600),
            @('Wide310x150Logo.png', 310, 150), @('Wide310x150Logo.scale-125.png', 388, 188), @('Wide310x150Logo.scale-150.png', 465, 225), @('Wide310x150Logo.scale-200.png', 620, 300), @('Wide310x150Logo.scale-400.png', 1240, 600)
        )
        foreach ($ts in @(16, 24, 32, 48, 256)) {
            $msixSpecs += , @("Square44x44Logo.targetsize-$ts.png", $ts, $ts)
            $msixSpecs += , @("Square44x44Logo.targetsize-${ts}_altform-unplated.png", $ts, $ts)
            $msixSpecs += , @("Square44x44Logo.targetsize-${ts}_altform-lightunplated.png", $ts, $ts)
        }
        foreach ($sp in $msixSpecs) { New-MinimalPng -Path (Join-Path $temp "packaging\Assets\$($sp[0])") -Width $sp[1] -Height $sp[2] }
        New-MinimalIco -Path (Join-Path $temp 'src\WingetRedirector.Server\Assets\app.ico')
        New-Item -ItemType Directory -Path (Join-Path $temp 'assets') -Force | Out-Null
        [System.IO.File]::WriteAllText((Join-Path $temp 'assets\logo.svg'), '<svg/>', $utf8)

        $policy = 'Local Redirector for WinGet collects zero telemetry and stores no credentials on disk.'
        [System.IO.File]::WriteAllText((Join-Path $temp 'PRIVACY.md'), "# Privacy`n`n$policy`n", $utf8)
        New-Item -ItemType Directory -Path (Join-Path $temp 'store\release-notes') -Force | Out-Null
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\privacy-policy.txt'), "$policy`n", $utf8)
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\release-notes\v1.0.0.txt'), "Local Redirector for WinGet 1.0.0 - What's new`n- Initial release.`n", $utf8)

        New-MinimalPng -Path (Join-Path $temp 'store\assets\store-logo-300x300.png') -Width 300 -Height 300
        New-MinimalPng -Path (Join-Path $temp 'store\assets\poster-art-1440x2160.png') -Width 1440 -Height 2160
        New-MinimalPng -Path (Join-Path $temp 'store\assets\box-art-1080x1080.png') -Width 1080 -Height 1080
        New-MinimalPng -Path (Join-Path $temp 'store\assets\super-hero-1920x1080.png') -Width 1920 -Height 1080
        New-MinimalPng -Path (Join-Path $temp 'store\assets\square-icon-358x358.png') -Width 358 -Height 358
        New-MinimalPng -Path (Join-Path $temp 'store\assets\background-1000x800.png') -Width 1000 -Height 800
        New-MinimalPng -Path (Join-Path $temp 'store\assets\promotional-414x180.png') -Width 414 -Height 180
        New-MinimalPng -Path (Join-Path $temp 'store\screenshots\01-shot.png') -Width 1920 -Height 1080
        New-MinimalPng -Path (Join-Path $temp 'store\trailers\01-thumb.png') -Width 1920 -Height 1080
        New-MinimalMp4 -Path (Join-Path $temp 'store\trailers\01-demo.mp4') -AtomOrder @('ftyp', 'moov', 'mdat')
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\trailers\01-demo.en-US.vtt'), "WEBVTT`n`n00:00:00.000 --> 00:00:02.000`nDemo.`n", $utf8)

        function New-BaseListingObj {
            return [ordered]@{
                schemaVersion = 1
                product = [ordered]@{
                    storeProductId       = '9PPSMF6G2GCF'
                    packageIdentityName  = '56889Shmuelie.LocalRedirectorforWinGet'
                    publisher            = 'CN=B6D01DFD-4799-4299-9BB8-DC2EB384E18C'
                    publisherDisplayName = 'Shmuelie'
                    manifestDisplayName  = 'Local Redirector for WinGet'
                    executionAlias       = 'wlr.exe'
                    targetDeviceFamily   = 'Windows.Desktop'
                    minOsVersion         = '10.0.19041.0'
                    architectures        = @('x64', 'ARM64')
                }
                properties = [ordered]@{
                    applicationCategory         = 'DeveloperTools_Utilities'
                    primaryCategory             = 'Developer tools'
                    subcategory                 = 'Utilities'
                    pricing                     = [ordered]@{ tier = 'Free'; freeTrial = $false }
                    websiteUrl                  = 'https://example.com/'
                    supportUrl                  = 'https://example.com/issues'
                    privacyPolicyUrl            = 'https://example.com/privacy'
                    privacyPolicyFile           = 'store/privacy-policy.txt'
                    collectsPersonalInformation = $false
                    capabilities                = @('runFullTrust')
                    appExtensions               = @([ordered]@{ category = 'windows.appExecutionAlias'; value = 'wlr.exe' })
                }
                notesForCertification = 'Requires runFullTrust. Test by running wlr --version.'
                listings = [ordered]@{
                    'en-US' = [ordered]@{
                        title                     = 'Local Redirector for WinGet'
                        shortTitle                = 'Local Redirector'
                        sortTitle                 = 'Local Redirector for WinGet'
                        shortDescription          = 'Localhost WinGet REST source.'
                        description               = 'Plain text description without URLs or HTML.'
                        features                  = @('Loopback WinGet REST Source')
                        keywords                  = @('winget', 'azure devops')
                        copyrightAndTrademarkInfo = 'Copyright (c) Shmueli Englard.'
                        licenseTerms              = ''
                        minimumHardware           = @('Windows 10 build 19041 or later')
                        recommendedHardware       = @('Windows 11')
                        images                    = @(
                            [ordered]@{ file = 'store/assets/store-logo-300x300.png'; imageType = 'Icon'; description = 'Icon' },
                            [ordered]@{ file = 'store/assets/poster-art-1440x2160.png'; imageType = 'StoreLogo9x16'; description = 'Poster' },
                            [ordered]@{ file = 'store/assets/box-art-1080x1080.png'; imageType = 'StoreLogoSquare'; description = 'Box' },
                            [ordered]@{ file = 'store/assets/super-hero-1920x1080.png'; imageType = 'PromotionalArt16x9'; description = 'Hero' },
                            [ordered]@{ file = 'store/assets/square-icon-358x358.png'; imageType = 'SquareIcon358X358'; description = 'Square' },
                            [ordered]@{ file = 'store/assets/background-1000x800.png'; imageType = 'BackgroundImage1000X800'; description = 'Bg' },
                            [ordered]@{ file = 'store/assets/promotional-414x180.png'; imageType = 'PromotionalArtwork414X180'; description = 'Banner' },
                            [ordered]@{ file = 'store/screenshots/01-shot.png'; imageType = 'Screenshot'; description = 'Main view' }
                        )
                        trailers                  = @(
                            [ordered]@{
                                title                = 'Overview'
                                videoFile            = 'store/trailers/01-demo.mp4'
                                thumbnailFile        = 'store/trailers/01-thumb.png'
                                thumbnailDescription = 'Overview thumb'
                                closedCaptionsFile   = 'store/trailers/01-demo.en-US.vtt'
                            }
                        )
                    }
                }
            }
        }

        $listingFile = Join-Path $temp 'store\listing.json'
        $writeListing = { param($obj) [System.IO.File]::WriteAllText($listingFile, ($obj | ConvertTo-Json -Depth 15), $utf8) }

        # 1. Valid baseline passes
        & $writeListing (New-BaseListingObj)
        $r1 = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe
        if (-not $r1.Passed) { throw "SelfTest 1 (valid) failed: $($r1.Errors -join '; ')" }

        # 2. >21 keyword words rejected
        $o = New-BaseListingObj
        $o.listings['en-US'].keywords = @('one two three four', 'five six seven eight', 'nine ten eleven twelve', 'thirteen fourteen fifteen sixteen', 'seventeen eighteen nineteen twenty', 'twentyone twentytwo')
        & $writeListing $o
        $r2 = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe
        if ($r2.Passed -or ($r2.Errors -join ' ') -notmatch '21') { throw 'SelfTest 2 (>21 keyword words) should fail.' }

        # 3. HTML & URL in description rejected
        $o = New-BaseListingObj
        $o.listings['en-US'].description = 'Visit https://localhost:47443 and <b>click</b>.'
        & $writeListing $o
        $r3 = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe
        if ($r3.Passed -or ($r3.Errors -join ' ') -notmatch 'HTML' -or ($r3.Errors -join ' ') -notmatch 'URL') { throw 'SelfTest 3 (HTML/URL in description) should fail.' }

        # 4. Leading bullet in feature rejected
        $o = New-BaseListingObj
        $o.listings['en-US'].features = @('- Leading hyphen bullet')
        & $writeListing $o
        $r4 = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe
        if ($r4.Passed -or ($r4.Errors -join ' ') -notmatch 'leading bullet') { throw 'SelfTest 4 (leading bullet) should fail.' }

        # 5. Non-Fast-Start MP4 (mdat before moov) rejected
        & $writeListing (New-BaseListingObj)
        New-MinimalMp4 -Path (Join-Path $temp 'store\trailers\01-demo.mp4') -AtomOrder @('ftyp', 'mdat', 'moov')
        $r5 = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe
        if ($r5.Passed -or ($r5.Errors -join ' ') -notmatch 'Fast Start') { throw 'SelfTest 5 (non-Fast-Start MP4) should fail.' }
        New-MinimalMp4 -Path (Join-Path $temp 'store\trailers\01-demo.mp4') -AtomOrder @('ftyp', 'moov', 'mdat')

        # 6. Trailer without PromotionalArt16x9 rejected
        $o = New-BaseListingObj
        $o.listings['en-US'].images = @($o.listings['en-US'].images | Where-Object { $_.imageType -ne 'PromotionalArt16x9' })
        & $writeListing $o
        $r6 = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe
        if ($r6.Passed -or ($r6.Errors -join ' ') -notmatch 'PromotionalArt16x9') { throw 'SelfTest 6 (missing PromotionalArt16x9 with trailer) should fail.' }

        # 7. Reused trailer thumbnail rejected
        $o = New-BaseListingObj
        $o.listings['en-US'].trailers = @(
            $o.listings['en-US'].trailers[0],
            [ordered]@{ title = 'Second'; videoFile = 'store/trailers/01-demo.mp4'; thumbnailFile = 'store/trailers/01-thumb.png'; thumbnailDescription = 'Dup' }
        )
        & $writeListing $o
        $r7 = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe
        if ($r7.Passed -or ($r7.Errors -join ' ') -notmatch 'distinct thumbnail') { throw 'SelfTest 7 (reused thumbnail) should fail.' }

        # 8. Path traversal rejected
        $o = New-BaseListingObj
        $o.listings['en-US'].images[0].file = '../outside.png'
        & $writeListing $o
        $r8 = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe
        if ($r8.Passed -or ($r8.Errors -join ' ') -notmatch 'escapes') { throw 'SelfTest 8 (path traversal) should fail.' }

        # 9. Release notes > 1500 chars rejected
        & $writeListing (New-BaseListingObj)
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\release-notes\v1.0.0.txt'), ('X' * 1501), $utf8)
        $r9 = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe
        if ($r9.Passed -or ($r9.Errors -join ' ') -notmatch '1500') { throw 'SelfTest 9 (release notes > 1500) should fail.' }

        # 10. Bad VTT header rejected
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\release-notes\v1.0.0.txt'), "Clean notes`n", $utf8)
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\trailers\01-demo.en-US.vtt'), "NOTVTT`n", $utf8)
        $r10 = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe
        if ($r10.Passed -or ($r10.Errors -join ' ') -notmatch 'WEBVTT') { throw 'SelfTest 10 (invalid VTT header) should fail.' }

        # Restore clean VTT for jargon tests
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\trailers\01-demo.en-US.vtt'), "WEBVTT`n`n00:00:00.000 --> 00:00:02.000`nDemo.`n", $utf8)

        # 11. Implementation jargon in shopper-facing listing fields & captions rejected
        $o = New-BaseListingObj
        $o.listings['en-US'].shortDescription = 'Fast NAOT local source.'
        $o.listings['en-US'].description = 'Compiled with Native AOT, PublishAot, and self-contained WinUI 3 on Windows App SDK with no .NET SDK.'
        $o.listings['en-US'].features = @('Ships .appxsym debug symbols')
        $o.listings['en-US'].keywords = @('winget', 'native aot')
        $o.listings['en-US'].images[7].description = 'Screenshot of WinUI interface'
        $o.listings['en-US'].trailers[0].title = 'Native AOT overview'
        $o.listings['en-US'].trailers[0].thumbnailDescription = 'Built with Windows App SDK'
        & $writeListing $o
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\trailers\01-demo.en-US.vtt'), "WEBVTT`n`n00:00:00.000 --> 00:00:02.000`nCompiled with Native AOT.`n", $utf8)
        $r11 = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe
        $r11Joined = $r11.Errors -join "`n"
        if ($r11.Passed) { throw 'SelfTest 11 (implementation jargon in shopper fields) should fail.' }
        foreach ($expectedNeedle in @('shortDescription', 'description', 'features\[0\]', 'keywords\[1\]', 'Image caption', 'Trailer title', 'Trailer thumbnailDescription', 'Trailer captions', 'Native AOT', 'NAOT', 'PublishAot', 'self-contained', '\.NET SDK', 'WinUI', 'Windows App SDK', '\.appxsym')) {
            if ($r11Joined -notmatch $expectedNeedle) {
                throw "SelfTest 11 missing expected jargon failure matching '$expectedNeedle'. Actual:`n$r11Joined"
            }
        }
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\trailers\01-demo.en-US.vtt'), "WEBVTT`n`n00:00:00.000 --> 00:00:02.000`nDemo.`n", $utf8)

        # 12. Implementation jargon in release notes rejected
        & $writeListing (New-BaseListingObj)
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\release-notes\v1.0.0.txt'), "Added PerMonitorV2 DPI awareness and deterministic Native AOT builds with .appxsym symbols.`n", $utf8)
        $r12 = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe
        $r12Joined = $r12.Errors -join "`n"
        if ($r12.Passed -or $r12Joined -notmatch 'PerMonitorV2' -or $r12Joined -notmatch 'Native AOT' -or $r12Joined -notmatch '\.appxsym') {
            throw "SelfTest 12 (implementation jargon in release notes) should fail. Actual:`n$r12Joined"
        }
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\release-notes\v1.0.0.txt'), "Clean notes`n", $utf8)

        # 13. Technical terms exempt in notesForCertification, minimumHardware, and recommendedHardware
        $o = New-BaseListingObj
        $o.notesForCertification = 'Requires runFullTrust. Test by running wlr --version. Published as self-contained Native AOT (NAOT, PublishAot) with .appxsym PDBs, PerMonitorV2, WinUI 3, Windows App SDK, and no .NET SDK.'
        $o.listings['en-US'].minimumHardware = @('Windows 10 build 19041 (no .NET SDK or Windows App SDK required)')
        $o.listings['en-US'].recommendedHardware = @('Windows 11 x64 or ARM64 for self-contained Native AOT runtime')
        & $writeListing $o
        $r13 = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe
        if (-not $r13.Passed) {
            throw "SelfTest 13 (exempt technical fields) should pass: $($r13.Errors -join '; ')"
        }

        # 14. Domain allowlist honors MSIX/APPX/MSIXBundle while rejecting disallowed terms & non-allowlistable internals
        $o = New-BaseListingObj
        $o.listings['en-US'].description = 'Serve MSIX, APPX, and MSIXBundle packages directly from your build pipelines.'
        $o.listings['en-US'].features = @('Supports MSIX, APPX, and MSIXBundle installers')
        & $writeListing $o
        $r14a = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe
        if (-not $r14a.Passed) {
            throw "SelfTest 14a (default domain allowlist MSIX/APPX/MSIXBundle) should pass: $($r14a.Errors -join '; ')"
        }
        $r14b = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe -AllowedDomainTerms @()
        if ($r14b.Passed -or ($r14b.Errors -join ' ') -notmatch 'MSIX') {
            throw 'SelfTest 14b (empty allowlist should reject MSIX/APPX/MSIXBundle) should fail.'
        }
        $o.listings['en-US'].description = 'Serve MSIX packages with Native AOT speed.'
        & $writeListing $o
        $r14c = Invoke-StoreListingValidation -Root $temp -ListingFile $listingFile -ExpectedVersion '1.0.0' -SkipFfprobe -AllowedDomainTerms @('MSIX', 'Native AOT')
        if ($r14c.Passed -or ($r14c.Errors -join ' ') -notmatch 'Native AOT') {
            throw 'SelfTest 14c (compilation internals must stay disallowed even if passed in allowlist) should fail.'
        }

        Write-Host 'Test-StoreListing.ps1 -SelfTest passed (14/14 scenarios).'
    }
    finally {
        Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($SelfTest) {
    Invoke-StoreListingSelfTests
    exit 0
}

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}
$resolvedRoot = (Resolve-Path -LiteralPath $RepoRoot).Path
$resolvedListing = if ([string]::IsNullOrWhiteSpace($ListingPath)) {
    Join-Path $resolvedRoot 'store\listing.json'
} else {
    $ListingPath
}

$result = Invoke-StoreListingValidation `
    -Root $resolvedRoot `
    -ListingFile $resolvedListing `
    -ExpectedVersion $Version `
    -ExplicitReleaseNotesPath $ReleaseNotesPath `
    -NoReleaseNotes:$NoReleaseNotes `
    -SkipFfprobe:$SkipFfprobe

foreach ($w in $result.Warnings) {
    Write-Warning $w
}

if (-not $result.Passed) {
    Write-Error ("Store listing validation failed with $($result.Errors.Count) error(s):`n - " + ($result.Errors -join "`n - "))
    exit 1
}

Write-Host "Store listing validation passed for version $($result.Version)."
