# Bicep.TypeGeneration.Build

This development package implements per-project contribution production and root
package generation during normal Build, with optional recursive collection of
project-reference contributions.

Use the .NET 10 SDK and a direct, private package reference in each participating
SDK-style C# project. Supported producer targets are `net10.0` and `netstandard2.0`.
The generator runs with its private portable SDK closure. Tasks run on .NET 10.
No global CLI is required.

Validation is scoped to Windows, including VS2026. Unix validation has been
explicitly dropped; it is not pending release work and no Unix compatibility is
claimed. This scope decision does not remove existing path-handling safeguards.

```xml
<PackageReference Include="Bicep.TypeGeneration.Build" Version="VERSION" PrivateAssets="all" />
```

Reference the existing authoring SDK separately when using resource attributes.
An ordinary library with no authoring SDK still produces an empty contribution.

Select a root in its project, not through global command-line properties:

```xml
<PropertyGroup>
  <BicepTypeGenerationEnabled>true</BicepTypeGenerationEnabled>
  <BicepExtensionName>Contoso</BicepExtensionName>
  <BicepExtensionVersion>1.2</BicepExtensionVersion>
</PropertyGroup>
```

Normal Build first completes local compilation and verification, then generates
`$(IntermediateOutputPath)bicep-type-generation/types.tgz`. The optional
`BicepTypeGenerationOutputPath` selects a different destination subject to the
ownership checks below. Only successful publication or validated reuse returns a
`BicepTypeGenerationPackageOutput` item. An existing package alone is not success.
Root-only mode does not require ordinary dependencies to install this package.

For cross-project discovery, also set `BicepTypeGenerationIncludeProjectReferences`
to `true` in the root project. Every selected project must directly reference the
same Build Package version; a shared `Directory.Build.props` can supply that
reference. Empty intermediate libraries still participate and forward descendants.

Collection follows original direct compilation-related project references, not
SDK-added transitive compilation items or arbitrary DLLs. Build-order-only edges
(`ReferenceOutputAssembly=false`) are excluded. An eligible alternate route still
selects the same project. Referenced CLR types remain usable in local schemas
without turning binary resources into independently discovered registrations.

Normal dependency builds and recursive queries use the same prepared request
metadata and effective properties. Queries never trigger Build, compiler or
verification tasks. A child's own root/discovery settings do not disable incoming
recursive queries, and querying it does not regenerate its package.

Selected references require successful emitting Build requests in the current
session. VS2026 may schedule the projects, but each selected child must still
complete normal Build and answer the checked query in that session. Skipped
dependency builds, unsupported replacement targets, missing collection targets
and incomplete responses are errors. The root does not publish a partial package.
Use ordinary `dotnet build` or supported VS2026 Build with dependencies enabled.
All coexisting normal compiler instances need isolated outputs, including any
additional variants built by SDK transitive-reference expansion.

`GetBicepTypeGenerationLocalContributionArtifact` is a read-only, current-session
query. It cannot compile, repair artifacts or restore completion from old files.
A fresh process cannot query a previous Build. Explicit package generation also
requires current normal Build completion.

The `required` C# keyword needs framework compiler-support attributes that
`netstandard2.0` does not provide. Authors using that keyword must supply those
standard compatibility declarations; this SDK does not add public framework types.
The installed S fixture supplies them locally while using the real authoring SDK.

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
For a multi-target root generating without a framework selector, every package
must remain inside its own inner intermediate directory.
The Clean check is independent and runs before inner deletion. Clean validates
current protected paths and package ownership before deleting tool-owned state.
It removes the carrier, stamp, pending state, confirmed local temporaries and
reserved default package. An existing selected non-default package requires a
matching receipt and complete archive digest. A missing package can remove only
its matching receipt. Unmatched history is preserved, never followed as a deletion
instruction. Final packages and receipts never enter `FileWrites`.

Standard Rebuild can reuse reference preparation performed during Clean. The
original direct-edge snapshot is therefore captured before that preparation and
retained in the same evaluated instance. It is not success evidence: Clean still
invalidates verified artifacts, query results and Build completion. Subsequent
normal Build must establish them again.

The supported toolchain is recorded by installed-package tests, not inferred from
the target framework alone. Core MSBuild runs tasks in its current runtime.
VS2026 Full MSBuild (18+) uses the .NET TaskHost to run the same net10.0 task
assembly. Other SDK generations and older Full MSBuild are rejected before
custom task loading. IDE reference collection is enabled only for the supported
VS2026 host, with the same current-build and artifact checks as command-line
collection. A failed Build may retain the last valid package; file existence is
not a successful result from that Build.

SDK 10.0.115's Roslyn 5.0 cannot
load this generator's Roslyn 5.9 reference; required artifact verification prevents
empty success. A general `10.0.*` version string is not a compatibility certificate.
The release matrix must distinguish actual VS2026 Build from invoking its
MSBuild.exe at a terminal. Additional IDE scheduling modes, editor environments
and non-Windows behavior are not implicitly certified. The established
command-line matrix uses SDK 10.0.404, MSBuild 18.9.15 and Roslyn 5.9 on
Windows/NTFS, for both producer targets. Use that dotnet build path when an IDE
operation cannot establish the required current-build state.

## Internal root services

The root service requires an explicitly authorized current-build selection. It
does not infer authorization from disk files. It validates and deduplicates the
complete descriptor set, checks the actual root identity, then independently reads
each original carrier and implementation DLL. The selected digest, MVID, identity,
context-stamp availability and absence of pending state must all match. Hashing and
decoding share one payload buffer. No producer artifact is repaired or rewritten.

Pure SDK aggregation preserves independent graphs, validates global registrations
and selects only the root configuration. Dependency candidates produce ignored
configuration warnings, not fallback configurations. Diagnostics retain producer
identity, captured ranges and related declarations through backend processing.
The existing backend still owns projection, canonical JSON and archive generation.

Non-default publication requires a matching six-field ownership receipt at the
current root's reserved state path. Its owner is project path, TFM and intermediate
directory, not the invocation's global-property digest. A configured path or valid
archive alone does not establish ownership. Stage both files, commit the archive,
then commit the receipt. Failure between commits preserves the complete archive
without reporting success; a subsequent operation rejects ambiguous ownership.

A generated package inside the project can appear in the SDK's implicit `None`
glob on the next build. Only the current output's unmodified SDK-default `None`
item is excluded from input-collision checks. Explicit items, metadata updates,
Compile inputs and other reserved paths remain protected. This does not exclude
files from SDK item lists or relax the receipt check for an existing file.

Reuse validates the existing archive and compares its canonical JSON bytes, not
its gzip encoding. Default-slot corruption can be repaired. Unproven or altered
non-default files are not adopted. Component cleanup uses only the currently
selected destination, preserves historical files and receipts, and does not search
external directories for staging files.

The root task adapts current local descriptors and host warning policy to these
services. A deferred warning treated as an error stops publication. Changing only
source positions can change the manifest while preserving the canonical package.
`RootPackageServicesTests` checks the component boundary; `SingleProjectBuildTests`
checks the installed single-project Build path. `ProjectGraphBuildTests` checks
installed recursive requests, full-key deduplication, original producer metadata,
serial/multiple-worker execution and actual descendant-driven package updates.

## Validation and release information

Actual VS Enterprise 2026 18.11.4 Build Solution has been checked with SDK
10.0.404 on Windows, using an installed package without product-target overrides:

- A single `net10.0` root and a `net10.0` root referencing a `netstandard2.0`
  contributor produce complete packages.
- Repeated Build preserves package bytes and timestamp. Changing the child's
  property type reaches the package with its new manifest hash and assembly MVID.
- Invalid child authoring and a child unchecked in Configuration Manager fail
  explicitly, return no current root output and preserve the last valid package.
- Restoring valid input and rebuilding after a missing child carrier recover
  through normal Build.

The corresponding Windows `dotnet build` controls produce the same canonical
packages. Their unchanged builds execute zero Csc tasks and preserve compiler
artifacts. The observed IDE repeated build rewrote identical compiler artifacts;
zero-compilation IDE builds are not promised. VS's terminal MSBuild.exe Rebuild
also passed for the two-project graph; that terminal result is separate from the
actual GUI lifecycle checks below.

An additional actual VS solution contains ten projects and twelve producer
instances. It verifies a shared-dependency diamond with an empty forwarding
project, a multi-target root with two receipt-owned packages, and a
mixed-framework diamond selecting both inner builds of a multi-target dependency.
The four packages contain the exact expected registrations without duplicated or
missing contributions. Changing a common leaf updates all three affected packages.
Duplicate registrations across dependency frameworks fail without replacing the
previous root package.

Actual VS Clean Solution removes all 42 observed owned artifacts, including four
packages and two receipts, while preserving an unrelated file. Normal Build
restores them. Actual Rebuild Solution runs both multi-target Clean and Build
preflights and restores byte-identical packages. The corresponding four-worker
dotnet solution builds produce the same packages; the warm run executes zero Csc
tasks and preserves the observed artifacts. These results do not certify every
custom property variant, selector or editor/design-time scheduling mode.

The initial compatibility record uses .NET SDK 10.0.404 on Windows, with both
supported producer targets. The installed-package tests cover the portable
analyzer closure, the .NET 10 task closure, normal compiler reuse, interrupted
attempts, corrupt artifacts, separate outer Clean preflight and default cleanup.
The compiler server is also exercised; the package does not globally disable it.

The repository version provider supplies the package version. Shared build
targets generate managed release constants and the installed release properties.
Tests compare those values with the actual nuspec and restore consumers from a
private feed with a separate package cache.

Run the `ProductionPackageTests`, `SingleProjectBuildTests`, `ProjectGraphBuildTests`,
`BuildLifecycleTests` and `BuildHostTests` integration classes
to exercise the installed package. Set `BICEP_TYPEGEN_TEST_ARTIFACTS` to an evidence directory when retaining
private feeds, package caches, exact command records and compiler binlogs is
required. Without it, each fixture cleans its own temporary directory.

Root generation emits low-importance `TGSTAGE|` JSON messages in the build log.
They report completed artifact-read, aggregation, backend and publication stages
in milliseconds. They contain no payload or effective-global-property map and
do not affect artifact hashes, compiler inputs or package bytes. Initial
descriptor/path checks are outside the artifact-read timer. A missing completion
record after a failure is not a zero-duration stage.

Measure cold, unchanged, schema-change and package-only recovery builds separately.
Keep restore outside Build timing and retain native compiler events. Summed task
work is not parallel wall time. A query target's body includes the child requests
it invokes, but excludes `DependsOnTargets`. The final combine target alone is not
the full collection latency.
The package does not promise a latency threshold or certify all SDK feature bands.
