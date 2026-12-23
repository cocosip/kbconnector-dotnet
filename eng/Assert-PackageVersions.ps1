#Requires -Version 7.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$Version,
    [string]$Tag = ''
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($Version -cnotmatch '\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z' -or
    ($Tag -and $Tag -cne "v$Version" -and $Tag -cne $Version)) {
    throw 'The release tag and package version must match the configured version, with an optional prerelease suffix and v prefix.'
}
foreach ($id in @('KingbaseConnector', 'KingbaseConnector.DependencyInjection')) {
    $archive = [IO.Compression.ZipFile]::OpenRead((Join-Path $PackageDirectory "$id.$Version.nupkg"))
    try {
        $manifests = @($archive.Entries | Where-Object { $_.FullName.EndsWith('.nuspec', [StringComparison]::OrdinalIgnoreCase) })
        if ($manifests.Count -ne 1) { throw "The $id archive must have exactly one nuspec." }
        $reader = [IO.StreamReader]::new($manifests[0].Open())
        try { [xml]$nuspec = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $metadata = $nuspec.package.metadata
        if ([string]$metadata.id -cne $id -or [string]$metadata.version -cne $Version) {
            throw "The $id nuspec identity/version does not match the configured release version."
        }
        $repository = $metadata.SelectSingleNode('*[local-name()="repository"]')
        if ($null -eq $repository -or $repository.GetAttribute('type') -cne 'git' -or
            $repository.GetAttribute('url') -cne 'https://github.com/cocosip/kbconnector-dotnet') {
            throw "The $id nuspec repository metadata does not match https://github.com/cocosip/kbconnector-dotnet."
        }
        $readme = $archive.GetEntry('README.md')
        if ([string]$metadata.readme -cne 'README.md' -or $null -eq $readme -or $readme.Length -le 0) {
            throw "The $id package must contain a README.md declared as its NuGet readme."
        }
        $icon = $metadata.SelectSingleNode('*[local-name()="icon"]')
        $iconEntry = $archive.GetEntry('kingbase.png')
        if ($null -eq $icon -or $icon.InnerText -cne 'kingbase.png' -or $null -eq $iconEntry -or $iconEntry.Length -le 0) {
            throw "The $id package must contain a kingbase.png declared as its NuGet icon."
        }
        $license = $metadata.SelectSingleNode('*[local-name()="license"]')
        if ($null -eq $license -or $license.GetAttribute('type') -cne 'expression' -or $license.InnerText -cne 'MIT') {
            throw "The $id nuspec must declare the MIT license expression."
        }
        foreach ($document in @('LICENSE', 'THIRD-PARTY-NOTICES.md')) {
            $entry = $archive.GetEntry($document)
            if ($null -eq $entry -or $entry.Length -le 0) {
                throw "The $id package is missing $document."
            }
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
Write-Host "PASS: core and DI package identities, versions, repository metadata, MIT license, READMEs, icons, notices and five assets match $Version."
