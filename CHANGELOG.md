# Changelog

## 2.1.0

- Give an import or delivery folder a workspace-scoped name with one Windows confirmation. Use the name across clients, list permissions with `clip_status`, and revoke them with `agentclip roots remove`. Named file references check their original grant on every use.
- The setup prompt checks the published, installed and live application versions independently. `agentclip version-check PUBLISHED [LIVE]` reports upgrade and reconnection states. Setup reports how it selected the workspace. The MCP contract remains version 2.

## 2.0.0

- Folder delivery verifies and pins the destination's ancestry before creating subfolders, including when an approved root contains the private vault.
- Delivery contract 2 replaces the per-file `replaced` boolean with `outcome`. It reports `created` or `delivered_after_collision` from the publishing rename operations.

## 1.2.0

- `clip_deliver` writes a saved file or image clip into a folder under a delivery root, such as a Unity project's Assets folder. Configure roots with `deliver_roots` or `--deliver-root`. Files are written under a temporary name and renamed into place. An existing name is kept unless `if_exists:"replace"` is set, and a replacement keeps the destination path. Receipts list each file's size and SHA-256.
- `clip_list({"slot":"name"})` lists a slot's retained versions with `bound_at`, `unbound_at` and `current`. Restore a version with `from_id` and `replace:true`. History uses an additional table and keeps schema version 1, so 1.0.x and 1.1.0 clients can share the vault.
- `clip_status` capabilities include `delivery` and `slot_history`. Its policy reports the delivery root count.
- Windows CI builds, tests and publishes the release ZIP and its checksum when a version tag is pushed.

## 1.1.0

- Save to an existing slot in one call with `replace:true`. Use `if_current` when a writer needs to guard a concurrent edit. Purge a slot’s last binding and capture together with `purge:true`.
- Tool schemas describe source combinations and accept null for optional fields. Invalid input names the field. Search pages report how many candidates were inspected.
- `serve --profile lite` exposes save, stage and list for GUI agents. Optional source-app metadata records the Windows clipboard owner and window class.
- The vault uses SQLite WAL. Native parsers accept allocation slack after valid terminators. Protected sources return the Windows privacy marker responsible.
- Windows Imaging Component handles PNGs directly. The portable release trims unused .NET code. A stable per-user launcher supports upgrades from the 1.0.0 installer and keeps runtime binaries off PATH.
- Added model-driven GUI benchmarks, Excel marker observations, Java and Electron clipboard tests, upgrade checks and hosted native CI.

## 1.0.0

Initial Windows x64 release with six MCP tools, DPAPI-protected named slots, optional history, text and HTML capture, image staging, Explorer references and frozen file snapshots. [Release](https://github.com/ehwwpk/AgentClipboard/releases/tag/v1.0.0)
