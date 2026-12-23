#Requires -Version 7.1
<#
.SYNOPSIS
Validates the release tag and writes the unified RELEASE_NOTES.md.

.DESCRIPTION
The version comes from <Version> in Directory.Build.props. The tag must equal
v<Version> or <Version>, point at HEAD and have a clean tracked working tree.
Release history boundaries are final releases only; checkpoints and prerelease
tags are skipped. Content that differs per repository lives in release.json next
to this script: product name, repository URL, package list and footer lines.
An optional docs/release-notes/<version>.md is included verbatim.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Tag,
    [string]$OutputPath = 'artifacts/packages/RELEASE_NOTES.md'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-Git([string[]]$Arguments) {
    $result = & git @Arguments 2>$null
    if ($LASTEXITCODE -ne 0) { throw "git failed ($LASTEXITCODE): $($Arguments -join ' ')" }
    return $result
}

$config = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'release.json') -Raw | ConvertFrom-Json
$root = Invoke-Git @('rev-parse', '--show-toplevel')
[xml]$properties = Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw
$version = ((@($properties.SelectNodes('//PropertyGroup/Version') | ForEach-Object { $_.InnerText }) |
    Where-Object { $_ }) -join '').Trim()
$stablePattern = '(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)'
$versionPattern = "$stablePattern(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?"
if ($version -cnotmatch "\A$versionPattern\z" -or ($Tag -cne "v$version" -and $Tag -cne $version)) {
    throw 'The release tag must match the standard project version with an optional prerelease suffix and v prefix.'
}
$commit = Invoke-Git @('rev-parse', '--verify', "refs/tags/$Tag^{commit}")
if ($commit -cne (Invoke-Git @('rev-parse', 'HEAD'))) { throw 'The release tag must point to HEAD.' }
& git diff --quiet HEAD --
if ($LASTEXITCODE -ne 0) { throw 'Release notes require a clean tracked working tree.' }

$previous = $null
$parents = (Invoke-Git @('rev-list', '--parents', '-n', '1', $commit)).Split(' ')
if ($parents.Count -gt 1) {
    # Release-history boundaries are final releases only; checkpoints and prerelease tags are skipped.
    $tags = @(Invoke-Git @('tag', '--list') | Where-Object { $_ -cmatch "\Av?$stablePattern\z" })
    if ($tags.Count -gt 0) {
        $describe = @('describe', '--tags', '--abbrev=0')
        foreach ($candidate in $tags) { $describe += @('--match', $candidate) }
        $describe += $parents[1]
        $previous = & git @describe 2>$null
        if ($LASTEXITCODE -ne 0) { $previous = $null }
    }
}
$range = if ($previous) { "$previous..$Tag" } else { $Tag }
$commits = @(Invoke-Git @('log', $range, '--no-merges', '--format=- %h %s (%an)'))
$url = ([string]$config.repository).TrimEnd('/')
$comparison = if ($previous) {
    "Changes since [$previous]($url/releases/tag/$previous). [Full changelog]($url/compare/$previous...$Tag)."
} else {
    "First release. [Commit history]($url/commits/$Tag)."
}
$versionNotesPath = Join-Path $root "docs/release-notes/$version.md"
$versionNotes = if (Test-Path -LiteralPath $versionNotesPath) {
    Get-Content -LiteralPath $versionNotesPath -Raw
}

$notes = [Collections.Generic.List[string]]::new()
$notes.Add("# $($config.product) $version")
$notes.Add('')
$notes.Add('## Packages')
$notes.Add('')
$notes.Add('```shell')
foreach ($package in @($config.packages)) {
    $notes.Add("dotnet add package $package --version $version")
}
$notes.Add('```')
$notes.Add('')
if ($versionNotes) {
    $notes.Add($versionNotes.TrimEnd())
    $notes.Add('')
}
$notes.Add('## Changes')
$notes.Add('')
$notes.Add($comparison)
$notes.Add('')
$notes.Add("$($commits.Count) commits (excluding merges).")
$notes.Add('')
foreach ($commit in $commits) { $notes.Add($commit) }
$notes.Add('')
foreach ($line in @($config.footer | Where-Object { $_ })) {
    $text = $line -replace '\{repo\}', $url
    $text = $text -replace '\{tag\}', $Tag
    $notes.Add($text)
}

$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
$null = New-Item -ItemType Directory -Path (Split-Path $destination -Parent) -Force
[IO.File]::WriteAllText($destination, ($notes -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
Write-Host "Validated release $version; wrote $destination"
