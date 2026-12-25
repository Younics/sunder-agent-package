# Workspace agents and subagents

Use **Agents → + Workspace** to create a profile for the current project.
Configure the model, instructions and tools as usual, then choose **Save**.
Sunder shows the filename in the editor. You can check the file into version
control after reviewing it for private information. **Delete** removes the
file and its local approval. It leaves the conversation history intact.

## Share a profile

For example, save this as `.sunder/agents/reviewer.json`:

```json
{
  "displayName": "Reviewer",
  "description": "Check changes before a pull request",
  "instructions": "Review the changed lines. Lead with regressions and identify a test for each finding."
}
```

Open **Agents** and select **Reviewer**. The editor has the same name,
description, instructions, model, behavior and capability controls as a global
agent. Review the settings and make any changes before choosing **Save**.
Expand **Original file settings** to inspect the complete configuration, including
options from packages that are unavailable here. Saving enables the agent for
this workspace. With no edits, the original file stays intact. With edits,
only the saved version is enabled.

In **Agents**, expand or collapse **Workspace** and **Global** independently.
The chat picker keeps both groups open, with **Workspace** first. Chat omits files
awaiting review and shows a flat global list when there are no enabled workspace
agents. After selection, the **· Workspace** label distinguishes a local agent
from a global agent with the same name.

Use a UTF-8 JSON object with a nonempty `displayName` (up to 128 characters).
The other fields are optional:

| Fields | Meaning |
| --- | --- |
| `description`, `instructions` | List description and standing agent instructions |
| `chatProviderId`, `chatModelId`, `chatModelSettingsJson` | Chat binding and provider settings |
| `embeddingProviderId`, `embeddingModelId` | Embedding binding |
| `capabilities` | Up to 128 entries with `kind`, `capabilityId` and optional `sourceId` |
| `behaviorLoopId`, `behaviorLoopSourceId`, `behaviorLoopSettingsJson` | Behavior loop selection and settings |

Settings fields ending in `Json` contain a JSON object encoded as a string.
Use the editor to obtain the identifiers and settings supported by installed
packages. Keep keys, tokens and other secrets out of every field. The file
cannot set profile identity, internal status, workspace bindings or permission
grants. Duplicate and unknown properties are rejected.

## Share a subagent

Open **Subagents → + Workspace** or save a file such as
`.sunder/subagents/scout.json` in the project's default host folder:

```json
{
  "displayName": "Scout",
  "description": "Trace gameplay code and report where it is used.",
  "instructions": "Give file and line references. Flag anything you could not verify."
}
```

Open **Subagents** and choose **Scout** under **Workspace**. Review the
instructions, model and capabilities in the same editor you use for global
subagents. **Save** approves this version for the current workspace. A description
is required for delegation and can contain up to 2,048 characters. The optional
`chatProviderId`, `chatModelId`, `chatModelSettingsJson` and `capabilities`
fields work as above. Leave out the chat binding to inherit the parent's model.
Subagent files cannot set a behavior loop, an embedding override or nested
subagent assignments.

To use Scout, select it in the parent agent's capabilities with a behavior loop
that supports delegation. The parent can then delegate work in this workspace.
When both files are in the project, the agent file records the assignment as
`{"kind":"subagent","capabilityId":"workspace:scout","sourceId":"younics.ai.agent.subagents"}`.
This points to `scout.json` in the same checkout. Each user reviews and approves
both files locally. A global parent stores the assignment for this workspace only.

The chat picker only lists agents. Global subagents stay in the Subagents
package's own local storage. Switching projects leaves them available.

## Location and trust

- Sunder reads direct children of `.sunder/agents` and `.sunder/subagents` under the workspace's
  default **host** folder, even for Docker. Without a marked default, the
  first folder in workspace order is used. Opening Agents does not create
  directories. Application-wide agents remain in the local Agent database.
- Use lowercase names such as `reviewer.json` or `build-helper.json`. The stem
  is 1–64 ASCII letters, digits, hyphens or underscores and starts with a
  letter or digit. Avoid reserved device names. Each file can be up to 64 KiB.
  Keep at most 32 `.json` files and 256 total entries in each directory. If
  the encoded profiles exceed the editor response limit, the list displays
  a warning so you can reduce file sizes.
  Use regular files with one link. Links and reparse points along the path
  are rejected.
- A profile's identity includes the workspace, the configured folder and
  the filename. Changing the display name preserves that identity. Moving
  the file or changing the workspace folder can require a fresh approval.
- Enabling a file approves the exact file bytes for that identity. The approval
  is stored separately in the owning package's local storage. A checkout cannot carry it to
  another user. An externally edited file becomes unavailable for new runs
  until reviewed. Reopen Agents or Subagents to refresh the file list. If the file changes
  while you review it, review the new contents before enabling it.
- Files created or saved in the editor are approved as part of that action.
  As with global agents, Sunder includes approved instructions as standing
  instructions in the user context. Tool use remains subject to the current permission settings, including
  **Unrestricted Mode**, and the execution target's checks. Editing a file
  does not stop a process that is already running.
- A package needs a separate grant to queue or steer messages in a session.
  Saving changed settings, enabling an edited file or deleting the agent
  revokes these grants and cancels pending package messages for that agent.
  A changed or missing file also blocks new package input and delivery of
  previously queued package input. Review access again before restoring it.
