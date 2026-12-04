# AgentClipboard for Windows

Give a Windows desktop agent named clipboard slots. Copy text, images or files once and paste them by name after another app changes the clipboard or the source closes.

<a name="give-this-to-your-agent"></a>

## Agent setup

```text
Set up AgentClipboard for this Windows 11 x64 user. Read tag_name from https://api.github.com/repos/ehwwpk/AgentClipboard/releases/latest and remove its leading v. Read the installed version with --version from the registered launcher. Call mcp__agentclipboard__clip_status (clip_status) with empty arguments in this host for the live version.

If the install is missing or older, use the pinned PowerShell command at https://github.com/ehwwpk/AgentClipboard#quick-install and preserve the workspace. If the client is unregistered, run setup. If the live version differs from the installed version, reconnect this client and call clip_status again. Compare exact app versions even when contract_version matches. Report published_version, installed_version, live_version, contract_version, workspace and clipboard_available as JSON. Use null for any observation you could not make.
```

## Quick install

<!-- release-installer:start -->
```powershell
& ([scriptblock]::Create((Invoke-RestMethod 'https://raw.githubusercontent.com/ehwwpk/AgentClipboard/766709ded394dc2fb6d7609a5deda4dc8eeed780/install.ps1')))
```

Run this once in Windows PowerShell 5.1 or PowerShell 7 on Windows 11 x64. Setup verifies the release ZIP, registers AgentClipboard with the Codex and Claude clients it finds and installs a local Ollama command. Each client uses the same seven tools, slot names and workspace.

The installer prints a result for each client. New registrations inherit a recognized workspace and data directory, or start in `default`. Choose `-Workspace shared` to create another group. To upgrade a managed installation, run the new release’s command and reconnect. [Review the pinned installer](https://github.com/ehwwpk/AgentClipboard/blob/766709ded394dc2fb6d7609a5deda4dc8eeed780/install.ps1) · [Windows ZIP and SHA-256](https://github.com/ehwwpk/AgentClipboard/releases/tag/v2.1.0)
<!-- release-installer:end -->

Setup reports how it selected the workspace. To compare a published version with the version observed by this chat, run `agentclip version-check 2.1.0 2.0.0`, substituting the two observations. The command reads its own installed version and works offline. Omitting the live version reports an unverified connection.

**Excel.** Agents can stage tab-separated values and paste rectangular ranges. Excel 16.0 build 20625 explicitly marked its native formula-range copy private. AgentClipboard honors that marker. Use the workbook API to move formulas, styles or a protected source range. [Excel verification](evidence/v1.1.0/interop-excel.json)

![A named caption survives a second copy and lands in two fields in Edge](docs/slot-demo.gif)

In five paired Codex trials, nine verified pastes of text, images and files took **three source visits with slots, nine with ordinary copy/paste**. Median times were 15.67 s and 11.80 s respectively. The benchmark driver could reach each source in a single call. Use slots when a source is transient, costly to reopen or shared between agents. For a single accessible source and destination, ordinary copy/paste took fewer calls. [Trial data, tool calls and tokens](evidence/v1.1.0/README.md#codex-benchmark)

When two separate agents handed off an image after the source closed, an easy PNG export verified 3/3 pastes in a median 18.17 s. Named slots verified 2/3 in 25.38 s. One receiver skipped staging. When using a slot, wait for the successful `clip_stage` receipt before pressing Paste and check what arrived. [2.1 handoff timings, tokens and failures](evidence/v2.1.0/README.md)

### First check by client

| Where you use it | First check |
| --- | --- |
| **Codex CLI or desktop** | Open a new local chat. Ask “Use `clip_status` and tell me the workspace.” |
| **Claude Code** | Start a new session. Open `/mcp` to see `agentclipboard`, then ask the same question. Setup uses Claude’s user scope. |
| **Claude Desktop on Windows** | Fully quit and reopen the app. In a new chat, ask the same question. The installer adds the server to the desktop JSON configuration. |
| **Ollama directly** | Start Ollama with a local model that supports tools. In PowerShell run the command below. |
| **Another local MCP client** | Copy the stdio command and arguments from the `McpConfig` file printed by setup. Reload the client’s tools and call `clip_status`. |
| **Shell-only agent** | Run the installed executable with `doctor --json` and the configured workspace and data directory. Report this as a CLI check. A remote-only session needs a process on the Windows desktop to reach its clipboard. |

```powershell
agentclip-ollama -Model qwen3:0.6b -Prompt 'Use clip_status and tell me the workspace.'
```

`ollama list` shows your installed models. If you want the small model used in verification, run `ollama pull qwen3:0.6b` once. For automation, `-Json` returns the answer and the actual tool calls. Check that the expected call has `ok: true` before treating an action as complete. `-Stdin` accepts a UTF-8 prompt from another process. The adapter reads instructions and JSON schemas from the running MCP server on every invocation and sends tool receipts back to the model through Ollama’s local API. A Claude Code session using Ollama as its model provider can use the Claude Code registration directly. [Ollama tool calling](https://docs.ollama.com/capabilities/tool-calling) · [Claude Code with Ollama](https://docs.ollama.com/integrations/claude-code) · [Claude Code MCP](https://code.claude.com/docs/en/mcp)

Use the tool receipt when an agent summarizes its answer in prose. For a quick save/read check, have it save a unique made-up phrase with `clip_save({"text":"..."})`, read the returned `id` with `clip_read({"ref":"<id>","view":"text"})`, compare the text exactly, then remove that ID with `clip_drop({"ref":"<id>"})`. This checks storage and retrieval while preserving the current Windows clipboard and existing named slots.

Try a handoff across two clients. In the first, ask “Save the text `Copper 17` in slot `handoff`.” In the second, ask “Read the text in slot `handoff`.” To paste it, ask the second client to stage `handoff` as text, focus an empty text field, press Ctrl+V and verify the characters. Both clients need the same Windows account, workspace and data directory. Clipboard staging and pasting also require the same window station. [Cross-client verification](evidence/v1.1.0/upgrade-clients.json)

## Save and paste by name

Copy an item once and give it a name. Call `clip_save` immediately after Copy. When you need it again, focus the destination, call `clip_stage`, then Paste. A **slot** is a name such as `stone_albedo`. A **clip ID** identifies an immutable capture. Both survive restarting the agent.

```text
UI: Copy Image on the first texture
clip_save({"slot":"stone_albedo"})
UI: Copy the second texture
clip_save({"slot":"stone_normal"})
UI: Ctrl+C on the selected prompt
clip_save({"slot":"generation_prompt"})
UI: Ctrl+C on two selected files in Explorer
clip_save({"slot":"mesh_files"})
UI: Focus the destination image field
clip_stage({"ref":"stone_albedo"})
UI: Ctrl+V and verify the image appeared
```

To paste the meshes, focus the receiving folder, stage `mesh_files` and paste. Stage the same texture again before each later paste. Check the destination's pixels, text or copied files. A staging receipt confirms the Windows write. Dimensions and file counts help identify captures. If two textures are hard to distinguish, request `clip_read({"ref":"stone_albedo","view":"thumbnail"})`. The ordinary path sends only metadata to the agent.

## Installation options

The installer appends `%LOCALAPPDATA%\Programs\AgentClipboard\bin` to your user PATH. The version-independent launcher points new sessions at the active release. Upgrades recognize registrations from the 1.0.0 installer and preserve their workspace and vault. Custom registrations keep their existing command and setup reports them. The executable is unsigned. The installer verifies the SHA-256 of the roughly 12.5 MB ZIP, including its Ollama adapter.

From a source checkout, run the following in Windows PowerShell 5.1 or PowerShell 7.

```powershell
.\install.ps1
```

- To select clients, append `-Clients ClaudeCode,Ollama` or any combination of `Codex`, `ClaudeCode`, `ClaudeDesktop` and `Ollama`. Rerun setup after installing another client. `-DataDirectory 'D:\AgentClipboard'` selects a shared vault for newly configured clients.
- For offline installation, use the matching installer and `-Archive .\AgentClipboard-2.1.0-win-x64.zip`. For the executable alone, use `-NoRegister`. Use `-NoPath` to launch installed commands by absolute path.
- The generated stdio configuration lives in `clients\agentclipboard.mcp.json` under the installation directory. Standalone Ollama UIs manage their own tool connections. Codex may show `enabled` together with `Auth Unsupported` for local stdio. [Installer source](install.ps1) · [Local MCP clients](https://modelcontextprotocol.io/docs/develop/connect-local-servers)

### Manual extraction and registration

Use Windows 11 x64 and run the MCP client under the same signed-in Windows user and desktop as the applications it controls. Put the release ZIP and its matching `.sha256` file in the same directory. Run in PowerShell from that directory.

```powershell
$zip = Get-Item '.\AgentClipboard-2.1.0-win-x64.zip'
$expected = ((Get-Content "$($zip.FullName).sha256" -Raw).Trim() -split '\s+')[0]
if ((Get-FileHash $zip.FullName -Algorithm SHA256).Hash -ne $expected) { throw 'ZIP checksum mismatch' }
Expand-Archive -LiteralPath $zip.FullName -DestinationPath .
$agentClipExe = (Resolve-Path '.\AgentClipboard\agentclip.exe').Path
& $agentClipExe doctor
$client = Get-Command codex -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$codexCli = if ($client) { $client.Source } else { Join-Path (Get-AppxPackage OpenAI.Codex).InstallLocation 'app\resources\codex.exe' }
& $codexCli mcp add agentclipboard -- $agentClipExe serve
& $codexCli mcp get agentclipboard --json
```

The registered server name can prefix tools, for example `mcp__agentclipboard__clip_save`. The executable includes its .NET runtime and dependencies. Installation and normal use work without administrator rights.

### Pair the actual UI driver

Pair AgentClipboard with the desktop driver you already use, such as Windows-MCP. The driver selects the source, presses Copy, focuses the destination and presses Paste. AgentClipboard saves the selection and restores it on demand. The standalone Ollama command can save and stage. A host with desktop controls can also perform the keystrokes. [Windows-MCP](https://github.com/CursorTouch/Windows-MCP)

1. Call `clip_status({})` and keep its `sequence`. In a disposable text field, enter a unique phrase such as `pair-<fresh UUID>-石`, select all, and Copy with the intended UI driver.
2. Call `clip_save` with a fresh disposable `slot`, the observed `after_sequence`, and `expect_kind:"text"`. Use `clip_read` with `view:"text"` to compare the phrase.
3. Copy a different phrase. Focus a second empty field, stage the first slot, and Paste. Compare the entire result. Clean up with `clip_drop({"ref":"<test-slot>","purge":true})`.

This two-way check detects clipboard isolation in browsers, remote sessions or virtual machines. An agent controlling a cloud browser needs a driver operating the same desktop as the local server. For a destination offering a file picker, supply the local path when it is already known. Type directly into a normal text input when that completes the task.

### PowerShell without MCP

```powershell
# Run immediately after Copy.
& $agentClipExe save stone_albedo
# Focus the receiving application, stage, then use its Paste command.
& $agentClipExe stage stone_albedo
# Direct text goes into storage without changing the Windows clipboard.
'{"slot":"caption","text":"Stone study"}' | & $agentClipExe call clip_save
```

`call <tool>` reads one UTF-8 JSON object. Receipts go to stdout. An unsuccessful command exits with status 1. The thumbnail form returns one image block. `serve` reserves stdout for MCP. For other clients see [the example stdio configuration](examples/stdio.json).

### Equivalent Codex configuration

Use the actual absolute extraction path.

```toml
[mcp_servers.agentclipboard]
command = 'C:\Tools\AgentClipboard\agentclip.exe'
args = ["serve"]
```

## Seven tools

| Tool | Common call | Result |
| --- | --- | --- |
| `clip_save` | `{"slot":"stone_albedo"}` | Captures supported clipboard formats. An unnamed save returns an ID. |
| `clip_stage` | `{"ref":"mesh_files","as":"files"}` | Publishes the supported bundle or a selected kind. Returns actual formats and an observation when available. |
| `clip_deliver` | `{"ref":"mesh_files","folder":"C:\\Game\\Assets\\Stone"}` | Writes a saved file or image clip into a folder under a delivery root. Returns names, sizes and SHA-256 hashes. |
| `clip_list` | `{"prefix":"stone","scope":"named"}` | Lists labels, IDs, sizes and kinds. Search and pagination are optional. `{"slot":"stone_albedo"}` lists that name's versions. |
| `clip_read` | `{"ref":"generation_prompt","view":"text","offset":0,"limit":256}` | Returns the requested preview. The default view shows metadata. |
| `clip_drop` | `{"ref":"stone_normal"}` | Detaches the name and returns the ID. Dropping an unbound ID deletes the stored clip. |
| `clip_status` | `{}` | Reports workspace, limits, vault usage, clipboard sequence and watcher state. |

**Update a slot in one call.** Use `clip_save({"slot":"caption","text":"New caption","replace":true})` to create or replace deliberately. An existing binding is protected by default. For two agents editing the same slot, pass its last observed ID as `if_current`. A changed binding returns `slot_conflict` before capture when visible at preflight and is rechecked at commit. A replacement receipt includes `previous_id`. Add a second name with `clip_save({"slot":"backup","from_id":"<clip ID>"})`.

**Version history.** `clip_list({"slot":"caption"})` lists the clips bound to a name, newest first, with `bound_at`, `unbound_at` and `current`. Restore one with `clip_save({"slot":"caption","from_id":"<clip ID>","replace":true})`. Replaced versions follow history retention, so they remain for `history_days` within `max_history_entries`. A binding made by a 1.1.0 or earlier client sharing the vault appears once this release displaces it, without `bound_at`.

**Clean up and search.** `clip_drop({"ref":"caption","purge":true})` removes the name and deletes its current capture if it has no other names. Former versions follow history retention. Filtered search returns `scanned`, `candidates` and `search_complete`. Follow `next_cursor` to finish a partial search. Optional fields accept JSON null. An `invalid_argument` receipt names the field and the rule.

**Three-tool profile.** For a small model driving a GUI, launch `agentclip serve --profile lite`. It gets only `clip_save({"slot":"name"})`, `clip_stage({"ref":"name"})` and `clip_list({})`. Saving the same name replaces its binding. The installer uses the full seven-tool profile so the setup prompt can call `clip_status`.

**Copy timing.** Observe `clip_status` before pressing Copy. Pass `after_sequence` and optionally `wait_ms` or `expect_kind` to the save. A changed sequence means some application wrote to this station. Check the receipt before advancing to the next source. An optional `if_sequence` on stage protects against overwriting a newly changed clipboard. No process reserves a future paste.

**Retrying.** Add a unique `request_id` to a save before sending it. Repeat the exact arguments after a lost reply. For 24 hours the service returns the original receipt, with replay and current availability information. Changing an argument requires a fresh key.

**Files and pixels.** Copying a PNG in Explorer produces files. “Copy image” in a browser normally produces pixels. Reference clips use the current contents at each path. An edited source therefore yields the edited file. A missing reference fails before staging. Explicit snapshots freeze file bytes. Their materialized copies exist in plaintext in the private vault staging directory for at least 24 hours after staging. Read file names with `view:"files"`. Add `full_paths:true` only for a reference clip when paths are needed.

### Models and desktop spreadsheets

- **3D exports.** Copy the model and its companion files in Explorer. Save with `file_mode:"snapshot"` under an allowed root, stage into a destination folder, then import through the editor. The test generates its own tetrahedron OBJ and MTL in a temporary folder. After both originals were deleted, Explorer restored both files byte-for-byte. A fresh Unity 6000.3.8f1 project and Blender 4.5.9 LTS each imported four vertex positions, four triangles and the named material. To skip the Explorer paste, deliver the saved files straight into the project with `clip_deliver`. Bundle nested textures and dependencies in an archive when folder structure matters. Unity Hierarchy objects, components and ZBrush SubTools use application-specific workflows. ZBrush itself is untested. [3D test source](tests/interop/models.py) · [Model import receipts](evidence/v1.1.0/interop-models.json)
- **Spreadsheet values.** Save a block with `clip_save({"slot":"prices","text":"Item\tQty\r\nStone\t2"})`. Select the upper-left destination cell, call `clip_stage({"ref":"prices","as":"text"})`, paste and read back the target range. A 3 × 3 block landed correctly in two Excel ranges. Excel preserved a leading-zero ID in a Text-formatted cell and converted a second ID in a General cell to a number. Preformat identifier columns as Text. Excel marked a copied formula range as protected in this test. For formulas, formatting, validation or multi-sheet edits, use the workbook API. [Excel checks and timings](evidence/v1.1.0/interop-excel.json)

### Optional trusted import root

Explorer reference capture works out of the box. Direct file inputs, image imports and file snapshots use an approved import folder. For an explicit file or image, an agent can request Windows confirmation with `approve_as`. An operator can also supply `--allow-root` at launch.

```powershell
# Choose an existing local folder containing the exports you want to import.
$imports = (Resolve-Path 'C:\Art Imports').Path
& $codexCli mcp add agentclipboard -- $agentClipExe serve --allow-root $imports
@{slot='mesh_archive';files=@((Join-Path $imports 'stone.fbx'));file_mode='snapshot'} |
    ConvertTo-Json -Compress | & $agentClipExe call clip_save --allow-root "$imports"
```

Use `image_path` with a PNG to import pixels. An Explorer snapshot uses `{"slot":"mesh_archive","file_mode":"snapshot"}` immediately after Copy. Directories can be referenced. Snapshots require regular local files. The file manager rejects network drives, UNC and device paths, alternate streams, SUBST drives, reparse points and offline/recall files. Normal drive-letter paths and local `\\?\C:\...` file paths are supported. Source files and their original names stay intact.

### Optional delivery root

`clip_deliver` writes a saved clip into an approved folder without the clipboard or Explorer. For a first delivery, pass the existing absolute folder and `"approve_as":"unity-art"` in the same call. Windows shows the resolved folder, workspace and permission. Clicking **Yes** saves the grant and continues delivery. Next time, any client in that workspace and vault can use `{"ref":"stone","folder":"@unity-art"}`. Use `@unity-art/Textures` for a subfolder. New folders require `create_folders:true`.

To import, add `approve_as` to a save with explicit files in one existing folder or one `image_path`. Subsequent saves can use `@sources/stone.obj`. Import and delivery are separate grants. `clip_status` lists their names and permissions. At the command line, use `agentclip roots allow deliver unity-art "C:\Projects\Game\Assets" --workspace art`, `agentclip roots list --workspace art` or `agentclip roots remove deliver unity-art --workspace art`. The allow command opens the same Windows dialog. Revocation applies to new operations and future uses of saved named-folder references. Existing snapshots retain the bytes already saved.

These permissions govern AgentClipboard. Other programs running as the Windows user retain that account's access. For an administrator-managed setup, roots in the vault's `config.json` apply across its workspaces, or pass `--deliver-root` at launch.

```json
{ "version": 1, "deliver_roots": ["C:\\Projects\\Game\\Assets"] }
```

```text
clip_save({"slot":"stone"})                                after Ctrl+C on stone.fbx and its textures in Explorer
clip_deliver({"ref":"stone","folder":"C:\\Projects\\Game\\Assets\\Stone","create_folders":true})
clip_deliver({"ref":"stone_albedo","folder":"C:\\Projects\\Game\\Assets\\Stone","name":"stone_albedo.png"})
```

File clips deliver each file under its saved name. A snapshot delivers its frozen bytes and a reference delivers the file's current bytes. An image clip delivers its retained PNG under the `.png` name you pass. Text and HTML clips are not delivered. An existing name fails with `destination_exists` unless `if_exists:"replace"` is set. Each file is written under a temporary `.agentclip-*.tmp` name, which Unity and most importers ignore, then renamed into place, so watchers never see a partial file. Replacing keeps the destination path, so Unity keeps the asset's `.meta` GUID and its references. If a later file in a multi-file delivery fails, the error lists the files already `delivered`. Junctions, symbolic links, dot segments and the private vault are refused.

Check each file's name, size and SHA-256 in the receipt. With `contract_version:"2"`, its `outcome` is `created` when the file claimed a free name, or `delivered_after_collision` when an occupied name triggered an authorized second rename that succeeded. [Delivery contract](docs/contract.md)

## History, privacy and removal

Named slots persist. Unnamed captures, detached versions and watcher items default to seven days and 200 entries per workspace. For an opt-in history, run `agentclip watch` in a separate terminal. Stop it with Ctrl+C. One watcher can own a Windows logon/session. It records allowed clipboard changes on a best-effort basis. A rapid series of copies can be coalesced.

Payloads, paths, file names and request receipts use Windows current-user DPAPI. Workspace and slot names, sizes, kinds, dimensions and timestamps are visible local metadata. An application running as you can access your clipboard and may be able to decrypt your vault. History opt-outs block both explicit and automatic capture. Staged items carry Windows history and cloud opt-outs. A saved ID is the supported way to alias a staged clip. Logical deletion does not guarantee forensic erasure.

To include the source application in receipts, set `record_source_app` to `true` in the vault’s `config.json`. Captures can then record the clipboard owner’s process name and window class. This is an advisory clue. Window titles and document paths are excluded from provenance.

Remove a Codex registration with `codex mcp remove agentclipboard`. For Claude Code, use `claude mcp remove --scope user agentclipboard`. For Claude Desktop, quit and remove `agentclipboard` from `mcpServers` in its configuration. Stop the watcher and close clients. Remove the installation’s `bin` directory from your user PATH, then remove the program directory. The separate data directory at `%LOCALAPPDATA%\AgentClipboard` (or your custom `--data-dir`) contains saved items and staged file copies. Allow outstanding pastes and file leases to finish before deleting that data.

Project resources include the [tool contract](docs/contract.md), [release evidence](evidence/v2.1.0/README.md), [changelog](CHANGELOG.md), [contributor guide](CONTRIBUTING.md), [build instructions](docs/development.md) and [third-party notices](THIRD_PARTY_NOTICES.md).

