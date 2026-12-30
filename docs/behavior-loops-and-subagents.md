# Behavior Loops, Child Runs, And Subagents

A behavior loop controls one Agent run's provider/tool cycle. It is the most privileged orchestration extension: incorrect checkpoint, cancellation, tool, or trust handling can corrupt user-visible run semantics. Prefer providers, tools, or prompt contributors unless the orchestration itself must change.

## Behavior Loop Contract

Select `younics.ai.agent.behavior.loop`, implement generated `IBehaviorLoopService` and
bind it with `SunderServiceProvider`, as in the [quickstart](extension-quickstart.md).
[`BehaviorLoopService`](../src/Sunder.Package.Agent/Rpc/Public/BehaviorLoop.cs)
owns the exact signature: `DescribeAsync` plus `RunAsync` with context, invocation ID,
a typed run-control reference and cancellation. No handwritten handler factory is needed.

`LoopId` plus optional `SourceId` is persisted on profiles. Keep both stable. `SettingsSchemaJson` is a loop-owned schema payload; validate profile settings defensively and preserve unknown values when evolving it.

When no selected loop is available, Agent falls back to the registered `default` loop and finally to its built-in default object. Never publish a custom loop with `LoopId = "default"`.

## Runtime Boundary

The supplied `ServiceReference<IRunControlService>` grants the exact run-control
binding for the invocation. Its bounded operations provide:

- Confirm active run ownership.
- Read persisted transcript snapshots.
- Build trusted instructions plus separately labeled supplementary context.
- List currently ready and profile-assigned tools.
- Use the selected provider through the run-control chat operations.
- Save durable checkpoints.
- Write/complete an assistant turn.
- invoke tools through the permission and persistence pipeline.
- Publish lifecycle events.
- Emit structured package events.

Do not reference Agent implementation classes or transfer process-local AI client
objects. A wrapper loop delegates default-loop execution through the supplied
run-control API, preserving its authenticated caller/run grants.

## Required Invariants

- Honor the supplied cancellation token at every async boundary.
- Check current run ownership before and after slow external work; stale revisions must not write.
- Persist assistant content only through runtime methods.
- Invoke every tool through `InvokeToolAsync`/`InvokeToolsAsync`; never call source/tool instances directly.
- Keep tool call ids stable and pair every persisted call with its result.
- Do not put supplementary context into provider system instructions.
- Return the checkpoint that represents the final state for this revision.
- Match `AgentBehaviorLoopCompletionKind` to the checkpoint/run state.
- Publish applicable lifecycle events exactly where the loop establishes the corresponding durable state.
- Keep individual operations cancellable, bound request/output size and concurrent work, and recover from repeated failures without replaying uncertain mutations. Total task length is not a failure condition.
- Treat provider/tool output as untrusted data.

Unhandled loop exceptions are converted by the outer run coordinator into a failed checkpoint and assistant-visible failure. This prevents process failure, but it cannot repair side effects or malformed transcript writes.

## Default Loop

The base loop performs:

1. Prompt projection and anchor-validated session-context checkpoints.
2. Trusted system prompt composition.
3. Lower-trust context serialization into a user-role message.
4. Ready/assigned native tool discovery.
5. Provider streaming with durable assistant-turn projection.
6. Permission-aware tool execution, with parallel calls only when provider support and `ParallelSafe` descriptors allow it.
7. Prompt refresh after tools.
8. Completion, approval suspension, stop, interruption, failure, and corrective recovery.

The default loop has no cumulative provider-cycle, tool-call, or wall-clock cutoff. It runs until completion, user stop, approval suspension, or a genuine failure. This also applies to child agents that delegate to the default loop. The existing budget-named public contracts and stored counters remain compatible usage accounting; they do not grant or limit execution. Approval waiting does not exhaust a task allowance.

Individual provider retries, operation deadlines, payload bounds, concurrency limits, permission checks, and durable execution identities remain enforced. A custom loop must preserve those boundaries and transcript/tool pairing rather than assuming the provider SDK does so.

### Continuation And Recovery

Provider output-token exhaustion is distinct from a final answer. Partial text is saved, and the model is asked to continue in smaller pieces without repeating completed work. No tool calls from a cut-off response are dispatched. Two consecutive continuation attempts are allowed for the same truncated response; if it still cannot finish, the run becomes Interrupted with the partial work retained. Normal provider/tool progression resets this recovery state; it is not a total-run allowance.

Transient provider failures use one recovery allowance per logical model step: at most ten retries (eleven attempts including the original), with at most three transport-timeout retries. Base delays are 2, 4, 8, then 10 seconds, each randomized by ±20%. A provider-requested minimum delay takes precedence, capped at fifteen minutes. Successful progression starts a fresh step; receiving partial tokens does not reset the allowance.

Before output, recovery retries the affected provider request. After partial text/reasoning, it retains the visible text and requests continuation from the saved transcript instead of replaying the old request. No local tool calls from an incomplete response are dispatched. Completed calls retain their ledger identities; ambiguous/possibly-dispatched operations remain outside automatic retry. Caller cancellation, unsafe RPC dispatch, stream-queue overflow, authentication, exhausted quota and invalid requests are not treated as transient overloads. Context overflow and output limits retain their separate recovery rules.

Agent and Subsessions keep one status row at the latest transcript end while work is active. Messages and tool rows precede it; Thinking, Running tools, Reviewing results, Responding and scheduled recovery update that same row. Reasoning previews are separate from status and survive phase changes. Retry countdowns derive from a run-bound deadline, not accumulated UI ticks; navigating/reconnecting restores current activity. Stop cancels the wait/request. When recovery is exhausted, progress stays in the transcript. The user can send their own next message in the composer. Primary SDK retry layers are disabled so the owner controls request attempts and visible scheduling.

Identical successful observations do not stop a run. Eight identical failed invocations produce corrective model feedback; sixteen without a changed outcome interrupt the run for guidance. Arguments are canonicalized, and the full meaningful text/structured outcome is fingerprinted rather than a short prefix. Changed results or success reset this streak. Corrective feedback grants no additional authority.

If every call in a provider response rereads unchanged media, the next request reminds the model to use the results it already has. Agent compares the latest validated bytes for each request in the run, keeping up to 64 request fingerprints. The reminder does not skip permissions, file access or validation. Changes in file content are visible immediately.

### Session Context Compaction

The default loop does not compact after a fixed number of turns. It reuses the active durable continuity checkpoint and advances it when estimated request size or provider-reported context usage reaches the model-specific compaction threshold, below the usable input limit. The input limit reserves output capacity; the compaction threshold reserves additional recovery headroom.

Compaction preserves the exact active user turn, keeps complete tool call/result exchanges together, and selects a suffix from at most the two most recent user-delimited exchanges within a tail budget of one quarter of the usable context, clamped to 2,000-8,000 estimated tokens. When the older exchange exceeds the remaining budget, only its fitting suffix is retained. The omitted prefix becomes a deterministic durable summary; configured utility-model refinement is optional. The original transcript remains authoritative and unchanged.

Provider usage complements local estimates, which cannot accurately price provider tokenization or media. A typed context-window overflow before output permits one forced compaction/retry of that request, only when the request's estimated input or binary payload actually shrinks. A later successful step gets its own recovery opportunity. Oversized fixed instructions/current attachments that cannot fit still produce a specific error.

For already summarized history, prompt preparation loads header anchors plus raw payloads for the recent suffix and active user turn. The complete transcript remains stored. Per-batch execution/approval maps are released after settlement; duplicate read-only results use a bounded cache rather than retaining every result for the lifetime of a long task.

## Child Run Service Port

The base Agent publishes one `younics.ai.agent.child.run.executor` RPC provider. Orchestration packages discover and invoke that exact endpoint; they must not publish a competing executor.

`AgentChildRunRequest` requires:

- Parent session id.
- Parent run id and exact revision.
- Parent tool call id.
- Workspace id.
- Optional stable task id.
- An immutable child profile snapshot.
- User message/title and agent kind.

The base executor validates the parent, persists the child profile as internal, creates or resolves a child session, correlates it to the parent run/tool call, uses the parent's workspace, queues the child message, and returns terminal or waiting state plus bounded assistant content.

Use a stable `TaskId` when retries should resolve the same logical child session. A task id is scoped with parent/profile correlation; it is not a global idempotency token. Never reuse parent correlation against a newer run revision.

Child sessions inherit session approvals from their parent or root. Unrestricted Mode defaults to on across Agent chats and subagents. Older explicit session choices can be inherited until the mode is changed in Agent settings. Child profiles must contain only capabilities the user selected for that child.

## First-Party Subagents

`younics.ai.agent.subagents` composes several public RPC capabilities:

- A selectable `subagent` capability provider.
- Dynamic `task` and `delegate_tasks` tools.
- Trusted tool-use instructions through a system prompt contributor.
- The `orchestrated` behavior loop.

The orchestrated loop delegates to the base default loop through run control. It
does not rediscover or recursively decorate another loop. Child profiles explicitly
select the default loop, preventing accidental orchestration recursion.

### Workspace and global subagents

The [Subagents editor](workspace-agents.md#share-a-subagent) shows configurations
under `.sunder/subagents` for the selected workspace, followed by global
subagents. The groups collapse independently. Project files require local
approval. Only approved configurations appear in the parent capability editor.

The editor asks the Agent runtime catalog for `@selected`. Delegation always
uses the parent session's workspace ID, even after the user selects a different
project. `task` and `delegate_tasks` resolve an assigned ID first and accept
a display name only when it identifies one eligible subagent. A missing
workspace ID cannot fall back to a same-named global subagent.

Agent follows parent links only within the owning workspace. Stop, rollback,
deletion and history search use that boundary, as do pending questions and
permission requests. An old root ID alone cannot grant a session approval.
If a stored task points to a child in a different workspace, delegation fails
before changing the profile or starting a new run.

The child snapshot includes the project, configured root, filename and source
digest in its identity. A source change requires review before more work can
start. Existing child transcripts remain available. Reassign a subagent after
moving it to another folder or renaming its file.

### Profile And Capability Inheritance

A child profile snapshot:

- Uses a subagent chat provider/model override when configured, otherwise the parent chat binding.
- Carries the parent embedding binding.
- Uses the subagent's instructions and selectable capability assignments.
- Is internal and identified by a hash of relevant parent/subagent configuration.
- Uses the base default behavior loop.

Changing parent or subagent configuration creates a distinct profile snapshot identity rather than mutating the historical child run's meaning.

### Single And Batch Delegation

`task` launches one enabled subagent. `delegate_tasks` launches up to three tasks concurrently, but only when every selected subagent can be proven read-only. Any unresolved assignment, group assignment, or mutating tool makes batch delegation ineligible; use single-task delegation instead.

When a child needs approval, `child-waiting-for-approval` suspends the parent.
The dispatcher joins each child using the original tool call, batch slot and
run revision. It reads the child's terminal checkpoint and output and records
the result in one transaction. A later run in the same child session cannot
replace that result. After a restart, the dispatcher can finish outstanding
joins and resume the parent once all required results are recorded.

For a background delegation, keep the returned `steer_run_id`. Pass it to
`task` with the follow-up prompt to address that run. A pending receipt means
the child can pick up the prompt at its next input boundary. If the reply is
lost, Agent checks the saved request and the addressed run before acknowledging
it. Repeating the same tool call cannot enqueue a second prompt. Closing the
run cancels undelivered steering; a later run never inherits it.

## Building An Orchestration Package

1. Register a stable behavior loop only if profile-level selection is required.
2. Select the base runtime-catalog service for immutable profile/session lookup.
3. Select the child-run-executor service for child state and correlation.
4. Expose delegation through `IToolSourceService` so normal profile assignment and tool security apply.
5. Pass the current `AgentToolExecutionContext` correlation into each child request.
6. Use structured payloads to retain child session ids/status, but bound content returned to the parent model.
7. Treat waiting, failed, stopped, and interrupted child states distinctly.
8. Make retries and process restart safe.

## Tests

- Loop selection/fallback by loop and source ids.
- Stale run revision and cancellation during provider/tool writes.
- Checkpoint/completion-kind consistency.
- Tool invocation only through Runtime permissions.
- Wrapper behavior with and without `IAgentInnerBehaviorLoopRuntime`.
- Child parent/workspace/tool-call correlation and stable task retries.
- Child approval suspension, parent continuation, restart recovery, and superseding runs.
- Capability inheritance and prevention of recursive orchestration.
- Batch read-only proof, maximum count, mixed success/wait/failure, and result bounds.

See `tests/Sunder.Package.Agent.Tests/AgentRunCoordinatorTests.cs`, `SubagentRuntimeOrchestrationTests.cs`, and `AgentLocalStoreDurableRunTests.cs`. Next: [Testing extensions](testing-extensions.md).
