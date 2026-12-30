# Agent package releases

**The unit of release is one package.** Each of the 16 projects in
`packages.json` owns its literal `<Version>`. A protected `main` push changing
the package inventory or a package project starts
[Release](../.github/workflows/sunder-package-release.yml). It checks only
versions increased by the merge against published releases in their own major.
Manual dispatch checks every project and can resume earlier drafts. Stable versions use `latest`; prereleases
use `preview`. Releasing a maintained major must not move either tag backwards.

### Review and release

**Select versions** posts the protected `main` commit, Hub origin and every
selected `packageId@version` in the run summary. A pending draft from an earlier
commit also shows its original archive source. Review that summary once in
`sunder-agent-release-approval`. An empty selection finishes without an approval.
The approval is bound to that run, source, destination and package selection.

The main Agent (`younics.ai.agent`) goes first if selected. Each extension then
runs [the same package workflow](../.github/workflows/sunder-package-ship.yml)
independently. Its plan contains the extension and the exact published Agent
version in its contract lock. The owner plan contains only Agent. A failing
extension leaves the owner and passing siblings alone. A new owner failure blocks
an extension that needs that new version; an extension pinned to an already
published owner can still ship.

1. **Test.** Run the package's `SunderTestOwner` suites on the six native targets.
   Keep discovery, TRX and required-platform case checks with their job. Retain
   the qualified role bytes from that build after the tests pass. Compose them
   once into a `.sunderpkg`, inspect it, and exercise that exact archive through
   the shipped App and its bundled Host on all six RIDs.
2. **Stage the release.** Verify the six receipts, locked dependencies and
   installed-size budgets. Create this package's `<inventory-key>/v<version>` tag
   and GitHub draft only after qualification. The draft retains the tested
   archive, original execution reports, source, checksums, SBOM and recovery plan.
3. **Upload exact versions.** Each Hub writer downloads and verifies its tested
   GitHub archive, then uploads it **Listed**, with `setLatest=false`. Users can
   select the exact version immediately. Dependencies are verified read-only.
   An immutable receipt's initial availability may differ from its Listed state today.
4. **Install from Hub.** After all uploads in the wave finish, [installed
   acceptance](../.github/workflows/sunder-package-accept.yml) runs for the
   successful uploads. Windows, Linux and macOS each install and exercise the
   package on x64 and ARM64 under real Hub policy. Production admits one
   plan query at a time, including the check immediately before install commit.
   Release queues these installs one at a time and makes no Hub writes until
   all installs in the wave finish, so its own writes cannot invalidate install previews.
5. **Promote and announce.** Only packages with a successful install job and
   its receipt on every RID reach promotion. Verify and retain those six receipts,
   use a revision-fenced dist-tag PUT to advance `latest` or `preview` (preserving
   newer channels), then announce the GitHub release. Writers remain serialized.
   A failed package stays unannounced; passing siblings can finish in the same run.

When selected, the owner completes all five steps before the extension wave
resolves its locked dependencies. Otherwise the extension wave starts directly.

macOS ARM64 uses `macos-26`. Validation queues components separately from family
integration; Release queues owned tests separately from archive exercises. Each
queue requests one ARM64 Mac at a time. If a runner never starts, the affected
package is reported as incomplete. Passing siblings can still enter installed
acceptance and promotion. Cancelling the workflow stops both steps.

The Windows x64 Agent validation job exercises its current-RID archive with
the signed App before merge. The snapshot and RPC probes check the ready
Runtime instance, generation and package build over authenticated IPC before
requesting a tracked load. `process.txt` records startup timing and the TRX
records session-open and permit timing. Release repeats the exercise with
the composed universal archive on every RID.

Each Browser PR job runs the Chromium-backed view and tool tests, then loads
the tested current-RID archive with the Agent version from Browser's contract
lock in the published App. Release repeats the native panel check with the
universal archive during development and after installation from Hub. From
Browser 0.2.0, both receipts retain `apps/browser-panel/process.txt` to verify
the owner stream, live document, hand-back, panel reattachment and retirement.
Browser 0.3.0 also requires a screenshot and a visible response to a page key
through the Agent tool in that same panel.
MCP tests its projected native library; OpenAI tests its auth flow; Memory
tests SQLite; Shell tests process fault isolation; Agent tests its App snapshot,
RPC stream and uninstall with Agent Chat active. Maker uses its own template toolset and also creates, builds
and activates a package with Agent **absent**. Those belong to their respective
packages. [Validate](../.github/workflows/sunder-package-smoke.yml) compares
project versions against the PR or merge queue base. An increase selects changed
packages and affected integration cases. Its selection
summary explains package ownership and lists the cases and native job count.
Private package changes can stay within their owners; shared build inputs and
unclassified executable changes in a versioned PR still select the full family.
Source-only PRs and main pushes normally start no workflow. A matching project
edit without a version increase stops after selection. Use local tests or
dispatch Validate with explicit package IDs at any version; `all` selects the
full family. GitHub evaluates path filters against at most 300 files. Keep
version changes in a small diff for large migrations and verify that the
expected run started before promotion.

On the default branch, the validation retry workflow can request up to two
additional attempts for a same-repository PR if GitHub reports that a hosted
runner never acquired a job and there are no unrelated failures. It keeps
successful jobs from the original attempt and stops when the PR is superseded.

### Ordinary CI inputs

Build with the SDK in `global.json`, locked public NuGet dependencies, and the
Node/npm versions in `.node-version` and `.npm-version`. No sibling Core
checkout is required. `eng/ci/app-release.json` selects a shipped App version.
Core's published provenance supplies the producer, size and digest for its DMG,
AppImage or Windows full archive. NuGet owns SDK integrity; Agent owns the
package locks, payload checks, native behavior and release receipts. The
active install-size budgets in `eng/ci/native-release.json` together fit the
existing family ceiling.

For one package locally, after its selected dependencies are published:

```sh
package='["younics.ai.agent.provider.openai"]'
work=$(mktemp -d)
python3 -B scripts/ci/agent_ci.py resolve --test-dependencies --packages "$package" --output "$work/inputs"
python3 -B scripts/ci/agent_ci.py validate --packages "$package" --inputs "$work/inputs"
```

For an unpublished owner, **Validate** builds its native leaves, composes its
archive and checks that it satisfies the consumers' declared locks. This works
without a previously Listed Agent or a `latest` tag on Hub. There is no
historical authoring archive to reproduce or version-specific test waiver.
See [native inputs](native-release-inputs.md) and [cold acceptance](cold-release-inputs.md).

### Recovery and configuration

The read-only planner uses GitHub's draft-read permission (`contents: write`).
Its public destination defaults to `https://hub.sunderapp.io`; a repository
variable `SUNDER_REGISTRY_API_URL` can select a different HTTPS Hub. Configure
these environments before the first nonempty release:

| Environment | Deployment branches and reviews | Hub configuration |
| --- | --- | --- |
| `sunder-agent-release-approval` | `main` only; required release reviewer | No Hub secret. The job records the plan after reading back GitHub's approval. |
| `sunder-agent-hub-writer` | Explicit branch `main` only; no reviewer or wait rule | Environment variable `SUNDER_REGISTRY_API_URL` and environment secret `SUNDER_REGISTRY_API_KEY`, scoped to `package:publish` and `package:release` on the exact IDs. |

Selection checks the required reviewer and writer branch policy before asking
for approval. Only upload and promotion jobs use the writer environment. Each
checks its destination against the reviewed plan. Provision the key only in
that environment. The caller must pass `SUNDER_REGISTRY_API_KEY` by name on
each reusable workflow call for GitHub to supply the environment value to the
writer job. Do not copy the key to repository secrets or use `secrets: inherit`.
Native runners and install receipts do not receive the key. Keep the existing
`sunder-agent-release-promotion` protection for historical workflows and rollback.

**Re-run failed jobs** keeps successful upstream jobs and their immutable
artifact IDs. A full rerun of the same run can finish the reviewed plan or a
subset: it authenticates the original approval job and its plan receipt. A
different Hub, source or expanded selection needs a new run and review. Install
receipts are taken from the successful job execution for that package and RID;
a stale artifact cannot stand in for a failed rerun.

An interrupted package draft can be empty. A fresh, reviewed Release discovers
the successful **Verify six native receipts** job on the draft's tagged `main`
commit and uses its immutable `qualified` Actions artifact, including the original
plan. It verifies the original producer checkout and completes that same draft.
Staging records both the qualification job/artifact ID and the run that actually
staged it. No tagged package is rebuilt. Missing or ambiguous qualification,
a moved tag, conflicting assets or a different Hub stop that package.

A complete draft can also resume on its original commit. The new controller
performs installed acceptance using `eng/ci/installed-app-release.json`; each
receipt identifies the acceptance commit and the App image used. Historical
batch drafts use their original workflow. The [reverse workflow](../.github/workflows/sunder-agent-cohort-rollback.yml)
prepares a reviewed reverse request and does not apply it.
