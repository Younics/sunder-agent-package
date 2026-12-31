# Release, Compatibility, And Troubleshooting

Packages use one authored project with generated role-local bindings and reviewed
API locks. Local canonical migration and qualified prebuilt tooling are implemented;
native/performance/production qualification has separate release gates. See
[compatibility evidence](../compatibility/README.md).

This guide is for extension authors. Maintainers releasing the complete first-party Agent family should also follow [`RELEASES.md`](RELEASES.md).

## Compatibility Contract

Agent derives its compatibility surface from ordinary implementation and declaration
source. It owns 20 public contracts and imports the Core Stack contract, each with
an independent semantic version; private contracts follow package versions. Cross-package behavior uses generated
APIs and manifest-declared providers, not implementation assembly references.

Use .NET 11 for development. App and CLI `1.4.0` introduced support for
scoped imports. Version `1.5.0` added support for packages with Browser
presentations. For the `2.6.0` family, use App and Host `1.5.1` or later
for [recovery after a temporary Agent failure](#recover-skills-and-subagents).
The CLI can stay at `1.5.0`. The headless template's project SDK supplies
the package defaults:

```xml
<Project Sdk="Sunder.Package.Build/1.5.0">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <Version>1.0.0</Version>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
```

Keep the template's optional imports and the SDK version. The SDK sets the
supported platforms and default Worker dependency before restore.
Build `1.5.0` selects Worker `1.5.0`. The base SDK, Avalonia and Stacks
remain at `1.4.0`. A target's `sdkVersion` reports the base SDK version.
Commit the resolved NuGet lock for reproducible release builds. Build dependency
selection is separate from runtime compatibility: Registry and receiving App/Host
profiles admit supported SDK majors, protocols and explicitly required capabilities.

Select `younics.ai.agent` with the reviewed runtime range `>=2.0.0 <3.0.0`
through the ordinary package API/provider-import commands. Use an Agent archive
from `2.4.0` or later in that range for .NET 11. The resulting lock owns
the imported dependency; do not duplicate it with an authored dependency attribute.
Provider-only imports select the contracts they implement. For consumption,
[preview the services and actions](extension-quickstart.md#5-consume-services-and-resources)
that each role needs. Existing full selections still cover the public package API.

Unpublished local families use validated local `.sunderpkg` candidates and the
canonical local Core catalog without a Registry. These selections omit
`registryOrigin`. Published dependencies use an explicitly selected pinned Registry;
publication evidence is a separate operation. Local restore may combine exact
archive/catalog inputs or reuse complete verified cache evidence, and never rewrites
the lock or silently falls back to a Registry.

NuGet and Sunder Runtime ranges use different syntax. Runtime dependencies accept
compatible 2.x releases and reject 3.0; contract versions/hashes remain exact and
independent. Sunder SDK packages keep their independent Core version range.

Do not use an unbounded `>=2.0.0` runtime dependency. A future major may intentionally change descriptors or behavioral invariants even when binary loading appears possible.

## Versioning An Extension

An independent extension can use its own package version, but every released build should record which Agent minor it targets:

- Patch release: fixes behavior without changing extension package contracts or Agent range.
- Minor release: adds backward-compatible extension features while retaining the same Agent range.
- Major release: breaks the extension's own persisted/public behavior.
- Agent-major update: explicitly select and review the new Agent API/provider inputs and runtime range, regenerate role-local bindings, and retest in a deliberate release.

Do not publish different bytes for an existing package id/version. Sunder package versions are immutable artifacts.

## Contract Surface

Canonical packages retain a reviewed import lock. Owned public APIs use explicit
Accept/Freeze and immutable history; private-only source needs no independent baseline.
Pack checks current source and reviewed evidence. Historical central Protocol
ledgers remain inert. Current tests use the independent 20-public/15-private
inventory and separately reviewed qualified-artifact records; there is no remote
Protocol absence or predecessor-parity prerequisite.

Extension authors should:

- Compile against generated package-local bindings and supported SDK types.
- Avoid reflection into concrete first-party assemblies.
- Treat optional interfaces as capability checks.
- Persist stable ids rather than CLR type/assembly names.
- Handle an endpoint becoming stale on package deactivation.
- Rebuild and retest for each supported Agent major.

Binary compatibility is not the only requirement. Descriptor ids, permission boundaries, trust channels, role ownership, ordering, persistence, and failure semantics are behavioral contracts documented in this guide set.

## Release Checklist

1. Set an immutable extension version.
2. Confirm reviewed API/provider locks use the fixed `>=2.0.0 <3.0.0` Agent family range and exact imported contract identities, including the intended prerelease policy.
3. Restore, build, and test against the declared public NuGet dependencies.
4. Inspect generated manifest capabilities and runtime dependencies.
5. Check/freeze owned public contracts where present, invoke `PackSunderPackage` on the canonical project and validate the exact `.sunderpkg` bytes.
6. Run clean install/activation, configuration, success/failure, unload/reload, and same-version reinstall smoke.
7. Validate App snapshot behavior when an App module exists.
8. Check logs/results/archive for secrets and local files.
9. For future supported extension upgrades, exercise their explicitly supported persistence/version policy. The current first-party clean-slate baseline has no pre-V1 migration prerequisite.
10. Publish immutable bytes, then move a Registry dist tag only after verification.

The first-party release selector publishes only never-published or version-increased
projects and qualifies each selected package with its exact retained dependencies.
Mixed versions must satisfy the actual dependency/contract constraints;
there is no forced family-wide bump or Protocol NuGet. Agent CI restores the
declared public dependencies and qualifies against the published App and bundled
Host. Recovery reuses the same tested bytes.
Native, authenticated publication and atomic visibility requirements remain in
[`RELEASES.md`](RELEASES.md).

## Troubleshooting

### Restore Or Compile Failure

| Symptom | Check |
| --- | --- |
| Generated API/provider types missing | Inspect the root import lock and generation diagnostics; restore its exact local candidate/catalog or pinned Registry evidence and build the canonical project. |
| SDK/module types missing | Check the Worker version in the restored graph and any direct SDK references for App or Stacks. |
| Manifest/build targets missing | Check the `Sunder.Package.Build` project SDK version in the project or `global.json` and restore from the reviewed feed. |
| Missing WebAssembly workload | For a project with a Browser presentation, install `wasm-tools` under the SDK that builds the project. The [native release guide](native-release-inputs.md#producer-and-native-test-handoff) covers distributed builds. |
| Mixed package downgrade/conflict | Inspect reviewed dependency ranges and exact imported contract identities; align the Agent runtime family to 2.x while preserving the supported Core SDK range. |
| Works only in private workspace | Restore from NuGet.org in a clean checkout; remove accidental project/implementation references. |

Useful commands:

```powershell
dotnet restore path/to/Extension.csproj --force-evaluate
dotnet list path/to/Extension.csproj package --include-transitive
dotnet build path/to/Extension.csproj
```

### Package Does Not Activate

Check the generated `sunder-package.json`, not a source manifest:

- Package id is lowercase dot-separated ASCII.
- Entry assembly contains one `SunderPackage` attribute.
- Dependency is exactly `younics.ai.agent` with a satisfiable bounded range.
- Installed Agent satisfies the declared range, and the receiving App/Host profile supports the SDK major and protocols.
- Required capabilities inferred by `Sunder.Package.Build` are supported by the host.
- No implementation/host assemblies were packaged as private dependencies.

Runtime validates the package graph before worker launch. A dependency-range or SDK-baseline error cannot be fixed inside worker code.

### Recover Skills and Subagents

If Skills or Subagents shows **Failed** with `rpc.required-provider-unsatisfied`,
check **Packages** on the computer running the Host. Both extensions need
services from **AI Agent**. Check that Agent is enabled and running, and
that the extensions have permission to use those services.

Host `1.5.1` retries affected extensions when a compatible Agent service
returns after a Worker failure. On an older Host, Agent can recover while
its extensions stay **Failed**. To restart them without reinstalling:

1. Finish active runs. Restarting the Runtime interrupts work on every connected device.
2. In Sunder Desktop on the Host, choose **Devices → This device → Restart Runtime**.
   In the older layout, choose **Sunder Server → Restart Runtime**.
3. Check Agent, Skills and Subagents in **Packages**. If the error returns,
   check the first Agent failure and the [required service registrations](#rpc-provider-is-missing).

### A View Is Missing On A Paired Device

Check the selected Host and the installed package version. A package with a
companion view needs a manifest V2 `app/browser-wasm` target in addition to
its native App. Files and Web supply tools without views. If the view opens
but a field is missing, check the package's Browser access declaration and
the device's [settings permissions](https://github.com/Younics/sunder-core/blob/main/docs/COMPANION-RELAY.md#share-individual-settings).
Permission to install packages does not grant access to individual settings.

### RPC Provider Is Missing

- Confirm ordinary source/provider-import declarations select the intended service and contract.
- Confirm the generated role plan, binding receipt, manifest and Worker advertisement agree on the provider id and exact contract identity.
- Inspect generated Worker composition for service construction and handler registration; do not recreate a central Protocol assembly or hand-authored default bootstrap.
- Confirm the provider code is in the Worker module, not only an `ISunderAppPackageModule`.
- For App presentation, confirm the inverse: the App contribution is registered in the App role and calls Runtime through typed owner RPC.
- Confirm stable semantic ids do not collide with another active contribution.
- Use RPC discovery in a diagnostic fixture to verify the contract id, owner package, provider id, and active endpoint.

Runtime and App provider visibility is intentionally role-scoped.

### Provider Or Model Is Unavailable

If Agent cannot check the provider, retry after the connection recovers. An empty model list can accompany a temporary outage, even when a separate readiness check succeeded. Reload the provider list in Agent or Subagents to check the saved model and options again. The editor keeps those selections during the outage.

If a tool already ran before the provider became unavailable, check the recorded result before requesting more work. A failed continuation does not repeat the tool.

If a stream fails after the model starts replying, the partial answer stays in the conversation. Agent keeps its failure notice visible in chat and excludes it from later prompts and continuity summaries. This applies to newly recorded notices. Older transcripts are left intact because their text alone cannot distinguish a notice from a model quoting it.

- Profile `ProviderId` must match the descriptor case-insensitively.
- If a successful lookup lists other models and omits the saved `ModelId`, check account access and select a supported model.
- Readiness should explain missing key/auth/configuration without throwing.
- Provider credentials must be in Runtime package secrets, not App settings/state.
- For embeddings, confirm the profile has a separate `model.embedding` binding and that the embedding provider supports that auth mode.

### Tool Is Not Advertised

- The tool/source must be active in Runtime.
- Readiness must be `Ready` for the current session/profile/workspace/binding.
- The profile must select the tool, its group, or its activation requirement.
- A dynamic source requiring a session cannot advertise during context-free discovery.
- Native declaration and descriptor identities must match.
- Duplicate ids resolve to the first source/tool and should be renamed.

### Tool Is Denied Or Waits

- Agent re-resolves the advertised source/id/read-only identity immediately before execution.
- Mutating tools need a specific permission request or receive the generic mutation `Ask` policy.
- Unknown action/boundary defaults to `Ask`; an empty action id is denied.
- Outside-scope paths require target classification plus an exact opaque resource-identity approval; the compatibility boolean is insufficient.
- Approval is tied to session/run revision/tool call. A superseding run makes it stale.
- Unrestricted Mode defaults to on across chats and subagents. Turn it off in Agent settings and save to configure permission rules. Explicit denials and target security checks remain effective in both modes.

### Execution Path Failure

- Verify the workspace has a current enabled primary execution binding.
- `ContributionId` must match the target `TargetId` or `TargetKind`.
- Check target readiness and configured roots.
- For `file-path-unresolvable`, check the workspace, parent directories and links, then retry with the corrected path. The rejected operation received no file authority.
- Use execution paths inside containers/remotes, not host paths.
- Remove symlinks/reparse points and mount/device transitions from Local structured paths, including configured-root ancestors and contained links.
- On Linux, use a kernel that supports `openat2` with the required resolution flags; unsupported Unix ABIs fail closed. Windows structured reads remain available, but writes and deletes deliberately return `strict-platform-mutation-unavailable` before mutation.
- `recursive-directory-delete-required` means a Unix directory delete must be retried only with an intentional `Recursive=true`; it also applies to empty directories.
- `strict-mutation-recovery-required` means a post-publication failure could not durably restore the original name automatically. Stop retries and preserve the hidden reserved entries for recovery; failed new bytes are sanitized and normal listing/search omits the recoverable state.
- `docker-structured-bind-required` means the path is outside configured host bind mounts.
  Docker structured access does not gain an outside-bind mode through approval. Changed
  claims require fresh classification; legacy resource references never authorize access.
- Docker requires a pinned local socket/npipe endpoint, stable daemon/container signature, host UID/GID execution, and a successful bidirectional challenge for every bind after container create, start, or reuse. Endpoint changes, remote contexts, Windows hosts, inaccessible mounts, or failed challenge cleanup stop execution.
- Approval retains target-owned handle authority but does not bypass current namespace, mount-root, endpoint, daemon, or container verification.

Local shell/process execution has host-user authority and is outside structured no-follow guarantees. Docker's writable mounts and daemon trust mean it is not a complete sandbox.

### Prompt Or Memory Content Is Missing

- System contributors require non-empty block id/title/content and are deduplicated by source plus block id.
- Optional contributor exceptions are isolated; inspect bounded package diagnostics.
- Optional recall context is suppressed when `ContextPlan.ShouldContribute` is false; host-reserved profile and scoped safety instructions are standing context with separate bounds.
- Context blocks are bounded and serialized in a user-role message. Only host-normalized profile/Files blocks receive standing/scoped authority; contributor-set enums do not.
- Semantic recall works lexically without embeddings; check the profile embedding binding/readiness for vector retrieval.
- The first-party memory package promotes only direct user turns, not assistant/tool claims.

### Scoped `AGENTS.md` Content Is Missing Or A Mutation Is Deferred

- Scoped discovery requires first-party Files composition plus a target implementing both `IAgentScopedInstructionDiscoveryTarget` and `IAgentExecutionScopeProvider`.
- Only exact `AGENTS.md` entries on a configured-root-to-target ancestor chain apply; similarly named files, sibling trees, and approved external paths are intentionally ignored.
- Root instructions are eager even for shell-only profiles. Nested instructions appear only after a structured read/search target or mutation reaches their subtree; listing a parent or naming a path inside arbitrary shell text does not claim children.
- A `files-prompt-context-refresh-required` mutation result means no file operation started. Let the next provider cycle rebuild context, then replan instead of blindly replaying the same call.
- Discovery rejects more than 64 probes per batch, ancestor chains over 64 directories, documents over 32,000 characters, or reserved prompt overflow. Older targets and Files versions have a 12,000-character document limit. Partial policy is never accepted.
- Exact hashes are acknowledged only after final prompt serialization. Required discovery/acknowledgment failure prevents provider progression. Shell mutations do not have the structured Files guarantee.
- Corrupt current claim state is quarantined and rebuilt; future-version state remains untouched and fails closed. Session deletion removes package-owned claims; transcript rollback invalidates old receipts.

### MCP Or OAuth Failure

- Local config needs a command array; remote config needs an absolute HTTP(S) URL.
- Credentialed non-loopback remote endpoints require HTTPS and cannot use URL user-info.
- Server must be enabled and selected as a profile tool group.
- Discovery and tool-call timeouts are separate.
- Interactive OAuth starts only from host callback/settings flow, never background discovery.
- Clear server authorization to remove stale token, dynamic registration, and client-secret caches, then authorize again.
- Host and SDK redirect URIs must match exactly.

### Session Deletion Or Unload Failure

- Register an idempotent `IAgentSessionDataCleaner` for package-local session data.
- Unsubscribe events and stop package-owned background services/processes/connections on deactivation.
- Do not retain contribution instances in static state after catalog removal.
- Cleaner failures remain as ids-only durable jobs with redacted diagnostics. Restore the owning package and stable cleaner id; Runtime retries on startup or package reactivation until the idempotent cleanup succeeds.

### Base Agent Data Migration Refusal

The Agent and Semantic Memory databases each use one immutable 2.0 baseline ledger entry. Startup accepts only an absent or empty database, or the exact current one-entry ledger. Old, partial, ledgerless nonempty, and checksum-mismatched databases fail before schema or ledger mutation. Do not edit/delete ledger rows, and do not let an extension open either database directly.

## Diagnostics Policy

Include package/version, Agent family version, provider/model, target kind, stable contribution ids, run/session correlation ids where safe, error codes, and bounded exception metadata. Remove API keys, tokens, OAuth codes/state, prompts, transcript text, memory content, file content, private paths, and remote secret headers before sharing logs.

Return to the [documentation index](README.md).
