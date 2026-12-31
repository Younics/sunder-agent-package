<div align="center">
  <img src="src/Sunder.Package.Agent/Assets/icon.png" alt="AI Agent icon" width="128" />
  <h1>AI Agent Packages</h1>
  <p>A composable local AI agent stack for Sunder.</p>
</div>

Install the base Agent, then add the providers, tools, execution targets and
integrations you need. Packages use the Sunder SDK, reviewed API locks and generated
service/model bindings. [Sunder Core](https://github.com/Younics/sunder-core) supplies
the desktop shell, local Host, CLI and package tooling.

## Install

Before installing Agent `2.6.0`, update Sunder App and Host to `1.5.1` or
later and the CLI to `1.5.0` or later. Host `1.5.1` can restart Skills
and Subagents after Agent recovers from a temporary failure.
Preview each install through your configured Registry, then replace `--dry-run`
with `--yes` to apply it. Install Agent before its extensions.

```sh
sunder package install younics.ai.agent --dry-run
sunder package install younics.ai.agent.provider.openai --dry-run
sunder package install younics.ai.agent.execution.local --dry-run
sunder package install younics.ai.agent.tools.files --dry-run
```

Upgrading an existing installation? In **Packages**, use **Update All** for
packages following `latest`. For pinned packages, select Agent `2.6.0`
first, then `2.6.0` for each installed extension, including Browser.
Older .NET 10 packages stay installed and inactive until you update them.
If **Skills** or **Subagents** still shows **Failed** after Agent starts,
see [Recover Skills and Subagents](docs/release-compatibility-troubleshooting.md#recover-skills-and-subagents).

For unpublished development, build archives or load the generated `sunder-dev`
folders. Local API selection uses exact candidates and a Core catalog without a Registry.

## Use the same Host from another device

Local Desktop works offline with remote access off. To connect a paired
Desktop or the Browser app, open **Devices → Remote access** on the computer
running Agent and follow the [pairing guide](https://github.com/Younics/sunder-core/blob/main/docs/COMPANION-RELAY.md#pair-and-disconnect).
Choose the Host on the other device. The Host runs the tools and keeps your
conversations, workspaces and credentials. Each device prepares the views
for that Host and can reuse verified files on its next connection.

In **Settings → Packages**, expand **AI Agent** to find **LM Studio** and
other extensions. To allow installs and updates from a paired device,
grant **Package permissions** on the Host and reconnect. Stack management
and access to individual settings have separate permissions. Native Browser
tabs and [Package Maker build approval](docs/package-maker.md#request-a-build-from-a-paired-device-experimental)
stay on local Desktop.

## Documentation

- [Extension author guide](docs/README.md) and [quickstart](docs/extension-quickstart.md)
- [Contract catalog](docs/extension-points.md)
- [Local History Search](docs/history-search.md)
- [Sunder Package Maker: local projects, live reload, and SDKs](docs/package-maker.md)
- [Releases](docs/RELEASES.md), [native inputs](docs/native-release-inputs.md),
  [cold inputs](docs/cold-release-inputs.md)
- [Script ownership](scripts/README.md) and [compatibility evidence](compatibility/README.md)

## Package Family

| Package | Identifier | Responsibility |
| --- | --- | --- |
| AI Agent | `younics.ai.agent` | Profiles, workspaces, sessions, chat, history, permissions and runs |
| OpenAI | `younics.ai.agent.provider.openai` | Chat and embeddings |
| Anthropic | `younics.ai.agent.provider.anthropic` | Chat |
| Gemini | `younics.ai.agent.provider.gemini` | Chat and embeddings |
| LM Studio | `younics.ai.agent.provider.lmstudio` | Local chat and embeddings |
| Local Execution | `younics.ai.agent.execution.local` | Host-user execution |
| Docker Execution | `younics.ai.agent.execution.docker` | Docker-backed execution |
| Browser | `younics.ai.agent.tools.browser` | Interactive native tabs and offline workspace previews in the Sunder desktop app |
| Files | `younics.ai.agent.tools.files` | Structured filesystem tools and permission surface |
| Shell | `younics.ai.agent.tools.shell` | Shell tools and permission surface |
| Web | `younics.ai.agent.tools.web` | Fetch and search |
| MCP | `younics.ai.agent.mcp` | MCP tools, configuration and OAuth |
| Semantic Memory | `younics.ai.agent.memory.semantic` | Durable indexing, recall and context |
| Skills | `younics.ai.agent.skills` | Profile-selected skills |
| Subagents | `younics.ai.agent.subagents` | Child sessions and orchestration |
| Sunder Package Maker | `younics.sunder.package.maker` | Local package creation, SDKs, builds, live reload and archives |

`packages.json` owns the 16-archive inventory. `Sunder.Agent.Execution.Common` is a
retained implementation library.

## Recommended Starting Sets

| Goal | Packages |
| --- | --- |
| Minimal chat | Agent and one provider |
| Local coding | Agent, provider, Local Execution, Files and Shell |
| Research | Agent, provider, Web and Semantic Memory |
| Local models | Agent, LM Studio and Local Execution |
| Extensible workspace | Agent, provider, MCP, Skills and Subagents |

## Sending a message during a run

Choose the Agent beside the send controls on the right of the chat toolbar.
Start typing while a run is active to see the delivery options. Choose how
to deliver the next message, then press **Send** or Enter.

- **Steer** adds the message at the next model request in the current run.
- **Queue** starts a later turn. Queued messages run in order.
- **Replace** stops the current run and starts with this message. Select it
  explicitly each time.

Changing the selector sends nothing. Between queued turns, sending a message
queues it automatically. During a run the button shows **Stop** while the prompt is empty.
Type a message to switch it to **Send**. Clear the prompt to bring back **Stop**,
or choose **Stop session work** from the session menu to keep your draft.

## Workspace agents and subagents

Open **Agents** with a workspace selected. **New → Workspace agent** saves an agent
in `.sunder/agents` in the workspace's default folder. **New → Global agent** creates
one for use in any workspace. Both **Agents** and the agent picker in chat
show **Workspace** above **Global**. In **Agents**, you can collapse each group
independently. Chat keeps both groups open. With no workspace agents,
the picker shows a single list of global agents.

Workspace and global agents share the same settings editor. Valid workspace
files are available immediately. Use **Refresh** beside **Agents** or
**Subagents** to see changes made outside Sunder.

Use **Subagents → New → Workspace subagent** for a project-specific helper in
`.sunder/subagents`. The Subagents editor lists workspace helpers first,
then global ones. Assign helpers to a parent agent for delegation. The chat
picker continues to list agents only.
See [workspace agents and subagents](docs/workspace-agents.md)
for the JSON format, workspace scope and permissions.

## Agent settings

- **Send with Enter** is on by default. Shift+Enter inserts a new line. Turn it
  off to use Enter for new lines and the **Send** button to submit.
- **Unrestricted Mode** is on by default. It automatically approves recognized
  requests that would ask, including shell commands and file changes in chats
  and subagents. Explicit denials and target security checks still apply.
  Turn it off to review or change the saved permission rules.

Choose **Save** to apply changes. Changing Unrestricted Mode replaces old
per-chat mode choices and keeps your permission rules.

## Import skills and MCP servers

In **Skills**, scan the common folders, choose a local folder or enter a GitHub
URL. In **MCP**, expand **Import servers** and choose a file or **From other
apps**. Review the names, sources and replacements before importing. You can
change individual checkboxes, **Select all** or **Unselect all**. If two
sources provide the same item, choose one.

**Import selected** saves only the checked items. **Cancel** leaves the installed
items alone. Reviews expire after 15 minutes. If a selected item changes in
Sunder while you review it, scan again. Sunder-managed MCP configuration files
continue to sync automatically.

## How It Fits Together

Each family has one authored Library project. Core generates isolated exact-RID
Worker and optional App roles, service clients, dispatch and composition. App views
call generated APIs; they do not own Runtime stores or credentials. Cross-package
consumers use reviewed locks rather than another package's implementation assembly.

The base Agent owns session continuity, transcript/tool pairing and working summaries.
Semantic Memory owns durable recallable knowledge. Provider credentials, MCP registrations
and OAuth token caches stay in the owning package's secrets. Browser callbacks are
Host-owned; packages do not bind callback ports. Stack contributions identify their
actual owning package so dependencies can be exported accurately.

Package Maker's Worker uses the Host-managed .NET execution runtime. Project build commands
use local SDKs/toolchains selected against each project's requirements. Runtime activation
and reload remain Host-owned. See the [Package Maker workflow](docs/package-maker.md).

## Safety Model

Local execution runs with the host user's privileges. Structured Local/Docker file
operations retain no-follow filesystem authority, reject links/hard links/device
transitions and enforce exact scope/approval claims. General shell/process execution
is outside that guarantee.

Local Execution and Browser do not request macOS App Management access.
macOS still enforces its permissions on commands that modify other apps.

Docker accepts local daemon endpoints, binds reuse to daemon/image/mount identity,
drops capabilities, enables no-new-privileges, bounds CPU/memory/PIDs and disables
networking by default. Writable mounts, trusted image code and daemon access mean it
is not a complete OS sandbox. See [execution security](docs/execution-targets.md).

## 2.x Compatibility Policy

Agent and its 2.x extensions move to .NET 11 at `2.4.0`, and Browser at `0.3.0`.
The first .NET 11 packages require App `1.3.0` or later. App and CLI `1.4.0`
added scoped service permissions. Agent `2.6.0` packages with views include
Browser presentations. Even on local Desktop, the Host must understand
manifest V2, introduced in `1.5.0`. Follow the [upgrade order](#install)
to get the Host recovery fix and update all installed Agent packages.
Earlier .NET 10 Workers cannot run on the new Host. Keep your existing package
data when updating.

Each package has its own version. Browser `0.2.0` and later require a desktop App with
`native-browser-tabs.v1`. You and the Agent use the same live page. **Take back
control** stops automation and waits for work already accepted by the tab.
Pending actions need fresh approval after you take back control.
Closing the panel keeps tabs available; closing a tab discards its page. Chat
links stay separate from Agent sessions. Workspace previews serve only the
approved files from an offline snapshot. The `logs` action reports diagnostics
from the current page. Console capture starts on the first page read and can
miss messages printed while the page loads.

Browser `0.3.0` adds `press` for pages that handle keyboard events. Pass
`key` (for example, `ArrowLeft`) or up to 16 `keys`. The events stay in the
approved document. Some pages ignore synthetic input. When a screenshot is
unavailable, the Agent can still read the same tab and check the visible text,
controls and positions of numbers.

To compare images or PDFs with Files, ask for them together. For a model
that supports the file type, Agent includes up to eight distinct attachments
(8 MiB total) from the newest media batch in the current run. Each file can
be up to 2 MiB. Duplicate results point to one copy in the request. Your
current uploads take priority if the combined request would exceed 32 MiB
after encoding. Agent reports omitted files so you can review just those
in a smaller batch.

Each read still checks permissions and reads the current file. Within a
session, Agent stores identical file content once and keeps changed versions
separately. Tool attachments and package screenshots share a limit of 64
files or 32 MiB per session. Older copies stay available and count toward
that limit. If a new attachment would exceed it, start a new session.

Browser screenshots stay in memory. Agent keeps up to four per session and
16 across the Worker (32 MiB maximum). When a screenshot is the newest
media result, only that screenshot goes to an image-capable model. The transcript keeps the
dimensions and up to 160 characters from the last read of that document.
This excerpt can miss changes since the read and details drawn on a canvas.
After a restart the text remains; request another screenshot for a fresh view.
Browser captures do not use the storage reserved for uploads and other tool media.

Public APIs owned by `younics.ai.agent` retain their independent reviewed versions
and frozen history; private contracts follow their owning package's version.
The platform-owned `sunder.stack.contributor` stays
at `2.0.0`. Runtime IDs and current test expectations follow the
[current inventory](compatibility/agent-current-inventory.json); C# project, assembly
and authored namespace names remain stable. No Protocol package
is published. Current qualification uses the clean-slate baseline; native/performance/production release
qualification remains separate.

Agent and Semantic Memory SQLite startup accepts an empty store or the exact current
checksummed baseline. Old, partial or mismatched ledgers fail without mutation; do
not edit ledger rows. Authenticated source captures and historical compatibility
oracles remain inert history, outside normal test/build/release inputs. See the
[current baseline and qualification inputs](docs/current-test-baseline.md).

## Build From Source

Agent targets .NET 11. The `2.6.0` source uses `Sunder.Package.Build` and
`Sunder.Sdk.Worker` `1.5.0` with `Sunder.Sdk`, `Sunder.Sdk.Avalonia` and
`Sunder.Sdk.Stacks` `1.4.0` from NuGet.org. Keep these independent versions.
You do not need a Core checkout. For unpublished imports, supply the exact Agent archive
selected by the contract locks and the matching platform catalog from the
public Sunder Registry.

The 14 projects with an Avalonia App include the native UI and Browser
presentation in one `.sunderpkg`. Files and Web are Worker-only packages.
Install the WebAssembly workload from the repository root using the pinned
SDK. The [native release guide](docs/native-release-inputs.md) explains how
the six platform builds share one presentation.

```sh
dotnet workload install wasm-tools --skip-manifest-update
python3 -B scripts/ci/agent_ci.py prepare --work /tmp/agent-public-build \
  --catalog /path/to/selected-catalog.json --candidate /path/to/exact-agent-archive.sunderpkg
python3 -B scripts/ci/agent_ci.py run --state /tmp/agent-public-build/ci-state.json -- \
  dotnet build Sunder.AgentPackage.slnx -c Release --no-restore
```

Use a new work directory for each isolated build. To build only the import-free
Agent package, pass `--packages '["younics.ai.agent"]'` and omit `--candidate`.
Build emits each current-RID `bin/<configuration>/<tfm>/sunder-dev`.
Invoke `PackSunderPackage` on the same canonical project for all declared RIDs.
For automatic development builds, run `dotnet watch build` from the package directory
and enable `--watch` when loading its output in Sunder.

## Tests

The published App/Host qualification lanes are documented in
[Releases](docs/RELEASES.md#ordinary-ci-inputs).

Start with the changed class, then the affected project:

```sh
dotnet test tests/Sunder.Package.Agent.Tests/Sunder.Package.Agent.Tests.csproj --no-restore --filter FullyQualifiedName~RepositoryArchitectureTests
dotnet test tests/Sunder.Package.Agent.Provider.OpenAI.Tests/Sunder.Package.Agent.Provider.OpenAI.Tests.csproj --no-restore
```

The all-family artifact/native lanes belong at their integration/release boundaries;
missing required inputs fail those lanes. See [testing](docs/testing-extensions.md).

## Releases

Each canonical project owns its `<Version>`. A push to protected `main` checks
only the versions increased by that push against published GitHub releases.
Manual dispatch checks all projects and can resume unfinished drafts. Releases
create package-key tags automatically, such as `agent-provider-openai/v2.1.0`.
Agent ships first. Each extension tests, stages and publishes independently using
its exact published Agent dependency. Its six native jobs exercise the composed
archive; six installed receipts are required before Hub promotes the version
to `latest` or `preview`. See [Releases](docs/RELEASES.md).

## Contributing And License

Read [CONTRIBUTING.md](CONTRIBUTING.md) for changes and [SECURITY.md](SECURITY.md) for
private vulnerability reporting. Licensed under [GPL-3.0](LICENSE).
