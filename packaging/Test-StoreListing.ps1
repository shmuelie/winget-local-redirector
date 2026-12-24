<#
.SYNOPSIS
    Validates Microsoft Store listing metadata (store/listing.json), release notes,
    privacy policy parity, Partner Center artwork, screenshots, trailers, and
    Package.appxmanifest.in identity alignment. Supports both PowerShell 7 and
    Windows PowerShell 5.1.
#>
param(
    [string]$RepoRoot = (Join-Path $PSScriptRoot '..'),
    [string]$Version,
    [switch]$SelfTest
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function Get-RepoVersion {
    param([string]$Root)
    $propsPath = Join-Path $Root 'Directory.Build.props'
    if (-not (Test-Path -LiteralPath $propsPath)) { return $null }
    [xml]$props = Get-Content -LiteralPath $propsPath
    $v = ($props.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
    if ($v) { return $v.Trim() }
    return $null
}

function Normalize-PolicyTokens {
    param([string]$Text)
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

function Test-PngImage {
    param(
        [string]$Path,
        [int]$ExpectedWidth,
        [int]$ExpectedHeight,
        [string]$Label,
        [System.Collections.Generic.List[string]]$Errors
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        $Errors.Add("${Label}: file not found at '$Path'.")
        return
    }

    try {
        $bmp = [System.Drawing.Bitmap]::FromFile($Path)
        try {
            if ($bmp.Width -ne $ExpectedWidth -or $bmp.Height -ne $ExpectedHeight) {
                $Errors.Add("${Label}: expected ${ExpectedWidth}x${ExpectedHeight}, got $($bmp.Width)x$($bmp.Height).")
            }
            $nonEmpty = $false
            $stepX = [Math]::Max(1, [int]($bmp.Width / 24))
            $stepY = [Math]::Max(1, [int]($bmp.Height / 24))
            for ($x = 0; $x -lt $bmp.Width -and -not $nonEmpty; $x += $stepX) {
                for ($y = 0; $y -lt $bmp.Height; $y += $stepY) {
                    $px = $bmp.GetPixel($x, $y)
                    if ($px.A -gt 0 -and ($px.R -gt 0 -or $px.G -gt 0 -or $px.B -gt 0)) {
                        $nonEmpty = $true
                        break
                    }
                }
            }
            if (-not $nonEmpty) {
                $Errors.Add("${Label}: image appears completely blank/transparent.")
            }
        }
        finally {
            $bmp.Dispose()
        }
    }
    catch {
        $Errors.Add("${Label}: failed to decode PNG ('$($_.Exception.Message)').")
    }
}

function Invoke-StoreListingValidation {
    param(
        [string]$Root,
        [string]$TargetVersion
    )

    $errors = New-Object 'System.Collections.Generic.List[string]'
    $resolvedRoot = (Resolve-Path -LiteralPath $Root).Path

    $schemaPath = Join-Path $resolvedRoot 'store\listing.schema.json'
    $listingPath = Join-Path $resolvedRoot 'store\listing.json'
    $privacyTxtPath = Join-Path $resolvedRoot 'store\privacy-policy.txt'
    $privacyMdPath = Join-Path $resolvedRoot 'PRIVACY.md'
    $manifestPath = Join-Path $resolvedRoot 'packaging\Package.appxmanifest.in'

    if (-not (Test-Path -LiteralPath $schemaPath)) {
        $errors.Add("Missing schema file: $schemaPath")
    }
    else {
        try {
            $null = Get-Content -LiteralPath $schemaPath -Raw -Encoding UTF8 | ConvertFrom-Json
        }
        catch {
            $errors.Add("Invalid JSON in store/listing.schema.json: $($_.Exception.Message)")
        }
    }

    if (-not (Test-Path -LiteralPath $listingPath)) {
        $errors.Add("Missing listing file: $listingPath")
        return @($errors)
    }

    $listing = $null
    try {
        $listing = Get-Content -LiteralPath $listingPath -Raw -Encoding UTF8 | ConvertFrom-Json
    }
    catch {
        $errors.Add("Invalid JSON in store/listing.json: $($_.Exception.Message)")
        return @($errors)
    }

    if ($listing.schemaVersion -ne 1) {
        $errors.Add('schemaVersion must be 1.')
    }
    if (-not $listing.productId -or $listing.productId -notmatch '^9[A-Z0-9]{11}$') {
        $errors.Add("productId '$($listing.productId)' must match 12-character Store ID (^9[A-Z0-9]{11}$).")
    }

    if (-not $listing.identity) {
        $errors.Add('Missing required section: identity.')
    }
    else {
        foreach ($field in @('name', 'publisher', 'publisherDisplayName', 'displayName')) {
            if ([string]::IsNullOrWhiteSpace($listing.identity.$field)) {
                $errors.Add("identity.$field is required.")
            }
        }
        if ($listing.identity.publisher -and $listing.identity.publisher -notmatch '^CN=') {
            $errors.Add("identity.publisher must start with 'CN='.")
        }
        if ($listing.identity.publisher -like '*OID.2.25.311729368913984317654407730594956997722*') {
            $errors.Add('identity.publisher must not include the unsigned OID.')
        }
    }

    if (Test-Path -LiteralPath $manifestPath) {
        [xml]$manifest = Get-Content -LiteralPath $manifestPath
        $ns = New-Object System.Xml.XmlNamespaceManager($manifest.NameTable)
        $ns.AddNamespace('m', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
        $idNode = $manifest.SelectSingleNode('/m:Package/m:Identity', $ns)
        $dispNode = $manifest.SelectSingleNode('/m:Package/m:Properties/m:DisplayName', $ns)
        $pubDispNode = $manifest.SelectSingleNode('/m:Package/m:Properties/m:PublisherDisplayName', $ns)

        if ($listing.identity) {
            if ($idNode -and $idNode.GetAttribute('Name') -ne $listing.identity.name) {
                $errors.Add("Package.appxmanifest.in Identity Name '$($idNode.GetAttribute('Name'))' != listing.identity.name '$($listing.identity.name)'.")
            }
            if ($dispNode -and $dispNode.InnerText -ne $listing.identity.displayName) {
                $errors.Add("Package.appxmanifest.in DisplayName '$($dispNode.InnerText)' != listing.identity.displayName '$($listing.identity.displayName)'.")
            }
            if ($pubDispNode -and $pubDispNode.InnerText -ne $listing.identity.publisherDisplayName) {
                $errors.Add("Package.appxmanifest.in PublisherDisplayName '$($pubDispNode.InnerText)' != listing.identity.publisherDisplayName '$($listing.identity.publisherDisplayName)'.")
            }
        }
    }

    if (-not $listing.listings -or -not $listing.listings.'en-us') {
        $errors.Add("Missing required listing locale 'en-us'.")
    }
    else {
        $en = $listing.listings.'en-us'
        if ([string]::IsNullOrWhiteSpace($en.title) -or $en.title.Length -gt 200) {
            $errors.Add('en-us.title must be 1..200 characters.')
        }
        if ([string]::IsNullOrWhiteSpace($en.shortTitle) -or $en.shortTitle.Length -gt 50) {
            $errors.Add('en-us.shortTitle must be 1..50 characters.')
        }
        if ([string]::IsNullOrWhiteSpace($en.shortDescription) -or $en.shortDescription.Length -gt 250) {
            $errors.Add('en-us.shortDescription must be 1..250 characters.')
        }
        if ([string]::IsNullOrWhiteSpace($en.description) -or $en.description.Length -gt 10000) {
            $errors.Add('en-us.description must be 1..10000 characters.')
        }

        $features = @($en.features)
        if ($features.Count -lt 1 -or $features.Count -gt 20) {
            $errors.Add("en-us.features must have 1..20 items (found $($features.Count)).")
        }
        foreach ($f in $features) {
            if ([string]::IsNullOrWhiteSpace($f) -or $f.Length -gt 200) {
                $errors.Add("en-us.features entry exceeds 200 chars or is empty.")
            }
        }

        $terms = @($en.searchTerms)
        if ($terms.Count -lt 1 -or $terms.Count -gt 7) {
            $errors.Add("en-us.searchTerms must have 1..7 items (found $($terms.Count)).")
        }
        foreach ($t in $terms) {
            if ([string]::IsNullOrWhiteSpace($t) -or $t.Length -gt 40) {
                $errors.Add("en-us.searchTerms entry '$t' must be 1..40 characters.")
            }
        }

        foreach ($urlField in @('privacyPolicyUrl', 'websiteUrl', 'supportUrl')) {
            $val = $en.$urlField
            if ([string]::IsNullOrWhiteSpace($val) -or $val -notmatch '^https://') {
                $errors.Add("en-us.$urlField must be an https:// URL.")
            }
        }

        if ([string]::IsNullOrWhiteSpace($en.copyrightAndTrademarkInfo) -or $en.copyrightAndTrademarkInfo.Length -gt 200) {
            $errors.Add('en-us.copyrightAndTrademarkInfo must be 1..200 characters.')
        }

        if ([string]::IsNullOrWhiteSpace($en.releaseNotesPath)) {
            $errors.Add('en-us.releaseNotesPath is required.')
        }
        else {
            $rnFull = Join-Path $resolvedRoot ($en.releaseNotesPath -replace '/', '\')
            if (-not (Test-Path -LiteralPath $rnFull)) {
                $errors.Add("Release notes file not found: $($en.releaseNotesPath)")
            }
            else {
                $rnText = (Get-Content -LiteralPath $rnFull -Raw -Encoding UTF8).Trim()
                if ([string]::IsNullOrWhiteSpace($rnText)) {
                    $errors.Add("Release notes file '$($en.releaseNotesPath)' is empty.")
                }
                elseif ($rnText.Length -gt 1500) {
                    $errors.Add("Release notes file '$($en.releaseNotesPath)' is $($rnText.Length) chars (Partner Center max is 1500).")
                }
                if ($rnText -match '(?m)^#{1,6}\s' -or $rnText -match '\[[^\]]+\]\(https?://[^\)]+\)') {
                    $errors.Add("Release notes file '$($en.releaseNotesPath)' must be plain text without Markdown headings or links.")
                }
            }
        }

        if ($TargetVersion) {
            $expectedRnRel = "store/release-notes/v$TargetVersion.txt"
            $expectedRnFull = Join-Path $resolvedRoot ($expectedRnRel -replace '/', '\')
            if (-not (Test-Path -LiteralPath $expectedRnFull)) {
                $errors.Add("Expected versioned release notes file '$expectedRnRel' not found for version '$TargetVersion'.")
            }
            else {
                $verRnText = (Get-Content -LiteralPath $expectedRnFull -Raw -Encoding UTF8).Trim()
                if ($verRnText.Length -gt 1500) {
                    $errors.Add("Release notes '$expectedRnRel' exceeds 1500 characters ($($verRnText.Length)).")
                }
            }
        }
    }

    if (-not $listing.capabilities -or -not $listing.capabilities.restrictedCapabilities) {
        $errors.Add('Missing capabilities.restrictedCapabilities.')
    }
    else {
        $caps = @($listing.capabilities.restrictedCapabilities)
        $fullTrust = @($caps | Where-Object { $_.name -eq 'runFullTrust' })
        if ($fullTrust.Count -ne 1) {
            $errors.Add('capabilities.restrictedCapabilities must include a runFullTrust justification.')
        }
        elseif ([string]::IsNullOrWhiteSpace($fullTrust[0].justification) -or $fullTrust[0].justification.Length -lt 20 -or $fullTrust[0].justification.Length -gt 2000) {
            $errors.Add('runFullTrust justification must be 20..2000 characters.')
        }
    }

    $expectedAssets = @{
        'Icon' = @(300, 300)
        'StoreLogoSquare' = @(1080, 1080)
        'StoreLogo9x16' = @(1440, 2160)
        'PromotionalArt16x9' = @(1920, 1080)
        'BoxArt' = @(358, 358)
        'FeatureBanner' = @(1000, 800)
        'CompactBanner' = @(414, 180)
    }

    $assets = @($listing.assets)
    $seenAssetTypes = @{}
    foreach ($asset in $assets) {
        if (-not $expectedAssets.ContainsKey($asset.type)) {
            $errors.Add("Unexpected asset type '$($asset.type)'.")
            continue
        }
        $seenAssetTypes[$asset.type] = $true
        $dims = $expectedAssets[$asset.type]
        if ($asset.width -ne $dims[0] -or $asset.height -ne $dims[1]) {
            $errors.Add("Asset '$($asset.type)' declares $($asset.width)x$($asset.height), expected $($dims[0])x$($dims[1]).")
        }
        if ($asset.type -eq 'PromotionalArt16x9' -and -not $asset.textFree) {
            $errors.Add('PromotionalArt16x9 must declare textFree=true.')
        }
        $assetFull = Join-Path $resolvedRoot ($asset.path -replace '/', '\')
        Test-PngImage -Path $assetFull -ExpectedWidth $dims[0] -ExpectedHeight $dims[1] -Label "Asset $($asset.type)" -Errors $errors
    }
    foreach ($reqType in $expectedAssets.Keys) {
        if (-not $seenAssetTypes.ContainsKey($reqType)) {
            $errors.Add("Missing required Partner Center asset '$reqType'.")
        }
    }

    $screenshots = @($listing.screenshots)
    if ($screenshots.Count -lt 1 -or $screenshots.Count -gt 10) {
        $errors.Add("screenshots must contain 1..10 items (found $($screenshots.Count)).")
    }
    foreach ($ss in $screenshots) {
        if ([string]::IsNullOrWhiteSpace($ss.caption) -or $ss.caption.Length -gt 200) {
            $errors.Add("Screenshot '$($ss.path)' caption must be 1..200 characters.")
        }
        if ($ss.width -ne 1920 -or $ss.height -ne 1080) {
            $errors.Add("Screenshot '$($ss.path)' must declare 1920x1080.")
        }
        $ssFull = Join-Path $resolvedRoot ($ss.path -replace '/', '\')
        Test-PngImage -Path $ssFull -ExpectedWidth 1920 -ExpectedHeight 1080 -Label "Screenshot $($ss.path)" -Errors $errors
    }

    if ($listing.trailers) {
        foreach ($tr in @($listing.trailers)) {
            foreach ($pField in @('videoPath', 'thumbnailPath', 'captionsPath')) {
                $rel = $tr.$pField
                if ([string]::IsNullOrWhiteSpace($rel)) {
                    $errors.Add("Trailer '$($tr.title)' missing $pField.")
                }
                else {
                    $full = Join-Path $resolvedRoot ($rel -replace '/', '\')
                    if (-not (Test-Path -LiteralPath $full) -or (Get-Item -LiteralPath $full).Length -le 0) {
                        $errors.Add("Trailer '$($tr.title)' $pField file missing or empty: $rel")
                    }
                    elseif ($pField -eq 'thumbnailPath') {
                        Test-PngImage -Path $full -ExpectedWidth 1920 -ExpectedHeight 1080 -Label "Trailer thumbnail $rel" -Errors $errors
                    }
                }
            }
        }
    }

    # Privacy policy parity check
    if (-not (Test-Path -LiteralPath $privacyMdPath)) {
        $errors.Add("Missing PRIVACY.md at '$privacyMdPath'.")
    }
    if (-not (Test-Path -LiteralPath $privacyTxtPath)) {
        $errors.Add("Missing store/privacy-policy.txt at '$privacyTxtPath'.")
    }
    if ((Test-Path -LiteralPath $privacyMdPath) -and (Test-Path -LiteralPath $privacyTxtPath)) {
        $mdText = Get-Content -LiteralPath $privacyMdPath -Raw -Encoding UTF8
        $txtText = Get-Content -LiteralPath $privacyTxtPath -Raw -Encoding UTF8

        $mdNorm = Normalize-PolicyTokens -Text $mdText
        $txtNorm = Normalize-PolicyTokens -Text $txtText

        $requiredSnippets = @(
            '1. no telemetry or publisher data collection',
            '2. credentials',
            '3. data stored locally on your device',
            '4. how to delete or clear local data',
            '5. network disclosures',
            '6. changes',
            '56889shmuelie.localredirectorforwinget',
            '1.28.0'
        )
        foreach ($snip in $requiredSnippets) {
            if ($mdNorm.IndexOf($snip, [System.StringComparison]::Ordinal) -lt 0) {
                $errors.Add("PRIVACY.md is missing required clause '$snip'.")
            }
            if ($txtNorm.IndexOf($snip, [System.StringComparison]::Ordinal) -lt 0) {
                $errors.Add("store/privacy-policy.txt is missing required clause '$snip'.")
            }
        }

        $mdDate = [regex]::Match($mdText, 'Effective Date:\*?\*?\s*([^\r\n]+)')
        $txtDate = [regex]::Match($txtText, 'Effective Date:\s*([^\r\n]+)')
        if (-not $mdDate.Success -or -not $txtDate.Success -or $mdDate.Groups[1].Value.Trim() -ne $txtDate.Groups[1].Value.Trim()) {
            $errors.Add("Effective Date mismatch between PRIVACY.md and store/privacy-policy.txt.")
        }

        if ($mdText -like '*ShmueliEnglard.WingetLocalRedirector*' -or $txtText -like '*ShmueliEnglard.WingetLocalRedirector*') {
            $errors.Add('Privacy policy still references legacy package identity ShmueliEnglard.WingetLocalRedirector.')
        }
    }

    return @($errors)
}

function New-SolidTestPng {
    param([string]$Path, [int]$Width, [int]$Height)
    $dir = Split-Path -Parent $Path
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    $bmp = [System.Drawing.Bitmap]::new($Width, $Height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try {
            $g.Clear([System.Drawing.Color]::FromArgb(255, 14, 46, 82))
        }
        finally {
            $g.Dispose()
        }
        $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $bmp.Dispose()
    }
}

function Invoke-SelfTest {
    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-listing-selftest-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
    try {
        function New-ValidFixture {
            param([string]$Dir)
            Remove-Item -LiteralPath $Dir -Recurse -Force -ErrorAction SilentlyContinue
            New-Item -ItemType Directory -Path (Join-Path $Dir 'store\release-notes') -Force | Out-Null
            New-Item -ItemType Directory -Path (Join-Path $Dir 'store\assets') -Force | Out-Null
            New-Item -ItemType Directory -Path (Join-Path $Dir 'store\screenshots') -Force | Out-Null
            New-Item -ItemType Directory -Path (Join-Path $Dir 'packaging') -Force | Out-Null

            Copy-Item -LiteralPath (Join-Path $RepoRoot 'Directory.Build.props') -Destination (Join-Path $Dir 'Directory.Build.props')
            Copy-Item -LiteralPath (Join-Path $RepoRoot 'packaging\Package.appxmanifest.in') -Destination (Join-Path $Dir 'packaging\Package.appxmanifest.in')
            Copy-Item -LiteralPath (Join-Path $RepoRoot 'PRIVACY.md') -Destination (Join-Path $Dir 'PRIVACY.md')
            Copy-Item -LiteralPath (Join-Path $RepoRoot 'store\listing.schema.json') -Destination (Join-Path $Dir 'store\listing.schema.json')
            Copy-Item -LiteralPath (Join-Path $RepoRoot 'store\listing.json') -Destination (Join-Path $Dir 'store\listing.json')
            Copy-Item -LiteralPath (Join-Path $RepoRoot 'store\privacy-policy.txt') -Destination (Join-Path $Dir 'store\privacy-policy.txt')
            Copy-Item -Path (Join-Path $RepoRoot 'store\release-notes\*.txt') -Destination (Join-Path $Dir 'store\release-notes')

            $assetSpecs = @(
                @('Icon.png', 300, 300),
                @('StoreLogoSquare.png', 1080, 1080),
                @('StoreLogo9x16.png', 1440, 2160),
                @('PromotionalArt16x9.png', 1920, 1080),
                @('BoxArt.png', 358, 358),
                @('FeatureBanner.png', 1000, 800),
                @('CompactBanner.png', 414, 180)
            )
            foreach ($sp in $assetSpecs) {
                New-SolidTestPng -Path (Join-Path $Dir "store\assets\$($sp[0])") -Width $sp[1] -Height $sp[2]
            }
            $listingObj = Get-Content -LiteralPath (Join-Path $Dir 'store\listing.json') -Raw | ConvertFrom-Json
            foreach ($ss in @($listingObj.screenshots)) {
                New-SolidTestPng -Path (Join-Path $Dir ($ss.path -replace '/', '\')) -Width 1920 -Height 1080
            }
        }

        $ver = Get-RepoVersion -Root $RepoRoot

        # 1. Positive case
        $fx1 = Join-Path $tempRoot 'valid'
        New-ValidFixture -Dir $fx1
        $res1 = Invoke-StoreListingValidation -Root $fx1 -TargetVersion $ver
        if ($res1.Count -ne 0) {
            throw "SelfTest valid fixture failed unexpectedly: $($res1 -join '; ')"
        }

        # 2. Release notes > 1500 chars
        $fx2 = Join-Path $tempRoot 'long-notes'
        New-ValidFixture -Dir $fx2
        Set-Content -LiteralPath (Join-Path $fx2 "store\release-notes\v$ver.txt") -Value ('A' * 1501) -Encoding utf8
        $res2 = Invoke-StoreListingValidation -Root $fx2 -TargetVersion $ver
        if ($res2.Count -eq 0 -or -not ($res2 -join ' ' -match '1500')) {
            throw 'SelfTest failed: expected >1500 char release notes rejection.'
        }

        # 3. Missing required field / excess search terms
        $fx3 = Join-Path $tempRoot 'bad-terms'
        New-ValidFixture -Dir $fx3
        $j3 = Get-Content -LiteralPath (Join-Path $fx3 'store\listing.json') -Raw | ConvertFrom-Json
        $j3.listings.'en-us'.searchTerms = @('a','b','c','d','e','f','g','h')
        $j3.listings.'en-us'.shortDescription = ''
        $j3 | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $fx3 'store\listing.json') -Encoding utf8
        $res3 = Invoke-StoreListingValidation -Root $fx3 -TargetVersion $ver
        if ($res3.Count -lt 2) {
            throw 'SelfTest failed: expected searchTerms overflow and missing shortDescription rejections.'
        }

        # 4. Wrong image dimensions
        $fx4 = Join-Path $tempRoot 'bad-dim'
        New-ValidFixture -Dir $fx4
        New-SolidTestPng -Path (Join-Path $fx4 'store\assets\Icon.png') -Width 128 -Height 128
        $res4 = Invoke-StoreListingValidation -Root $fx4 -TargetVersion $ver
        if ($res4.Count -eq 0 -or -not ($res4 -join ' ' -match '300x300')) {
            throw 'SelfTest failed: expected wrong artwork dimension rejection.'
        }

        # 5. Missing trailer captions/thumbnail
        $fx5 = Join-Path $tempRoot 'bad-trailer'
        New-ValidFixture -Dir $fx5
        $j5 = Get-Content -LiteralPath (Join-Path $fx5 'store\listing.json') -Raw | ConvertFrom-Json
        $j5.trailers = @([pscustomobject]@{
            title = 'Demo'
            videoPath = 'store/trailers/demo.mp4'
            thumbnailPath = 'store/trailers/demo.png'
            captionsPath = 'store/trailers/demo.vtt'
        })
        $j5 | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $fx5 'store\listing.json') -Encoding utf8
        $res5 = Invoke-StoreListingValidation -Root $fx5 -TargetVersion $ver
        if ($res5.Count -lt 3) {
            throw 'SelfTest failed: expected missing trailer video/thumbnail/captions rejections.'
        }

        # 6. Broken privacy policy parity
        $fx6 = Join-Path $tempRoot 'bad-privacy'
        New-ValidFixture -Dir $fx6
        Set-Content -LiteralPath (Join-Path $fx6 'store\privacy-policy.txt') -Value 'Effective Date: January 1, 2020' -Encoding utf8
        $res6 = Invoke-StoreListingValidation -Root $fx6 -TargetVersion $ver
        if ($res6.Count -eq 0 -or -not ($res6 -join ' ' -match 'Effective Date mismatch')) {
            throw 'SelfTest failed: expected broken privacy policy parity rejection.'
        }

        Write-Host 'Test-StoreListing.ps1 -SelfTest passed (6/6 scenarios).'
    }
    finally {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($SelfTest) {
    Invoke-SelfTest
    return
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = Get-RepoVersion -Root $RepoRoot
}

$validationErrors = Invoke-StoreListingValidation -Root $RepoRoot -TargetVersion $Version
if ($validationErrors.Count -gt 0) {
    Write-Error ("Store listing validation failed with $($validationErrors.Count) error(s):`n - " + ($validationErrors -join "`n - "))
    exit 1
}

Write-Host "Store listing validation passed (version $Version)."
