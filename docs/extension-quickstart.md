# Extension Quickstart

Create one headless package that cleans up its own session notes when Agent deletes
a session. The example uses the current generated service/model surface; select a
matching reviewed Agent candidate. See [service contracts](service-contracts.md)
for the current authoring boundary and compatibility policy.

## 1. Create One Package Project

Use the .NET 11 SDK and Sunder's `1.5.0` templates. To test with Agent
`2.6.0`, use App and Host `1.5.1` or later and CLI `1.5.0` or later.
This headless example needs no WebAssembly workload.

```sh
dotnet new install Sunder.Package.Templates@1.5.0
dotnet new sunder-package --name Acme.SessionNotes --packageId com.acme.sessionnotes --packageName "Acme Session Notes" --output Acme.SessionNotes
rm Acme.SessionNotes/Services/SampleService.cs
dotnet restore Acme.SessionNotes/Acme.SessionNotes.csproj
```

The template creates one library project. Its `Sunder.Package.Build` SDK
selects the Worker dependency and platforms. Keep the SDK pin, package metadata
and NuGet lock. Sunder generates the Worker and any App role from this source.
New owned services are private by default.

## 2. Select The Extension Contract

This example uses the published Agent `2.4.0` archive to select the session
cleaner contract. The installed Agent can be a later 2.x version that
satisfies the reviewed range and exact contract. Download both inputs,
set `AGENT_ARCHIVE` and `CORE_CATALOG` to their absolute file paths and
check the SHA-256 values before selection.

| Input | SHA-256 |
| --- | --- |
| [Agent 2.4.0](https://github.com/Younics/sunder-agent-package/releases/download/agent/v2.4.0/younics.ai.agent.2.4.0.sunderpkg) | `0f3275c6cfa1d55982ee11c6b327aa88fa42b78c8e392184dc50a137d644d78a` |
| [Core platform catalog 1.1.0](https://hub.sunderapp.io/api/v1/platform-contracts/sunder.core/releases/1.1.0/catalog) | `7c79ee38af47a3b7c45fb9b9715233887a9f581bea354d6d874144e545fa6210` |

Core verifies the complete Agent inventory, including its platform entries.
Select only the session cleaner before adding its implementation:

```sh
dotnet msbuild Acme.SessionNotes/Acme.SessionNotes.csproj -t:ImplementSunderPackageApi \
  -p:SunderPackageId=younics.ai.agent -p:SunderContractId=younics.ai.agent.session.cleaner \
  -p:SunderPackageVersionRange=">=2.0.0 <3.0.0" \
  -p:SunderPackageCandidatePath="$AGENT_ARCHIVE" -p:SunderPlatformCatalogPath="$CORE_CATALOG"
```

Retain the tool-written `sunder-contracts.lock.json`. It selects exact descriptors
and model-projection metadata and derives the Agent runtime dependency. A published
selection uses the explicitly chosen `SunderRegistryOrigin` instead of a candidate.
Provider selection grants implementation intent, not consumer access to other APIs.

On another machine, supply the same two files to restore the committed selection
from an empty cache. Machine paths stay outside the lock.

```sh
dotnet restore Acme.SessionNotes/Acme.SessionNotes.csproj \
  -p:SunderPackageCandidatePath="$AGENT_ARCHIVE" -p:SunderPlatformCatalogPath="$CORE_CATALOG"
```

## 3. Implement The Business Operation

Add `Services/SessionNotesCleaner.cs`. Copy the `ICleanerProviderService`
alias printed by the selection command into this file:

```csharp
using Sunder.Generated.Packages.Younics_Ai_Agent_Models;
using ICleanerProviderService = global::Sunder.Generated.Packages.Younics_Ai_Agent_Services.ICleanerProviderService;
using Sunder.Sdk.Abstractions;
using Sunder.Sdk.Services;

namespace Acme.SessionNotes;

[SunderServiceProvider(typeof(ICleanerProviderService), ProviderId = "acme.session.notes.cleaner")]
public sealed partial class SessionNotesCleaner(IPackageContext context) : ICleanerProviderService
{
    public ValueTask<AgentServiceIdentity> DescribeAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new AgentServiceIdentity
        {
            Id = "acme.session.notes.cleaner",
            DisplayName = "Acme session notes",
        });
    }

    public async ValueTask DeleteSessionAsync(Guid sessionId, CancellationToken token = default)
    {
        await context.Storage.State.DeleteValueAsync($"session.notes.{sessionId:N}", token);
    }
}
```

Use the same key when storing a session's notes. Deletion is package-local and
idempotent, so a replay can safely repeat it. Core generates provider registration,
dispatch and composition from the attribute and imported interface. The example's
`AgentServiceIdentity` is a generated model, initialized through its properties.

If two services have the same short name, choose distinct aliases for the
printed interfaces. Their contract identities stay fixed. Import the generated
models for the service's arguments and results.

One implementation may provide several contracts: repeat `SunderServiceProvider`
with distinct provider IDs and implement each generated interface. Use explicit
interface methods for colliding names, as in
[SkillsFeature](../src/Sunder.Package.Agent.Skills/Services/SkillsFeature.cs).

## 4. Build And Inspect

```sh
dotnet build Acme.SessionNotes/Acme.SessionNotes.csproj --no-restore
dotnet msbuild Acme.SessionNotes/Acme.SessionNotes.csproj -t:PackSunderPackage -p:Configuration=Release
```

Build composes the current-RID `bin/Debug/net11.0/sunder-dev`; Pack produces one
universal `.sunderpkg` for the declared RIDs. Inspect the generated Agent dependency,
session-cleaner bundle and `acme.session.notes.cleaner` Runtime provider. Private-only
owned source needs no Accept/Freeze. Defining a new public API requires its own
explicit review; implementing a selected Agent API does not take ownership of it.

## 5. Consume Services And Resources

The cleaner needs no consumer grants. If your Worker also needs to discover
execution targets, preview just that permission:

```sh
dotnet msbuild Acme.SessionNotes/Acme.SessionNotes.csproj -t:AddSunderPackageApi \
  -p:SunderPackageId=younics.ai.agent -p:SunderPackageVersionRange=">=2.0.0 <3.0.0" \
  -p:SunderPackageCandidatePath="$AGENT_ARCHIVE" -p:SunderPlatformCatalogPath="$CORE_CATALOG" \
  -p:SunderPackageApiConsumerRoles=runtime \
  -p:SunderPackageApiServices=younics.ai.agent.execution.target:discover \
  -p:SunderPackageApiPreview=true
```

Review the role, actions and owner before removing the preview option to
commit a change. Omitting the services option on **Add** selects the complete
public package API. **Update** retains the existing selection by default.
For multiple implementations, inject
`IServiceProviders<TService>`, select an authorized entry and call `provider.Service`.
Pass `provider.Reference` when a business value needs a typed exact-provider reference.
Entries are borrowed; generated DI owns transport observation and cleanup.

Use `SunderContent` for content and dispose it and its opened streams normally.
Transient authority stays `[JsonIgnore]`; only an explicit `SunderServiceMember`
opts a public property into service transfer. Neither a generated type nor a
reference supplies a use grant. Server context belongs only on genuine
authenticated-caller policy methods. Longer deadlines are declaration metadata,
such as `SunderMethod(TimeoutSeconds = 2100)`, subject to Host limits.

Optional reference availability is an explicit business choice: mark a transferred,
direct nullable reference property with `SunderOptionalServiceReference` to receive
null on safe exact-provider absence. Nullable syntax alone stays strict; permission,
malformed metadata and unsafe failures propagate. For narrow imported discovery,
declare `[SunderRuntimeUse(typeof(IExecutionTargetService), Actions = ["discover"])]`
on a bound imported provider class whose selected API includes this reference,
as in [Web](../src/Sunder.Package.Agent.Tools.Web/Services/WebToolSource.cs).
Use this file-local alias:

```csharp
using IExecutionTargetService = Sunder.Generated.Packages.Younics_Ai_Agent_Services.CYounics_Ai_Agent_Execution_Target.IExecutionTargetService;
```

This grants no invocation. A provider that actually calls `resolve-file` and
`read-file`, such as Browser, needs `Actions = ["discover", "invoke"]`. Choose
one consistent policy for a contract. A discovery-only declaration conflicts
with an existing package-wide selection granting invocation.
Replayable content watches can opt into provider-local
`CompleteOnResponseContentRetirement = true`, with consumers resnapshotting/resuming.
Compiled model JSON metadata and empty completion need no authored resolver or Unit.

The Agent's 20 public contracts have independent versions. Keep the exact
versions and hashes selected from the reviewed archive. Private contracts
follow their package version, and the platform-owned `sunder.stack.contributor`
remains at `2.0.0`.

See the [contract catalog](extension-points.md), [chat/embedding providers](providers.md)
and [Core ordinary-service guide](https://github.com/Younics/sunder-core/blob/main/docs/package-development/ORDINARY-SERVICES.md).
