<#
.SYNOPSIS
    Stamps and copies DSC v3 resource manifests (*.dsc.resource.json) into a target directory.
#>
param(
    [Parameter(Mandatory)]
    [string]$OutputDirectory,

    [string]$Version,

    [string]$Executable = 'WingetRedirector.Server.exe'
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$props = Get-Content (Join-Path $PSScriptRoot '..\Directory.Build.props')
    $Version = ($props.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
}

$templateDir = Join-Path $PSScriptRoot 'dsc'
if (-not (Test-Path $templateDir)) {
    throw "DSC manifest template directory not found at '$templateDir'."
}

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null

$templates = Get-ChildItem -Path $templateDir -Filter '*.dsc.resource.json' -File
if ($templates.Count -eq 0) {
    throw "No *.dsc.resource.json templates found in '$templateDir'."
}

foreach ($tpl in $templates) {
    $content = (Get-Content -LiteralPath $tpl.FullName -Raw) `
        -replace '\{\{VERSION\}\}', $Version `
        -replace '\{\{EXECUTABLE\}\}', $Executable
    $destPath = Join-Path $OutputDirectory $tpl.Name
    [System.IO.File]::WriteAllText($destPath, $content, [System.Text.UTF8Encoding]::new($false))
}
