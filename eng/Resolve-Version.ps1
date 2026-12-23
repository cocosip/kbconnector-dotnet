#Requires -Version 7.1
<#
.SYNOPSIS
Resolves the package version for CI from the single source, Directory.Build.props.

.DESCRIPTION
Validates that <Version> is a standard major.minor.patch version with an optional
prerelease suffix. In GitHub Actions it writes `version` and `release` (true only
for a version tag push) to $GITHUB_OUTPUT.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path $PSScriptRoot -Parent
[xml]$properties = Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw
# Only the non-empty value counts: a plain [string] cast over the collection
# would join an empty PropertyGroup with the version.
$version = ((@($properties.SelectNodes('//PropertyGroup/Version') | ForEach-Object { $_.InnerText }) |
    Where-Object { $_ }) -join '').Trim()
$pattern = '(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?'
if ($version -cnotmatch "\A$pattern\z") {
    throw 'Directory.Build.props must define a standard major.minor.patch version with an optional prerelease suffix.'
}
$release = ($env:GITHUB_EVENT_NAME -eq 'push') -and ([string]$env:GITHUB_REF).StartsWith('refs/tags/')
if ($env:GITHUB_OUTPUT) {
    "version=$version" >> $env:GITHUB_OUTPUT
    "release=$($release.ToString().ToLowerInvariant())" >> $env:GITHUB_OUTPUT
}
Write-Host "Version: $version"
