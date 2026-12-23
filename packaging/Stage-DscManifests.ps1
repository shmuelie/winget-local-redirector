<#
.SYNOPSIS
    Generates and stages DSC v3 resource manifests (*.dsc.resource.json) into a target directory
    using Shmuelie.Dsc.Hosting via 'WingetRedirector.Server dsc manifest export'.
#>
param(
    [Parameter(Mandatory)]
    [string]$OutputDirectory,

    [string]$Version,

    [string]$Executable = 'WingetRedirector.Server.exe',

    [ValidateSet('cli', 'both', 'jsonrpc')]
    [string]$Transport = 'cli',

    [string]$GeneratorExecutable,

    [switch]$Bundle
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$props = Get-Content (Join-Path $PSScriptRoot '..\Directory.Build.props')
    $Version = ($props.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
}

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null

$exportArgs = @(
    'dsc',
    'manifest',
    'export',
    '--dir', $OutputDirectory,
    '--executable', $Executable,
    '--version', $Version,
    '--transport', $Transport
)
if ($Bundle) {
    $exportArgs += '--bundle'
}

if (-not [string]::IsNullOrWhiteSpace($GeneratorExecutable) -and (Test-Path -LiteralPath $GeneratorExecutable)) {
    & $GeneratorExecutable @exportArgs | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to export DSC manifests via '$GeneratorExecutable' (exit code $LASTEXITCODE)."
    }
}
else {
    $serverProject = Join-Path $PSScriptRoot '..\src\WingetRedirector.Server\WingetRedirector.Server.csproj'
    & dotnet run --project $serverProject --no-launch-profile -- @exportArgs | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to export DSC manifests via 'dotnet run' (exit code $LASTEXITCODE)."
    }
}
