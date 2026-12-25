<#
.SYNOPSIS
    Drafts a Partner Center "What's new" release note from a version's
    CHANGELOG.md section.

.DESCRIPTION
    Extracts a version's section from CHANGELOG.md and converts it to the plain
    text the Microsoft Store expects: no markdown, hyphen bullets, and short
    section labels.

    Supports multi-paragraph Markdown list items where the first line is a
    concise synopsis and indented follow-up paragraphs or sub-bullets carry
    implementation or usage details:
      - By default, emits only the synopsis line of each user-facing item so
        drafts stay concise and within the 1500-character Partner Center limit.
      - Pass -IncludeDetails to append each item's indented follow-up detail
        paragraphs as well.
      - Internal-only items (tagged `<!-- internal -->` on the synopsis line or
        any follow-up detail paragraph) are dropped completely, including all
        follow-up detail paragraphs.

    The Store's "What's new in this version" field is plain text and capped at
    1500 characters. The generated note is reused verbatim as both the GitHub
    Release body and the Partner Center release notes.

.PARAMETER Version
    The version to extract (e.g. '0.7.0'). Defaults to <Version> in
    Directory.Build.props.

.PARAMETER ChangelogPath
    Path to CHANGELOG.md. Defaults to the repository's CHANGELOG.md.

.PARAMETER OutFile
    Where to write the draft. Defaults to store/release-notes/v<version>.txt.
    Pass '-' to write to stdout only.

.PARAMETER IncludeDetails
    Include indented follow-up detail paragraphs in addition to each list item's
    synopsis line.

.PARAMETER AsError
    Exit non-zero if the result exceeds the 1500-character Store limit.

.PARAMETER SelfTest
    Run offline self-tests for multi-paragraph parsing, internal-entry removal,
    and Store limit enforcement, then exit.

.EXAMPLE
    pwsh .\scripts\New-StoreReleaseNotes.ps1

.EXAMPLE
    pwsh .\scripts\New-StoreReleaseNotes.ps1 -Version 0.7.0 -OutFile -

.EXAMPLE
    pwsh .\scripts\New-StoreReleaseNotes.ps1 -SelfTest
#>
[CmdletBinding()]
param(
    [string] $Version,
    [string] $ChangelogPath,
    [string] $OutFile,
    [switch] $IncludeDetails,
    [switch] $AsError,
    [switch] $SelfTest
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$StoreLimit = 1500

function Convert-StoreInlineMarkdown {
    param([string] $Text)
    $t = $Text
    $t = [regex]::Replace($t, '<!--.*?-->', '')
    $t = [regex]::Replace($t, '\[([^\]]+)\]\([^)]+\)', '$1')
    $t = $t -replace '`', ''
    $t = $t -replace '\*\*', ''
    $t = $t -replace '(?<!\w)_([^_]+)_(?!\w)', '$1'
    return $t.Trim()
}

function ConvertFrom-ChangelogSectionToStoreNotes {
    param(
        [Parameter(Mandatory)]
        [string] $TargetVersion,

        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string[]] $ChangelogLines,

        [switch] $IncludeDetailParagraphs
    )

    $escaped = [regex]::Escape($TargetVersion)
    $startIndex = -1
    for ($i = 0; $i -lt $ChangelogLines.Count; $i++) {
        if ($ChangelogLines[$i] -match "^##\s+\[$escaped\]") { $startIndex = $i; break }
    }
    if ($startIndex -lt 0) {
        throw "No '## [$TargetVersion]' section found in changelog."
    }

    $sectionLines = New-Object 'System.Collections.Generic.List[string]'
    for ($i = $startIndex + 1; $i -lt $ChangelogLines.Count; $i++) {
        if ($ChangelogLines[$i] -match '^##\s+\[') { break }
        $sectionLines.Add($ChangelogLines[$i])
    }

    $sectionMap = @{
        'Added'      = 'New features:'
        'Changed'    = 'Changes:'
        'Fixed'      = 'Fixes:'
        'Removed'    = 'Removed:'
        'Deprecated' = 'Deprecated:'
        'Security'   = 'Security:'
    }

    $out = New-Object 'System.Collections.Generic.List[string]'
    $out.Add("Local Redirector for WinGet $TargetVersion - What's new")
    $out.Add('')

    $pendingLabel = $null
    $i = 0
    while ($i -lt $sectionLines.Count) {
        $line = $sectionLines[$i]

        if ($line -match '^\[[^\]]+\]:\s+https?://') { $i++; continue }

        if ($line -match '^###\s+(.+?)\s*$') {
            $label = $sectionMap[$Matches[1].Trim()]
            if (-not $label) { $label = $Matches[1].Trim() + ':' }
            $pendingLabel = $label
            $i++
            continue
        }

        if ($line -match '^-\s+(.*)$') {
            $synopsisRaw = $Matches[1]
            $itemLines = New-Object 'System.Collections.Generic.List[string]'
            $itemLines.Add($line)
            $detailParagraphs = New-Object 'System.Collections.Generic.List[string]'
            $currentParagraph = New-Object 'System.Collections.Generic.List[string]'
            $i++

            while ($i -lt $sectionLines.Count) {
                $next = $sectionLines[$i]
                if ($next -match '^[ \t]+-\s+(.*)$') {
                    if ($currentParagraph.Count -gt 0) {
                        $detailParagraphs.Add(($currentParagraph -join ' '))
                        $currentParagraph.Clear()
                    }
                    $itemLines.Add($next)
                    $currentParagraph.Add($Matches[1].Trim())
                    $i++
                    continue
                }
                if ($next -match '^[ \t]+(\S.*)$') {
                    $itemLines.Add($next)
                    $currentParagraph.Add($Matches[1].Trim())
                    $i++
                    continue
                }
                if ([string]::IsNullOrWhiteSpace($next)) {
                    $lookahead = $i
                    while ($lookahead -lt $sectionLines.Count -and [string]::IsNullOrWhiteSpace($sectionLines[$lookahead])) {
                        $lookahead++
                    }
                    if ($lookahead -lt $sectionLines.Count -and $sectionLines[$lookahead] -match '^[ \t]+\S') {
                        if ($currentParagraph.Count -gt 0) {
                            $detailParagraphs.Add(($currentParagraph -join ' '))
                            $currentParagraph.Clear()
                        }
                        $i = $lookahead
                        continue
                    }
                }
                break
            }
            if ($currentParagraph.Count -gt 0) {
                $detailParagraphs.Add(($currentParagraph -join ' '))
            }

            $isInternal = $false
            foreach ($itemLine in $itemLines) {
                if ($itemLine -match '<!--\s*internal\s*-->') {
                    $isInternal = $true
                    break
                }
            }
            if ($isInternal) { continue }

            $synopsis = Convert-StoreInlineMarkdown $synopsisRaw
            if ([string]::IsNullOrWhiteSpace($synopsis)) { continue }

            if ($null -ne $pendingLabel) {
                if ($out.Count -gt 2 -and $out[$out.Count - 1] -ne '') {
                    $out.Add('')
                }
                $out.Add($pendingLabel)
                $pendingLabel = $null
            }

            $out.Add("- $synopsis")

            if ($IncludeDetailParagraphs -and $detailParagraphs.Count -gt 0) {
                foreach ($detailRaw in $detailParagraphs) {
                    $detail = Convert-StoreInlineMarkdown $detailRaw
                    if (-not [string]::IsNullOrWhiteSpace($detail)) {
                        $out.Add("  $detail")
                    }
                }
            }
            continue
        }

        $i++
    }

    while ($out.Count -gt 0 -and [string]::IsNullOrWhiteSpace($out[$out.Count - 1])) {
        $out.RemoveAt($out.Count - 1)
    }

    return ($out -join "`n") + "`n"
}

function Invoke-ReleaseNotesSelfTest {
    $sample = @(
        '# Changelog'
        ''
        '## [1.2.3] - 2026-12-24'
        ''
        '### Added'
        '- **Public feature** with [docs link](https://example.com) and `wlr --schema`.'
        '  Indented detail paragraph explaining implementation.'
        '  - Nested sub-bullet detail for -IncludeDetails.'
        '- Internal CI tweak <!-- internal -->'
        '  Should never appear in release notes.'
        '- Another hidden item'
        '  Detail line carrying <!-- internal --> marker.'
        ''
        '### Changed'
        '- Completely internal refactor <!-- internal -->'
        ''
        '### Fixed'
        '- Fixed _edge case_ on loopback bind.'
        ''
        '[1.2.3]: https://github.com/shmuelie/winget-local-redirector/releases/tag/v1.2.3'
    )

    $synopsisText = ConvertFrom-ChangelogSectionToStoreNotes -TargetVersion '1.2.3' -ChangelogLines $sample
    if ($synopsisText -notmatch "Local Redirector for WinGet 1\.2\.3 - What's new") {
        throw 'SelfTest failed: missing title header.'
    }
    if ($synopsisText -notmatch '- Public feature with docs link and wlr --schema\.') {
        throw "SelfTest failed: inline markdown stripping failed:`n$synopsisText"
    }
    if ($synopsisText -match 'Indented detail paragraph' -or $synopsisText -match 'Nested sub-bullet') {
        throw 'SelfTest failed: default synopsis mode should omit indented detail paragraphs.'
    }
    if ($synopsisText -match 'Internal CI tweak' -or $synopsisText -match 'Another hidden item' -or $synopsisText -match 'Completely internal') {
        throw 'SelfTest failed: internal items were not dropped.'
    }
    if ($synopsisText -match 'Changes:') {
        throw 'SelfTest failed: empty section label Changes: should be suppressed.'
    }
    if ($synopsisText -notmatch 'Fixes:\n- Fixed edge case on loopback bind\.') {
        throw "SelfTest failed: Fixed section did not map cleanly:`n$synopsisText"
    }
    if ($synopsisText -match 'https://github.com/') {
        throw 'SelfTest failed: reference link definitions were not stripped.'
    }

    $detailedText = ConvertFrom-ChangelogSectionToStoreNotes -TargetVersion '1.2.3' -ChangelogLines $sample -IncludeDetailParagraphs
    if ($detailedText -notmatch '  Indented detail paragraph explaining implementation\.' -or $detailedText -notmatch '  Nested sub-bullet detail for -IncludeDetails\.') {
        throw "SelfTest failed: -IncludeDetails did not include follow-up paragraphs:`n$detailedText"
    }

    $longLine = 'A' * 1600
    $longSample = @('## [9.9.9]', '### Added', "- $longLine")
    $longNotes = ConvertFrom-ChangelogSectionToStoreNotes -TargetVersion '9.9.9' -ChangelogLines $longSample
    if ($longNotes.TrimEnd("`n").Length -le $StoreLimit) {
        throw 'SelfTest failed: overflow fixture was not longer than 1500 chars.'
    }

    Write-Host 'New-StoreReleaseNotes.ps1 -SelfTest passed (all assertions).'
}

if ($SelfTest) {
    Invoke-ReleaseNotesSelfTest
    exit 0
}

$repoRoot = (Resolve-Path -LiteralPath (Split-Path -Parent $PSScriptRoot)).Path

if ([string]::IsNullOrWhiteSpace($Version)) {
    $propsPath = Join-Path $repoRoot 'Directory.Build.props'
    if (-not (Test-Path -LiteralPath $propsPath -PathType Leaf)) {
        throw "Directory.Build.props not found at '$propsPath'."
    }
    [xml]$props = Get-Content -LiteralPath $propsPath
    $Version = ($props.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw 'Could not determine <Version> from Directory.Build.props.'
    }
}

if ([string]::IsNullOrWhiteSpace($ChangelogPath)) {
    $ChangelogPath = Join-Path $repoRoot 'CHANGELOG.md'
}
if (-not (Test-Path -LiteralPath $ChangelogPath -PathType Leaf)) {
    throw "CHANGELOG.md not found at '$ChangelogPath'."
}

$lines = Get-Content -LiteralPath $ChangelogPath -Encoding UTF8
$notes = ConvertFrom-ChangelogSectionToStoreNotes -TargetVersion $Version -ChangelogLines $lines -IncludeDetailParagraphs:$IncludeDetails
$charCount = $notes.TrimEnd("`n").Length

if ($OutFile -eq '-') {
    Write-Output $notes.TrimEnd("`n")
} else {
    if ([string]::IsNullOrWhiteSpace($OutFile)) {
        $OutFile = Join-Path $repoRoot "store\release-notes\v$Version.txt"
    }
    $outDir = Split-Path -Parent $OutFile
    if (-not [string]::IsNullOrWhiteSpace($outDir) -and -not (Test-Path -LiteralPath $outDir)) {
        New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    }
    [System.IO.File]::WriteAllText($OutFile, $notes, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "Wrote Store release notes to '$OutFile' ($charCount / $StoreLimit chars)."
}

if ($charCount -gt $StoreLimit) {
    $msg = "Release notes for v$Version are $charCount chars, exceeding the Partner Center limit of $StoreLimit chars."
    if ($AsError) {
        Write-Error $msg
        exit 1
    }
    Write-Warning $msg
}
