# Current-only Agent test baseline

## Reviewed expected inventory

The clean-slate contract is authored in
[`agent-current-inventory.json`](../compatibility/agent-current-inventory.json).
It is independent of generated receipts, owned/lock JSON and archived identity maps.
Source review uses each entry's explicit service declaration path, source provider
attributes, canonical project metadata and reviewed consumer intent.

Package versions come from each canonical project's authored `Version`, not from
the archives under test. Core binds private RPC versions to their owning package.
Readers therefore authenticate the original reviewed records first, then project
**only the private descriptor's root version label** to the authored version;
the complete API body and ABI must remain unchanged. Public contract versions and
bytes are never projected. This does not edit the reviewed inventory/record files,
re-freeze a public API, change a dependency lock or qualify untested artifacts.

During extension release inspection, a retained dependency's private API is checked
against the reviewed records at **its own producer commit**. Its pinned native
evidence must identify the exact archive and version. Selected packages and all
public descriptors still use the current reviewed expectations.

Compact pagination added `read-compact-transcript` and `read-activity-members` to
runtime-catalog `2.0.0`; its frozen evidence remains retained. The Agent
owner and Subagents owner each gain the corresponding two App reads. These are
read-only, session-scoped projections: no new provider, grant, execution authority
or package identity is introduced.

Provider recovery advances `chat-provider` to `3.0.0` (typed failure categories,
HTTP status and minimum retry timing), `run-control` to `2.0.0` (the same stream
error projection and activity phases), and `runtime-catalog` to `3.0.0` (current
run activity read/event, reasoning preview and absolute retry deadline). Previous
frozen versions remain immutable history. These are status/recovery data, not new
tool grants or permission to replay possibly-dispatched mutations. The Agent and
Subagents private projections carry the same active-run state for restoration.

Indexed transcript presentation advances `runtime-catalog` to `4.0.0`,
`run-control` to `3.0.0`, and `durable-lifecycle-observer`,
`prompt-context-contributor`, and `system-prompt-contributor` to `2.0.0`.
They carry durable session-local turn ordering; the catalog additionally carries
three-state group counts, presentation-membership epochs and targeted group
updates. Agent's private owner includes correlated admission receipts and matching
cursor/group projections; Subagents' private cursor includes durable sequence.
Previous public snapshots and the original `qualificationInputs` remain unchanged.
No new invocation authority or permission to replay mutations is introduced.

The Agent Worker owns the selected profile, workspace, conversation and
send-on-enter setting. The private `younics.ai.agent.owner.runtime` service
adds `chat-preferences` and `update-chat-preferences`. A chat snapshot includes
the current preferences, and the existing change stream carries revisions.
An update must match the Worker instance and the preference revision. On a
conflict the caller receives the current state; it must not retry the older
selection automatically. The Worker remembers the last conversation in each
workspace and imports the original App keys on first use. Other package state,
including command ownership records, stays outside these operations.

The private owner negotiates each client's limits against the Worker policy.
Snapshot, transcript, tool presentation, history and run requests carry the response limit;
each change subscription carries its own event limit. The Worker retains
replay under its own policy and projects live and replayed events separately
for each subscriber. Replay covers up to 16 changes within one event payload
budget. Older cursors and larger bursts get a single resnapshot cursor with
the live subscription already attached. Only the read-only change watch
resumes from its last applied revision after a Worker stream queue overflow.
A zero content-reference limit disables attachment transfer on that
connection. Public catalog queries keep their existing schemas.

The Worker embeds the transcript index, inbox and submission SQL alongside
the transcript baseline. `AgentLocalStoreMigrationTests` checks the original
checksums and upgrades from existing databases.

The private Docker presentation replaces `pull-image` with `start-pull`,
`cancel-pull` and the `watch-images` change stream. Its App now subscribes
to its own Worker and no longer requires `background-processes.v1`. The
catalog reports active pull IDs and an opaque change token. The Worker
retains `background-services.v1` and owns the queue through shutdown.

Paired Local settings use `get-timeout` and `save-settings`. Docker uses
`get-portable-settings` and `save-timeout` alongside its image operations
and availability check. Neither presentation selects generic settings keys.
The Host denies native settings reads, shell catalog edits and Docker CLI
selection. Portable Docker responses omit the executable and replace stored
diagnostics with status messages, including for unrelated catalog entries.

Chat, History, Workspaces, Agents and Settings use 27 methods from the
Agent's private owner contract. The paired presentation has no generic
settings keys or public extension methods. With Browser packaging enabled,
Agent and Subagents each compile a separate App from the same project.
Local Desktop keeps LiveMarkdown and routes transcript links to Browser.
Paired clients display selectable text with bounded Markdown formatting,
show HTTP(S) destinations as text and leave images unloaded. Large or
unsupported messages retain their full source. Both App builds must agree
on contract identities, view declarations and the reviewed dependency lock.

On a compatible paired client, a History result opens its turn in Chat or
Subsessions. Chat can also open a child session or the profile named in a
setup notice. Agent and Subagents must both declare the same Subsessions
links. Only the workspace selection is shared with other devices. The
transcript location and profile ID stay on the device that followed the
link. Without a matching destination, History keeps the search results
available. These links cannot open external URLs or pass credentials.

Paired profile edits use the Agent owner's dashboard, catalog and profile
commands. The paired editor selects three private profile methods:
`list-workspace-profiles`, `create-workspace-profile` and
`invalidate-workspace-selection`. **Refresh** uses the last method to tell
Chat and catalog consumers to reread the selected workspace. Subagents uses
`editor` and `change-workspace` for workspace edits. Valid files are available
immediately. The Worker checks the file revision before saving or deleting it.

Workspaces accepts paths on the Host, including `~/` for the Host
user's home folder. The Worker checks the folders and documents before
saving any part of a workspace. Shell and container configuration stays
on the local Desktop. In Chat, attach files from the device you are using.
The paired App reads the selected bytes, up to 25 MiB per file and ten
attachments per message. Switching sessions or sending the message discards
late selections. Client file paths are never sent to the Worker.

Paired Commands can list runs, read one command and stop it. Launching
commands stays with the execution target. The Memory inspector uses the
bounded `graph` page and excludes the `memories` list. Subagents uses its
owner service for profile edits, session history and live updates. These
views select no generic settings. The Subagents editor now uses the view ID
`younics.ai.agent.subagents.profiles` on all clients. Its old hotbar position
resets on upgrade. The package ID and Subsessions view ID stay the same.

The private LM Studio credential service adds `get-endpoint`. The Worker
returns the complete normalized destination or `null` if validation fails
or either URL exceeds 2,048 characters. Provider tests check the paired
method and setting selections, key presence and Host-only endpoint edits.
See [paired provider settings](providers.md#paired-settings-experimental).

The private Browser service adds `observe-tabs` and `stop-action` for paired
views. Multiple observers can see the current tab titles and addresses with
queries and fragments removed. The native Desktop owns the single `watch`
stream, browser documents, input and preview files. Stop applies only to the
displayed Agent action on the same session, tab and document revision. It
invalidates queued approvals even when input already reached the page. The
Worker keeps a completed action's result so a client can tell what happened.
These two operations are the entire Browser RPC selection for this package.
Chat and the native panel use the same `younics.ai.agent.tools.browser.tabs`
view ID as the paired presentation. Upgrade Chat and Browser together. The
package ID is unchanged; saved placements keyed by the former view ID reset.

Package Maker adds `paired-projects`, `request-build` and `resolve-request` to
its owner service. Its separately compiled paired App selects only the first
two, with no generic settings access. The local Desktop reviews the exact
request before submitting a job through its existing admission journal.
Reading recent activity leaves the native owner's heartbeat unchanged.
See [paired build requests](package-maker.md#request-a-build-from-a-paired-device-experimental).

| Boundary | Expected |
| --- | --- |
| Canonical project/package pairs | 16, including Browser and C# `Sunder.Package.Agent.Builder` → runtime `younics.sunder.package.maker` |
| Roles | 16 exact-RID framework-dependent Worker V2; 14 App (Files and Web have no App) |
| Public APIs | 20: `runtime-catalog` at `5.0.0`; `prompt-context-contributor` / `run-control` at `4.0.0`; `chat-provider` / `durable-lifecycle-observer` / `system-prompt-contributor` / `tool-source` at `3.0.0`; `execution-target` / `selectable-capability-provider` at `2.0.0`; eleven at `1.0.0`, including `execution-commands` and `session-submissions`; five concrete owner services, fifteen declaration-only contracts |
| Private APIs | 15 at the authored package versions: Agent owner + profile; Maker; Docker/Local presentation; MCP; Memory; four provider management/credential APIs; Browser panel; Shell Commands; Skills; Subagents |
| Providers | 73 Runtime providers; public APIs/Stack use public audience, package-private APIs use owner audience |
| Agent consumer policy | 16 Runtime uses (behavior loop, run control and runtime catalog required); five App uses (owner/profile required) |
| Scoped API consumers | MCP, Memory, Skills, Subagents, Browser, Files, Shell; Maker optionally. Twenty public Runtime uses, including discovery of Execution Target by MCP and Memory. |
| Browser | The App displays native tabs and watches an owner-only stream of authorized requests. The Worker retains the pinned Agent selection, tools, permissions and session cleanup. |
| Package Maker | Thirteen-method owner-only private service with three bounded App relay methods; optional `maker.tools` / `maker.permissions`; no required Agent package/provider or direct implementation-assembly dependency |
| Web | Execution-target discovery only; no inferred invocation or App grant |
| External authority | `sunder.stack.contributor` / `sunder.core` / platform / `2.0.0` |
| Capabilities | Exact authored sets in `packages.json`, compared to the union of actual target capabilities |

The original .NET 11 qualification used Agent and 2.x extensions at `2.4.0`,
Browser at `0.3.0` and App and SDK `1.3.0`. Scoped consumption requires
`package-api.selection.v1` on the consuming role. Managed client helpers and
App startup services require `managed-rpc-client.v1` and
`app-activation-services.v1` respectively where used. All fifteen extensions
retain the same Agent archive, with App and Worker targets for each of the six RIDs. Each lock records
the exact content identity and 21 inventory entries: 20 public Agent contracts
and `sunder.stack.contributor`. A lock's inventory describes the owner; the
consumer's explicit imports determine what it can use or provide.

Every Worker requires `worker-framework-selection.v1`. Earlier Hosts accepted any
Worker framework during Registry selection. This requirement keeps .NET 11 releases
out of their update plans, including Files and Web, which have no App target.

Skills and MCP replace the immediate manual import operations in their private
services with `preview-common` and source-specific previews (`preview-git-hub`,
`preview-transfer`, `preview-file` or `preview-document`). A preview contains display metadata
and a single-use ID. Only `apply-import` can commit the selected indices from
that review. `discard-import` is idempotent. The Worker expires a pending review
after 15 minutes and rechecks existing entries before replacement. MCP parses
uploaded documents in memory, so it no longer requires `role-local-workspace.v1`.
Sunder-managed MCP synchronization remains separate. No public API or provider
audience changes.

Paired Skills views use `preview-file` for SKILL.md (1 MiB) or a ZIP (8 MiB)
selected on the client. The Worker checks the declared length and hash, then
uses the same bounded archive extraction, staging and review as native imports.
The native Desktop folder picker retains `preview-transfer` and its cleanup
journal. Both App compilations declare the native storage requirements, while
the Browser target selects only the eight other Skills owner methods and no
settings. Common folders are on the Host. Their absolute paths stay out of
the review, installed list and error response.

Paired MCP settings select `changes`, `paired-catalog`, `save-draft`,
`delete-draft`, `preview-drafts`, `apply-drafts` and `discard-drafts` on the
private management service. The catalog reports server names and status.
Command arguments, Host URLs, credentials, OAuth, diagnostics and tool details
stay on the Host. Paired clients may prepare disabled HTTPS drafts, including
header values stored by the Worker. They can see the draft URL and header names.
Editing or deleting a draft requires its current revision. Saving it in the
native editor ends paired editing, even when the server remains disabled.

The Worker stages new drafts from a JSON or JSONC file up to 1 MiB in a
separate single-use review. This review cannot confirm a native import or
replace existing servers. A local user reviews the configuration and enables
the server on the Host.

With Stack management enabled for a paired device, the Host can export and
apply Docker image references (`docker.stack`) and Subagent definitions
(`subagents.stack`). Adding a reference leaves the image unpulled. A Subagent
import saves a definition without running it. Capability assignments and model
settings have separate export choices. Selecting a package requirement by
itself includes no setup data.

Other contributors still require the local Desktop. In particular, the MCP
importer can enable servers, the Skills importer can fetch GitHub content,
and workspace setup can resolve local paths. A Stack grant cannot call
these providers or enable their setup through another package.

No Agent App or Worker role requires `system-permissions.v1`. Local Execution
settings cover shell configuration and timeouts. macOS decides access when a
command runs.

Local and Docker implement `execution-commands` `1.0.0` alongside
`execution-target` `2.0.0`. Only those two targets import the commands provider.
Shell's owner-only `shell.commands` provider supplies list, detail and stop to the
Commands view. Live tickets support bounded output reads and cancellation through
the exact issuing activation. The detail reports whether a ticket can be stopped.
The Agent Worker checks the issuing provider's exact persisted command ticket
after an uncertain Start reply. A still-reserved ticket is cleaned up; recovery
never sends another Start. The Shell App uses `theming.v1` for the shared panel
styles and command-output font.

`session-submissions` binds `submit`, `get-status` and `cancel` to the authenticated
caller and its request ID. The owner App grants access to one session, workspace
and profile. Omitted mode means queue; steering needs a separate grant and the
current run revision. Only a completed queued submission exposes response text.
While a queued submission waits for an answer, its public state is
`waiting-for-approval`. An accepted answer moves it to `preparing` until the
dispatcher resumes the same run.

Browser's private panel contract at `0.3.0` retains `list-tabs` and `open-link`.
`watch` streams commands and cancellations to the Browser App; `read-preview`
delivers only the approved files for an active request. `complete` and `report`
bind results and tab changes to the current connection. App and Worker check
the session, tab and document revision. Disconnecting cancels pending work.
Only the App opts into `native-browser-tabs.v1`. The desktop test adapter uses
Chromium to exercise page scripts; the package uses the host's native tab.

The initial `agent-current-contracts.json` is now populated from qualified current
artifacts and separate source/intent review. Only Agent owns a public baseline file;
the fifteen private/provider-only families use qualified baseline absence. No
pre-V1 history or publication record is inherited. Docker's current capability set
omits `role-local-workspace.v1`, confirmed by its generated role closure after the
storage-validation cleanup. SDK freeze and native/release acceptance remain separate.

Agent and Subagents explicitly opt into `rpc.call-ownership.v1` for activation-owned work.
The shared output and archive checks require the capability in `packages.json`
and on both Worker targets. It authorizes independent roots while preserving
named-parent deadlines, the process-wide active depth floor and the existing
service grants and resource authority.

Package Maker's local-project refactor updates only its reviewed private descriptor
and consumer intent. The dated `qualificationInputs` in the contract record retain
the original first-baseline capture; they are not a current source hash manifest.
Fresh all-family qualified outputs and the current source-artifact gate must validate
the refactored package against the reviewed current descriptor. Earlier captures
are not relabeled as evidence for the refactor.

Builder's reviewed private API retains its original seven methods, including the
idempotent `get-backend-id` read. Start carries that exact backend identity in its job request;
read/cancel require both `jobId` and `expectedBackendId`. A replacement rejects the
old identity with `agent.builder.backend-changed` rather than acknowledging or
replaying an old job. Its private descriptor/ABI changes do not alter any of the
public or other private contract records. Its three additional relay methods
are `connect-development-app`, `read-development-command`, and
`complete-development-command`. Connect/complete are idempotent; read is not.
All three declare only `agent.builder.development-unavailable`; completion carries
the bounded typed failure in its existing nullable error string. The exact App
lease/request binding, cancellation and no-mutation-replay rules remain enforced.
Archive review must check these request shapes, outcomes, idempotency and unchanged
owner-only provider audience,
not just copy the generated hashes. Full all-family qualification remains required.

Separately, Agent's private pending-permission DTO includes the persisted
`approveForSession` boolean. This records approval intent, not a permission grant;
session permission still requires validated execution start. It does not alter a
public contract tuple.

The package-private `agent.profile` service adds the idempotent
`list-workspace-profiles` query and the `create-workspace-profile` and
`approve-workspace-profile` mutations. The list returns `canCreate`, profiles
and an optional warning. The mutations declare `agent.owner.operation-failed`.
`approve-workspace-profile` remains available to older owner clients for
matching file digests. The paired editor omits it. Execution and selection use
stable profile IDs; edits carry the observed revision. Public runtime catalog
methods retain their signatures and list global profiles by default.

The private `subagents.owner` service adds `editor` and `change-workspace`.
`editor` combines workspace and global records. `change-workspace` accepts a
creation scope or an exact record identity and expected digest for saving,
deletion or the legacy approval operation. Both operations declare
`subagents.owner.operation-failed`. The public delegation contracts stay unchanged.
The first `changes` subscription for a new presentation uses `9007199254740991`,
the largest RPC-safe integer, to start at the current revision. The Worker registers the live reader and
captures that revision together. The editor and Subsessions then read their
full snapshots. A late connection invalidates any data read during the timeout.
Reconnects request replay from the last processed revision, including zero.

The private Agent workspace command now carries a nullable `selectedProfileId`.
Creating a workspace binds its first session to that profile only if it is still
available. OpenAI's private management service accepts a registration ID for
disconnect (`null` selects the legacy connection). Status returns the active
registration ID, account choices and the account's ordered model choices; access,
refresh and identity tokens stay in Worker-owned secrets. The OpenAI Worker uses
`storage.v1` and `role-local-workspace.v1` for an empty cross-process rotation
lock. Both services retain their existing methods, audiences and grants. The
other private and all public descriptor records are unchanged.

OpenAI Settings adds three owner-only management operations: `get-saved-auth-status`
reads registrations without refreshing tokens or discovering models; `select-account`
selects a saved payer; `rename-account` updates its local nickname. Account rows
also carry the nickname and the `needsCheck` and `checkUnavailable` flags. The App
caches only display data. The existing consent, credential storage and provider
audiences are unchanged.

Builder's App role also requires `app-state-updates.v1` for accepted bookmark
settlement. This is a host-owned App service, supplied by composition fixtures as
well as the production shell; it must never be required by a Worker role.
Builder's Worker additionally requires `development-toolchain.v1` to read the
running Host's exact .NET SDK and Node/npm pins. Updating those development tools
does not change a package's execution-runtime binding or its target framework.
The App role additionally requires `package-development-revisions.v1` for sampled
and applied output identities, and `worker-execution-observations.v1` for exact
pre-Start execution capture and Host cleanup observations. Both are App-only:
the reviewed package capability union includes them, while the independently
admitted Worker target must not require either. Cleanup observations do not
manufacture a terminal job outcome or authorize Start replay.
The App also requires `app-activation-services.v1`, `package-development-reload.v1`,
`package-development-logs.v1`, `package-development-log-queries.v1`, and
`package-development-views.v1` and `package-development-feedback.v1`; its Worker uses
the declared extended-deadline capability without gaining these App capabilities.
The query capability separately gates filtered paging, encoded-byte budgets and
activation-retained post-unload diagnostics. The legacy logs capability alone
does not prove that an older App implements these members. Maker's Worker relays
portable query data; it never references the App-only SDK query type.
Feedback separately gates semantic view discovery/query, explicit opening and
native-inclusive scoped capture. Legacy view inspection alone does not advertise
these implementations. Its addition changes Maker's reviewed capability union
while preserving the existing contract identities and descriptors.

Removed API: `younics.ai.agent.workspace.path.migrator`, including Local/Docker
providers and test-only generated providers. No predecessor identity translation
or pre-V1 source/storage reconstruction participates in current acceptance.

## Coverage transfer

### Pre-release working-summary retirement

Current session/turn contexts and durable lifecycle payloads no longer carry the
duplicate `WorkingSummary` field. Runtime Catalog exposes only the existing
`get-session-context-checkpoint` read; Semantic Memory's inspector uses that
checkpoint directly and has no `working-summary` method or fallback DTO.

The owning tools advance `durable-lifecycle-observer` to `3.0.0`,
`prompt-context-contributor` to `4.0.0`, and `runtime-catalog` to `5.0.0`.
These are independent pre-release contract revisions, not a new Worker or Host
protocol. Earlier frozen descriptors remain immutable history. Existing stored
lifecycle JSON and its hash retain their exact identities; retired JSON fields
are ignored by the current typed projection and remain covered by content erasure.

| Unique invariant previously coupled to history | Current owner |
| --- | --- |
| Sixteen exact canonical projects; Library authoring; six RID defaults; no authored split roles, bootstrap targets or nested build overrides | `CurrentCompatibilityTests.CurrentTopology_*` |
| `SunderPackageReference` Worker/App selection and aliases; real solution/reference targets; captures excluded from compilation | `CurrentCompatibilityTests`, `ArchitectureReferenceTests`, `ProviderArchitectureTests` |
| Full provider/consumer/contract closure, required/action grants, audience, authority, dependencies, package/provider/platform imports and capabilities | `CurrentPackagePolicyAssertions`, used by both current outputs and `AgentSourceArtifactMigrationTests.Policy` |
| Independent exact descriptor/ABI bytes; public owned baseline and generated receipt agreement | `CurrentContractRecords`, `CanonicalDescriptorInventory`, `RepositoryArchitectureTests`, `PackageFamilyArchiveContractTests` |
| Strict value profile, reachable definitions, domain errors, finite semantic bounds, envelope-free bindings | `PackageLocalRpcDescriptorProfileTests`, `RepositoryArchitectureTests`, public/owner/catalog functional suites |
| Current source-backed secrets, cancellation, failed activation, App/Worker isolation and stack behavior | `CredentialSourceMigrationTests`, `OpenAiManagementSourceTests`, `AgentOwnerSourceMigrationTests` (only historical reads removed) |
| Workspace-path persistence, atomic aggregate rollback/concurrency and explicit current config | `WorkspacePersistenceTests.AgentWorkspaceService_SaveWorkspacePathsAndDocuments_PersistsHydratedWorkspace`, aggregate-stage/concurrency cases, Local/Docker config and editor suites |
| Full exact-activation stale-identity matrix, post-invoke invalidation, pre-cancel no-dispatch, receiver retirement/drain and scope disposal | Existing `VerifyAgentExecutionConsumer` and `VerifyAgentWorkspaceEditorConsumer`; migrator-only duplicates removed |
| Real all-family build/pack/import/activation and behavioral/security probes | `CompleteOwnerArtifact_DerivesConsumerAndProviderLocksFromFreshSourcePayload`; every family and the required-input flag |
| Exact skip owner/reason/platform/capability and actual test identities | `generate-test-duration-report.py`; current owners only, no reverse mapping or alternate hash acceptance |
| No Protocol package dependency, build/release path or artifact | Offline boundary fixtures, evaluated project checks and existing archive/deps checks; no remote absence audit |

`AgentCompatibilityCandidateTests*` and `AgentSourceMigrationProjectChanges*`
reconstruction tests/readers are removed. Counts of retired projects, inverses,
relocations and old descriptors are historical facts, not current invariants.
Frozen captures remain intact. Current domain interfaces change only through the
explicitly reviewed pre-release retirement above.

## Current qualified-artifact record proposal

### Capability selection and Memory Inspector evolution

The non-Chat UI refactor explicitly adds package-authored bulk-selection flags.
`AgentToolDescriptor.SelectionGroupAllowsBulkSelection` affects prompt-context
contributor `3.0.0`, run-control `4.0.0`, system-prompt contributor `3.0.0`, and
tool-source `3.0.0`. `AgentProfileSelectableCapabilityDescriptor.GroupAllowsBulkSelection`
affects selectable-capability-provider `2.0.0`. Each change is the new required
boolean in the generated DTO and its reviewed version, not a change to assignment
or authorization semantics. The preceding descriptors remain in owned history.
Private profile/workspace projections may transitively carry the same descriptor.

The private Memory Inspector adds an idempotent `graph` method with the existing
`memory.semantic.operation-failed` error. It returns a prefix bounded to at most
1,000 records and to the encoded content-byte budget, with a `hasMore` indicator.
This does not add a public graph contract or change recall. Graph edges show only
recorded source-turn, evidence, and supersession links; node placement is local UI
state, not semantic similarity or a stored-memory mutation.

These intentional changes require a fresh all-family qualified-artifact proposal
and semantic review before replacing current byte records. Earlier toolchain and
detail-refresh results do not qualify this refactor.

The verifier consumes a complete index with this shape (all sixteen rows required):

```json
{
  "schemaVersion": 1,
  "scope": "local-unpublished-current-RID",
  "inventorySha256": "<SHA-256 of compatibility/agent-current-inventory.json>",
  "configuration": "Debug",
  "rid": "osx-arm64",
  "packages": [
    {
      "packageId": "younics.ai.agent",
      "qualification": { "path": "artifacts/current/agent/role-inputs.v1.json", "sha256": "<exact SHA-256>" },
      "archive": { "path": "artifacts/current/younics.ai.agent.2.4.0.sunderpkg", "sha256": "<exact SHA-256>" }
    }
  ]
}
```

Paths are repository-relative regular files. The verifier authenticates the current
source frame, evaluated compile/resources, owned/lock inputs, embedded Worker
receipt, exact archive file bytes and descriptor/provider/use closure. Existing
release tooling validates lock-selected import projection. It does not build or
contact a Registry. Local evidence does not grant native or publication authority.

Fresh source qualification can select the current Agent archive in a Core-generated
`obj` lock when its authored version satisfies the reviewed range and prerelease
policy. The verifier checks that every consumer selects that archive's exact version,
content identity and public inventory. Restoring the locked version label in the
candidate's model projection must reproduce the reviewed bytes. For earlier locks
that lack `execution-commands` or `session-submissions`, the verifier first checks
the additional entries against their frozen projections and removes only those
entries for this comparison. The fixture preserves each consumer's package,
provider and platform imports.

`--propose` prints `schemaVersion`, `inventorySha256`, all 35 canonical descriptor
records and qualified-input hashes. Review this output against the authored
inventory, current source and semantic tests; only then add
`compatibility/agent-current-contracts.json`. Default mode compares qualified
observations to that reviewed record. Tests never update expected records.
Public contract evolution continues through Core's normal owning tools, including
future history/projection reviews; no identity-fork receipt is needed by Agent.

## Qualification prerequisites

1. Finish clean-slate source and private value-shape adjustments.
   The expected 15 private identities and methods come from current service source;
   any intentional change requires a separate inventory review.
2. Qualify owning public Accept/Freeze and all family selections through Core tools
   after source completion. Refresh active owned/lock JSON only through owning
   tools. The previous 19-public receipts/archives cannot seed current expectations.
3. Produce fresh role qualifications and all sixteen
   archives; prepare the explicit input index above and review the proposal.
4. After build inputs are ready, run focused current inventory/architecture
   checks, functional PublicSource/Owner/Catalog/Credential suites, the full affected
   suite and the required all-family gate. Then collect actual Linux source/package
    TRX evidence with the adapter-discovered selection for each run. The report
    rejects missing cases, incomplete runs and unexpected skips against current
    project ownership and source policy; no checked-in expanded identity hashes
    need refreshing.

Shared descriptor fixtures are linked through `tests/CurrentContractFixtures.props`;
`tests/RegressionTestHarness.props` imports it. Main tests compile their local copies.
OpenAI links only descriptor helpers and does not gain an Agent production reference.
No .NET/npm build or test is required to run the offline verifier fixtures.
