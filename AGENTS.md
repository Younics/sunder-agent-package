# Sunder Agent Package -- AI Agent Rules

This repository contains the public first-party Sunder Agent package family.

## Git and CI

- Start from the latest `origin/main`. Use one `feat/`, `fix/` or `chore/` branch per change; push it and open a PR targeting `main`. Land it through normal review and checks. If blocked, leave the PR branch intact and report the blocker.
- After merge, run `git fetch --prune origin`, `git switch main`, and `git merge --ff-only origin/main`. Verify local `main` matches `origin/main` and the working tree is clean.
- Remove the merged PR branch locally and on GitHub if it still exists, along with your finished temporary branches and worktrees. For a deleted upstream, verify the local tip is in `main` or is the exact head of a PR merged into `main` (including squash merges). Preserve local-only commits, unrelated edits and other active worktrees.
- Keep only active OpenCode plans and their resources. Use event-driven or manual GitHub Actions; do not add scheduled workflows.

## Project Map

- `src/Sunder.Package.Agent` -- main Agent package.
- `src/Sunder.Package.Agent.Builder` -- package project creation, prerequisite, build, and publish package.
- `tests/Sunder.Package.Agent.Tests/Fixtures/PreCanonicalProjects` -- inert protected history for removed projects and wrappers; never compile, reconstruct, or consume it in current tests/build/release. Preserve frozen evidence and genuine domain interfaces byte-for-byte.
- `compatibility/agent-current-inventory.json` -- independently reviewed current test expectations: 15 package/project pairs, 12 App / 15 Worker roles, 19 public / 13 private contracts. See `docs/current-test-baseline.md` for qualification and byte-record review.
- `src/Sunder.Agent.Execution.Common` -- retained execution support boundary; it is not part of the 26-project retirement set.
- `src/Sunder.Package.Agent.Execution.*` -- execution backends.
- `src/Sunder.Package.Agent.Provider.*` -- model/provider integrations.
- `src/Sunder.Package.Agent.Tools.*` -- tool packages.
- `src/Sunder.Package.Agent.Memory.*` -- memory packages.
- `src/Sunder.Package.Agent.Mcp` -- MCP integration package.
- `src/Sunder.Package.Agent.Skills` -- skills package.
- `src/Sunder.Package.Agent.Subagents` -- subagents package.

## References

Ordinary Agent builds use public NuGet packages (`Sunder.Sdk`, its role/stacks
companions, and `Sunder.Package.Build`). A sibling checkout must not change that
graph. Use public npm packages when authoring needs Node tooling.

Hosted integration and native qualification use the published App and bundled
Runtime Host, never a Core checkout. Keep Agent behavior, archive, and installed
acceptance assertions intact. Product projects must not reference `Sunder.App` or
`Sunder.Runtime.Host`.

## Package Rules

- Runtime package identity is authored with `[assembly: SunderPackage(...)]`.
- Imported package dependencies derive from reviewed API locks; do not duplicate them with authored dependency attributes.
- Package authors do not maintain source `sunder-package.json` files.
- `Sunder.Package.Build` generates manifests, composes `sunder-dev` on build, and emits `.sunderpkg` through direct `PackSunderPackage` on the canonical project.
- Every family has one root, unsuffixed authored Library package project. Core generates isolated exact-RID framework-dependent Worker V2 and optional App roles from that source. Current validation has no pre-V1 migration prerequisite; native/prebuilt, performance and production-release gates remain separate.
- Local unpublished-family development selects validated `.sunderpkg` candidates and a local Core catalog without a Registry; local selections omit `registryOrigin`. Published dependency selection uses an explicit pinned Registry. Publication evidence is separate.
- `packages.json` contains exactly 15 canonical archive entries. Native fan-in must preserve tested/prebuilt role bytes through Core's qualified role-input evidence and explicit selection; it must not restore, compile or rebuild those inputs. See `docs/native-release-inputs.md` and `docs/cold-release-inputs.md`.

## Build And Test

```powershell
dotnet build Sunder.AgentPackage.slnx --no-restore
dotnet test tests/Sunder.Package.Agent.Tests/Sunder.Package.Agent.Tests.csproj --no-restore
dotnet test tests/Sunder.Package.Agent.Provider.OpenAI.Tests/Sunder.Package.Agent.Provider.OpenAI.Tests.csproj --no-restore
```

These are full-project checks, not the default inner loop. During iteration, filter
the changed class/method in its owning test project and add only relevant consumer/
security regressions. Run the full affected project at a coherent integration point.
The required all-family source-artifact lane builds fifteen families and
belongs at integration checkpoints or shared generator/contract changes; do not repeat
it after every local edit. Keep its required-input and final acceptance gates intact.
