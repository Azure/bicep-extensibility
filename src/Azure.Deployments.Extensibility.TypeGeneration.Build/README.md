# Bicep.TypeGeneration.Build

This development package implements per-project contribution production. Root
aggregation, recursive collection and final type-package publication are not yet
connected. An enabled root fails explicitly rather than claiming package success.

Use the .NET 10 SDK and a direct, private package reference in each participating
SDK-style C# project. Supported producer targets are `net10.0` and `netstandard2.0`.
The generator runs with its private portable SDK closure. Tasks run on .NET 10.
No global CLI is required.

```xml
<PackageReference Include="Bicep.TypeGeneration.Build" Version="VERSION" PrivateAssets="all" />
```

Reference the existing authoring SDK separately when using resource attributes.
An ordinary library with no authoring SDK still produces an empty contribution.

The compiler emits `Bicep.TypeGeneration.ContributionManifest.g.cs` under its
generator-specific generated-source directory. The carrier contains the payload
and an assembly metadata hash. Local verification reads that exact carrier and
the selected implementation DLL. It does not execute author code or publish a
second contribution JSON file.

Preparation writes a deterministic producer-context stamp only when it changes.
An incomplete attempt leaves a pending marker. The next normal build invalidates
only this tool's carrier and lets normal compiler scheduling recover it. Unchanged
successful builds can skip compilation but still verify both artifacts.

Do not use embedded PDBs, disable the required analyzer or generated-file output,
include generated source as author input, or override private compiler context.
Design-time requests perform diagnostics without touching formal artifacts.
The IDE fast up-to-date bypass is disabled; compiler incrementality remains active.
Use diagnostic-only compile targets for design-time analysis. A full `Build` with
non-emitting or design-time settings is rejected before incremental cleanup can
remove previously produced artifacts.

Outer Build and outer Clean each validate the SDK's actual inner output plans.
The Clean check is independent and runs before inner deletion. Clean removes only
the current tool-owned carrier, stamp, pending state, private stamp temporaries and
reserved default package. Existing non-default packages are rejected until the
receipt-based publisher and cleanup are implemented. Historical receipts are not
followed. Final packages and receipts never enter `FileWrites`.

The supported toolchain is recorded by installed-package tests, not inferred from
the target framework alone. Other SDK generations and full-framework MSBuild are
rejected before custom task loading. Real IDE and non-Windows certification remain
separate release gates.

## Validation and release information

The initial compatibility record uses .NET SDK 10.0.404 on Windows, with both
supported producer targets. The installed-package tests cover the portable
analyzer closure, the .NET 10 task closure, normal compiler reuse, interrupted
attempts, corrupt artifacts, separate outer Clean preflight and default cleanup.
The compiler server is also exercised; the package does not globally disable it.

The repository version provider supplies the package version. Shared build
targets generate managed release constants and the installed release properties.
Tests compare those values with the actual nuspec and restore consumers from a
private feed with a separate package cache.

Run the `ProductionPackageTests` integration class to exercise the installed
package. Set `BICEP_TYPEGEN_TEST_ARTIFACTS` to an evidence directory when retaining
private feeds, package caches, exact command records and compiler binlogs is
required. Without it, each fixture cleans its own temporary directory.
