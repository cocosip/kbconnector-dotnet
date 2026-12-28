# Third-party dependencies and references

This project is licensed under the MIT License; see `LICENSE`. That license applies to this project's original work and does not replace licenses or notices for third-party components.

The NuGet packages declare their runtime dependencies rather than embedding those dependencies' assemblies. Their licenses and copyright notices remain with the original packages and repositories. This inventory does not replace the release source-provenance review or grant a license to this project.

## Direct runtime dependencies

| Dependency | Version / target | License / source |
| --- | --- | --- |
| `System.Diagnostics.DiagnosticSource` | Minimum `8.0.0` for the `netstandard2.0` and `netstandard2.1` core assets, no upper bound; modern assets use the runtime API | MIT, https://github.com/dotnet/runtime |
| `Microsoft.Extensions.DependencyInjection.Abstractions` | Minimum `8.0.0` for `net8.0`, `9.0.0` for `net9.0`, and `10.0.0` for the Standard assets and `net10.0`; no upper bounds | MIT, https://github.com/dotnet/runtime |

The `KingbaseConnector.DependencyInjection` package also depends on the matching `KingbaseConnector` package version. Inclusive minimums are centrally managed in `Directory.Packages.props`; applications may resolve newer dependencies. Transitive dependencies are declared by their owning packages and resolved by NuGet. The generated package nuspec and restore assets are authoritative.

`Microsoft.NET.Test.Sdk`, `xunit.v3` and `xunit.runner.visualstudio` are development/test tooling and are not declared runtime dependencies of either product package.

## Reference inputs

Official Kingbase JDBC (`kingbase8`/PostgreSQL JDBC) and ADO.NET (`Kdbndp`) drivers and their documentation are comparison inputs only. No official binaries or decompiled source are referenced by, bundled in, or redistributed with the product packages. This project is independent and does not claim Kingbase endorsement.
