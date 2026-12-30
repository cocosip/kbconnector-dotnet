# CI/CD and package releases

The [workflow](../.github/workflows/ci-cd.yml) follows the shared connector conventions used by
`obconnector-dotnet` and `opengauss-connector-dotnet`. The version comes only from
`Directory.Build.props`; use a standard `major.minor.patch` version with an optional prerelease suffix
such as `0.3.0-preview.1`. The repository `global.json` selects the Microsoft.Testing.Platform test
runner and does not pin an SDK version; the default SDK line is .NET 10. CI installs the .NET 8, 9 and
10 SDK lines on both operating systems, whose runtimes run the tests and package consumers.

| Trigger | Validation | Publication |
| --- | --- | --- |
| Push to `master` | Full Windows/Linux matrix; Windows also packs, verifies and consumes the packages | None |
| Pull request targeting `master` | Full Windows/Linux matrix, tests only | None |
| Manual workflow dispatch | Full Windows/Linux matrix, tests only (even when dispatched on a tag) | None |
| Push `v<Version>` or `<Version>` tag | Validate tag/version/HEAD and a clean tree, generate notes, then the full matrix | NuGet core and DI packages, then GitHub Release (marked prerelease for a prerelease version) |

Other branches and non-version tags do not trigger the workflow. Concurrent pull-request runs replace
older runs for the same pull request; `master` and tag runs are never cancelled.

## What each job does

`build-and-test` runs on `windows-latest` and `ubuntu-latest`:

1. Resolve the version with `eng/Resolve-Version.ps1` and, on a version tag push, validate the tag and
   generate `artifacts/packages/RELEASE_NOTES.md` with `eng/New-ReleaseNotes.ps1`.
2. Run the release-tooling self-test `eng/Test-ReleaseNotes.ps1`.
3. Set up the .NET 8, 9 and 10 SDK lines (providing the runtimes the tests and consumers need), cache
   and restore.
4. On `master` pushes and version tags on Windows, run `./eng/verify.ps1 -ContinuousIntegration`: it
   builds the solution once in Release, runs the full offline suites, packs both packages into
   `artifacts/packages`, checks the DI dependency floors and executes the five package consumers with
   fresh caches. SHA-512 comparisons require the restored core and DI archives to match the packages
   built in that run. On a tag push the packages embed the GitHub Release URL as `PackageReleaseNotes`.
5. On every other leg (pull requests, manual runs, and the Linux leg of `master`/tag pushes), run
   `./eng/verify.ps1 -ContinuousIntegration -SkipPack`: restore, build and the same offline tests, no
   packaging. `KINGBASE_TEST_LIVE=0` keeps the live gate visibly skipped; no database credentials are
   used.
6. `eng/Assert-PackageVersions.ps1` checks the built packages against `eng/release.json` and the version;
   the checker and `release.json` are staged into `artifacts/packages`. TRX results go to
   `artifacts/test-results` and are uploaded for each OS, including failed runs. The `nuget-packages`
   artifact keeps the packages, notes, checker and configuration for 30 days.

## Publishing

`publish` runs only for a `push` of a version tag, after the whole OS matrix succeeds. It never checks
out, restores, builds or packs source. It downloads `nuget-packages`, runs the artifact's own
`Assert-PackageVersions.ps1` against the tag, version, repository, license, README, icon and five
assemblies, then:

1. Exchanges the GitHub OIDC token for a NuGet temporary key (`NuGet/login@v1`; no long-lived secret).
2. Pushes both `*.nupkg` files to nuget.org with `--skip-duplicate`; pushing a `.nupkg` also publishes a
   sibling `.snupkg` symbol package if one exists.
3. Creates the GitHub Release from the tag with `RELEASE_NOTES.md` as its notes and the packages as
   assets. Prerelease versions are marked as prereleases.

Only the tag-push `publish` job has `contents: write` and `id-token: write`; every other job is
read-only. Configure a nuget.org trusted publishing policy for GitHub owner `cocosip`, repository
`kbconnector-dotnet`, workflow file `ci-cd.yml` and no GitHub Environment. The publisher profile defaults
to `virtual`; override the repository variable `NUGET_USER` if that profile name differs.

## Release notes and shared scripts

`eng/release.json` is the per-repository configuration: product name, repository URL, package list,
license, icon, required package documents and footer lines. `eng/New-ReleaseNotes.ps1` validates the tag
against `Directory.Build.props`, requires the tag to point at HEAD and the tracked tree to be clean,
compares against the previous **final** release (checkpoints and prerelease tags are skipped), excludes
merge commits and writes the install commands, an optional `docs/release-notes/<version>.md`, the commit
list and the footer lines. `eng/Resolve-Version.ps1`, `eng/New-ReleaseNotes.ps1`,
`eng/Test-ReleaseNotes.ps1` and `eng/Assert-PackageVersions.ps1` are the same in the sibling connector
repositories; only `release.json` differs.

## Preparing a release

1. Update `<Version>` in `Directory.Build.props` and align the maintained documentation with the
   release. Add or update `docs/release-notes/<version>.md` when version-specific release notes are
   needed; the generator includes it verbatim after the install commands.
2. Run `./eng/Test-ReleaseNotes.ps1`, `./eng/Test-PackageProvenance.ps1` and
   `./eng/verify.ps1 -ContinuousIntegration`, review the change, and commit on `master`.
3. Wait for the `master` push workflow to pass; it packs and verifies the packages before any tag exists.
4. Create and push an annotated or lightweight tag equal to the version, optionally prefixed with a
   lowercase `v`, at that commit. Publishing the tag runs the workflow; a version with a prerelease
   suffix produces a GitHub prerelease.

## Local checks and evidence limits

```powershell
./eng/Test-ReleaseNotes.ps1
./eng/Test-PackageProvenance.ps1
./eng/verify.ps1 -ContinuousIntegration            # tests + packages + consumers
./eng/verify.ps1 -ContinuousIntegration -SkipPack  # tests only, as on PRs
```

The first two commands use disposable fixtures under ignored `artifacts/` directories; they do not create
release tags in this repository or publish anything. `ContinuousIntegrationBuild` is enabled by
`-ContinuousIntegration`; CI reporting adds TRX files under `artifacts/test-results/`.

Generated notes live at `artifacts/packages/RELEASE_NOTES.md`. The workflow artifact contains those
notes, the two packages, `Assert-PackageVersions.ps1` and `release.json`; GitHub Release assets contain
the notes and packages. NuGet pushes use `--skip-duplicate` for a retry after partial publication; GitHub
Release creation reports an error if the release already exists. Recover an existing release explicitly
rather than replacing its notes/assets automatically.

These workflows automate engineering checks and publication mechanics. They do not replace the
[V9 release gates](kbconnector-design.md#112-v9-release-gates) or establish real Kingbase compatibility.
Current hosted Windows/Linux, OIDC and publication evidence is recorded separately in the
[progress tracker](kbconnector-development-progress.md).
