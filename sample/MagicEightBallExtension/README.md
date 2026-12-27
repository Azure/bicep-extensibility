# Magic 8-Ball Extension — Sample Bicep Extension

A fun sample extension that demonstrates how to build a third-party or local Bicep extension using the Managed SDK. It implements a **Magic 8-Ball** resource provider: you ask a question, shake the 8-ball, and get a fortune!

This process hosts the exact extension version `2.0.0` and exercises **all 5 API endpoints** defined by the [contract](../../docs/contract/contract.md):

| Endpoint | What it does in this sample |
|---|---|
| **Preview** | Returns a preview fortune without persisting anything. Demonstrates handling of `unevaluated` expressions and preview metadata (`readOnly`, `calculated`). The v2 preview adds placeholder `confidence` and `mood` values. |
| **Create or Update** | Shakes the 8-ball, generates a random fortune, and stores it. One special fortune ("The cosmos need more time to decide...") triggers a **long-running operation** (202 Accepted). The v2 handler adds `confidence` and `mood` fields. |
| **Get** | Retrieves a stored fortune by name. Returns 404 if it doesn't exist. |
| **Delete** | Removes a fortune. Returns 204 if it was already gone. |
| **Get LRO** | Polls the status of a "cosmic contemplation" operation. Completes after 5 seconds. |

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

## Build & Run

```bash
cd sample/MagicEightBallExtension
dotnet run
```

The server starts at `http://localhost:5000` by default. Open the Scalar API explorer at:

```
http://localhost:5000/scalar/v2
```

## Try It Out

All endpoints require `x-ms-client-request-id` and `x-ms-correlation-request-id` headers, plus `Referer`, `traceparent`, and `tracestate`.

### 1. Preview a Fortune

```bash
curl -X POST http://localhost:5000/2.0.0/resource/preview \
  -H "Content-Type: application/json" \
  -H "x-ms-client-request-id: test-001" \
  -H "x-ms-correlation-request-id: corr-001" \
  -H "Referer: http://localhost" \
  -H "traceparent: 00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" \
  -H "tracestate: congo=t61rcWkgMzE" \
  -d '{
    "type": "Fortune",
    "apiVersion": "2025-01-01",
    "properties": {
      "name": "my-fortune",
      "question": "Will this sample work?"
    }
  }'
```

**Expected response (200 OK):**
```json
{
  "type": "Fortune",
  "apiVersion": "2025-01-01",
  "identifiers": { "name": "my-fortune" },
  "properties": {
    "name": "my-fortune",
    "question": "Will this sample work?",
    "fortune": "Preview: The stars are aligning... (actual fortune generated on create)",
    "answeredAt": "2024-10-01T12:00:00.0000000+00:00"
  },
  "metadata": {
    "calculated": ["/properties/fortune", "/properties/answeredAt"],
    "readOnly": ["/properties/fortune"]
  }
}
```

### 2. Create a Fortune

```bash
curl -X POST http://localhost:5000/2.0.0/resource/createOrUpdate \
  -H "Content-Type: application/json" \
  -H "x-ms-client-request-id: test-002" \
  -H "x-ms-correlation-request-id: corr-002" \
  -H "Referer: http://localhost" \
  -H "traceparent: 00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" \
  -H "tracestate: congo=t61rcWkgMzE" \
  -d '{
    "type": "Fortune",
    "apiVersion": "2025-01-01",
    "properties": {
      "name": "my-fortune",
      "question": "Should I use Bicep?"
    }
  }'
```

**Expected response — synchronous (200 OK):**
```json
{
  "type": "Fortune",
  "apiVersion": "2025-01-01",
  "identifiers": { "name": "my-fortune" },
  "properties": {
    "name": "my-fortune",
    "question": "Should I use Bicep?",
    "fortune": "It is certain.",
    "answeredAt": "2024-10-01T12:00:00.0000000+00:00"
  }
}
```

**Or — long-running (202 Accepted):** if the cosmos need more time:
```json
{
  "status": "CosmicContemplation",
  "retryAfterSeconds": 3,
  "operationHandle": { "operationId": "abc123..." }
}
```

### 3. Poll a Long-Running Operation

If you got a 202, poll the LRO endpoint:

```bash
curl -X POST http://localhost:5000/2.0.0/longRunningOperation/get \
  -H "Content-Type: application/json" \
  -H "x-ms-client-request-id: test-003" \
  -H "x-ms-correlation-request-id: corr-003" \
  -H "Referer: http://localhost" \
  -H "traceparent: 00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" \
  -H "tracestate: congo=t61rcWkgMzE" \
  -d '{ "operationId": "abc123..." }'
```

**While contemplating:**
```json
{
  "status": "CosmicContemplation",
  "retryAfterSeconds": 3,
  "operationHandle": { "operationId": "abc123..." }
}
```

**After 5 seconds:**
```json
{
  "status": "Succeeded"
}
```

### 4. Get a Fortune

```bash
curl -X POST http://localhost:5000/2.0.0/resource/get \
  -H "Content-Type: application/json" \
  -H "x-ms-client-request-id: test-004" \
  -H "x-ms-correlation-request-id: corr-004" \
  -H "Referer: http://localhost" \
  -H "traceparent: 00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" \
  -H "tracestate: congo=t61rcWkgMzE" \
  -d '{
    "type": "Fortune",
    "apiVersion": "2025-01-01",
    "identifiers": { "name": "my-fortune" }
  }'
```

**If found (200 OK):** returns the resource. **If not found (404).**

### 5. Delete a Fortune

```bash
curl -X POST http://localhost:5000/2.0.0/resource/delete \
  -H "Content-Type: application/json" \
  -H "x-ms-client-request-id: test-005" \
  -H "x-ms-correlation-request-id: corr-005" \
  -H "Referer: http://localhost" \
  -H "traceparent: 00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" \
  -H "tracestate: congo=t61rcWkgMzE" \
  -d '{
    "type": "Fortune",
    "apiVersion": "2025-01-01",
    "identifiers": { "name": "my-fortune" }
  }'
```

**If deleted (200 OK):** returns the deleted resource. **If already gone (204 No Content).**

## How It Works

The extension is wired up in `Program.cs` using standard ASP.NET Core APIs and the Managed SDK:

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<FortuneStore>();
builder.Services.Configure<JsonOptions>(options =>
{
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, FortuneModelSerializerContext.Default);
});

builder.Services.AddBicepExtension(extension => extension
    .AddGlobalHandlerBehavior<ResponseLoggingBehavior>()
    .AddGlobalHandlerBehavior<NameValidationBehavior>()
    .AddGlobalHandlerBehavior(_ => new PreviewRewriteBehavior(new FakeValueSubstitutionPreviewRewriter()))
    .AddHandlerBehavior(_ => new ApiVersionValidationBehavior("2025-01-01", "2025-01-01-preview"))
    .AddHandler<FortuneLongRunningOperationGetHandler>()
    .ForResourceType("Fortune", type => type
        .AddHandler<FortunePreviewHandler>()
        .AddHandler<FortuneCreateOrUpdateHandler>()
        .AddHandler<FortuneGetHandler>()
        .AddHandler<FortuneDeleteHandler>()));

var app = builder.Build();

app.UseBicepExtension();
app.MapDevelopmentApiExplorer(explorer => explorer
    .WithTitle("Magic Eight Ball Extension API")
    .ConfigureExamples(FortuneExamples.Configure));

await app.RunAsync();
```

Each handler extends one of the SDK's typed base classes (`TypedResourceCreateOrUpdateHandler<TProperties, TIdentifiers>`, `TypedResourceGetHandler<TProperties, TIdentifiers>`, etc.) and overrides a single `HandleAsync` method. The SDK handles:
- JSON serialization/deserialization (with support for custom `JsonSerializerContext` via `JsonOptions`)
- Request header extraction and correlation
- Error handling and `ErrorResponse` mapping
- Exact extension version routing from the project identity (`2.0.0`)
- **Behaviors** (decorators) that run cross-cutting logic before/after handlers — both global (e.g., `ResponseLoggingBehavior`) and registration-scoped (e.g., `ApiVersionValidationBehavior`)
- Resource-type routing via `ForResourceType` — handlers are scoped to specific resource types like `"Fortune"`

## Publish as a Bicep Extension

`Publish-Extension.ps1` builds a self-contained `linux-x64` single-file binary and publishes it, together with the Bicep types in `types/`, as an OCI artifact. The binary layer uses the media type that marks an Extension API Contract V2 (HTTP) binary.

Prerequisites:

- PowerShell 7 and the .NET 10 SDK
- A Bicep CLI whose `publish-extension` command has the `--contract` option. No released Bicep CLI has it yet, so build one from a branch that does and pass it with `-BicepPath`.
- For a registry target, `az login` with push access to the registry

```powershell
# Build only; prints the binary's path, size and sha256 digest
./Publish-Extension.ps1

# Build and publish to a registry
./Publish-Extension.ps1 -Target br:myregistry.azurecr.io/bicep/extensions/magiceightball:2.0.0 -BicepPath <path-to-bicep>
```

The binary is written to `artifacts/MagicEightBallExtension/linux-x64/` at the repository root.

The types in `types/` are written by hand in the Bicep types v1 format. Keep them in sync with `Models/FortuneModels.cs`: `name` is the required identifier, `question` is the only other input, and the remaining properties are read-only. The resource type is `Fortune@2025-01-01`, one of the API versions that `ApiVersionValidationBehavior` accepts.

## Run a V2 local deployment

Use a Bicep CLI build that supports authenticated V2 local deploy. From the
sample directory on Windows x64, build and publish a local archive:

```powershell
dotnet publish -c Release -r win-x64 --self-contained `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -o .\bin\local-v2
bicep publish-extension .\types\index.json --contract v2 `
  --bin-win-x64 .\bin\local-v2\MagicEightBallExtension.exe `
  --target .\bin\local-v2\magiceightball.tgz
```

In the archive directory, create `bicepconfig.json`:

```json
{
  "experimentalFeaturesEnabled": { "localDeploy": true }
}
```

Create `main.bicep`:

```bicep
targetScope = 'local'

extension './magiceightball.tgz'

resource fortunes 'Fortune@2025-01-01' = [for i in range(0, 64): {
  name: 'local-${i}'
  question: 'Does V2 local deployment work?'
}]

output answers array = [for i in range(0, 64): fortunes[i].fortune]
```

Create `main.bicepparam`:

```bicep
using './main.bicep'
```

Run the deployment and check the trace for a `202` create response and
subsequent `longRunningOperation/get` calls:

```powershell
$env:BICEP_TRACING_ENABLED = 'true'
bicep local-deploy .\main.bicepparam --format json
Remove-Item Env:\BICEP_TRACING_ENABLED
```

The CLI starts the extension on loopback and authenticates both peers with
per-launch certificates. No registry or Azure deployment is needed. The
fortunes are random, so rerun if none require cosmic contemplation. A
successful polling run exits with code `0` and includes the cosmic
contemplation fortune in `answers`.

The CLI picks a free loopback port and passes it to the extension. If another
process takes that port before the extension binds it, startup fails with
`Failed to start V2 extension`; rerun the deployment. The CLI aborts the TLS
handshake with any peer that doesn't present the per-launch certificate, so no
request reaches it, and it doesn't fall back to a V1 binary. An extension built
with an SDK version that doesn't support authenticated local launch fails the
same way.

If the extension has only V2 executables, and only for other platforms, builds
can still use its types, but deploying a resource that uses the extension
reports `UnsupportedExtensionPlatform`.

Local deploy runs the executable that restore cached; it doesn't repair the
cache. If the cache entry lacks the V2 executable for the current platform,
for example because an older Bicep CLI restored it, deploying reports
`ExtensionBinaryNotCached` with the fix: run `bicep restore --force` on the
Bicep file for a registry reference, or delete the named cache folder for a
local archive.

## Project Structure

```
sample/MagicEightBallExtension/
├── Program.cs                                          # Entry point — wires up handlers and behaviors
├── FortuneExamples.cs                                  # OpenAPI examples for the Scalar explorer
├── MagicEightBallExtension.csproj                      # Project file
├── Publish-Extension.ps1                               # Builds the linux-x64 binary and publishes the extension
├── README.md                                           # This file
├── Behaviors/
│   ├── ApiVersionValidationBehavior.cs                 # Registration-scoped: validates resource API version
│   ├── NameValidationBehavior.cs                       # Global: validates required "name" property/identifier
│   └── ResponseLoggingBehavior.cs                      # Global: logs handler results
├── Data/
│   └── FortuneStore.cs                                 # Thread-safe in-memory store for resources and LROs
├── Handlers/
│   ├── FortuneLongRunningOperationGetHandler.cs        # LRO polling
│   ├── FortunePreviewHandler.cs                        # Preview — adds confidence & mood placeholders
│   ├── FortuneCreateOrUpdateHandler.cs                 # Create/Update — adds confidence & mood
│   ├── FortuneGetHandler.cs                            # Get — deserializes fortune properties
│   └── FortuneDeleteHandler.cs                         # Delete — deserializes fortune properties
├── Models/
│   ├── FortuneModels.cs                                # FortuneProperties, FortunePropertiesV2, FortuneIdentifiers
│   └── FortuneModelSerializerContext.cs                # Source-generated JSON serializer context
├── Properties/
│   └── launchSettings.json                             # Local run profile (http://localhost:5000)
└── types/
    ├── index.json                                      # Bicep types index (Fortune@2025-01-01)
    └── types.json                                      # Bicep type definitions for the Fortune resource
```
