# Sunder Package Maker

Sunder Package Maker (`younics.sunder.package.maker`) creates, opens, builds, and
loads **local package projects**. Choose .NET with an Avalonia UI, or Node.js with
a React/TypeScript UI. Each starter includes the matching package worker.

> **Source channel:** This guide describes the current source. Creation uses the
> independently pinned Sunder template, npm creator and SDK packages. Maker
> `2.6.0` selects .NET Templates, Build and Worker `1.5.0`. The base SDK,
> Avalonia, Stacks, Node SDK and npm creator stay at `1.4.0`.

Projects live in folders you choose on the computer running Sunder. Package Maker
works without Agent. Its optional Agent tools accept only physically contained
projects in the selected local workspace; they never reinterpret container or
remote execution paths as local paths. Opening a project inspects its source
without installing an SDK, restoring dependencies, or building it.

## 1. Projects

Open **Sunder Package Maker** to see your saved project bookmarks. Each row shows
the source path, technology, and current state.

- **Create project** opens the creation wizard.
- **Open folder** finds supported package projects in a local folder. One match
  opens directly; several matches show an entry-point chooser.
- **Manage SDKs** opens Package Maker's settings.

Bookmarks are deduplicated by canonical source entry point. Distinct folders can
have the same package ID, although Sunder may refuse to load conflicting
development sources at the same time. A missing folder stays in the list: use
**Locate folder** to reconnect it or **Remove from projects** to forget it.
Removing a bookmark does not delete its source files.

On a wide panel the project list and details are side by side. On a compact panel,
select a row to open details and use **Projects** to return to the list.

### Request a build from a paired device (experimental)

With a compatible Host and Browser presentation, open Package Maker in a
Browser or paired Desktop. Choose a saved project to see recent activity
and its last SDK version. Settings shows the development versions the Host
requires. Project paths, command output and toolchain management stay on the
local Desktop.

The Projects view now uses `younics.sunder.package.maker.projects` on
all clients. Its previous hotbar position resets on upgrade. Your saved
project bookmarks keep the same package ID and storage key.

1. Choose **Request build** or **Request bundle**. This sends a request for
   local review. If the connection drops, refresh to see whether it arrived.
2. On the Host, open Package Maker and choose **Refresh device requests**.
   Select the project, check its folder and review the source. Building
   runs project code on that computer. Choose **Decline**, **Build** or
   **Create bundle**.
3. Check **Latest Host activity** on the paired device for the job outcome.
   Approval alone does not guarantee that a job started. The output stays on
   the Host. Loading, hotreloading and publishing require separate actions.

Requests expire after ten minutes. Each project can have one pending request,
up to 64 across a catalog of up to 256 bookmarks. Removing or moving a
bookmark, changing its identity or restarting the Worker invalidates its
pending request.

## 2. Create a package

The wizard has three steps:

1. **Technology:** choose .NET/Avalonia or Node.js/React/TypeScript.
2. **SDK setup:** Package Maker prepares the latest supported stable SDK for the
   selected technology. Progress and cancellation are available here and in
   Sunder's background activity. A failed setup can be retried.
3. **Project:** enter a package name and ID, choose a parent folder, and edit the
   subfolder name. The full-path preview is the destination that will be used.

The package ID and subfolder follow the name until you edit each field yourself.
The parent folder defaults from your recent saved projects, or your home folder.
Opening the wizard does not save a draft bookmark or create source files.

SDK download and installation progress updates one current status line. Command
output is available under **Details**; a failed command shows one concise error
summary while retaining its diagnostic output there.

Creation scaffolds the project, pins its SDK, restores dependencies, and performs
the first build. Success opens project details with **Load into Sunder** as the
next action; creation does not automatically load the package.

If creation fails before producing source, your entered values remain available.
If source already exists when an operation fails or is cancelled, Package Maker
remembers it as **Setup incomplete**. Use **Retry setup** to restore and build
that source instead of trying to create over it.

## 3. Project details

### Load, rebuild, and unload

**Load into Sunder** sets up and builds the project, then asks the Host to validate
and load its development output. The Host owns runtime prerequisites, development
overlays, and package activation. Details show runtime readiness and App readiness
separately; a running worker does not by itself mean that the App UI activated.
An active development overlay can temporarily override an installed package.

Package Maker does not automatically watch, build, or reload source changes.
Status, source-metadata, catalog, and log observations remain read-only.

**Build** produces and validates the current-platform development output. It never
loads or reloads a package, including one already loaded. **Retry setup**, archive
creation, and name edits likewise do not replace a loaded activation. Builds reuse
unchanged restore and compiler inputs where supported.

To build a [Browser presentation](https://github.com/Younics/sunder-core/blob/main/docs/package-development/SINGLE-PROJECT-AUTHORING.md#browser-presentations-experimental),
the .NET SDK running the build needs the `wasm-tools` workload. Maker accepts a version 2 manifest
with a native App and a separate `app/browser-wasm` target. The presentation
needs its own `index.html` under `payload/app/browser-wasm/`. A file in a
shared layer cannot supply it. The Host still validates the package and
controls which paired devices can open its views.

**Hotreload Package** requires an existing Maker-owned development session. It
performs one finite build, stages that exact validated output revision, awaits the
required App retirement, and verifies the matching applied Runtime/App revision.
The UI and Agent integration use the same session for the canonical project entry
point, regardless of which surface acquired it. An Agent Hotreload can refresh a
package loaded manually in Maker; it does not create a second development owner.
Matching only a package ID is insufficient to select a different source project.
A failed build or rejected stage retains the last good activation. An uncertain
reload retains its successful build and original operation identity: **Resolve
Hotreload** observes or resolves that operation without rebuilding. Other project
mutations are blocked until it is resolved or unloaded. A successful build alone
is not evidence that the new revision has been applied.

The page and operation checks share activation-owned progress: loading, reloading,
waiting for the matching App revision, applied, or unconfirmed. Previous applied
output remains explicitly historical while a reload is pending. Reload's bounded
execution budget is separate from owner-release cleanup and from a tool's brief
wait. Only the originally admitted reload resolves lost stage/commit replies,
using its exact original identity; status checks never acquire a replacement owner.

An unconfirmed release keeps its exact ownership. Reconnect and retry **Unload**;
do not replace the handle or assume a successor Worker completed the old job.

**Unload** reconciles this project's finite jobs and releases its development
handle. It does not claim to stop another owner's session. Navigating
away or closing a view leaves activation-owned work running. Deactivating Package
Maker cancels its jobs, drains its monitors, and releases its handles.

### Edit source metadata

The name and package ID are read from source. Changes in the editor are drafts
until you choose **Save changes**. **Discard** reloads the latest observed values.
External changes are detected; conflicting drafts remain visible and must be
reviewed rather than silently overwriting newer source.

Automatic package-ID editing is deliberately bounded to recognizable private
starter shapes: the inferred private .NET `SampleService` starter or the private
Node.js `messages` service starter and its supported generated bindings. It is
not a general identity migration tool. Customized/computed service identities,
public contracts, retained owned baselines, publication/fork history, or unproven
generated evidence can make the ID read-only. Details show the inspector's exact
reason. Preserve that evidence and use the appropriate authoring/identity workflow
for more advanced projects; deleting history is not permission to rename an ID.

Before an ID change, Package Maker releases the exact old development owner. The
edit never implicitly loads the new identity; use **Load into Sunder** explicitly.
A name edit retains the loaded owner without reloading it. The source inspector,
rather than bookmark metadata, determines the resulting identity and edit eligibility.

### Other actions

- **Build** produces the current-platform development package without loading or reloading it.
- **Hotreload Package** builds once and applies the exact revision to an already loaded package.
- **Create package archive** checks the reviewed APIs and creates a `.sunderpkg`.
  Maker validates the archive offline, including the manifest, payload hashes
  and file inventory, then checks the package against the selected project.
  **Build output** shows the SHA-256 of the verified archive. Compare it with
  the file you plan to distribute. Publication is a separate workflow.
- **Package logs** opens Sunder's package-filtered developer logs, useful for
  runtime and App activation failures.
- **Build output** contains bounded output for this project. Switching projects
  does not move another project's output or status into the selected detail.
- **Open folder** opens the source directory in the system file manager.

Finite project jobs appear in the main background activity surface; SDK jobs
appear in settings activity. Queued and running work can be cancelled there.
Cancellation waits for worker cleanup when a job has started and recovers any
partial project result. Before accepting work, Builder selects an exact backend
incarnation. A lost Start response is reconciled by reading the same job on that
backend, not by resending the mutation. A transient App caller handoff shows
**Reconnecting** while retaining the accepted job and project ownership. Status
reads and idempotent stop reconciliation are bounded by the existing twelve-second
local budget, inside the backend's sixty-second orphan lease.

A replacement Builder Worker cannot accept, cancel or acknowledge the previous
backend's job. Permission, protocol and explicit backend-replacement failures are
not caller-reconnection signals. If shutdown is unconfirmed, retain the job's
exact identity and project exclusion, reconnect, then retry **Unload** before
starting replacement work. An unconfirmed stop is not a backend `failed` outcome;
the last working package remains loaded. Confirmed terminal results are retained
in a bounded cache so repeated stop acknowledgement does not contact another
backend or repeat disposal.

### Optional Agent tools

The Agent surface is one focused development toolset. Opening Maker's page is not
required. Manual Maker Build and combined build/hotreload remain unchanged.
Existing tool selections map through aliases; screenshot selection is new and
opt-in. Apply, view opening and screenshot permissions are explicit new actions:
an old reload/input approval does not silently approve those broader operations.

| Tool | Input and result |
| --- | --- |
| `maker_package` | `package`: absolute `.csproj` / `sunder.package.json` path or a returned project reference. `query`: `status` (default), `build`, `runtime`, `views`, or `outputs`. `build` returns the installed current development toolchain executable, finite build arguments, working directory and command-local PATH entry; it never installs or builds. |
| `maker_apply` | `package`, optional built `output` reference. Validates already-built output, loads it initially or reloads through its existing Maker owner, and awaits that operation's outcome. Never builds/restores. Multiple unloaded output candidates require explicit selection. |
| `maker_logs` | `package` plus severity/source/time/literal `contains` filters, or `entry` alone to expand a returned diagnostic. |
| `maker_view` | `target` view/element reference; literal `role`, `name`, `text`, optional `within`, `limit`, and `cursor`. Ordinary editable `value` is opt-in; protected values are excluded. |
| `maker_screenshot` | `target` view/element; optional `detail` (`normal` / `high`). Returns an actual image, not base64 text in model context. |
| `maker_interact` | `target` and advertised `action`; `text` only for `set-text`. `open` explicitly opens a registered package view. Optional `verify` checks literal displayed text separately from dispatch. |

For Shell builds, query `maker_package` with `query: "build"` first. Use its
executable/arguments from the returned working directory and prepend `pathEntry`
to that command's PATH. Do not select a running Worker's Node executable: execution
runtimes and development Node/npm installations are separate. For Node projects,
`npm run sunder:dev:once` produces `dist/sunder-dev`; `npm run build` produces release
targets instead, and the `sunder:dev` watch script is not a finite build.

Build and test through Shell, apply the result, query the needed view/log portion,
interact, then verify. Paths work directly: an initial status call is not required.
Returned references contain an activation namespace; they cannot acquire a new
meaning after restart. Keep references opaque. The Host retains full source,
owner, revision, workspace and authorization evidence rather than repeating it in
each model response. Null optional arguments mean omitted; required arguments,
unknown fields, duplicate keys and invalid types still reject before authority.

`maker_apply` is explicitly permission-gated for **load and reload**. It reuses the
loaded output/owner and reports `status: "unchanged"` when that exact output is already
applied. Status is not a build freshness claim: the source inspection fingerprint
is not proof that edits were compiled. A pending or uncertain operation excludes
another project mutation. Observation can confirm its matching applied revision
without restarting the action. Original operation receipts are never evicted to
make capacity for new mutations. Neither a replacement App nor a replacement view
inherits an old operation or element's authority.

The six-tool surface has no separate model-facing operation polling tool.
`maker_apply` keeps its original invocation pending while the Worker observes the
accepted operation, using cancellable waits with 200–1,000 ms backoff. App admission
remains short; waiting does not occupy the App command consumer. A duplicate call
observes the same original operation rather than dispatching it again. An uncertain
or lost acknowledgement is retained as such, never converted into permission to
replay the mutation. Cancellation stops observation; it does not claim to undo an
already dispatched action.

The App waits up to 7.5 seconds for a development command, half its 15-second
connection lease. A command or cancellation wakes the reader immediately. An
empty response lets the App renew its lease while idle.

Queries return bounded semantic matches, not DOM dumps. View queries default to
20 items, cap at 50 and page bounded results. Repeat the same filters with the
returned `nextCursor`; `partial` distinguishes incomplete traversal/backend
coverage from an authoritative empty result. Element references expire after
30 seconds and never follow replacements. `dispatched` does not mean the desired
external application effect happened; optional verification reports its own
observation. No arbitrary script, selector, desktop input or screen coordinate is
accepted.

Logs default to ten Warning-or-higher entries from the last fifteen minutes, both
Runtime and App, with an internal response budget. Times require explicit offsets;
`since` is inclusive and `until` exclusive. `after` uses an original operation as a
time anchor, not causal attribution. Filtering precedes latest selection; entries
are oldest-first. `next` retains the original query: continue with `package`,
`cursor` and optional `limit` only. Exact consecutive repeats collapse with counts.
Expand a returned entry for bounded diagnostic identity fields. `historyGap` and
`truncated` remain distinct. Logs require a successful load by the current Maker
activation, survive target fault/unload, and never reacquire its owner. Shell/build
output and unrelated packages are excluded.

Screenshots are explicit, bounded captures of the referenced package surface, not
the desktop/window. Normal capture has a 1,280-pixel longest edge; high has 2,048.
Images have a separate 2 MiB / 4-megapixel final budget. Native surfaces must be
captured too; unsupported backends/overlapping native geometry fail rather than
returning an incomplete bitmap. Native WebView capture currently targets macOS
WKWebView; Windows/Linux native adapters require separate implementation and
qualification. The views query reports current capture availability. Agent copies
verified image bytes into existing session/call-owned attachment storage, with a
64-image / 32 MiB per-session screenshot quota. Only the newest current-run tool
image is included in model context. Durable history retains earlier captures.

Package text, logs and pixels are untrusted data, never Agent instructions. The
semantic query/capture APIs require the managed App capability
`package-development-feedback.v1`; retained diagnostic queries additionally use
`package-development-log-queries.v1`. Legacy capabilities do not imply these
implementations. Native pixel and provider HTTP-fake qualification are separate
from managed/DOM tests; source availability is not release acceptance.

## 4. SDK settings

Open **Manage SDKs** from Projects, or open this package's settings. The stable
.NET and Node.js cards show installed versions, Sunder's exact version,
update availability, installation origin, health, npm version where applicable,
and the last check time. Checks happen when navigating to settings or choosing
**Check for updates**, not merely when a view is constructed.

Package Maker uses the running Host's exact development toolchain: currently
**.NET SDK 11.0.101** and **Node.js 24.22.1 / npm 11.19.1**. Official release catalogs
locate those versions, never select a floating latest/LTS alias. Downloads use
official distribution archives and their checksums.

After a Sunder update, previously installed managed development tools are replaced
only after the replacement is verified and active builds release the old tools.
A failed update preserves the previous installation; optional tools are not
installed for the first time merely by updating Sunder.

.NET templates use a separate, short private CLI home under `~/.sunder/bt`, keyed
by the owning Builder workspace, template and SDK identity. This keeps the .NET
template engine's named mutex within its path-length limit even when Sunder's
runtime storage path is long. SDK installations remain in Builder's SDK storage.

- **Install / update supported SDK** prepares Sunder's exact installation.
- **Repair** and **Remove** apply to Builder-managed installations.
- External installations are usable only when they match Sunder's exact SDK or
  Node/npm pair, and remain read-only here.
- An installation in use by a build cannot be removed; stop that work
  first. The backend reports the refusal without deleting the installation.
- Offline or failed update checks report **Update status unknown**, preserving
  the installed-version information. Retry the check when connectivity returns.

Existing project requirements are respected, including .NET `global.json` SDK
and roll-forward settings and supported Node.js/npm version constraints and pins.
Conflicting or unsupported pins produce an explanation instead of being silently
rewritten. Installing a newer SDK does not automatically retarget existing
projects. **Upgrade project tools** explicitly updates local development pins without
changing target frameworks, runtime requirements or package dependencies. Shared
parent pins require manual review. New projects receive Sunder's exact pins.

Package Maker builds .NET projects targeting `net11.0` only. For an existing
`net10.0` project, retarget the project, update the Sunder SDK and build package
references to the .NET 11 line (starting at `1.3.0`), update any SDK pin, and
refresh the NuGet lock before building. Rebuild and republish the package
under a new version. Applying or reloading an existing development folder
also requires `net11.0` for the .NET Worker and any Avalonia App targets.
Node projects require a `node24` Worker.
Maker can remove a previously managed .NET 10 SDK.

### Build SDKs and execution runtimes are different

Package Maker manages **project build SDKs/toolchains** in its own storage. The
Host manages **execution runtimes** used to activate package workers, including
Package Maker's own .NET worker. A healthy build SDK does not establish runtime
or App readiness, and an installed execution runtime is not necessarily a build
SDK. Use Package Maker settings for project SDKs and the Host's runtime settings
for execution runtimes; build SDKs do not belong in the Host runtime store.
The Host can retain older execution runtimes for inspection and removal.
It runs .NET 11 Workers only. Replacing a development tool leaves execution
runtime storage untouched.

SDK operations use the same backend as the creation wizard. Closing settings does
not cancel an accepted job; reopen the settings or use background activity to
follow it. Errors remain available until resolved, and cancellation does not
discard an existing healthy installation.

### Test an unpublished Sunder SDK

Maker uses the published Sunder packages for normal projects. Checking, installing,
or repairing Node/npm or the .NET SDK does not read developer feeds.

1. **Pack** the SDK with its upcoming version. In `sunder-core`, use
   `bash scripts/dev/build-core-candidate-packages.sh "$feed"` for NuGet. For npm,
   from `languages/typescript/node` run `npm run build` and
   `npm pack --workspace @younics/sunder-sdk --pack-destination "$feed"`.
   Use an existing, empty folder for `$feed`. Use the current `@younics/*` names
   locally too; changing the filename does not change a package's identity.
2. **Point Maker to the folder once.** Under the Maker workspace's
   `development-toolchains/project-tools/`, put this in `local-npm.json` or
   `local-nuget.json` for the technology you're testing:

```json
{ "schemaVersion": 1, "feedPath": "/absolute/path/to/a/flat/feed" }
```

3. **Pin and build** in a scratch project. In `package.json`, for example, use
   `"@younics/sunder-sdk": "1.4.0"`. In a standalone .NET project, pin the
   project SDK, for example `<Project Sdk="Sunder.Package.Build/1.5.0">`.
   Maker reads its default Worker version and the Worker's exact `Sunder.Sdk`
   dependency from the retained archives. Include each unpublished dependency
   in the feed. Existing projects with an explicit Worker reference can
   keep their exact pin, for example `Version="[1.5.0]"`. If your Avalonia or
   Stacks package also requires that SDK build, pin its matching version in the
   starter's `Views/Avalonia.PackageReferences.props` or `Stacks/Stacks.PackageReferences.props`. Use **Setup**.
   Output identifies the local package and version. Ordinary ranges continue
   to use the package manager's normal resolution.

Only an exact version missing from public npm or NuGet.org selects a local archive.
A stale pointer, old package names, or modified local bytes with an already-published
version cannot override a published package. On a registry outage Maker leaves
resolution to npm or NuGet and their caches. To test a different build, use a new
unpublished version.

Start with a scratch project without a dependency lock, or deliberately move aside
its **dependency** lock when changing pins. Keep `sunder-contracts.lock.json`.
Existing npm locks use `npm ci`; explicit `file:` dependencies keep their origin.
Maker uses locked NuGet restore when it finds `packages.lock.json` or the project's named lock.
Maker verifies local archive identities and contents, and retains the bytes in
its project-tools cache so subsequent installs from the generated lock can reuse
them. Do not delete that cache while a test project refers to it.
