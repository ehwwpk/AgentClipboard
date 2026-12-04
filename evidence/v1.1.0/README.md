# Windows 1.1.0 verification

The release suite checks the extracted ZIP on Windows with temporary vaults and a separate window station. [Release hashes](release.json) · [Native formats](native.json) · [MCP contract](contract.json) · [Storage](storage.json) · [File and snapshot checks](files.json) · [Desktop destinations](desktop.json)

The Windows ZIP shrank from 67,522,839 to 12,454,308 bytes (81.6%). It contains 110 files, including 78 inventoried runtime files. The binary inventory identifies 52 assemblies rewritten by ILLink with both their input and output hashes. [Inventory and CycloneDX validation](inventory-schema.json)

GitHub built the application from its release source commit and ran the storage, native Windows clipboard, MCP contract and local adapter suites on a hosted Windows runner. The separate workstation release checks also exercised an ordinary user token, Office, Edge, Unity and Blender. [Hosted source checks](https://github.com/ehwwpk/AgentClipboard/actions/runs/47261953990)

A fresh Windows PowerShell 5.1 client downloaded the public installer and ZIP, registered the local clients, and verified a native paste. An anonymous download independently matched the ZIP to its checksum and immutable installer. A separate GitHub Actions job downloads those same public assets for its Windows tests. [Public install](public-install.json) · [Download verification](public-release.json) · [Hosted public ZIP checks](https://github.com/ehwwpk/AgentClipboard/actions/runs/47262826561)

## Codex benchmark

Codex CLI 0.173.0-alpha.4.1 drove real Windows text, Edge image and Explorer file destinations with `gpt-6.2-sol`. Each trial had a fresh fixture and one user prompt. Five paired trials per scenario alternated which route went first. Every intended paste was checked independently at the destination. This measured the full six-tool workflow in a 1.1.0 development build. The raw record identifies the exact managed assembly. [All 20 trials](model-trials.json) · [Reproduction script](../../tests/desktop/model_benchmark.py)

| Scenario and route | Source revisits | Tool calls | Seconds | Input tokens (includes cached) | Cached input | Output tokens |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Nine pastes, ordinary | 6 | 18 | 11.80 | 47,096 | 43,648 | 171 |
| Nine pastes, named slots | 0 | 24 | 15.67 | 51,865 | 44,672 | 297 |
| Single paste, ordinary | 0 | 2 | 9.81 | 62,131 | 56,576 | 125 |
| Single paste, named slot | 0 | 4 | 33.80 | 99,603 | 94,720 | 211 |

A fresh run on the exact trimmed release binary repeated both routes for both scenarios. All four trials passed, including 20 verified pastes. The nine-paste slot route again used 24 calls and revisited zero sources. [Release-binary model receipts](release-model-smoke.json)

Entries are per-trial medians. Both routes completed all 10 trials, 50 destination pastes each, with zero recorded failed tool calls or incorrect pastes. All trials completed in one client turn. Provider inference rounds are unavailable in this trace. One desktop tool could acquire any source without screenshot reasoning. This setup demonstrates source reuse and measures its extra calls. It does not estimate how much time an agent would spend finding a closed tab, reconstructing a selection or navigating another desktop.

For agents that only need the current clipboard, Windows-MCP includes clipboard reads and writes alongside the desktop controls. Raycast exposes search of existing Windows clipboard history, and Paste lets agents search history and organize pinboards. With AgentClipboard, the agent names an item while working, stages the same item later and checks the receiving application. [Windows-MCP](https://github.com/CursorTouch/Windows-MCP) · [Raycast MCP for Windows](https://www.raycast.com/changelog/windows/2-13) · [Paste MCP](https://pasteapp.io/updates)

## Application checks

- Excel 16.0 build 20625 advertised `ExcludeClipboardContentFromMonitorProcessing` on a copied formula range. A separate native observer inspected the marker and the server returned `protected_clip`. Agent-generated 3 × 3 TSV pasted correctly twice. [Excel receipt](interop-excel.json)
- A Java AWT producer and VS Code’s Electron clipboard each supplied Unicode text. After a different clipboard write, the staged original pasted into a native edit control. [Producer receipts](producers.json)
- A 1.0.0-to-1.1.0 upgrade retained the same saved ID and vault. The tested Codex and Claude Code clients each discovered all six tools, the Claude Desktop JSON configuration retained its other entries, and Qwen3 ran through both Claude Code and the local Ollama adapter. A native text receiver confirmed the model-staged paste. [Upgrade and client receipts](upgrade-clients.json)
- Exported 3D files use ordinary snapshot and Explorer paste semantics. The fixture generated its own OBJ and MTL and imported both into fresh Blender and Unity scenes. Both editors reported four vertices, four triangles and the expected material. [Model import checks](interop-models.json)
- RDP clipboard redirection and native ZBrush object transfer have no verified result. The release targets a local Windows 11 x64 session.
