# Execution Targets, Paths, And Security

An execution target implements shell and file operations for an Agent workspace.
Select `younics.ai.agent.execution.target`, implement generated `IExecutionTargetService`
and bind it with `SunderServiceProvider`. See the [quickstart](extension-quickstart.md)
and [exact service declaration](../src/Sunder.Package.Agent/Rpc/Public/ExecutionTarget.cs).

Execution targets are authorities, not presentation adapters. They own path interpretation, process/container/remote lifecycle, output bounds, timeout enforcement, and final scope checks.

## Core Contract

Every target exposes:

- `AgentExecutionTargetDescriptor` with stable `TargetKind`, stable `TargetId`, display metadata, and shell/file support flags.
- `GetReadinessAsync` for the selected workspace and binding.
- `GetShellAsync` describing actual shell syntax and executable.
- `ResolveFileResourceAsync` for canonical permission classification.
- Shell execution and file read/write/delete operations.

Agent workspace bindings persist a contribution id. Resolution uses the first target whose `TargetId` or `TargetKind` matches it, case-insensitively. Keep both values stable; do not publish two active targets with colliding ids or kinds.

Return `NeedsConfiguration` for missing user configuration and `Failed` for an unusable configured backend. A descriptor's `SupportsShell` or `SupportsFiles` must match actual behavior.

## First-Party Implementation Facets

The local interfaces below organize first-party implementations; they are not
cross-package CLR dependencies. External extensions implement the selected generated
service methods, advertise their supported facets and return the declared
`agent.execution.facet-unavailable` error when a requested facet is unsupported.

| Interface | Use |
| --- | --- |
| `IAgentProcessExecutionTarget` | Execute a file name plus an ordered argument list without caller-authored shell quoting. |
| `IAgentStructuredFileSearchExecutionTarget` | Execute a bounded structured grep/glob request under target-owned filesystem authority. First-party Local and Docker implement this without launching a process. |
| `IAgentRangedFileExecutionTarget` | Declare that `ReadFileAsync` validates one-based `Offset`/`Limit` and returns line metadata/errors. |
| `IAgentExecutionScopeProvider` | Describe target-visible workspace roots, default working directory, and path syntax. Required by consumers that need a concrete execution workspace. |
| `IAgentExecutionPathMapper` | Map a target-visible path back to a host path inside an allowed root. |
| `IAgentExecutionPathEnvironment` | List and add target-visible executable search paths. Persist changes in binding-scoped target configuration. |
| `IAgentExecutionResourceResolver` | Project host resources into target-visible paths, preserving source, access mode, and metadata. |
| `IAgentScopedInstructionDiscoveryTarget` | Discover exact `AGENTS.md` files on bounded configured-root-to-target ancestor chains in the target's own path namespace. |
| `IAgentWorkspaceEditorContributor` | Supply target-specific workspace fields. Use separate Runtime authority and App presentation/proxy contributions. |
| `IAgentWorkspacePathMigrationContributor` | Migrate legacy target-owned paths into Agent-owned `AgentWorkspaceRecord.Paths`. |

Do not advertise a facet with partial or misleading behavior. Use the selected
contract's descriptor and method semantics rather than guessing support from a CLR type.

### Scoped Instruction Discovery

`IAgentScopedInstructionDiscoveryTarget` is an optional filesystem capability used by the first-party Files source. It does not recursively scan a workspace. For each requested file or directory probe, the target must:

1. Resolve in the execution target's filesystem namespace and retain operation-owned authority for every traversed ancestor.
2. Select the most-specific configured workspace root containing the target directory.
3. Inspect only exact, case-sensitive `AGENTS.md` entries on that root-to-target ancestor chain.
4. Return target-visible canonical paths and subtree applicability, never substituted host paths for Docker or remote targets.
5. Omit probes outside configured roots even when the enclosing operation has separate outside-scope approval.
6. Reject requests over 64 probes and chains over 64 directories. Never return a partial policy.

Local and Docker accept up to 32,000 characters per `AGENTS.md` file. Each scope
can contain at most 20 documents and 48,000 rendered characters, including paths
and labels. If any of these limits is exceeded, the target returns no documents
for that scope and sets `WasTruncated` on both the scope and the batch. Files
also checks the 20-document and 48,000-character limits across the combined
prompt after removing duplicate paths.

Files withholds results for a newly accessed path until it can verify the
instructions. An unrelated operation can proceed if its own instructions, the
workspace roots and previously claimed directories are complete. Older versions
of Files and the execution targets use a 12,000-character document limit.

Strict no-follow targets reject a linked root, ancestor, final probe, or `AGENTS.md` entry rather than deriving policy through it. First-party Local and Docker read each exact-case document through the pinned directory handle used for discovery. Target and scope fingerprints must change when persisted claims are no longer safe to reuse, such as a different structured namespace, configured root identity, or fingerprint scheme version. Discovery grants no file permission.

## Path Model

Three path domains can exist:

| Domain | Example | Owner |
| --- | --- | --- |
| Host path | `/Users/alex/project` or `C:\Users\alex\project` | Host/execution package |
| Workspace record path | Host path selected by the user | Base Agent workspace store |
| Execution path | `/workspace/project` in a container or remote target path | Execution target |

`AgentExecutionScopeDescriptor.WorkspacePaths` and `DefaultWorkingDirectory` are execution paths. `AgentExecutionPathMapping` explicitly carries execution and host paths plus `IsInsideAllowedRoot`, but is advisory only: it retains no handle and must not be turned into a host-side structured mutation. Never infer equivalence between path domains by string concatenation.

Sunder Package Maker uses local project folders and its own SDK/toolchain selection; it does not consume Agent workspace mappings or run builds through execution targets. Its Worker still uses the Host-managed .NET execution runtime, independently of project build SDKs. See the [local Package Maker workflow](package-maker.md) for creation, source edits, live reload, archives, and SDK settings.

`AgentExecutionResourceDescriptor` allows another package to request mapping for a host resource, including `ReadOnly` or `ReadWrite` access. Return one `AgentResolvedExecutionResource` per accepted descriptor with the same stable resource/source identity. Do not silently upgrade access.

## Canonicalization Requirements

For every file and working-directory operation:

1. Reject empty, malformed, unsupported, or target-incompatible paths.
2. Resolve relative paths against the configured default execution directory.
3. Normalize `.` and `..` segments using target path rules.
4. Reject any requested path that traverses or ends at a symbolic link, magic link, or reparse point, even inside a configured root. Directory listings mark links and searches skip them without following them.
5. Pin the configured root, existing absolute ancestors, and traversed child directories for the full operation.
6. Reject device/volume transitions and perform mutation relative to the pinned parent.
7. Reject outside-scope access unless the target supports it and Runtime supplied both compatibility context and an exact opaque resource identity for that invocation. First-party Docker never widens structured access beyond configured bind mounts.

`ResolveFileResourceAsync` is used for permission planning and should classify a resolvable path as `configured-scope`, `outside-configured-scope`, or `unknown`. Multi-path operations carry every canonical reference. A target may inspect an outside path for classification, but that does not authorize a later operation. First-party Docker instead rejects paths without configured host-bind mappings as `docker-structured-bind-required`.

Never trust `AgentPermissionRequest.Path` or a previous resolution as the final path. The execution target performs the last check.

`IAgentStructuredFileSearchExecutionTarget` accepts structured grep/glob fields and returns structured matches. It is the only supported file-search facet; execution targets cannot delegate Files searches to caller-shaped processes. First-party Local and Docker perform managed, handle-relative traversal and never pass a validated path to `rg`, `grep`, or `find`. They skip links during enumeration, reject explicit link paths and device transitions, skip binary files without returning partial matches, apply regex timeout/cancellation, and bound expression size/expansion, traversal, matches, and output.

Glob and grep include filters advance the pattern once per entry. For example, `**/src/**/config*.json` can match `src/config.json` and `project/src/settings/config-dev.json`. Each directory retains its own pattern positions while its children are searched. All alternatives and directories share the request's comparison and wildcard evaluation limits. Reserved internal entries count toward the raw traversal limit before filtering. On POSIX a backslash is a literal filename character.

## File Semantics

- Enforce text/binary and full-read size policy. First-party Local limits unrestricted full reads to 4 MiB and directory listings to 10,000 entries; these package-local product safety limits are not Agent RPC limits.
- A ranged target validates positive one-based offsets/limits, reports `StartLine`, `EndLine`, and `TotalLines`, and uses the shared stable read error codes.
- Preserve `WasTruncated` whenever content or directory entries are bounded.
- Writes specify complete text. First-party host targets update existing regular files in place through identity-validated handles, preserving the existing filesystem object and its access policy. If `ExpectedContentHash` is present, compare the lowercase SHA-256 of current UTF-8 text immediately before mutation and fail without writing on mismatch. This last-point conflict check is not a transaction excluding arbitrary external writers or writable mappings.
- Deletes with `ExpectedContentHash` apply the same compare-and-swap rule to regular files.
- New user files are created exclusively using ordinary current-user ownership and filesystem permission inheritance; internal challenge files continue to use their separate private creation policy. Readers may observe intermediate contents after an authorized create/edit begins. Process termination or I/O failure can leave empty/partial new files or partially edited existing files. No private temporary replacement or crash-rollback guarantee is implied.
- Cancellation is observed before committing file contents and deferred through the finite byte/length/flush sequence once modification begins. This cannot prevent process death or I/O failure. Report successful completion only after all contents, final length and required flushes succeed; report incomplete/uncertain mutation explicitly without claiming the file was unchanged. Parent-directory side effects and cleanup are separate from file-content completion.
- When `CapturePostMutationResource` is requested, return a JSON-ignored `PostMutationResource` bound to the actual updated/created object or deletion state. An error receipt does not prove the complete intended content was written. Do not implement rollback by resolving the pathname again after mutation.
- Escape control characters in display-only directory listings; structured search paths preserve newline-bearing names as data.
- Return expected failures as `AgentFileReadResult.Failure` or error `AgentFileMutationResult`, not backend exception dumps.

## Process And Shell Semantics

- `AgentProcessCommandRequest.Arguments` are already separated. Do not join them into a shell command unless the backend intrinsically requires it and applies correct target quoting.
- Resolve bare executables against the target's effective `PATH`; reject missing or disallowed executables explicitly.
- Apply bounded positive timeouts, stdout/stderr limits, process-tree cleanup, and non-interactive environment settings.
- Return a bounded combined output, exit code, timeout flag, resolved target working directory, and truncation flag.
- Treat command output as untrusted data that may contain secrets or prompt injection.
- Cancellation should stop owned work where possible without killing unrelated host processes.

With the optional `younics.ai.agent.execution.commands` contract selected, Shell and Agent persist the target's reservation before starting the command. The same ticket is used to read output or cancel; a lost Start reply never causes another launch. The target keeps the workspace writer until the process exits. Open **Shell → Commands** to select a run and read its output while it is running.

`foregroundWaitSeconds` limits how long a dispatcher-owned run waits for a command; `timeoutSeconds` limits the process itself. Committed Steer input can end the foreground wait early. Queue leaves that wait alone. Caller-owned execution stays joined and cancels its process on caller cancellation. **Session actions → Stop session work** also reaches detached commands between turns.

A detached receipt says `queued` when the target has accepted Start but has not confirmed launch, `running` after launch, or `unconfirmed` if the reply was lost and the ticket is still reserved. The v1 target page stays `reserved` until launch. Check **Commands** using the command ID instead of starting another copy. In chat and subsessions the original call shows the command, follows its status and retains up to 51,200 characters of output. These display updates leave the model's original result unchanged. Older status notices remain readable.

**Commands → Stop** cancels one waiting or running ticket with its original issuer. If the process has already exited, its own result wins. Legacy targets without a live ticket have no individual Stop control. The full input and output remain selectable after completion; Back returns to the list in a narrow pane.

When stopping a whole session, Agent checks the current state of its tickets. It sends cancellations for waiting commands before stopping running writers, since releasing a writer can start the next command. Recovery follows the same order when an issuer reconnects. A command can still exit during the request; the transcript shows the outcome reported by its issuer.

If the provider disconnects, **Commands** shows `unconfirmed` and resumes checking when the original provider returns. If that provider confirms it no longer has the ticket, the panel shows `final status unavailable` and stops checking. Neither state authorizes another launch.

Agent and Shell retain damaged command records for diagnosis. A damaged record cannot authorize a launch, receive a ticket or keep Agent polling on its own. **Commands** still lists valid records, and a session Stop continues with verified tickets before reporting the error. Shell counts unreadable command IDs against its pending limit and preserves their saved input files.

### Serving a static site while editing

On a selected Local or Docker target advertising `loopback-server` and a live command provider, use the Shell built-in with an explicit public directory:

```json
{"command":"sunder:serve 8765","workingDirectory":"spike","foregroundWaitSeconds":1,"timeoutSeconds":3600}
```

Open `http://127.0.0.1:8765/` on the host. Each site needs its own port (1024–65535). Shell approval covers serving the directory to local clients. The server handles GET and HEAD for static web assets up to 16 MiB each. Directory requests resolve to `index.html`; hidden paths, links, directory listings and writes are rejected.

The listener reads through the retained directory handle so workspace edits are visible on reload. Docker verifies the configured bind mount before handing off the directory and rejects nested mounts within the site. Serving releases the writer and Docker lease. Running an arbitrary command such as `python -m http.server` holds the writer until exit.

## Workspace Editing And Migration

An execution package commonly has three role-separated objects:

- Runtime target implementing execution.
- Runtime editor/configuration service reached through typed package operations.
- App `IAgentWorkspaceEditorContributor` that renders fields and calls the Runtime service.

`AgentWorkspaceEditorContext.ConfigurationId` is binding-scoped. Validate section/field ids and preserve unknown configuration owned by newer versions. Return expected save errors through `AgentEditorSaveResult.Failed`.

The Agent App contains each workspace-editor contributor independently. A Runtime invocation failure, package retirement, or unavailable owner replaces only that owner's affected section with a retryable host card; it does not abort aggregate discovery or remove healthy Local/Docker sections. Retry is bound to the original owner-activation reference and is discarded if the workspace, target, or adaptive editor intent changes. Unexpected contributor exceptions are not treated as recoverable section failures: the App reports them against the exact owning package and applies its normal package-disable policy.

A path migrator runs only when the Agent workspace has no current paths. `GetLegacyWorkspacePathsAsync` should be read-only and idempotent; `CompleteWorkspacePathMigrationAsync` removes or marks legacy data only after Agent persists the migrated paths. Cleanup may be retried.

## Security Boundaries

### Local Execution

Open **Local execution** on any connected client to change the default command
timeout (1–86,400 seconds). Paired clients read just the timeout. To see detected
shells or choose a custom executable, open settings on the Host computer.

The native settings view loads before it becomes interactive. Detected shells are read-only and separate from revisioned custom shells. Custom-shell saves carry the catalog revision, reconcile by shell id, and preserve newer field edits, drafts, and selection when a refresh or save response arrives late.

Local structured file operations use an operation-owned secure root. Linux uses `openat2` with no-link, no-magic-link, beneath, and no-cross-device resolution plus descriptor-relative mutation. macOS uses `openat` with `O_NOFOLLOW|O_DIRECTORY|O_CLOEXEC`, descriptor-relative mutation, `fstat`, and `st_dev` checks. Unsupported Unix ABIs and Linux kernels without the required `openat2` guarantees fail closed. Windows opens the local drive root with `CreateFileW`, then uses parent-handle-relative `NtCreateFile`, handle-relative enumeration, identity-validated content handles and exact-object deletion quarantine.

The revised Windows mutation path is an enabled development candidate, not a released
six-platform qualification. Ordinary-token Windows x64 checks cover the normal generated
Local/Docker roles and Files read/write/edit/patch/delete consumers, including real
Docker Desktop bind challenges with an explicitly provisioned image. The shared
content-write implementation creates user files with normal inherited policy and edits
existing files without replacing their identity or copying security policy. Native tests
also cover exact-object receipts, incomplete writes, mapped readers and edits without
original delete/policy-change rights or parent write access. The superseded separate-file
publication helpers have been retired. Native Unix/ARM64 and final archive acceptance
remain separate required gates; skipped filesystem capabilities are not qualification.
Manual **Validate** or **Qualify** selects package IDs through the ordinary
inventory. Both Windows ABIs are part of the six-platform behavior matrix, not a
feature-specific opt-in. The test-owned required-case inventory rejects missing
or skipped native execution; it does not establish final-archive acceptance.
This is an implementation checkpoint, not a supported read-only Windows profile.
Completion requires the same successful Files read/write/edit/patch/delete contract
on every supported OS, without OS-specific public methods, flags or reduced tests.
Native qualification and remaining integration/release checks are still required.
In-place editing keeps
unrelated streams, ACLs and extended attributes attached to the same file; ordinary
OS write effects such as size, timestamps, archive state or cleared privilege bits
are not restored by changing policy after the write.

Configured roots and approved outside resources containing any link/reparse point, hard-linked regular file, or device/volume transition are unsupported, including links that remain inside a configured root. Permission planning emits a durable `local-host-resource-claim-v1` identity record for the exact logical path, configured root, complete opened identity chain, target expectation, invocation scope, generations, and owners. An outside path may lack its final component only. Inside configured roots the claim can describe a missing suffix. A configured mutation may retain a directory lease for verifying parents created by sibling operations of this invocation. The lease cannot widen the workspace boundary. Outside planning issues distinct random `local-resource-authority-v4` capabilities for the bounded number of authority uses required by the tool. Each owns one retained no-follow chain, is process-local and single-use, and binds the exact claim and tool activation.

Only initial permission planning may request new grants. Local rolls back grants if it observes cancellation before returning them. For a call that may issue grants, Agent and Files check cancellation before calling and allow up to two seconds after cancellation for a reply to arrive, subject to RPC deadlines and provider retirement. Each registers the received handles before checking cancellation again. An abandoned plan releases its handles through the original target; a successful handoff passes cleanup to the recipient. A failed release never triggers a retry of the file operation. Local also limits both types of grant to 30 minutes and releases them on activation disposal.

Execution never treats serialized identities as handles. Outside preflight validates capabilities without redeeming them; access then transfers the retained authority from one capability into the operation, so a retargeted alias cannot redirect a read or search. Mutations additionally audit a fresh no-follow chain immediately before dispatch, then mutate only through the retained authority, so changed aliases, parents, or final targets require reapproval and are never touched. Configured operations acquire a fresh chain and can resume after restart only when every opened path identity, the target expectation, workspace/binding generations, and exact package owners still match. Post-access scoped-instruction discovery omits outside roots and does not redeem file authority; completion releases unused capabilities. Outside operations after restart require explicit reapproval because their capabilities are deliberately not persisted. Recursive deletion opens identity chains for every configured root in the same operation and rejects a target whose physical identity equals or precedes any root, including case-folded aliases. Legacy v1-v3 references fail closed. The boolean outside-scope flag alone is never authority.

Patch rollback uses the same rule. A successful write transfers fresh metadata and retained authority over the actual updated/created file into a post-state claim; it does not reopen the name to select rollback authority. A successful delete retains the exact parent chain and a missing-target expectation. Compensation validates that post-state claim and expected content immediately before restoring the pre-state. Outside Local receipts issue one invocation-bound capability for that rollback; configured Local and Docker reacquire fresh authority and compare it to the receipt. Local receipts also retain invocation-bound borrowing of operation-created parents when needed, independently of the original planning authority. If the name or identity changes, compensation fails closed rather than modifying the replacement. Missing receipts cannot be substituted with a fresh pathname resolution or matching text. An incomplete write is reported as unresolved, even when earlier completed operations were successfully compensated; multi-file patches are not transactions.

These guarantees apply to structured Files read/list/write/delete/search and Local scoped-instruction discovery. The first-party Local target still runs general shell/process commands with the current host user's authority. A launched process can traverse links, mounts, and any resource available to that user; it is not an operating-system sandbox. Working-directory and executable path resolution for shell/process execution remain outside the structured guarantee.

### Docker Execution

Docker settings show the image catalog, active pulls and command timeout.
The native view on the Host computer also loads the Docker CLI path. Paired
clients receive status messages in place of raw Docker output. Check the
logs on the Host for diagnostics.

Image add/delete are serialized single-document commits with a monotonically increasing catalog revision; listing is read-only and malformed, old, or future catalog documents are preserved and surfaced. New image references require an explicit tag, including `latest`, or a full sha256 digest; tagless references are accepted only for existing schema-3 entries explicitly marked `NeedsAttention`. Before launch, Docker resolves the selected reference to a complete local sha256 image ID and runs with `--pull never`.

**Pull Selected** adds a configured image to the Docker Worker’s queue. Closing
the settings view or disconnecting leaves the pull running. Reopen settings on
any authorized client to see its status or select **Cancel Pull**. The Worker
accepts up to 32 outstanding pulls per catalog and runs one at a time. Repeated
requests for the same active image share one job. Cancel a pull and wait for
it to finish before deleting its reference. Stopping the Worker cancels active
work and discards the queue. The catalog retains completed image results.

The package-private `start-pull` operation returns a catalog snapshot after
admission. `cancel-pull` targets the observed job ID, so a late cancellation
cannot stop a subsequent pull. `watch-images` sends the current change token
and coalesces updates. On a change or reconnection the view reads a fresh
snapshot and keeps unsaved settings edits. A lost reply never triggers an
automatic retry of a mutation. Choose the Docker executable on the Host computer.
Saving a timeout from a paired client leaves that selection unchanged.

The first-party Docker target drops all Linux capabilities, enables `no-new-privileges`, disables networking by default, bounds memory/CPU/PIDs, and uses an init process. It is still not a complete sandbox:

- Configured workspace paths are writable bind mounts.
- Container images execute trusted code.
- Docker daemon access is security-sensitive and commonly host-equivalent.
- Kernel/container runtime vulnerabilities remain outside Agent's permission model.

Docker structured read/list/write/delete/search, permission resolution, and scoped `AGENTS.md` discovery perform the filesystem operation directly against configured host bind roots through the same operation-owned secure-handle engine as Local. Container paths are mapped lexically to the most-specific configured bind, while every host root and traversed component is then opened no-follow with device/volume checks. Results retain POSIX container-visible paths. Before every structured operation, Docker acquires the lifecycle lock and verifies the selected running container and bind relationship; the actual requested file operation does not run through a container shell helper. Permission resolution emits a stable `docker-host-resource-claim-v1` record whose namespace binds the pinned endpoint, daemon/container signature, selected binding, image, and complete ordered mount identity chains. It retains no mount or target handles and issues no transient capability.

Docker structured operations have no container-private or outside-bind mode. A path without a configured host-bind mapping fails closed as `docker-structured-bind-required`, even when compatibility context contains `AllowOutsideConfiguredScope` or approved references. Each execution reacquires and re-challenges fresh mount roots, recomputes the structured namespace, captures the exact target or bounded absent suffix, and validates the current claim before access. POSIX component text is preserved exactly; Windows host mapping rejects separator, ADS, rooted, trailing-dot/space, and device-name aliases and proves the combined host path remains below the selected bind. Configured bind roots and logical ancestors of nested binds cannot be deleted, while fresh same-generation physical chains also protect roots reached through host aliases, case-folding, or reparenting that preserves the final inode. Unchanged configured claims can survive process restart; changed endpoint, daemon, container signature, image, mount chain, root, target, binding generation, or owner requires a new claim. Legacy `docker-resource-v3` references are not authority. `MapToHostPath` is advisory, remains limited to configured mounts, and performs the same no-follow host probe.

General Docker shell/process execution still uses normal container filesystem semantics. It is outside the structured no-follow guarantee and may traverse links available inside writable bind mounts. Remote Docker contexts and TCP/SSH endpoints are rejected. The first accepted local endpoint is pinned for the target lifetime, and every subsequent daemon, image, container, exec, and cleanup invocation receives an explicit `--host` argument, so later ambient context or environment changes cannot redirect work. Container reuse signatures include the pinned endpoint, daemon id, immutable image id, security policy, host access policy, and exact mount-root identities. Unix containers run as the host effective UID/GID; Windows Docker Desktop uses an internal unprivileged Linux principal, not a Windows SID-to-UID conversion. After every create, start, or reuse, each mount must pass a random bidirectional challenge: the container reads a host-created secret, creates and reads a nested response, the host verifies it through retained handles, and the container must remove the exact challenge files. Failure removes a newly created container and stops the operation. Docker structured and shell/process work share the same lifecycle lock.

Structured host content writes prepare encoded bytes before modifying an existing file,
then write explicit offsets, set final length and flush through its identity-validated
handle. New files use exclusive no-follow creation; their file and parent namespace are
flushed before success. Existing edits do not require quarantine capacity, delete access,
security-policy changes or parent-directory write access. Failure after a destructive
operation begins returns `strict-mutation-recovery-required` with an incomplete-content
message; it does not imply hidden recovery bytes or an automatic restoration. Regular-file
hard links remain unsupported. In-process coordination serializes cooperating mutations,
not arbitrary external writers. Windows sharing reservations add ordinary writer/rename
exclusion while held, but do not supply a whole-file transaction or isolate existing mappings.

Deletion retains the existing quarantine and ownership mechanisms. Unix quarantine
entries are intentionally retained after successful deletion because pathname unlink
cannot prove inode identity at the final syscall. Reserved challenge, temporary and
quarantine names remain inaccessible and hidden from results while consuming raw traversal
budgets. Quarantine capacity remains bounded at 1,024 retained entries per directory and
an 8,192-entry accounting scan. Nonrecursive directory deletion fails before mutation;
recursive deletion retains traversal bounds and configured-root/ancestor protection.
Recovery never moves an unrelated replacement aside to restore an original: the new
arrival remains at its name, the operation's quarantined original is retained, and the
result reports recovery-required. Windows availability has the qualification scope above.

### Custom Or Remote Execution

Document the effective principal, filesystem boundary, network policy, persistence, resource limits, tenancy, and cleanup behavior. Readiness text and settings must not call a target sandboxed unless the implementation establishes and tests that boundary.

## Conformance Tests

At minimum, run the same contract scenarios against every target:

- Relative/absolute paths, sibling-prefix confusion, `..`, root/child links, reparse points, device transitions, case behavior, and root deletion attempts.
- Read ranges, binary/large files, directory bounds, expected-content-hash success/conflict, and cancellation races.
- Shell/process argument boundaries, working-directory containment, timeout, output bounds, process-tree cleanup, and missing executable.
- Readiness for missing settings/backend/root and transition to ready.
- Mapping round trips and access-mode preservation for optional resource mapping.
- Exact `AGENTS.md` casing, longest-root selection, root-to-target-only discovery, fail-closed depth/content bounds, linked roots/targets/documents, newline paths, and target-namespace paths when scoped discovery is implemented.
- Deterministic parent/target substitution before writable acquisition, exclusive creation, content commit, receipt capture, quarantine and recovery, with attacker-selected objects never adopted, overwritten, moved or unlinked.
- Runtime/App reference boundaries and package unload cleanup.

See the first-party conformance and hardening fixtures under `tests/Sunder.Package.Agent.Execution.Local.Tests`. Next: [Static and dynamic tools](tools-and-permissions.md).
