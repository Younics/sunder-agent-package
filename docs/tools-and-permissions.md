# Static And Dynamic Tools

Agent tools are Worker services implementing the selected `IToolSourceService` API.
Fixed and dynamic catalogs share this contract. Package-local helper interfaces may
organize business code but are not dependencies that external packages reference.

## Static Tools

Select `younics.ai.agent.tool.source` and bind the implementation with
`SunderServiceProvider`, as in the [quickstart](extension-quickstart.md). For a fixed
tool, return a stable single-entry list. Sunder generates registration and dispatch.

An implementation provides:

- One stable `AgentToolDescriptor`.
- Cheap, cancellation-aware readiness through `GetReadinessAsync`.
- Validated execution through `ExecuteAsync`.
- `PermissionAsync` for a specific approval request, or null when none is required.
- `PresentationAsync` for deterministic transcript presentation, or null for default rendering.

A fixed, read-only static tool is the smallest implementation of this contract.

## Dynamic Tool Sources

For a changing catalog, derive `ListToolsAsync` from `AgentToolSourceContext`.
`DescribeAsync` supplies stable source metadata. The
[service declaration](../src/Sunder.Package.Agent/Rpc/Public/ToolSource.cs) owns the
complete list, readiness, preflight, execution, permission and presentation signatures.

`AgentToolSourceContext` supplies the current session, profile, workspace, and selected execution binding. `AgentToolExecutionContext` additionally supplies durable correlation, the compatibility outside-scope flag, and opaque process-local resource leases approved for that exact invocation. The flag alone never authorizes outside-scope file access.

Agent derives model tool declarations from the public descriptors and JSON Schema.
Framework-native tool objects stay process-local; the generated service boundary
transfers business values, not AI framework instances.

Agent re-lists and re-resolves a tool before preparing an invocation. New calls require a ready tool assigned to the profile. Prepared calls retain their exact package owners and advertised descriptor.

For a global profile, editing assignments or changing the model leaves an already pending action intact. For a [workspace agent or subagent](workspace-agents.md), execution also requires the file revision that requested the action. If the file changes or disappears, the pending action expires.

Execution checks the original arguments, descriptor, workspace and binding, target configuration and resource claims, and honors current deny policies. A missing continuation model does not prevent the approved action from executing: Agent records its result first, then selects the current model for continuation.

Permission descriptions must be deterministic before authorized preflight. Do not depend on a cached preflight plan to decide whether to return a permission request; preflight may resolve resources only after authorization. A tool result acknowledging UI input is presented as **Input dispatched**. It does not establish that the application effect was applied; verify that separately.

Use `PreflightAsync` for bounded checks after permission resolution and before the
durable execution ledger is marked started, including approved resume. Return null
to dispatch normally; a non-null result must be a safe error recorded without execution.

## Descriptor Contract

| Property | Requirement |
| --- | --- |
| `ToolId` | Stable, non-empty, globally collision-resistant, and case-insensitively unique. Do not change it for display-name edits. |
| `DisplayName` / `Description` | User/model-facing text. Keep descriptions factual and bounded. |
| `IsReadOnly` | Security-sensitive. Set `false` if any successful path can mutate local, remote, account, process, or durable state. |
| `RequiresNetwork` | Declare network dependence. It is descriptive and does not itself authorize traffic. |
| `ArgumentsJsonSchema` | JSON object schema. Set `additionalProperties: false` unless unknown fields are intentionally supported. |
| `SourceKind`, `SourceId`, `SourceDisplayName` | Stable source identity. Agent fills missing fields from the source but explicit values are clearer. |
| `Aliases` | Compatibility lookup names only. Canonical results must use `ToolId`. Avoid ambiguous aliases. |
| `SelectionScope` | `Tool` for individual selection or `Group` for all tools selected through `SelectionGroupId`. |
| `ActivationRequirement` | Optional required profile capability kind/source/id. Use it when tool availability depends on another selected capability. |
| `RuntimeInstructions` | Trusted package-authored instructions added to the system prompt. Never place discovered server text, user content, tool output, or workspace data here. |
| `Priority` | Higher-priority tools are advertised first when several tools fit. It does not bypass profile selection or permissions. |
| `ConcurrencyMode` | Default `Sequential`. Use `ParallelSafe` only for independent, side-effect-free or concurrency-safe calls. |

Profiles explicitly select tools, tool groups, skills, and subagents. A tool being installed does not guarantee it is advertised to every profile. A profile with no matching assignments receives no unconditionally selectable tools.

## Arguments And Results

Use `AgentToolArgumentObject.TryParse` or equivalent strict parsing. It enforces shared JSON depth, property-count, and case-collision policy. Runtime's `ISunderRpcClient.ResourceProfile` is authoritative for RPC payload size. Validate required fields, ranges, enum values, paths, URLs, and cross-field constraints before any side effect.

Expected failures should return an `AgentToolResult` with:

- The canonical `ToolId`.
- A short `Summary` safe for transcript and model consumption.
- Bounded `Content` and optional structured JSON.
- `IsError = true` and a stable package-scoped `ErrorCode`.
- `WasTruncated = true` when output was bounded.
- `BackendId` when it helps identify the selected executor/server without exposing secrets.
- `RequiresPromptContextRefresh = true` when the next provider cycle must rebuild supplementary context before continuing.

Do not return secrets, raw authorization responses, unrestricted local paths, or unbounded command/network output. Unexpected source/tool exceptions are converted by Agent to `tool-execution-exception`; caller cancellation is preserved.

## Permission Pipeline

Permissions authorize a described Agent action; they are not a sandbox.

1. Agent confirms the tool was advertised, assigned, and ready for the current run.
2. `PermissionAsync` may build an `AgentPermissionRequest`.
3. Agent resolves `ActionId` and `BoundaryId` against selected permission-surface services.
4. A configured override, session-tree approval, or Unrestricted Mode may change an `Ask` decision.
5. `Deny` records a denied outcome. `Ask` durably suspends the run. `Allow` supplies the approved context to preflight and execution.
6. Approval resumes only the correlated session/run revision/tool call. Stale requests do not execute under a newer run.

**Unrestricted Mode** in Agent settings defaults to on. It allows recognized `Ask`
requests in a chat or subagent, including the generic mutation boundary. An
explicit `Deny`, unrecognized boundary, missing action ID or failed identity
check cannot gain approval this way. Older explicit per-chat choices remain
effective until the mode is changed in settings. Changing the mode preserves
permission rules and individual approvals. Turn it off to edit or reset rules.

If a read-only tool returns no permission request, it runs after advertisement checks. If a mutating tool returns no request, Agent uses the generic `agent.tool.mutate:provider-requested-mutation` boundary, whose default is `Ask`. If durable correlation or source/workspace identity is insufficient, that mutating tool is denied instead of approved ephemerally.

### Define A Surface

For an issue-creation tool, a surface could declare action `acme.issue.create`,
boundary `selected-project`, a factual description and default decision `Ask`.
Expose the actions in the descriptor returned by `IPermissionSurfaceService.DescribeAsync`,
selected from `younics.ai.agent.permission.surface` and bound with `SunderServiceProvider`.
Action and boundary IDs are persisted preference keys; changing them changes policy identity.

Build the corresponding request from parsed, canonicalized arguments. Include the
exact action/boundary, current tool/workspace/binding correlation, a bounded display
summary, canonical resource identity and `IsMutation=true`. Use the imported model's
properties; do not infer authority from a display name or a previous prompt.

Unknown action/boundary pairs default to `Ask`; an empty action id is denied. Never choose an `Allow` default for an unclassified or outside-scope resource.

## Path And Command Permissions

Local returns `file-path-unresolvable` without a claim, reference or capability
if it cannot establish a safe identity. Files rejects the whole operation before
dispatch, including a patch with even one such path. Agent reports the error to
the model so it can correct the path. Independent parallel-safe reads can finish.
A missing leaf with a securely resolved parent still follows normal permission
and creation rules.

File sources should ask the selected execution target to resolve a canonical resource and use one of the shared boundary ids:

- `configured-scope`
- `outside-configured-scope`
- `selected-execution-target`
- `unknown`

Classify first with scope widening allowed only for inspection. Populate `ResourceClaims` for every path in a multi-file operation and keep `ResourceReferences` only as stable compatibility correlation data. A claim records the logical path, configured root, no-follow root-chain and target expectations, workspace/binding generations, call/action/resource index, and exact tool/target package owners. Claims are data, not authority: Runtime fingerprints and persists them, then propagates them through preflight and execution. `AllowOutsideConfiguredScope` is set only for an allowed `outside-configured-scope` request.

Local can return two kinds of temporary access in the permission reply:

- Outside the workspace, each `local-resource-authority-v4` capability retains one no-follow chain. It binds the activation, run, revision, call, action, resource and owners. Preflight validates it; access redeems it once. Mutations compare a fresh chain before dispatch and use the retained one.
- For a configured mutation, a directory lease lets sibling operations verify parents created by this invocation. It grants no outside access. Configured Local operations still open and verify a fresh chain, as do Docker host-bind operations. Docker issues no temporary capability.

Files releases any grants it cannot hand to Agent. Agent retains the original handles during approval, passes them to preflight and execution, and releases unused ones on completion, denial, Stop, supersession, deletion or shutdown. Revalidation cannot request replacement grants. Files separately releases handles from patch compensation receipts. Release always addresses the original issuer. If the reply is lost or release cannot be confirmed, Local expires remaining grants after 30 minutes or on activation disposal.

Only claims and stable references survive restart. An unchanged configured claim can resume with the exact persisted owners and matching path identities. Outside Local access requires a new approval (`permission-reapproval-required`). Legacy `local-resource-v3` and `docker-resource-v3` pending references never auto-execute.

`apply_patch` accepts at most 64 operations and 64 distinct paths. Permission planning checks those bounds before resource resolution, requests at most two outside capabilities per path, and never transfers more than 128 capabilities into one invocation. A later resolution failure, cancellation, capability overflow or failed durable permission suspension triggers cleanup of every received grant. After a successful patch mutation, Local and Docker can return a post-mutation resource receipt. Compensation replaces the pre-state claim with that exact created/deleted-state claim; outside Local compensation additionally receives one capability backed by the published target handle or retained missing-target parent. Cancellation is rethrown only after every observed mutation is restored and the interrupted operation is proven unchanged or restored. A rollback conflict, unavailable probe, or other uncertain state returns `patch-partial-application` with the exact completed, failed, and uncertain rollback paths.

Local configured-scope patch siblings may reuse parent directories created by the
same exact approved invocation. Retained executor handles must prove both the
original identity-chain prefix and every appended ancestor; matching names alone
never establish ownership. Optional capabilities expire and release independently
of in-flight borrows. An operation owns at most 512 new parent directories.
Release only attempts nonrecursive, identity-checked retirement of empty owned
directories. Populated directories and the existing secure quarantine/recovery
entries are retained. Restoring patch files therefore does not prove physical
directory cleanup or a pristine filesystem; compensation reports these separately.

Shell permission includes a bounded command summary and the selected binding. Structured process invocation is safer than caller-authored shell quoting but still requires execution permission. Shell commands are not parsed into trustworthy file paths and are outside Local and Docker no-follow structured-files guarantees, so scoped `AGENTS.md` mutation enforcement applies only to structured Files tools. Shell completion refreshes workspace roots and known claims; it does not claim arbitrary command paths.

First-party package composition constructs `FilesToolSource` with `IPackageContext` and resolves targets through the Agent RPC catalog. Local/Docker use also requires `IAgentScopedInstructionDiscoveryTarget` and `IAgentExecutionScopeProvider`. Files `grep`/`glob` require `IAgentStructuredFileSearchExecutionTarget` and never fall back to process or broad shell authorization.

## First-Party File Tools

- `read` uses 1-based file-line or directory-entry offsets, up to 2,000 per page.
  Model-visible output is bounded to 50 KiB, with explicit long-line shortening
  and continuation guidance. Display pages are not complete mutation snapshots.
  Image/PDF reads are not supported by these text tools.
  Directory listings mark symbolic links and reparse points without opening
  their destinations. Explicit reads through a link remain disallowed.
  Directories over the 10,000-entry enumeration bound fail with narrowing guidance
  instead of claiming a complete total or a continuation beyond the captured set.
- `grep` supports literal text and invariant case-insensitive matching as explicit
  options. Regex uses bounded .NET non-backtracking syntax, not ripgrep syntax;
  lookarounds/backreferences are unsupported. `glob` supports explicit hidden-file
  inclusion; wildcard matches otherwise exclude hidden segments.
- Search defaults to 100 results, accepts at most 1,000, and has a 30-second
  deadline. Search visits at most 250,000 raw entries with a 16 MiB name budget.
  Incomplete results report their limiting bound and narrowing guidance.
  Secure traversal and exact execution-target selection still apply.
- `edit` requires a unique exact/LF-aware match, including overlapping matches.
  Repeated replacements require explicit `replaceAll`. Planning preserves original
  source offsets, UTF-8 BOMs and unchanged mixed line endings. There is no fuzzy
  edit or automatic formatter.
- `apply_patch` supports contextual updates, insertions/deletions, EOF anchors and
  no-final-newline markers. All operations preflight before mutation, and each path
  appears at most once. Strict parsing rejects malformed or trailing patch content.
- Existing-file writes/edits/patches require complete bounded text snapshots and
  compare-and-swap checks. Invalid UTF-8, binary or incomplete snapshots are not
  writable through these tools. A new-path write is create-only. Concurrent changes
  fail without a blind retry; partial patch outcomes retain existing compensation
  and ambiguity reporting.

**Patch moves:** immediately follow `*** Update File: <source>` with
`*** Move to: <destination>`, with optional edit hunks. As in OpenCode, this is a
text-content move: create the destination, then remove the source. It is **not an
atomic native rename**, and filesystem identity/metadata are not guaranteed to
survive. UTF-8 BOMs and unchanged line endings are preserved.

Both paths participate in permission, scope/instruction and 64-path limit checks.
Unlike OpenCode's overwrite behavior, a destination must not exist; publication
is create-only, and source deletion checks its complete preflight content hash.
Source/destination overlap, case-only moves and compound AGENTS.md changes are
rejected. A failed move uses guarded best-effort compensation, not a transaction:
if source restoration or destination ownership cannot be confirmed, recovery
files are retained and the partial/uncertain outcome is reported. Never blindly
retry it. Rejected create/CAS operations are not treated as applied merely because
another writer's content happens to match the planned result.

## Discovery And Presentation

- Return `null` readiness when a source does not own the requested id; return `Failed` for an owned but unavailable tool.
- Cache external discovery only with explicit invalidation and bounded lifetime. A stale cache is never authority to execute.
- Dynamic sources that alter selectable groups should also implement `IAgentProfileSelectableCapabilityProvider` and `IAgentProfileSelectableCapabilityChangeNotifier`.
- `IAgentToolPresentationResolver` must be pure and tolerate malformed historical arguments/results. Presentation failure must not be needed to understand execution security.

Agent and Subsession transcripts default to **Compact activity**. A visible message
or a complete adjacent tool group counts as one paging entry, even for thousands of
calls. Groups include all tools and their failure summaries; visible
messages and execution-scope boundaries separate them. Call/result pairs count once,
and a delayed result updates its original invocation instead of moving the group.
Collapsed groups load metadata only. Expansion reads invocation headers in bounded
chunks through a finite snapshot; expanding one call separately loads its payload.
Collapsing cancels member reads and releases header/detail view models. Permission
controls and child-session links keep their existing behaviour. **Detailed activity**
pages individual logical messages/invocations without reading tool payloads.
Mode changes preserve the reading anchor;
neither mode changes stored history, execution identities, permissions or model context.

Tool and group headers have three visual states: **Running** (yellow),
**Completed** (green), and **Failed** (red). Prepared/started ledger entries are
running; failed and ambiguous outcomes are failed. Detailed execution/recovery
evidence and ambiguity warnings remain available in lazy details. Group state is
running while any member runs, otherwise failed if any member failed, otherwise
completed. A receipt's presentation metadata cannot override another execution.
Compact group headers show only a checkmark for completion, a 12-pixel animation
while running, and a failure count such as `1!` or `2!`. They omit visible state
labels and loading-call text; accessible descriptions still name the state and
loading progress, and actual member-loading errors remain visible.

Allow Once, Allow In Session and Deny dismiss the matching permission card on the
first click, before awaiting Runtime. All three share one request-level reservation;
delayed snapshots cannot reintroduce that card while its decision is pending.
Failed submissions reconcile authoritative permission state before a still-pending
request is offered again. Late completion cannot change a newly selected session.

Raw conversation receipts remain authoritative for provider context and recovery.
Runtime maintains lightweight timeline entries, invocation links, group boundaries
and counts in the same write transaction. Session-local `TurnSequence` determines
chronology, not timestamps or GUID ordering. Header/detail revisions are explicit;
presentation-membership epochs are separate from provider-context invalidation.
Normal live events update only the affected invocation/group; authoritative
snapshots may revalidate expanded headers. Details read direct persisted call/result
links in one bounded snapshot, including results outside the visible page.

Compact pages retain the views' initial budgets (45 Agent / 60 Subsessions), then
30 entries per page and a 60-entry outer window. Expanded members never spend that
outer budget, and trimming removes a whole group rather than part of its calls.

Older/newer transcript paging preserves the current visible row and its viewport
position, including input received while a page is in flight. Loading indicators
overlay the retained content rather than replacing it. Reaching the edge of a
historical window loads another page without navigating through it automatically;
**Jump to latest** remains an explicit action. Window trimming does not advance a
page cursor past fetched rows that were not retained.

Send reserves one correlated submission before awaiting uploads or Runtime admission;
it does not read old history to identify acceptance. Its authoritative receipt
reconciles that exact submission without clearing a subsequently edited draft.
Send follows latest immediately; later manual scrolling or session navigation takes
precedence, and a delayed receipt does not force the viewport back to the bottom.

The current local store is fresh baseline 3 (`agent-transcript-3-baseline`). Older
stores are rejected without mutation; there is no migration or compatibility reader.

## Security Checklist

- Tool identity remains stable and unique.
- Mutating behavior is never labeled read-only.
- Input and output are bounded.
- URLs reject unsupported schemes and apply SSRF/DNS policies where relevant.
- Structured paths are acquired through target-owned no-follow authority rather than validated and reopened by path.
- Permission requests persist stable resource claims, never transient capability tokens or retained handles.
- Multi-path requests bind every claim to an exact resource index, call, action, workspace/binding generation, and package owners.
- Outside Local access requires an invocation-bound, single-use `local-resource-authority-v4` capability. A configured directory lease cannot authorize outside access.
- Duplicate dispatch returns the authoritative tool-ledger result rather than reacquiring authority or replaying a side effect.
- Cancellation is honored, but code does not claim cancellation rolled back a completed side effect.
- Parallel-safe tools have no hidden shared mutation.
- Preflight performs no represented tool side effect, returns only error skip results, and is tested before durable start in normal and approved-resume flows.
- Logs and results contain no secrets.

Next: [Execution targets, paths, and security](execution-targets.md) and [Testing extensions](testing-extensions.md).
