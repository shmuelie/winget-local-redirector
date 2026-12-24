<#
.SYNOPSIS
    Builds a deterministic full or delta Microsoft Store Partner Center submission bundle
    (<app>-v<version>-store-listing.zip) with canonical cross-PowerShell SHA-256 state
    tracking. Supports both PowerShell 7 and Windows PowerShell 5.1.
#>
param(
    [string]$RepoRoot = (Join-Path $PSScriptRoot '..'),
    [string]$Version,
    [string]$OutputPath,
    [string]$PreviousStatePath,
    [switch]$Full,
    [switch]$SelfTest
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Get-RepoVersion {
    param([string]$Root)
    $propsPath = Join-Path $Root 'Directory.Build.props'
    [xml]$props = Get-Content -LiteralPath $propsPath
    return ($props.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
}

function Get-Sha256HexFromBytes {
    param([byte[]]$Bytes)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha.ComputeHash($Bytes)
        return ([System.BitConverter]::ToString($hash) -replace '-', '').ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }
}

function Get-Sha256HexFromString {
    param([string]$Text)
    $normalized = ($Text -replace "`r`n", "`n") -replace "`r", "`n"
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($normalized)
    return Get-Sha256HexFromBytes -Bytes $bytes
}

function Get-Sha256HexFromFile {
    param([string]$Path)
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    return Get-Sha256HexFromBytes -Bytes $bytes
}

function ConvertTo-CanonicalJson {
    param(
        $Value,
        [int]$Indent = 0
    )

    $pad = '  ' * $Indent
    $childPad = '  ' * ($Indent + 1)

    if ($null -eq $Value) {
        return 'null'
    }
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
                '"' { [void]$sb.Append('\"') }
                '\' { [void]$sb.Append('\\') }
                "`b" { [void]$sb.Append('\b') }
                "`f" { [void]$sb.Append('\f') }
                "`n" { [void]$sb.Append('\n') }
                "`r" { [void]$sb.Append('\r') }
                "`t" { [void]$sb.Append('\t') }
                default {
                    if ($code -lt 32) {
                        [void]$sb.Append(('\u{0:x4}' -f $code))
                    }
                    else {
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
        $lines = New-Object 'System.Collections.Generic.List[string]'
        foreach ($k in $keys) {
            $ek = ConvertTo-CanonicalJson -Value $k
            $ev = ConvertTo-CanonicalJson -Value $Value[$k] -Indent ($Indent + 1)
            $lines.Add("${childPad}${ek}: ${ev}")
        }
        return "{`n" + ($lines -join ",`n") + "`n${pad}}"
    }
    if ($Value -is [System.Management.Automation.PSCustomObject]) {
        $dict = @{}
        foreach ($prop in $Value.PSObject.Properties) {
            $dict[$prop.Name] = $prop.Value
        }
        return ConvertTo-CanonicalJson -Value $dict -Indent $Indent
    }
    if ($Value -is [System.Collections.IEnumerable]) {
        $items = New-Object 'System.Collections.Generic.List[string]'
        foreach ($item in $Value) {
            $ev = ConvertTo-CanonicalJson -Value $item -Indent ($Indent + 1)
            $items.Add("${childPad}${ev}")
        }
        if ($items.Count -eq 0) { return '[]' }
        return "[`n" + ($items -join ",`n") + "`n${pad}]"
    }

    return ConvertTo-CanonicalJson -Value ([string]$Value)
}

function Write-Utf8Lf {
    param([string]$Path, [string]$Content)
    $normalized = (($Content -replace "`r`n", "`n") -replace "`r", "`n")
    if (-not $normalized.EndsWith("`n")) {
        $normalized += "`n"
    }
    [System.IO.File]::WriteAllText($Path, $normalized, [System.Text.UTF8Encoding]::new($false))
}

function Read-PreviousState {
    param([string]$Path)
    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path)) {
        return $null
    }
    if ($Path -like '*.zip') {
        $zip = [System.IO.Compression.ZipFile]::OpenRead($Path)
        try {
            $entry = $zip.GetEntry('listing-state.json')
            if (-not $entry) {
                throw "Previous bundle '$Path' does not contain listing-state.json."
            }
            $reader = New-Object System.IO.StreamReader($entry.Open(), [System.Text.Encoding]::UTF8)
            try {
                return ($reader.ReadToEnd() | ConvertFrom-Json)
            }
            finally {
                $reader.Dispose()
            }
        }
        finally {
            $zip.Dispose()
        }
    }
    return (Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json)
}

function Convert-PsObjectToHashtable {
    param($Obj)
    $ht = @{}
    if ($null -eq $Obj) { return $ht }
    if ($Obj -is [System.Collections.IDictionary]) {
        foreach ($k in $Obj.Keys) { $ht[[string]$k] = $Obj[$k] }
        return $ht
    }
    foreach ($p in $Obj.PSObject.Properties) {
        $ht[$p.Name] = $p.Value
    }
    return $ht
}

function New-StoreSubmissionBundleInternal {
    param(
        [string]$Root,
        [string]$TargetVersion,
        [string]$DestinationZip,
        [string]$PriorStatePath,
        [bool]$ForceFull
    )

    $resolvedRoot = (Resolve-Path -LiteralPath $Root).Path
    $listingPath = Join-Path $resolvedRoot 'store\listing.json'
    $listing = Get-Content -LiteralPath $listingPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $en = $listing.listings.'en-us'

    $rnRel = $en.releaseNotesPath
    $versionedRnRel = "store/release-notes/v$TargetVersion.txt"
    $versionedRnFull = Join-Path $resolvedRoot ($versionedRnRel -replace '/', '\')
    if (Test-Path -LiteralPath $versionedRnFull) {
        $rnRel = $versionedRnRel
    }
    $rnFull = Join-Path $resolvedRoot ($rnRel -replace '/', '\')
    if (-not (Test-Path -LiteralPath $rnFull)) {
        throw "Release notes file not found: $rnRel"
    }
    $releaseNotesText = ((Get-Content -LiteralPath $rnFull -Raw -Encoding UTF8) -replace "`r`n", "`n").Trim()

    $privacyFull = Join-Path $resolvedRoot 'store\privacy-policy.txt'
    $privacyText = ((Get-Content -LiteralPath $privacyFull -Raw -Encoding UTF8) -replace "`r`n", "`n").Trim()

    $prevState = if ($ForceFull) { $null } else { Read-PreviousState -Path $PriorStatePath }
    $prevFields = if ($prevState) { Convert-PsObjectToHashtable -Obj $prevState.fields } else { @{} }
    $prevMedia = if ($prevState) { Convert-PsObjectToHashtable -Obj $prevState.media } else { @{} }
    $isDelta = ($null -ne $prevState)

    # Build canonical field hashes
    $fieldValues = @{
        'productId' = [string]$listing.productId
        'identity.name' = [string]$listing.identity.name
        'identity.publisher' = [string]$listing.identity.publisher
        'identity.publisherDisplayName' = [string]$listing.identity.publisherDisplayName
        'identity.displayName' = [string]$listing.identity.displayName
        'category' = [string]$listing.category
        'subcategory' = [string]$listing.subcategory
        'pricing.priceId' = [string]$listing.pricing.priceId
        'listings.en-us.title' = [string]$en.title
        'listings.en-us.shortTitle' = [string]$en.shortTitle
        'listings.en-us.shortDescription' = [string]$en.shortDescription
        'listings.en-us.description' = [string]$en.description
        'listings.en-us.features' = (ConvertTo-CanonicalJson -Value @($en.features))
        'listings.en-us.searchTerms' = (ConvertTo-CanonicalJson -Value @($en.searchTerms))
        'listings.en-us.releaseNotes' = $releaseNotesText
        'listings.en-us.privacyPolicyUrl' = [string]$en.privacyPolicyUrl
        'listings.en-us.websiteUrl' = [string]$en.websiteUrl
        'listings.en-us.supportUrl' = [string]$en.supportUrl
        'listings.en-us.copyrightAndTrademarkInfo' = [string]$en.copyrightAndTrademarkInfo
        'privacyPolicyText' = $privacyText
        'capabilities' = (ConvertTo-CanonicalJson -Value $listing.capabilities)
        'ageRating' = (ConvertTo-CanonicalJson -Value $listing.ageRating)
    }

    $currentFields = @{}
    foreach ($k in $fieldValues.Keys) {
        $currentFields[$k] = Get-Sha256HexFromString -Text $fieldValues[$k]
    }

    # Build canonical media hashes
    $currentMedia = @{}
    $mediaDescriptors = New-Object 'System.Collections.Generic.List[hashtable]'

    foreach ($asset in @($listing.assets)) {
        $rel = $asset.path -replace '\\', '/'
        $full = Join-Path $resolvedRoot ($rel -replace '/', '\')
        $sha = Get-Sha256HexFromFile -Path $full
        $bundleRel = "media/assets/$(Split-Path -Leaf $full)"
        $currentMedia[$rel] = $sha
        $mediaDescriptors.Add(@{
            kind = 'asset'
            imageType = [string]$asset.type
            repoPath = $rel
            fullPath = $full
            bundlePath = $bundleRel
            caption = ''
            sha256 = $sha
        })
    }

    foreach ($ss in @($listing.screenshots)) {
        $rel = $ss.path -replace '\\', '/'
        $full = Join-Path $resolvedRoot ($rel -replace '/', '\')
        $sha = Get-Sha256HexFromFile -Path $full
        $bundleRel = "media/screenshots/$(Split-Path -Leaf $full)"
        $currentMedia[$rel] = $sha
        $mediaDescriptors.Add(@{
            kind = 'screenshot'
            imageType = 'DesktopScreenshot'
            repoPath = $rel
            fullPath = $full
            bundlePath = $bundleRel
            caption = [string]$ss.caption
            sha256 = $sha
        })
    }

    if ($listing.trailers) {
        foreach ($tr in @($listing.trailers)) {
            foreach ($role in @(@('video', $tr.videoPath), @('thumbnail', $tr.thumbnailPath), @('captions', $tr.captionsPath))) {
                $rel = $role[1] -replace '\\', '/'
                $full = Join-Path $resolvedRoot ($rel -replace '/', '\')
                $sha = Get-Sha256HexFromFile -Path $full
                $bundleRel = "media/trailers/$(Split-Path -Leaf $full)"
                $currentMedia[$rel] = $sha
                $mediaDescriptors.Add(@{
                    kind = 'trailer'
                    role = $role[0]
                    title = [string]$tr.title
                    repoPath = $rel
                    fullPath = $full
                    bundlePath = $bundleRel
                    sha256 = $sha
                })
            }
        }
    }

    # Compute diffs
    $fieldsAdded = New-Object 'System.Collections.Generic.List[string]'
    $fieldsModified = New-Object 'System.Collections.Generic.List[string]'
    $fieldsRemoved = New-Object 'System.Collections.Generic.List[string]'

    foreach ($k in ($currentFields.Keys | Sort-Object -CaseSensitive)) {
        if (-not $prevFields.ContainsKey($k)) {
            $fieldsAdded.Add($k)
        }
        elseif ($prevFields[$k] -ne $currentFields[$k]) {
            $fieldsModified.Add($k)
        }
    }
    foreach ($k in ($prevFields.Keys | Sort-Object -CaseSensitive)) {
        if (-not $currentFields.ContainsKey($k)) {
            $fieldsRemoved.Add($k)
        }
    }

    $mediaAdded = New-Object 'System.Collections.Generic.List[string]'
    $mediaModified = New-Object 'System.Collections.Generic.List[string]'
    $mediaRemoved = New-Object 'System.Collections.Generic.List[string]'
    $mediaStatus = @{}

    foreach ($m in $mediaDescriptors) {
        $rel = $m.repoPath
        if (-not $isDelta -or -not $prevMedia.ContainsKey($rel)) {
            $mediaAdded.Add($rel)
            $mediaStatus[$rel] = 'PendingUpload'
        }
        elseif ($prevMedia[$rel] -ne $m.sha256) {
            $mediaModified.Add($rel)
            $mediaStatus[$rel] = 'PendingUpload'
        }
        else {
            $mediaStatus[$rel] = 'Uploaded'
        }
    }
    foreach ($rel in ($prevMedia.Keys | Sort-Object -CaseSensitive)) {
        if (-not $currentMedia.ContainsKey($rel)) {
            $mediaRemoved.Add($rel)
            $mediaStatus[$rel] = 'PendingDelete'
        }
    }

    # Build submission-api.json payload
    $apiImages = New-Object 'System.Collections.Generic.List[hashtable]'
    foreach ($m in $mediaDescriptors) {
        if ($m.kind -eq 'asset' -or $m.kind -eq 'screenshot') {
            $apiImages.Add(@{
                fileName = $m.bundlePath
                repoPath = $m.repoPath
                imageType = $m.imageType
                description = $m.caption
                fileStatus = $mediaStatus[$m.repoPath]
            })
        }
    }
    foreach ($removedRel in $mediaRemoved) {
        $apiImages.Add(@{
            fileName = $removedRel
            repoPath = $removedRel
            imageType = 'Removed'
            description = ''
            fileStatus = 'PendingDelete'
        })
    }

    $submissionApi = @{
        applicationId = [string]$listing.productId
        applicationCategory = [string]$listing.category
        pricing = @{
            priceId = [string]$listing.pricing.priceId
        }
        applicationPackages = @(
            @{
                fileName = "winget-local-redirector-v$TargetVersion.msixupload"
                fileStatus = 'PendingUpload'
            }
        )
        listings = @{
            'en-us' = @{
                baseListing = @{
                    title = [string]$en.title
                    shortTitle = [string]$en.shortTitle
                    shortDescription = [string]$en.shortDescription
                    description = [string]$en.description
                    features = @($en.features)
                    searchTerms = @($en.searchTerms)
                    releaseNotes = $releaseNotesText
                    copyrightAndTrademarkInfo = [string]$en.copyrightAndTrademarkInfo
                    images = @($apiImages)
                }
            }
        }
        notesForCertification = (($listing.capabilities.restrictedCapabilities | ForEach-Object { "$($_.name): $($_.justification)" }) -join "`n`n")
    }

    $propertiesPayload = @{
        productId = [string]$listing.productId
        identity = @{
            name = [string]$listing.identity.name
            publisher = [string]$listing.identity.publisher
            publisherDisplayName = [string]$listing.identity.publisherDisplayName
            displayName = [string]$listing.identity.displayName
        }
        category = [string]$listing.category
        subcategory = [string]$listing.subcategory
        pricing = @{
            priceId = [string]$listing.pricing.priceId
            isFree = [bool]$listing.pricing.isFree
        }
        privacyPolicyUrl = [string]$en.privacyPolicyUrl
        websiteUrl = [string]$en.websiteUrl
        supportUrl = [string]$en.supportUrl
        capabilities = $listing.capabilities
        ageRating = $listing.ageRating
    }

    $listingState = @{
        schemaVersion = 1
        fields = $currentFields
        media = $currentMedia
    }

    $changesPayload = @{
        mode = if ($isDelta) { 'delta' } else { 'full' }
        version = $TargetVersion
        fields = @{
            added = @($fieldsAdded)
            modified = @($fieldsModified)
            removed = @($fieldsRemoved)
        }
        media = @{
            added = @($mediaAdded)
            modified = @($mediaModified)
            removed = @($mediaRemoved)
        }
    }

    # Build human-readable partner-center-guide.md
    $modeLabel = if ($isDelta) { 'Delta update' } else { 'Full baseline' }
    $guideLines = New-Object 'System.Collections.Generic.List[string]'
    $guideLines.Add("# Partner Center Submission Guide -- $($listing.identity.displayName) v$TargetVersion")
    $guideLines.Add('')
    $guideLines.Add("- **Mode:** $modeLabel")
    $guideLines.Add("- **Store Product ID:** ``$($listing.productId)``")
    $guideLines.Add("- **Package Identity Name:** ``$($listing.identity.name)``")
    $guideLines.Add("- **Package Publisher:** ``$($listing.identity.publisher)``")
    $guideLines.Add("- **Publisher Display Name:** ``$($listing.identity.publisherDisplayName)``")
    $guideLines.Add("- **Package Upload:** ``winget-local-redirector-v$TargetVersion.msixupload``")
    $guideLines.Add('')
    $guideLines.Add('## Metadata Fields To Update')
    if ($fieldsAdded.Count -eq 0 -and $fieldsModified.Count -eq 0 -and $fieldsRemoved.Count -eq 0) {
        $guideLines.Add('- No metadata fields changed since the previous baseline.')
    }
    else {
        foreach ($f in $fieldsAdded) { $guideLines.Add("- [Added] ``$f``") }
        foreach ($f in $fieldsModified) { $guideLines.Add("- [Modified] ``$f``") }
        foreach ($f in $fieldsRemoved) { $guideLines.Add("- [Removed] ``$f``") }
    }
    $guideLines.Add('')
    $guideLines.Add('## Media Files To Upload / Delete')
    if ($mediaAdded.Count -eq 0 -and $mediaModified.Count -eq 0 -and $mediaRemoved.Count -eq 0) {
        $guideLines.Add('- No media files changed (all existing Partner Center assets remain Uploaded).')
    }
    else {
        foreach ($m in $mediaAdded) { $guideLines.Add("- [PendingUpload / Added] ``$m``") }
        foreach ($m in $mediaModified) { $guideLines.Add("- [PendingUpload / Modified] ``$m``") }
        foreach ($m in $mediaRemoved) { $guideLines.Add("- [PendingDelete / Removed] ``$m``") }
    }
    $guideLines.Add('')
    $guideLines.Add('## Notes for Certification (runFullTrust)')
    $guideLines.Add('')
    $guideLines.Add($submissionApi.notesForCertification)

    # Stage and pack ZIP
    $stageDir = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-store-bundle-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $stageDir -Force | Out-Null
    try {
        Write-Utf8Lf -Path (Join-Path $stageDir 'submission-api.json') -Content (ConvertTo-CanonicalJson -Value $submissionApi)
        Write-Utf8Lf -Path (Join-Path $stageDir 'properties.json') -Content (ConvertTo-CanonicalJson -Value $propertiesPayload)
        Write-Utf8Lf -Path (Join-Path $stageDir 'listing-state.json') -Content (ConvertTo-CanonicalJson -Value $listingState)
        Write-Utf8Lf -Path (Join-Path $stageDir 'changes.json') -Content (ConvertTo-CanonicalJson -Value $changesPayload)
        Write-Utf8Lf -Path (Join-Path $stageDir 'partner-center-guide.md') -Content ($guideLines -join "`n")

        foreach ($m in $mediaDescriptors) {
            if ($mediaStatus[$m.repoPath] -eq 'PendingUpload') {
                $destFile = Join-Path $stageDir ($m.bundlePath -replace '/', '\')
                New-Item -ItemType Directory -Path (Split-Path -Parent $destFile) -Force | Out-Null
                Copy-Item -LiteralPath $m.fullPath -Destination $destFile -Force
            }
        }

        $manifestEntries = New-Object 'System.Collections.Generic.List[hashtable]'
        $stagedFiles = Get-ChildItem -LiteralPath $stageDir -Recurse -File | Sort-Object FullName
        foreach ($sf in $stagedFiles) {
            $relPath = $sf.FullName.Substring($stageDir.Length + 1) -replace '\\', '/'
            $manifestEntries.Add(@{
                path = $relPath
                bytes = [long]$sf.Length
                sha256 = (Get-Sha256HexFromFile -Path $sf.FullName)
            })
        }
        $bundleManifest = @{
            schemaVersion = 1
            version = $TargetVersion
            mode = if ($isDelta) { 'delta' } else { 'full' }
            files = @($manifestEntries)
        }
        Write-Utf8Lf -Path (Join-Path $stageDir 'bundle-manifest.json') -Content (ConvertTo-CanonicalJson -Value $bundleManifest)

        $destParent = Split-Path -Parent $DestinationZip
        if ($destParent) {
            New-Item -ItemType Directory -Path $destParent -Force | Out-Null
        }
        Remove-Item -LiteralPath $DestinationZip -Force -ErrorAction SilentlyContinue
        [System.IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $DestinationZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

        return @{
            OutputPath = $DestinationZip
            Mode = if ($isDelta) { 'delta' } else { 'full' }
            StateSha256 = Get-Sha256HexFromFile -Path (Join-Path $stageDir 'listing-state.json')
            PendingUploadCount = ($mediaAdded.Count + $mediaModified.Count)
            PendingDeleteCount = $mediaRemoved.Count
        }
    }
    finally {
        Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Invoke-SelfTest {
    Add-Type -AssemblyName System.Drawing
    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-bundle-selftest-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
    try {
        $fx = Join-Path $tempRoot 'repo'
        New-Item -ItemType Directory -Path (Join-Path $fx 'store\release-notes') -Force | Out-Null
        New-Item -ItemType Directory -Path (Join-Path $fx 'store\assets') -Force | Out-Null
        New-Item -ItemType Directory -Path (Join-Path $fx 'store\screenshots') -Force | Out-Null

        Copy-Item -LiteralPath (Join-Path $RepoRoot 'Directory.Build.props') -Destination (Join-Path $fx 'Directory.Build.props')
        Copy-Item -LiteralPath (Join-Path $RepoRoot 'store\listing.json') -Destination (Join-Path $fx 'store\listing.json')
        Copy-Item -LiteralPath (Join-Path $RepoRoot 'store\privacy-policy.txt') -Destination (Join-Path $fx 'store\privacy-policy.txt')
        Copy-Item -Path (Join-Path $RepoRoot 'store\release-notes\*.txt') -Destination (Join-Path $fx 'store\release-notes')

        $listingObj = Get-Content -LiteralPath (Join-Path $fx 'store\listing.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($a in @($listingObj.assets)) {
            [System.IO.File]::WriteAllBytes((Join-Path $fx ($a.path -replace '/', '\')), [byte[]]@(1, 2, 3, 4))
        }
        foreach ($s in @($listingObj.screenshots)) {
            [System.IO.File]::WriteAllBytes((Join-Path $fx ($s.path -replace '/', '\')), [byte[]]@(5, 6, 7, 8))
        }

        $ver = Get-RepoVersion -Root $fx
        $fullZip = Join-Path $tempRoot 'full.zip'
        $rFull = New-StoreSubmissionBundleInternal -Root $fx -TargetVersion $ver -DestinationZip $fullZip -PriorStatePath '' -ForceFull $true
        if ($rFull.Mode -ne 'full' -or $rFull.PendingUploadCount -ne (@($listingObj.assets).Count + @($listingObj.screenshots).Count)) {
            throw "SelfTest full bundle mismatch: mode=$($rFull.Mode), pending=$($rFull.PendingUploadCount)"
        }

        # Delta with no changes -> 0 media files in ZIP, identical listing-state.json hash
        $deltaSameZip = Join-Path $tempRoot 'delta-same.zip'
        $rSame = New-StoreSubmissionBundleInternal -Root $fx -TargetVersion $ver -DestinationZip $deltaSameZip -PriorStatePath $fullZip -ForceFull $false
        if ($rSame.Mode -ne 'delta' -or $rSame.PendingUploadCount -ne 0 -or $rSame.PendingDeleteCount -ne 0) {
            throw "SelfTest unchanged delta mismatch: mode=$($rSame.Mode), upload=$($rSame.PendingUploadCount), delete=$($rSame.PendingDeleteCount)"
        }
        if ($rSame.StateSha256 -ne $rFull.StateSha256) {
            throw "SelfTest canonical state hash drifted between full and unchanged delta ($($rFull.StateSha256) vs $($rSame.StateSha256))."
        }

        # Delta with 1 modified asset + 1 removed screenshot
        [System.IO.File]::WriteAllBytes((Join-Path $fx 'store\assets\Icon.png'), [byte[]]@(9, 9, 9, 9))
        $listingObj.screenshots = @($listingObj.screenshots | Select-Object -First (@($listingObj.screenshots).Count - 1))
        $listingObj | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $fx 'store\listing.json') -Encoding utf8

        $deltaChangedZip = Join-Path $tempRoot 'delta-changed.zip'
        $rChanged = New-StoreSubmissionBundleInternal -Root $fx -TargetVersion $ver -DestinationZip $deltaChangedZip -PriorStatePath $fullZip -ForceFull $false
        if ($rChanged.PendingUploadCount -ne 1 -or $rChanged.PendingDeleteCount -ne 1) {
            throw "SelfTest modified delta mismatch: upload=$($rChanged.PendingUploadCount), delete=$($rChanged.PendingDeleteCount)"
        }

        $z = [System.IO.Compression.ZipFile]::OpenRead($deltaChangedZip)
        try {
            $mediaFiles = @($z.Entries | Where-Object { ($_.FullName -replace '\\', '/') -like 'media/*' })
            if ($mediaFiles.Count -ne 1 -or ($mediaFiles[0].FullName -replace '\\', '/') -ne 'media/assets/Icon.png') {
                throw "SelfTest delta ZIP should contain only media/assets/Icon.png, found: $($mediaFiles.FullName -join ', ')"
            }
            $apiReader = New-Object System.IO.StreamReader($z.GetEntry('submission-api.json').Open(), [System.Text.Encoding]::UTF8)
            try {
                $apiObj = $apiReader.ReadToEnd() | ConvertFrom-Json
            }
            finally {
                $apiReader.Dispose()
            }
            $imgs = @($apiObj.listings.'en-us'.baseListing.images)
            $pendingUp = @($imgs | Where-Object { $_.fileStatus -eq 'PendingUpload' })
            $uploaded = @($imgs | Where-Object { $_.fileStatus -eq 'Uploaded' })
            $pendingDel = @($imgs | Where-Object { $_.fileStatus -eq 'PendingDelete' })
            if ($pendingUp.Count -ne 1 -or $pendingDel.Count -ne 1 -or $uploaded.Count -lt 1) {
                throw "SelfTest submission-api.json status counts wrong: up=$($pendingUp.Count), uploaded=$($uploaded.Count), del=$($pendingDel.Count)"
            }
        }
        finally {
            $z.Dispose()
        }

        Write-Host "Build-StoreSubmissionBundle.ps1 -SelfTest passed (state sha256: $($rFull.StateSha256))."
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

if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $RepoRoot "artifacts\store\winget-local-redirector-v$Version-store-listing.zip"
}

$result = New-StoreSubmissionBundleInternal -Root $RepoRoot -TargetVersion $Version -DestinationZip $OutputPath -PriorStatePath $PreviousStatePath -ForceFull ([bool]$Full)
Write-Host "Built Store submission bundle ($($result.Mode)): $($result.OutputPath) (pending upload: $($result.PendingUploadCount), pending delete: $($result.PendingDeleteCount), state: $($result.StateSha256))"
