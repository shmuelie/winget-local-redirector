<#
.SYNOPSIS
    Builds a deterministic full or true-delta Microsoft Store Partner Center
    submission bundle (*-store-listing.zip) with cross-PowerShell canonical
    SHA-256 state tracking.

.DESCRIPTION
    Compares the current store/listing.json, release notes, privacy policy,
    Store artwork, screenshots, and trailer sub-files (.mp4, thumbnail .png,
    .vtt) against a prior baseline (a previous *-store-listing.zip or
    listing-state.json) and packages ONLY changed fields and binaries unless
    -Full is specified.

    Always included in the ZIP:
      - listing-state.json     Canonical cross-PS SHA-256 snapshot
      - changes.json           Machine-readable diff summary
      - partner-center-guide.md Human-readable checklist (changed items only)
      - bundle-manifest.json   SHA-256 inventory of every file in the ZIP

    Included only when changed (or -Full):
      - submission-api.json    True delta Partner Center Submission API patch
      - properties.json        Product & properties snapshot
      - privacy-policy.txt     Plain-text privacy policy
      - release-notes.txt      Plain-text "What's new" notes
      - assets/*, screenshots/*, trailers/*  Changed/added binaries only

    Supports both PowerShell 7 and Windows PowerShell 5.1 with identical
    canonical listing-state.json SHA-256 hashes.

.PARAMETER RepoRoot
    Repository root path. Defaults to the parent of scripts/.

.PARAMETER ListingPath
    Optional path to store/listing.json.

.PARAMETER Version
    Target SemVer version. Defaults to <Version> in Directory.Build.props.

.PARAMETER ReleaseNotesPath
    Optional explicit path to release notes (overrides convention
    store/release-notes/v<Version>.txt).

.PARAMETER OutputPath
    Destination ZIP path. Defaults to
    artifacts/store-listing/winget-local-redirector-v<Version>-store-listing.zip.

.PARAMETER PreviousStatePath
    Prior *-store-listing.zip or listing-state.json for delta calculation.

.PARAMETER Full
    Force a full baseline bundle containing every field and asset.

.PARAMETER NoSaveState
    Do not update artifacts/store-listing/last-listing-state.json.

.PARAMETER SelfTest
    Run offline regression tests for full and delta bundling, then exit.

.EXAMPLE
    pwsh .\scripts\Build-StoreSubmissionBundle.ps1 -Full -NoSaveState
#>
[CmdletBinding()]
param(
    [string] $RepoRoot,
    [string] $ListingPath,
    [string] $Version,
    [string] $ReleaseNotesPath,
    [string] $OutputPath,
    [string] $PreviousStatePath,
    [switch] $Full,
    [switch] $NoSaveState,
    [switch] $SelfTest
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$script:Utf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Get-RepoVersion {
    param([string] $Root)
    $propsPath = Join-Path $Root 'Directory.Build.props'
    [xml]$props = Get-Content -LiteralPath $propsPath
    return ($props.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
}

function Get-Sha256HexFromBytes {
    param([byte[]] $Bytes)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha.ComputeHash($Bytes)
        return ([System.BitConverter]::ToString($hash) -replace '-', '').ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }
}

function Get-Utf8Sha256 {
    param([string] $Text)
    $normalized = ($Text -replace "`r`n", "`n") -replace "`r", "`n"
    return Get-Sha256HexFromBytes -Bytes $script:Utf8NoBom.GetBytes($normalized)
}

function Get-FileSha256 {
    param([string] $Path)
    return Get-Sha256HexFromBytes -Bytes ([System.IO.File]::ReadAllBytes($Path))
}

function ConvertTo-CanonicalJson {
    param(
        $Value,
        [int] $Indent = 0
    )

    $pad = '  ' * $Indent
    $childPad = '  ' * ($Indent + 1)

    if ($null -eq $Value) { return 'null' }
    if ($Value -is [bool]) {
        if ($Value) { return 'true' } else { return 'false' }
    }
    if ($Value -is [int] -or $Value -is [long] -or $Value -is [double] -or $Value -is [decimal]) {
        return [System.Convert]::ToString($Value, [System.Globalization.CultureInfo]::InvariantCulture)
    }
    if ($Value -is [string]) {
        $sb = New-Object System.Text.StringBuilder
        [void]$sb.Append('"')
        foreach ($ch in $Value.ToCharArray()) {
            $code = [int]$ch
            switch ($ch) {
                '"'  { [void]$sb.Append('\"') }
                '\'  { [void]$sb.Append('\\') }
                "`b" { [void]$sb.Append('\b') }
                "`f" { [void]$sb.Append('\f') }
                "`n" { [void]$sb.Append('\n') }
                "`r" { [void]$sb.Append('\r') }
                "`t" { [void]$sb.Append('\t') }
                default {
                    if ($code -lt 32) {
                        [void]$sb.Append(('\u{0:x4}' -f $code))
                    } else {
                        [void]$sb.Append($ch)
                    }
                }
            }
        }
        [void]$sb.Append('"')
        return $sb.ToString()
    }
    if ($Value -is [System.Collections.IDictionary]) {
        $keys = @($Value.Keys | ForEach-Object { [string]$_ } | Sort-Object -CaseSensitive)
        if ($keys.Count -eq 0) { return '{}' }
        $parts = New-Object 'System.Collections.Generic.List[string]'
        foreach ($k in $keys) {
            $kJson = ConvertTo-CanonicalJson -Value $k -Indent 0
            $vJson = ConvertTo-CanonicalJson -Value $Value[$k] -Indent ($Indent + 1)
            $parts.Add("${childPad}${kJson}: ${vJson}")
        }
        return "{`n" + ($parts -join ",`n") + "`n${pad}}"
    }
    if ($Value -is [pscustomobject]) {
        $dict = @{}
        foreach ($prop in $Value.PSObject.Properties) {
            $dict[$prop.Name] = $prop.Value
        }
        return ConvertTo-CanonicalJson -Value $dict -Indent $Indent
    }
    if ($Value -is [System.Collections.IEnumerable]) {
        $items = @()
        foreach ($item in $Value) {
            $items += (ConvertTo-CanonicalJson -Value $item -Indent ($Indent + 1))
        }
        if ($items.Count -eq 0) { return '[]' }
        $lines = $items | ForEach-Object { "${childPad}$_" }
        return "[`n" + ($lines -join ",`n") + "`n${pad}]"
    }
    return ConvertTo-CanonicalJson -Value ([string]$Value) -Indent 0
}

function Get-CanonicalSha256 {
    param($Value)
    return Get-Utf8Sha256 -Text (ConvertTo-CanonicalJson -Value $Value -Indent 0)
}

function Get-ObjectPropertyValue {
    param($Obj, [string] $Name)
    if ($null -eq $Obj) { return $null }
    if ($Obj -is [System.Collections.IDictionary]) {
        if ($Obj.Contains($Name)) { return $Obj[$Name] }
        return $null
    }
    $prop = $Obj.PSObject.Properties[$Name]
    if ($null -ne $prop) { return $prop.Value }
    return $null
}

function Read-BaselineState {
    param([string] $Path)
    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return $null
    }
    $ext = [System.IO.Path]::GetExtension($Path).ToLowerInvariant()
    if ($ext -eq '.zip') {
        $zip = [System.IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Path).Path)
        try {
            $entry = $zip.GetEntry('listing-state.json')
            if (-not $entry) {
                throw "Baseline ZIP '$Path' does not contain listing-state.json."
            }
            $reader = New-Object System.IO.StreamReader($entry.Open(), $script:Utf8NoBom)
            try { return ($reader.ReadToEnd() | ConvertFrom-Json) }
            finally { $reader.Dispose() }
        }
        finally {
            $zip.Dispose()
        }
    }
    return ([System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8) | ConvertFrom-Json)
}

function Write-DeterministicZip {
    param(
        [string] $SourceDirectory,
        [string] $DestinationZip
    )
    $parent = Split-Path -Parent $DestinationZip
    if (-not [string]::IsNullOrWhiteSpace($parent) -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    if (Test-Path -LiteralPath $DestinationZip) {
        Remove-Item -LiteralPath $DestinationZip -Force
    }
    $fixedTime = New-Object System.DateTimeOffset(2026, 1, 1, 0, 0, 0, [System.TimeSpan]::Zero)
    $rootFull = [System.IO.Path]::GetFullPath($SourceDirectory).TrimEnd('\') + '\'
    $files = @(Get-ChildItem -LiteralPath $SourceDirectory -Recurse -File | Sort-Object { $_.FullName.Substring($rootFull.Length).Replace('\', '/') })

    $fs = [System.IO.File]::Create($DestinationZip)
    $zip = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create, $false)
    try {
        foreach ($file in $files) {
            $rel = $file.FullName.Substring($rootFull.Length).Replace('\', '/')
            $level = if ($rel -match '\.(png|mp4|zip|msixupload)$') {
                [System.IO.Compression.CompressionLevel]::NoCompression
            } else {
                [System.IO.Compression.CompressionLevel]::Optimal
            }
            $entry = $zip.CreateEntry($rel, $level)
            $entry.LastWriteTime = $fixedTime
            $entryStream = $entry.Open()
            try {
                $inStream = [System.IO.File]::OpenRead($file.FullName)
                try { $inStream.CopyTo($entryStream) }
                finally { $inStream.Dispose() }
            }
            finally {
                $entryStream.Dispose()
            }
        }
    }
    finally {
        $zip.Dispose()
        $fs.Dispose()
    }
}

function Invoke-BuildStoreBundle {
    param(
        [Parameter(Mandatory)][string] $Root,
        [Parameter(Mandatory)][string] $ListingFile,
        [Parameter(Mandatory)][string] $TargetVersion,
        [string] $ExplicitReleaseNotesPath,
        [Parameter(Mandatory)][string] $ZipDestination,
        [string] $BaselinePath,
        [switch] $ForceFull,
        [switch] $SkipSaveState
    )

    if (-not (Test-Path -LiteralPath $ListingFile -PathType Leaf)) {
        throw "Listing file not found: '$ListingFile'."
    }
    $listing = [System.IO.File]::ReadAllText($ListingFile, [System.Text.Encoding]::UTF8) | ConvertFrom-Json

    $rnPath = if (-not [string]::IsNullOrWhiteSpace($ExplicitReleaseNotesPath)) {
        $ExplicitReleaseNotesPath
    } else {
        Join-Path $Root "store\release-notes\v$TargetVersion.txt"
    }
    $releaseNotes = ''
    if (Test-Path -LiteralPath $rnPath -PathType Leaf) {
        $releaseNotes = (([System.IO.File]::ReadAllText($rnPath, [System.Text.Encoding]::UTF8)) -replace "`r`n", "`n" -replace "`r", "`n").TrimEnd("`n")
    }

    $ppRel = [string](Get-ObjectPropertyValue $listing.properties 'privacyPolicyFile')
    $ppPath = if (-not [string]::IsNullOrWhiteSpace($ppRel)) {
        Join-Path $Root ($ppRel -replace '/', '\')
    } else {
        Join-Path $Root 'store\privacy-policy.txt'
    }
    $privacyText = if (Test-Path -LiteralPath $ppPath -PathType Leaf) {
        (([System.IO.File]::ReadAllText($ppPath, [System.Text.Encoding]::UTF8)) -replace "`r`n", "`n" -replace "`r", "`n").TrimEnd("`n")
    } else {
        ''
    }

    # --- Compute current canonical state --------------------------------------
    $currentListingsState = [ordered]@{}
    foreach ($locProp in @($listing.listings.PSObject.Properties | Sort-Object Name -CaseSensitive)) {
        $loc = $locProp.Name
        $entry = $locProp.Value

        $fieldHashes = [ordered]@{}
        $scalarFields = @(
            'title', 'shortTitle', 'sortTitle', 'voiceTitle',
            'shortDescription', 'description', 'features', 'keywords',
            'copyrightAndTrademarkInfo', 'licenseTerms',
            'minimumHardware', 'recommendedHardware'
        )
        foreach ($fname in $scalarFields) {
            $fval = Get-ObjectPropertyValue $entry $fname
            if ($null -ne $fval) {
                $fieldHashes[$fname] = Get-CanonicalSha256 -Value $fval
            }
        }
        $fieldHashes['releaseNotes'] = Get-Utf8Sha256 -Text $releaseNotes

        $imagesState = [ordered]@{}
        foreach ($img in @($entry.images)) {
            $subDir = if ($img.imageType -ceq 'Screenshot') { 'screenshots' } else { 'assets' }
            $leaf = [System.IO.Path]::GetFileName(([string]$img.file -replace '/', '\'))
            $stagedRel = "$subDir/$leaf"
            $imgKey = "$($img.imageType)|$stagedRel"
            $srcFull = Join-Path $Root ([string]$img.file -replace '/', '\')
            if (-not (Test-Path -LiteralPath $srcFull -PathType Leaf)) {
                throw "Image file not found: '$($img.file)'."
            }
            $imagesState[$imgKey] = [ordered]@{
                imageType         = [string]$img.imageType
                fileName          = $stagedRel
                fileSha256        = Get-FileSha256 -Path $srcFull
                descriptionSha256 = Get-Utf8Sha256 -Text ([string]$img.description)
            }
        }

        $trailersState = [ordered]@{}
        foreach ($tr in @($entry.trailers)) {
            $vidLeaf = [System.IO.Path]::GetFileName(([string]$tr.videoFile -replace '/', '\'))
            $thumbLeaf = [System.IO.Path]::GetFileName(([string]$tr.thumbnailFile -replace '/', '\'))
            $stagedVid = "trailers/$vidLeaf"
            $stagedThumb = "trailers/$thumbLeaf"
            $vidFull = Join-Path $Root ([string]$tr.videoFile -replace '/', '\')
            $thumbFull = Join-Path $Root ([string]$tr.thumbnailFile -replace '/', '\')
            if (-not (Test-Path -LiteralPath $vidFull -PathType Leaf)) { throw "Trailer video not found: '$($tr.videoFile)'." }
            if (-not (Test-Path -LiteralPath $thumbFull -PathType Leaf)) { throw "Trailer thumbnail not found: '$($tr.thumbnailFile)'." }

            $vttFile = Get-ObjectPropertyValue $tr 'closedCaptionsFile'
            $stagedVtt = $null
            $vttSha = ''
            if (-not [string]::IsNullOrWhiteSpace([string]$vttFile)) {
                $vttFull = Join-Path $Root ([string]$vttFile -replace '/', '\')
                if (-not (Test-Path -LiteralPath $vttFull -PathType Leaf)) { throw "Trailer captions not found: '$vttFile'." }
                $stagedVtt = 'trailers/' + [System.IO.Path]::GetFileName(([string]$vttFile -replace '/', '\'))
                $vttSha = Get-FileSha256 -Path $vttFull
            }

            $trailersState[$stagedVid] = [ordered]@{
                videoFileName              = $stagedVid
                videoSha256                = Get-FileSha256 -Path $vidFull
                thumbnailFileName          = $stagedThumb
                thumbnailSha256            = Get-FileSha256 -Path $thumbFull
                closedCaptionsFileName     = $(if ($stagedVtt) { $stagedVtt } else { '' })
                closedCaptionsSha256       = $vttSha
                titleSha256                = Get-Utf8Sha256 -Text ([string]$tr.title)
                thumbnailDescriptionSha256 = Get-Utf8Sha256 -Text ([string]$tr.thumbnailDescription)
            }
        }

        $currentListingsState[$loc] = [ordered]@{
            fields   = $fieldHashes
            images   = $imagesState
            trailers = $trailersState
        }
    }

    $currentState = [ordered]@{
        schemaVersion         = 1
        version               = $TargetVersion
        productSha256         = Get-CanonicalSha256 -Value $listing.product
        propertiesSha256      = Get-CanonicalSha256 -Value $listing.properties
        applicationCategorySha256 = Get-Utf8Sha256 -Text ([string]$listing.properties.applicationCategory)
        privacyPolicySha256   = Get-Utf8Sha256 -Text $privacyText
        notesForCertificationSha256 = Get-Utf8Sha256 -Text ([string]$listing.notesForCertification)
        listings              = $currentListingsState
    }

    # --- Resolve baseline -----------------------------------------------------
    $prevState = $null
    if (-not $ForceFull) {
        if (-not [string]::IsNullOrWhiteSpace($BaselinePath)) {
            $prevState = Read-BaselineState -Path $BaselinePath
        } else {
            $defaultLocalState = Join-Path (Split-Path -Parent $ZipDestination) 'last-listing-state.json'
            if (Test-Path -LiteralPath $defaultLocalState -PathType Leaf) {
                $prevState = Read-BaselineState -Path $defaultLocalState
            }
        }
    }

    $mode = if ($ForceFull -or $null -eq $prevState) { 'full' } else { 'delta' }
    $baselineVersion = if ($null -ne $prevState) { [string](Get-ObjectPropertyValue $prevState 'version') } else { $null }

    # --- Stage bundle directory -----------------------------------------------
    $stageDir = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-store-bundle-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

    try {
        function Copy-StagedFile {
            param([string] $SourceRepoRelative, [string] $DestRelative)
            $src = Join-Path $Root ($SourceRepoRelative -replace '/', '\')
            $dst = Join-Path $stageDir ($DestRelative -replace '/', '\')
            $dstDir = Split-Path -Parent $dst
            if (-not (Test-Path -LiteralPath $dstDir)) {
                New-Item -ItemType Directory -Path $dstDir -Force | Out-Null
            }
            Copy-Item -LiteralPath $src -Destination $dst -Force
            return ($DestRelative -replace '\\', '/')
        }

        $hasAnyChange = ($mode -eq 'full')
        $changedTopLevel = New-Object 'System.Collections.Generic.List[string]'

        $productChanged = ($mode -eq 'full') -or ($currentState.productSha256 -cne (Get-ObjectPropertyValue $prevState 'productSha256'))
        $propsChanged = ($mode -eq 'full') -or ($currentState.propertiesSha256 -cne (Get-ObjectPropertyValue $prevState 'propertiesSha256'))
        $appCategoryChanged = ($mode -eq 'full') -or ($currentState.applicationCategorySha256 -cne (Get-ObjectPropertyValue $prevState 'applicationCategorySha256'))
        $privacyChanged = ($mode -eq 'full') -or ($currentState.privacyPolicySha256 -cne (Get-ObjectPropertyValue $prevState 'privacyPolicySha256'))
        $notesCertChanged = ($mode -eq 'full') -or ($currentState.notesForCertificationSha256 -cne (Get-ObjectPropertyValue $prevState 'notesForCertificationSha256'))

        if ($productChanged) { $changedTopLevel.Add('product'); $hasAnyChange = $true }
        if ($propsChanged) { $changedTopLevel.Add('properties'); $hasAnyChange = $true }
        if ($appCategoryChanged) { $changedTopLevel.Add('applicationCategory'); $hasAnyChange = $true }
        if ($privacyChanged) { $changedTopLevel.Add('privacyPolicy'); $hasAnyChange = $true }
        if ($notesCertChanged) { $changedTopLevel.Add('notesForCertification'); $hasAnyChange = $true }

        if ($productChanged -or $propsChanged) {
            $propsPayload = [ordered]@{
                product    = $listing.product
                properties = $listing.properties
            }
            [System.IO.File]::WriteAllText((Join-Path $stageDir 'properties.json'), ((ConvertTo-CanonicalJson -Value $propsPayload) + "`n"), $script:Utf8NoBom)
        }
        if ($privacyChanged -and -not [string]::IsNullOrWhiteSpace($privacyText)) {
            [System.IO.File]::WriteAllText((Join-Path $stageDir 'privacy-policy.txt'), ($privacyText + "`n"), $script:Utf8NoBom)
        }

        $guideLines = New-Object 'System.Collections.Generic.List[string]'
        $guideLines.Add("# Microsoft Store Partner Center Submission Guide (v$TargetVersion)")
        $guideLines.Add('')
        $guideLines.Add("- **Product:** $($listing.product.manifestDisplayName) (Store ID ``$($listing.product.storeProductId)``)")
        $guideLines.Add("- **Mode:** ``$mode``$(if ($baselineVersion) { " (baseline: ``v$baselineVersion``)" } else { '' })")
        $guideLines.Add('')

        if ($productChanged -or $propsChanged) {
            $guideLines.Add('## Properties & Identity')
            $guideLines.Add('')
            $guideLines.Add("- **Application Category:** ``$($listing.properties.applicationCategory)`` ($($listing.properties.primaryCategory) / $($listing.properties.subcategory))")
            $guideLines.Add("- **Pricing:** $($listing.properties.pricing.tier)")
            $guideLines.Add("- **Website:** $($listing.properties.websiteUrl)")
            $guideLines.Add("- **Support:** $($listing.properties.supportUrl)")
            $guideLines.Add("- **Privacy Policy URL:** $($listing.properties.privacyPolicyUrl)")
            $guideLines.Add('')
        }
        if ($notesCertChanged) {
            $guideLines.Add('## Notes for Certification')
            $guideLines.Add('')
            $guideLines.Add('```text')
            $guideLines.Add([string]$listing.notesForCertification)
            $guideLines.Add('```')
            $guideLines.Add('')
        }

        $prevListings = Get-ObjectPropertyValue $prevState 'listings'
        $apiListings = [ordered]@{}
        $apiTrailersByVideo = [ordered]@{}
        $localeChangesSummary = [ordered]@{}
        $unchangedFieldsCount = 0
        $unchangedImagesCount = 0
        $unchangedTrailersCount = 0
        $anyReleaseNotesChanged = $false

        foreach ($locProp in @($listing.listings.PSObject.Properties | Sort-Object Name -CaseSensitive)) {
            $loc = $locProp.Name
            $entry = $locProp.Value
            $curLocState = $currentListingsState[$loc]
            $prevLocState = Get-ObjectPropertyValue $prevListings $loc
            $prevLocFields = Get-ObjectPropertyValue $prevLocState 'fields'
            $prevLocImages = Get-ObjectPropertyValue $prevLocState 'images'
            $prevLocTrailers = Get-ObjectPropertyValue $prevLocState 'trailers'

            $deltaBaseListing = [ordered]@{}
            $changedFields = New-Object 'System.Collections.Generic.List[string]'

            foreach ($fKey in $curLocState.fields.Keys) {
                $curHash = $curLocState.fields[$fKey]
                $prevHash = Get-ObjectPropertyValue $prevLocFields $fKey
                if ($mode -eq 'full' -or $curHash -cne $prevHash) {
                    if ($fKey -ceq 'releaseNotes') {
                        if (-not [string]::IsNullOrWhiteSpace($releaseNotes)) {
                            $deltaBaseListing['releaseNotes'] = $releaseNotes
                            $changedFields.Add('releaseNotes')
                            $anyReleaseNotesChanged = $true
                        }
                    } else {
                        $deltaBaseListing[$fKey] = Get-ObjectPropertyValue $entry $fKey
                        $changedFields.Add($fKey)
                    }
                } else {
                    $unchangedFieldsCount++
                }
            }

            # --- Diff images (assets + screenshots) ---------------------------
            $deltaApiImages = New-Object 'System.Collections.Generic.List[object]'
            $addedImages = New-Object 'System.Collections.Generic.List[string]'
            $updatedImageFiles = New-Object 'System.Collections.Generic.List[string]'
            $updatedImageCaptions = New-Object 'System.Collections.Generic.List[string]'
            $removedImages = New-Object 'System.Collections.Generic.List[string]'
            $guideImages = New-Object 'System.Collections.Generic.List[object]'

            foreach ($img in @($entry.images)) {
                $subDir = if ($img.imageType -ceq 'Screenshot') { 'screenshots' } else { 'assets' }
                $leaf = [System.IO.Path]::GetFileName(([string]$img.file -replace '/', '\'))
                $stagedRel = "$subDir/$leaf"
                $imgKey = "$($img.imageType)|$stagedRel"
                $curImg = $curLocState.images[$imgKey]
                $prevImg = Get-ObjectPropertyValue $prevLocImages $imgKey

                if ($mode -eq 'full' -or $null -eq $prevImg) {
                    $staged = Copy-StagedFile -SourceRepoRelative ([string]$img.file) -DestRelative $stagedRel
                    $deltaApiImages.Add([ordered]@{
                        fileName    = $staged
                        fileStatus  = 'PendingUpload'
                        imageType   = [string]$img.imageType
                        description = [string]$img.description
                    })
                    $addedImages.Add($staged)
                    $guideImages.Add([pscustomobject]@{ Action = 'Added'; Type = [string]$img.imageType; File = $staged; Description = [string]$img.description })
                } else {
                    $fileChanged = ($curImg.fileSha256 -cne (Get-ObjectPropertyValue $prevImg 'fileSha256'))
                    $descChanged = ($curImg.descriptionSha256 -cne (Get-ObjectPropertyValue $prevImg 'descriptionSha256'))
                    if ($fileChanged) {
                        $staged = Copy-StagedFile -SourceRepoRelative ([string]$img.file) -DestRelative $stagedRel
                        $deltaApiImages.Add([ordered]@{
                            fileName    = $staged
                            fileStatus  = 'PendingUpload'
                            imageType   = [string]$img.imageType
                            description = [string]$img.description
                        })
                        $updatedImageFiles.Add($staged)
                        $guideImages.Add([pscustomobject]@{ Action = 'Updated file'; Type = [string]$img.imageType; File = $staged; Description = [string]$img.description })
                    } elseif ($descChanged) {
                        $deltaApiImages.Add([ordered]@{
                            fileName    = $stagedRel
                            fileStatus  = 'Uploaded'
                            imageType   = [string]$img.imageType
                            description = [string]$img.description
                        })
                        $updatedImageCaptions.Add($stagedRel)
                        $guideImages.Add([pscustomobject]@{ Action = 'Updated caption only'; Type = [string]$img.imageType; File = $stagedRel; Description = [string]$img.description })
                    } else {
                        $unchangedImagesCount++
                    }
                }
            }

            if ($null -ne $prevLocImages) {
                foreach ($prevImgProp in $prevLocImages.PSObject.Properties) {
                    $prevKey = $prevImgProp.Name
                    if (-not $curLocState.images.Contains($prevKey)) {
                        $pImg = $prevImgProp.Value
                        $removedFile = [string](Get-ObjectPropertyValue $pImg 'fileName')
                        $removedType = [string](Get-ObjectPropertyValue $pImg 'imageType')
                        $deltaApiImages.Add([ordered]@{
                            fileName   = $removedFile
                            fileStatus = 'PendingDelete'
                            imageType  = $removedType
                        })
                        $removedImages.Add($removedFile)
                        $guideImages.Add([pscustomobject]@{ Action = 'Removed'; Type = $removedType; File = $removedFile; Description = '(remove in Partner Center)' })
                    }
                }
            }

            if ($deltaApiImages.Count -gt 0) {
                $deltaBaseListing['images'] = $deltaApiImages.ToArray()
            }

            # --- Diff trailers independently per .mp4, thumbnail .png, .vtt ---
            $addedTrailers = New-Object 'System.Collections.Generic.List[string]'
            $updatedTrailers = New-Object 'System.Collections.Generic.List[string]'
            $removedTrailers = New-Object 'System.Collections.Generic.List[string]'
            $guideTrailers = New-Object 'System.Collections.Generic.List[object]'

            foreach ($tr in @($entry.trailers)) {
                $vidLeaf = [System.IO.Path]::GetFileName(([string]$tr.videoFile -replace '/', '\'))
                $thumbLeaf = [System.IO.Path]::GetFileName(([string]$tr.thumbnailFile -replace '/', '\'))
                $stagedVid = "trailers/$vidLeaf"
                $stagedThumb = "trailers/$thumbLeaf"
                $vttFile = Get-ObjectPropertyValue $tr 'closedCaptionsFile'
                $stagedVtt = if (-not [string]::IsNullOrWhiteSpace([string]$vttFile)) {
                    'trailers/' + [System.IO.Path]::GetFileName(([string]$vttFile -replace '/', '\'))
                } else { $null }

                $curTr = $curLocState.trailers[$stagedVid]
                $prevTr = Get-ObjectPropertyValue $prevLocTrailers $stagedVid

                $isNewTrailer = ($mode -eq 'full') -or ($null -eq $prevTr)
                $vidChanged = $isNewTrailer -or ($curTr.videoSha256 -cne (Get-ObjectPropertyValue $prevTr 'videoSha256'))
                $thumbChanged = $isNewTrailer -or ($curTr.thumbnailSha256 -cne (Get-ObjectPropertyValue $prevTr 'thumbnailSha256'))
                $vttChanged = ($null -ne $stagedVtt) -and ($isNewTrailer -or ($curTr.closedCaptionsSha256 -cne (Get-ObjectPropertyValue $prevTr 'closedCaptionsSha256')))
                $vttRemoved = (-not $isNewTrailer) -and ($null -eq $stagedVtt) -and (-not [string]::IsNullOrWhiteSpace([string](Get-ObjectPropertyValue $prevTr 'closedCaptionsFileName')))
                $titleChanged = $isNewTrailer -or ($curTr.titleSha256 -cne (Get-ObjectPropertyValue $prevTr 'titleSha256'))
                $thumbDescChanged = $isNewTrailer -or ($curTr.thumbnailDescriptionSha256 -cne (Get-ObjectPropertyValue $prevTr 'thumbnailDescriptionSha256'))

                $anyTrChange = $vidChanged -or $thumbChanged -or $vttChanged -or $vttRemoved -or $titleChanged -or $thumbDescChanged
                if (-not $anyTrChange) {
                    $unchangedTrailersCount++
                    continue
                }

                $partsChanged = New-Object 'System.Collections.Generic.List[string]'
                if ($vidChanged) {
                    [void](Copy-StagedFile -SourceRepoRelative ([string]$tr.videoFile) -DestRelative $stagedVid)
                    $partsChanged.Add('video')
                }
                if ($thumbChanged) {
                    [void](Copy-StagedFile -SourceRepoRelative ([string]$tr.thumbnailFile) -DestRelative $stagedThumb)
                    $partsChanged.Add('thumbnail')
                }
                if ($vttChanged) {
                    [void](Copy-StagedFile -SourceRepoRelative ([string]$vttFile) -DestRelative $stagedVtt)
                    $partsChanged.Add('captions')
                } elseif ($vttRemoved) {
                    $partsChanged.Add('captions-removed')
                }
                if ($titleChanged -and -not $isNewTrailer) { $partsChanged.Add('title') }
                if ($thumbDescChanged -and -not $isNewTrailer) { $partsChanged.Add('thumbnail-description') }

                if (-not $apiTrailersByVideo.Contains($stagedVid)) {
                    $apiTrailersByVideo[$stagedVid] = [ordered]@{
                        videoFileName   = $stagedVid
                        videoFileStatus = $(if ($vidChanged) { 'PendingUpload' } else { 'Uploaded' })
                        trailerAssets   = [ordered]@{}
                    }
                }
                $trObj = $apiTrailersByVideo[$stagedVid]
                $assetEntry = [ordered]@{
                    title     = [string]$tr.title
                    imageList = @(
                        [ordered]@{
                            fileName    = $stagedThumb
                            fileStatus  = $(if ($thumbChanged) { 'PendingUpload' } else { 'Uploaded' })
                            description = [string]$tr.thumbnailDescription
                        }
                    )
                }
                if ($stagedVtt) {
                    $assetEntry['closedCaptions'] = @(
                        [ordered]@{
                            fileName   = $stagedVtt
                            fileStatus = $(if ($vttChanged) { 'PendingUpload' } else { 'Uploaded' })
                        }
                    )
                }
                $trObj.trailerAssets[$loc] = $assetEntry

                if ($isNewTrailer) {
                    $addedTrailers.Add($stagedVid)
                    $actionLabel = 'Added'
                } else {
                    $updatedTrailers.Add("$stagedVid ($($partsChanged -join ', '))")
                    $actionLabel = "Updated ($($partsChanged -join ', '))"
                }
                $guideTrailers.Add([pscustomobject]@{
                    Action    = $actionLabel
                    Title     = [string]$tr.title
                    Video     = $(if ($vidChanged) { $stagedVid } else { "$stagedVid (unchanged)" })
                    Thumbnail = $(if ($thumbChanged) { $stagedThumb } else { "$stagedThumb (unchanged)" })
                    Captions  = $(if ($vttChanged) { $stagedVtt } elseif ($stagedVtt) { "$stagedVtt (unchanged)" } elseif ($vttRemoved) { '(removed)' } else { '(none)' })
                })
            }

            if ($null -ne $prevLocTrailers) {
                foreach ($prevTrProp in $prevLocTrailers.PSObject.Properties) {
                    $prevVid = $prevTrProp.Name
                    if (-not $curLocState.trailers.Contains($prevVid)) {
                        $removedTrailers.Add($prevVid)
                        $guideTrailers.Add([pscustomobject]@{
                            Action    = 'Removed'
                            Title     = '(remove in Partner Center)'
                            Video     = $prevVid
                            Thumbnail = ''
                            Captions  = ''
                        })
                    }
                }
            }

            $localeChanged = ($changedFields.Count -gt 0) -or ($guideImages.Count -gt 0) -or ($guideTrailers.Count -gt 0)
            if ($localeChanged) {
                $hasAnyChange = $true
                if ($deltaBaseListing.Count -gt 0) {
                    $apiListings[$loc] = [ordered]@{ baseListing = $deltaBaseListing }
                }
                $localeChangesSummary[$loc] = [ordered]@{
                    changedFields        = $changedFields.ToArray()
                    addedImages          = $addedImages.ToArray()
                    updatedImageFiles    = $updatedImageFiles.ToArray()
                    updatedImageCaptions = $updatedImageCaptions.ToArray()
                    removedImages        = $removedImages.ToArray()
                    addedTrailers        = $addedTrailers.ToArray()
                    updatedTrailers      = $updatedTrailers.ToArray()
                    removedTrailers      = $removedTrailers.ToArray()
                }

                $guideLines.Add("## Store Listing ($loc)")
                $guideLines.Add('')
                foreach ($f in @('title', 'shortTitle', 'sortTitle', 'voiceTitle', 'copyrightAndTrademarkInfo')) {
                    if ($deltaBaseListing.Contains($f)) {
                        $guideLines.Add("- **${f}:** $($deltaBaseListing[$f])")
                    }
                }
                if ($deltaBaseListing.Contains('keywords')) {
                    $guideLines.Add("- **Keywords ($((@($deltaBaseListing['keywords'])).Count)/7):** $(@($deltaBaseListing['keywords']) -join ', ')")
                }
                if ($deltaBaseListing.Contains('shortDescription')) {
                    $guideLines.Add('')
                    $guideLines.Add("### Short Description ($($deltaBaseListing['shortDescription'].Length) chars)")
                    $guideLines.Add('')
                    $guideLines.Add($deltaBaseListing['shortDescription'])
                }
                if ($deltaBaseListing.Contains('description')) {
                    $guideLines.Add('')
                    $guideLines.Add("### Description ($($deltaBaseListing['description'].Length) / 10000 chars)")
                    $guideLines.Add('')
                    $guideLines.Add($deltaBaseListing['description'])
                }
                if ($deltaBaseListing.Contains('releaseNotes')) {
                    $guideLines.Add('')
                    $guideLines.Add("### What's New in This Version ($($releaseNotes.Length) / 1500 chars)")
                    $guideLines.Add('')
                    $guideLines.Add('```text')
                    $guideLines.Add($releaseNotes)
                    $guideLines.Add('```')
                }
                if ($deltaBaseListing.Contains('features')) {
                    $guideLines.Add('')
                    $guideLines.Add("### Product Features ($((@($deltaBaseListing['features'])).Count) / 20)")
                    $guideLines.Add('')
                    foreach ($f in @($deltaBaseListing['features'])) { $guideLines.Add("- $f") }
                }
                if ($deltaBaseListing.Contains('minimumHardware') -or $deltaBaseListing.Contains('recommendedHardware')) {
                    $guideLines.Add('')
                    $guideLines.Add('### Additional System Requirements')
                    if ($deltaBaseListing.Contains('minimumHardware')) {
                        $guideLines.Add('')
                        $guideLines.Add('**Minimum:**')
                        foreach ($h in @($deltaBaseListing['minimumHardware'])) { $guideLines.Add("- $h") }
                    }
                    if ($deltaBaseListing.Contains('recommendedHardware')) {
                        $guideLines.Add('')
                        $guideLines.Add('**Recommended:**')
                        foreach ($h in @($deltaBaseListing['recommendedHardware'])) { $guideLines.Add("- $h") }
                    }
                }
                if ($guideImages.Count -gt 0) {
                    $guideLines.Add('')
                    $guideLines.Add('### Visual Assets & Screenshots')
                    $guideLines.Add('')
                    $guideLines.Add('| Action | Type | File | Caption / Description |')
                    $guideLines.Add('|--------|------|------|-----------------------|')
                    foreach ($gi in $guideImages) {
                        $guideLines.Add("| $($gi.Action) | ``$($gi.Type)`` | ``$($gi.File)`` | $($gi.Description) |")
                    }
                }
                if ($guideTrailers.Count -gt 0) {
                    $guideLines.Add('')
                    $guideLines.Add('### Trailers')
                    $guideLines.Add('')
                    $guideLines.Add('| Action | Title | Video | Thumbnail | Closed Captions |')
                    $guideLines.Add('|--------|-------|-------|-----------|-----------------|')
                    foreach ($gt in $guideTrailers) {
                        $guideLines.Add("| $($gt.Action) | $($gt.Title) | ``$($gt.Video)`` | ``$($gt.Thumbnail)`` | $($gt.Captions) |")
                    }
                }
                $guideLines.Add('')
            }
        }

        $removedLocales = New-Object 'System.Collections.Generic.List[string]'
        if ($null -ne $prevListings) {
            foreach ($prevLocProp in $prevListings.PSObject.Properties) {
                if (-not $currentListingsState.Contains($prevLocProp.Name)) {
                    $removedLocales.Add($prevLocProp.Name)
                    $hasAnyChange = $true
                }
            }
        }

        if ($anyReleaseNotesChanged -and -not [string]::IsNullOrWhiteSpace($releaseNotes)) {
            [System.IO.File]::WriteAllText((Join-Path $stageDir 'release-notes.txt'), ($releaseNotes + "`n"), $script:Utf8NoBom)
        }

        if (-not $hasAnyChange) {
            $guideLines.Add("No Store listing fields or visual assets changed since baseline ``$baselineVersion``.")
            $guideLines.Add('')
        } elseif ($mode -eq 'delta') {
            $guideLines.Add('---')
            $guideLines.Add('')
            $guideLines.Add("Unchanged items omitted: $unchangedFieldsCount field(s), $unchangedImagesCount image(s), $unchangedTrailersCount trailer(s).")
            $guideLines.Add('')
        }

        # Emit true-delta submission-api.json ONLY when API-submittable fields changed
        $submissionApi = [ordered]@{}
        if ($appCategoryChanged) {
            $submissionApi['applicationCategory'] = [string]$listing.properties.applicationCategory
        }
        if ($notesCertChanged) {
            $submissionApi['notesForCertification'] = [string]$listing.notesForCertification
        }
        if ($apiListings.Count -gt 0) {
            $submissionApi['listings'] = $apiListings
        }
        if ($apiTrailersByVideo.Count -gt 0) {
            $trailerVals = New-Object 'System.Collections.Generic.List[object]'
            foreach ($tv in $apiTrailersByVideo.Values) { $trailerVals.Add($tv) }
            $submissionApi['trailers'] = $trailerVals.ToArray()
        }
        if ($submissionApi.Count -gt 0) {
            [System.IO.File]::WriteAllText((Join-Path $stageDir 'submission-api.json'), ((ConvertTo-CanonicalJson -Value $submissionApi) + "`n"), $script:Utf8NoBom)
        }

        $changesObj = [ordered]@{
            mode            = $mode
            version         = $TargetVersion
            baselineVersion = $baselineVersion
            hasChanges      = $hasAnyChange
            changedTopLevel = $changedTopLevel.ToArray()
            locales         = $localeChangesSummary
            removedLocales  = $removedLocales.ToArray()
            unchangedCounts = [ordered]@{
                fields   = $unchangedFieldsCount
                images   = $unchangedImagesCount
                trailers = $unchangedTrailersCount
            }
        }
        [System.IO.File]::WriteAllText((Join-Path $stageDir 'changes.json'), ((ConvertTo-CanonicalJson -Value $changesObj) + "`n"), $script:Utf8NoBom)

        $stateJson = (ConvertTo-CanonicalJson -Value $currentState) + "`n"
        $stateSha = Get-Utf8Sha256 -Text $stateJson
        [System.IO.File]::WriteAllText((Join-Path $stageDir 'listing-state.json'), $stateJson, $script:Utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $stageDir 'partner-center-guide.md'), (($guideLines -join "`n").TrimEnd("`n") + "`n"), $script:Utf8NoBom)

        # Build bundle-manifest.json across all staged files
        $stageRootFull = [System.IO.Path]::GetFullPath($stageDir).TrimEnd('\') + '\'
        $manifestEntries = [ordered]@{}
        foreach ($sf in @(Get-ChildItem -LiteralPath $stageDir -Recurse -File | Sort-Object { $_.FullName.Substring($stageRootFull.Length).Replace('\', '/') })) {
            $rel = $sf.FullName.Substring($stageRootFull.Length).Replace('\', '/')
            $manifestEntries[$rel] = [ordered]@{
                sizeBytes = [long]$sf.Length
                sha256    = Get-FileSha256 -Path $sf.FullName
            }
        }
        $bundleManifest = [ordered]@{
            version = $TargetVersion
            mode    = $mode
            files   = $manifestEntries
        }
        [System.IO.File]::WriteAllText((Join-Path $stageDir 'bundle-manifest.json'), ((ConvertTo-CanonicalJson -Value $bundleManifest) + "`n"), $script:Utf8NoBom)

        Write-DeterministicZip -SourceDirectory $stageDir -DestinationZip $ZipDestination

        if (-not $SkipSaveState) {
            $savedStatePath = Join-Path (Split-Path -Parent $ZipDestination) 'last-listing-state.json'
            [System.IO.File]::WriteAllText($savedStatePath, $stateJson, $script:Utf8NoBom)
        }

        return [pscustomobject]@{
            ZipPath     = $ZipDestination
            Mode        = $mode
            HasChanges  = $hasAnyChange
            StateSha256 = $stateSha
            Changes     = $changesObj
        }
    }
    finally {
        Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# ==============================================================================
# Self-Test Suite (verifies full + true delta bundle behavior offline)
# ==============================================================================
function Get-ZipEntryNames {
    param([string] $ZipPath)
    $z = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try { return @($z.Entries | ForEach-Object { $_.FullName -replace '\\', '/' }) }
    finally { $z.Dispose() }
}

function Read-ZipEntryJson {
    param([string] $ZipPath, [string] $EntryName)
    $z = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        $e = $z.GetEntry($EntryName)
        if (-not $e) { return $null }
        $r = New-Object System.IO.StreamReader($e.Open(), $script:Utf8NoBom)
        try { return ($r.ReadToEnd() | ConvertFrom-Json) }
        finally { $r.Dispose() }
    }
    finally { $z.Dispose() }
}

function Invoke-StoreBundleSelfTests {
    $temp = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-bundle-test-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path (Join-Path $temp 'store\assets') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $temp 'store\screenshots') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $temp 'store\trailers') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $temp 'store\release-notes') -Force | Out-Null
    try {
        [System.IO.File]::WriteAllText((Join-Path $temp 'Directory.Build.props'), '<Project><PropertyGroup><Version>1.0.0</Version></PropertyGroup></Project>', $script:Utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\privacy-policy.txt'), 'Privacy text v1', $script:Utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\release-notes\v1.0.0.txt'), 'Initial release notes', $script:Utf8NoBom)
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\release-notes\v1.1.0.txt'), 'Updated v1.1.0 release notes', $script:Utf8NoBom)
        [System.IO.File]::WriteAllBytes((Join-Path $temp 'store\assets\store-logo-300x300.png'), [byte[]]@(1, 2, 3, 4))
        [System.IO.File]::WriteAllBytes((Join-Path $temp 'store\screenshots\01-main.png'), [byte[]]@(5, 6, 7, 8))
        [System.IO.File]::WriteAllBytes((Join-Path $temp 'store\screenshots\02-extra.png'), [byte[]]@(9, 10, 11, 12))
        [System.IO.File]::WriteAllBytes((Join-Path $temp 'store\trailers\01-demo.mp4'), [byte[]]@(13, 14, 15, 16))
        [System.IO.File]::WriteAllBytes((Join-Path $temp 'store\trailers\01-demo-thumbnail.png'), [byte[]]@(17, 18, 19, 20))
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\trailers\01-demo.en-US.vtt'), "WEBVTT`n`n00:00:00.000 --> 00:00:02.000`nHello`n", $script:Utf8NoBom)

        function New-FixtureListing {
            return [ordered]@{
                schemaVersion = 1
                product = [ordered]@{
                    storeProductId       = '9PPSMF6G2GCF'
                    packageIdentityName  = '56889Shmuelie.LocalRedirectorforWinGet'
                    publisher            = 'CN=B6D01DFD-4799-4299-9BB8-DC2EB384E18C'
                    publisherDisplayName = 'Shmuelie'
                    manifestDisplayName  = 'Local Redirector for WinGet'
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
                    appExtensions               = @()
                }
                notesForCertification = 'Cert notes v1'
                listings = [ordered]@{
                    'en-US' = [ordered]@{
                        title                     = 'Local Redirector for WinGet'
                        shortTitle                = 'Local Redirector'
                        sortTitle                 = 'Local Redirector for WinGet'
                        shortDescription          = 'Short desc'
                        description               = 'Long desc'
                        features                  = @('Feature 1')
                        keywords                  = @('winget')
                        copyrightAndTrademarkInfo = 'Copyright'
                        licenseTerms              = ''
                        minimumHardware           = @('Win10')
                        recommendedHardware       = @('Win11')
                        images                    = @(
                            [ordered]@{ file = 'store/assets/store-logo-300x300.png'; imageType = 'Icon'; description = 'Icon' },
                            [ordered]@{ file = 'store/screenshots/01-main.png'; imageType = 'Screenshot'; description = 'Main caption' },
                            [ordered]@{ file = 'store/screenshots/02-extra.png'; imageType = 'Screenshot'; description = 'Extra caption' }
                        )
                        trailers                  = @(
                            [ordered]@{
                                title                = 'Demo'
                                videoFile            = 'store/trailers/01-demo.mp4'
                                thumbnailFile        = 'store/trailers/01-demo-thumbnail.png'
                                thumbnailDescription = 'Demo thumb'
                                closedCaptionsFile   = 'store/trailers/01-demo.en-US.vtt'
                            }
                        )
                    }
                }
            }
        }

        $listingFile = Join-Path $temp 'store\listing.json'
        $writeObj = { param($o) [System.IO.File]::WriteAllText($listingFile, (ConvertTo-CanonicalJson -Value $o), $script:Utf8NoBom) }

        # 1. Full baseline
        & $writeObj (New-FixtureListing)
        $zipFull = Join-Path $temp 'out-full.zip'
        $rFull = Invoke-BuildStoreBundle -Root $temp -ListingFile $listingFile -TargetVersion '1.0.0' -ZipDestination $zipFull -ForceFull -SkipSaveState
        $entriesFull = Get-ZipEntryNames -ZipPath $zipFull
        foreach ($req in @('listing-state.json', 'changes.json', 'bundle-manifest.json', 'partner-center-guide.md', 'submission-api.json', 'properties.json', 'privacy-policy.txt', 'release-notes.txt', 'assets/store-logo-300x300.png', 'screenshots/01-main.png', 'trailers/01-demo.mp4', 'trailers/01-demo-thumbnail.png', 'trailers/01-demo.en-US.vtt')) {
            if ($entriesFull -notcontains $req) { throw "SelfTest 1 (full): missing '$req'." }
        }

        # 2. No-change delta omits submission-api.json and all media
        $zipNoChange = Join-Path $temp 'out-nochange.zip'
        $rNoChange = Invoke-BuildStoreBundle -Root $temp -ListingFile $listingFile -TargetVersion '1.0.0' -ZipDestination $zipNoChange -BaselinePath $zipFull -SkipSaveState
        if ($rNoChange.HasChanges) { throw 'SelfTest 2 (no-change): expected HasChanges=$false.' }
        $entriesNoChange = Get-ZipEntryNames -ZipPath $zipNoChange
        if ($entriesNoChange -contains 'submission-api.json' -or @($entriesNoChange | Where-Object { $_ -like 'assets/*' -or $_ -like 'screenshots/*' -or $_ -like 'trailers/*' }).Count -gt 0) {
            throw "SelfTest 2 (no-change): unexpected files in delta: $($entriesNoChange -join ', ')"
        }

        # 3. Release-notes-only delta emits ONLY releaseNotes in submission-api.json
        $zipRn = Join-Path $temp 'out-rn.zip'
        $rRn = Invoke-BuildStoreBundle -Root $temp -ListingFile $listingFile -TargetVersion '1.1.0' -ZipDestination $zipRn -BaselinePath $zipFull -SkipSaveState
        $apiRn = Read-ZipEntryJson -ZipPath $zipRn -EntryName 'submission-api.json'
        $baseKeys = @($apiRn.listings.'en-US'.baseListing.PSObject.Properties.Name)
        if ($baseKeys.Count -ne 1 -or $baseKeys[0] -cne 'releaseNotes') {
            throw "SelfTest 3 (release-notes delta): expected only releaseNotes, got $($baseKeys -join ', ')."
        }

        # 4. Caption-only edit emits Uploaded without staging PNG; removal emits PendingDelete; binary edit emits PendingUpload
        $obj4 = New-FixtureListing
        $obj4.listings['en-US'].images[1].description = 'Updated main caption'
        $obj4.listings['en-US'].images = @($obj4.listings['en-US'].images[0], $obj4.listings['en-US'].images[1])
        [System.IO.File]::WriteAllBytes((Join-Path $temp 'store\assets\store-logo-300x300.png'), [byte[]]@(99, 98, 97, 96))
        & $writeObj $obj4
        $zipImg = Join-Path $temp 'out-img.zip'
        [void](Invoke-BuildStoreBundle -Root $temp -ListingFile $listingFile -TargetVersion '1.0.0' -ZipDestination $zipImg -BaselinePath $zipFull -SkipSaveState)
        $entriesImg = Get-ZipEntryNames -ZipPath $zipImg
        if ($entriesImg -notcontains 'assets/store-logo-300x300.png' -or $entriesImg -contains 'screenshots/01-main.png') {
            throw "SelfTest 4 (image delta): unexpected staged files: $($entriesImg -join ', ')"
        }
        $apiImg = Read-ZipEntryJson -ZipPath $zipImg -EntryName 'submission-api.json'
        $imgs = @($apiImg.listings.'en-US'.baseListing.images)
        $statusMap = @{}
        foreach ($im in $imgs) { $statusMap[$im.fileName] = $im.fileStatus }
        if ($statusMap['assets/store-logo-300x300.png'] -cne 'PendingUpload' -or $statusMap['screenshots/01-main.png'] -cne 'Uploaded' -or $statusMap['screenshots/02-extra.png'] -cne 'PendingDelete') {
            throw 'SelfTest 4 (image delta): unexpected fileStatus map.'
        }

        # 5. Trailer VTT-only delta stages ONLY .vtt (omits .mp4 and thumbnail .png)
        [System.IO.File]::WriteAllBytes((Join-Path $temp 'store\assets\store-logo-300x300.png'), [byte[]]@(1, 2, 3, 4))
        & $writeObj (New-FixtureListing)
        [System.IO.File]::WriteAllText((Join-Path $temp 'store\trailers\01-demo.en-US.vtt'), "WEBVTT`n`n00:00:00.000 --> 00:00:02.000`nUpdated caption`n", $script:Utf8NoBom)
        $zipVtt = Join-Path $temp 'out-vtt.zip'
        [void](Invoke-BuildStoreBundle -Root $temp -ListingFile $listingFile -TargetVersion '1.0.0' -ZipDestination $zipVtt -BaselinePath $zipFull -SkipSaveState)
        $entriesVtt = Get-ZipEntryNames -ZipPath $zipVtt
        if ($entriesVtt -notcontains 'trailers/01-demo.en-US.vtt' -or $entriesVtt -contains 'trailers/01-demo.mp4' -or $entriesVtt -contains 'trailers/01-demo-thumbnail.png') {
            throw "SelfTest 5 (VTT-only delta): unexpected trailer files staged: $($entriesVtt -join ', ')"
        }
        $apiVtt = Read-ZipEntryJson -ZipPath $zipVtt -EntryName 'submission-api.json'
        if ($apiVtt.trailers[0].videoFileStatus -cne 'Uploaded' -or $apiVtt.trailers[0].trailerAssets.'en-US'.closedCaptions[0].fileStatus -cne 'PendingUpload') {
            throw 'SelfTest 5 (VTT-only delta): unexpected trailer statuses.'
        }

        # 6. -Full override ignores baseline
        $zipForce = Join-Path $temp 'out-force.zip'
        $rForce = Invoke-BuildStoreBundle -Root $temp -ListingFile $listingFile -TargetVersion '1.0.0' -ZipDestination $zipForce -BaselinePath $zipFull -ForceFull -SkipSaveState
        if ($rForce.Mode -cne 'full') { throw 'SelfTest 6 (-Full override): expected mode=full.' }

        Write-Host "Build-StoreSubmissionBundle.ps1 -SelfTest passed (6/6 scenarios, state sha256: $($rFull.StateSha256))."
    }
    finally {
        Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($SelfTest) {
    Invoke-StoreBundleSelfTests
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
$targetVer = if ([string]::IsNullOrWhiteSpace($Version)) {
    Get-RepoVersion -Root $resolvedRoot
} else {
    $Version.Trim()
}
$destZip = if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    Join-Path $resolvedRoot "artifacts\store-listing\winget-local-redirector-v$targetVer-store-listing.zip"
} else {
    $OutputPath
}

$res = Invoke-BuildStoreBundle `
    -Root $resolvedRoot `
    -ListingFile $resolvedListing `
    -TargetVersion $targetVer `
    -ExplicitReleaseNotesPath $ReleaseNotesPath `
    -ZipDestination $destZip `
    -BaselinePath $PreviousStatePath `
    -ForceFull:$Full `
    -SkipSaveState:$NoSaveState

Write-Host "Built $($res.Mode) Store submission bundle: $($res.ZipPath) (hasChanges=$($res.HasChanges), stateSha256=$($res.StateSha256))."
