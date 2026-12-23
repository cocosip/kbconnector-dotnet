#Requires -Version 7.1
<#
.SYNOPSIS
Validates the packages about to be published against the version, the tag and release.json.

.DESCRIPTION
Reads release.json next to this script (in the repository: eng/release.json; in the
publish job: the downloaded package artifact) and checks every expected package for
identity, version, repository metadata, README, icon, license expression and the five
shipped target-framework assemblies.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$Version,
    [string]$Tag = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$config = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'release.json') -Raw | ConvertFrom-Json
$pattern = '(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?'
if ($Version -cnotmatch "\A$pattern\z" -or ($Tag -and $Tag -cne "v$Version" -and $Tag -cne $Version)) {
    throw 'The release tag and package version must match the configured version, with an optional prerelease suffix and v prefix.'
}
$repository = ([string]$config.repository).TrimEnd('/')
foreach ($id in @($config.packages)) {
    $path = Join-Path $PackageDirectory "$id.$Version.nupkg"
    if (!(Test-Path -LiteralPath $path)) { throw "Missing package: $id.$Version.nupkg" }
    $archive = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $manifests = @($archive.Entries | Where-Object { $_.FullName.EndsWith('.nuspec', [StringComparison]::OrdinalIgnoreCase) })
        if ($manifests.Count -ne 1) { throw "The $id archive must have exactly one nuspec." }
        $reader = [IO.StreamReader]::new($manifests[0].Open())
        try { [xml]$nuspec = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $metadata = $nuspec.package.metadata
        if ([string]$metadata.id -cne $id -or [string]$metadata.version -cne $Version) {
            throw "The $id nuspec identity/version does not match the configured release version."
        }
        $repositoryNode = $metadata.SelectSingleNode('*[local-name()="repository"]')
        if ($null -eq $repositoryNode -or $repositoryNode.GetAttribute('type') -cne 'git' -or
            ($repositoryNode.GetAttribute('url').TrimEnd('/') -cne $repository -and
             $repositoryNode.GetAttribute('url').TrimEnd('/') -cne "$repository.git")) {
            throw "The $id nuspec repository metadata does not match $repository."
        }
        $readme = $archive.GetEntry('README.md')
        if ([string]$metadata.readme -cne 'README.md' -or $null -eq $readme -or $readme.Length -le 0) {
            throw "The $id package must contain a README.md declared as its NuGet readme."
        }
        $iconNode = $metadata.SelectSingleNode('*[local-name()="icon"]')
        $iconEntry = $archive.GetEntry([string]$config.icon)
        if ($null -eq $iconNode -or $iconNode.InnerText -cne [string]$config.icon -or $null -eq $iconEntry -or $iconEntry.Length -le 0) {
            throw "The $id package must contain $($config.icon) declared as its NuGet icon."
        }
        $license = $metadata.SelectSingleNode('*[local-name()="license"]')
        if ($null -eq $license -or $license.GetAttribute('type') -cne 'expression' -or $license.InnerText -cne [string]$config.license) {
            throw "The $id nuspec must declare the $($config.license) license expression."
        }
        foreach ($document in @($config.documents | Where-Object { $_ })) {
            $entry = $archive.GetEntry($document)
            if ($null -eq $entry -or $entry.Length -le 0) { throw "The $id package is missing $document." }
        }
        foreach ($target in @('netstandard2.0', 'netstandard2.1', 'net8.0', 'net9.0', 'net10.0')) {
            $assembly = $archive.GetEntry("lib/$target/$id.dll")
            if ($null -eq $assembly -or $assembly.Length -le 0) {
                throw "The $id package is missing lib/$target/$id.dll."
            }
        }
    }
    finally { $archive.Dispose() }
}
Write-Host "PASS: $($config.packages.Count) packages match $Version (identities, versions, repository metadata, $($config.license) license, READMEs, icons, documents and five assets)."
