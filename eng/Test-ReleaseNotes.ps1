#Requires -Version 7.1
# Self-test for New-ReleaseNotes.ps1. Uses a throwaway git repository under artifacts/;
# no tags are created in this repository and nothing is published.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$generator = Join-Path $PSScriptRoot 'New-ReleaseNotes.ps1'
$config = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'release.json') -Raw | ConvertFrom-Json
$fixtureRoot = [IO.Path]::GetFullPath((Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts/release-notes-tests'))
$fixture = Join-Path $fixtureRoot ([Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $fixture -Force

function Invoke-Git([string[]]$Arguments) {
    & git @Arguments | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Fixture git command failed: $($Arguments -join ' ')" }
}
function Assert-Contains([string]$Text, [string]$Value) {
    if (!$Text.Contains($Value)) { throw "Release notes are missing: $Value" }
}
function Assert-Rejected([string]$Tag, [string]$OutputPath) {
    $rejected = $false
    try { & $generator -Tag $Tag -OutputPath $OutputPath } catch { $rejected = $true }
    if (!$rejected -or (Test-Path -LiteralPath $OutputPath)) { throw 'Invalid release input must fail before writing notes.' }
}

Push-Location $fixture
try {
    Invoke-Git @('init', '--quiet', '--initial-branch=master')
    Invoke-Git @('config', 'user.name', 'Release test')
    Invoke-Git @('config', 'user.email', 'release-test@example.invalid')
    Invoke-Git @('config', 'commit.gpgsign', 'false')
    Invoke-Git @('config', 'tag.gpgsign', 'false')
    Set-Content Directory.Build.props '<Project><PropertyGroup><Version>0.1.0</Version></PropertyGroup></Project>'
    Invoke-Git @('add', 'Directory.Build.props')
    Invoke-Git @('commit', '--quiet', '-m', 'Initial package')
    Invoke-Git @('tag', '-a', 'v0.1.0', '-m', 'First release')
    & $generator -Tag v0.1.0 -OutputPath first.md
    $first = Get-Content first.md -Raw
    Assert-Contains $first "# $($config.product) 0.1.0"
    Assert-Contains $first 'First release'
    Assert-Contains $first 'Initial package'
    foreach ($package in @($config.packages)) {
        Assert-Contains $first "dotnet add package $package --version 0.1.0"
    }
    foreach ($footer in @($config.footer | Where-Object { $_ })) {
        $expectedFooter = $footer -replace '\{repo\}', [string]$config.repository
        $expectedFooter = $expectedFooter -replace '\{tag\}', 'v0.1.0'
        Assert-Contains $first $expectedFooter
    }

    # A prerelease compares against the previous final release; checkpoints and prerelease
    # tags are skipped as boundaries. Version-specific notes from docs/release-notes are included.
    Set-Content Directory.Build.props '<Project><PropertyGroup><Version>0.2.0-rc.1</Version></PropertyGroup></Project>'
    $null = New-Item -ItemType Directory -Path 'docs/release-notes' -Force
    Set-Content docs/release-notes/0.2.0-rc.1.md '## Migration notes: replace the old connection option.'
    Set-Content docs/release-notes/0.1.0.md 'Previous version migration must not leak.'
    Invoke-Git @('add', 'Directory.Build.props', 'docs/release-notes')
    Invoke-Git @('commit', '--quiet', '-m', 'Fix protocol handling')
    Invoke-Git @('tag', 'checkpoint')
    Invoke-Git @('tag', 'v0.1.999-archive')
    Invoke-Git @('tag', '0.2.0-rc.1')
    & $generator -Tag 0.2.0-rc.1 -OutputPath next.md
    $next = Get-Content next.md -Raw
    Assert-Contains $next 'Fix protocol handling'
    Assert-Contains $next 'compare/v0.1.0...0.2.0-rc.1'
    Assert-Contains $next '## Migration notes: replace the old connection option.'
    if ($next.Contains('Previous version migration must not leak.')) { throw 'Previous version notes leaked into the new release.' }
    if ($next.Contains('Initial package')) { throw 'Previous release commits leaked into the new release.' }

    Assert-Rejected v9.9.9 invalid-version.md
    Assert-Rejected v0.2.0 missing-tag.md
    Invoke-Git @('commit', '--quiet', '--allow-empty', '-m', 'Unreleased change')
    Assert-Rejected 0.2.0-rc.1 wrong-commit.md

    Set-Content Directory.Build.props '<Project><PropertyGroup><Version>0.2.0</Version></PropertyGroup></Project>'
    Invoke-Git @('add', 'Directory.Build.props')
    Invoke-Git @('commit', '--quiet', '-m', 'Promote stable release')
    Invoke-Git @('tag', 'v0.2.0')
    & $generator -Tag v0.2.0 -OutputPath stable.md
    $stable = Get-Content stable.md -Raw
    Assert-Contains $stable 'compare/v0.1.0...v0.2.0'
    Assert-Contains $stable 'Promote stable release'

    Set-Content Directory.Build.props '<Project><PropertyGroup><Version>0.3.0-rc.1</Version></PropertyGroup></Project>'
    Invoke-Git @('add', 'Directory.Build.props')
    Invoke-Git @('commit', '--quiet', '-m', 'Prerelease candidate')
    Invoke-Git @('tag', '0.3.0-rc.1')
    & $generator -Tag 0.3.0-rc.1 -OutputPath prerelease.md
    $prerelease = Get-Content prerelease.md -Raw
    Assert-Contains $prerelease "# $($config.product) 0.3.0-rc.1"
    Assert-Contains $prerelease 'compare/v0.2.0...0.3.0-rc.1'

    Set-Content Directory.Build.props '<Project><PropertyGroup><Version>0.4.0</Version></PropertyGroup></Project>'
    Invoke-Git @('tag', 'v0.4.0')
    Assert-Rejected v0.4.0 dirty-tree.md
    Write-Host 'PASS: release notes (first/subsequent, annotated/lightweight tags, stable/prerelease, version notes, invalid version/tag/commit/dirty tree).'
}
finally {
    Pop-Location
    $resolvedFixture = [IO.Path]::GetFullPath($fixture)
    if (!$resolvedFixture.StartsWith($fixtureRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing to remove a fixture outside the release-notes test directory.'
    }
    Remove-Item -LiteralPath $resolvedFixture -Recurse -Force
}
# Expected rejection cases may leave git's nonzero native exit code behind.
$global:LASTEXITCODE = 0
