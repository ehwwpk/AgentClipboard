# AgentClipboard 1.0.0 release verification

December 3, 2026. The portable Windows x64 ZIP was built from a fresh local Git checkout of `2b562526e310015ade5ac69fcb64f16ad128882d`. That commit is embedded in the managed assembly's product version. The verification runner checked the archive checksum, extracted it into a new directory containing spaces, and ran the published executable. The local Git repository contains subsequent independent test results and build-script refinements.

| Artifact | Identity |
| --- | --- |
| `AgentClipboard-1.0.0-win-x64.zip` | 67,522,839 bytes, unsigned |
| ZIP SHA-256 | `ea94ccb5eb6379790e1b0ced32cfc041e1dc7bf57fb2d0bc7e41e7f332dd2d27` |
| `agentclip.exe` SHA-256 | `d3e1d6ffe1866b712853c21ca925eec02c09747230a59e9dfa2022aa78beb53e` |
| `agentclip.dll` SHA-256 | `40f4cdf43d69dff62bd5d8c9ec82c79eadb55cf3b621cd145614f376ff982360` |

Windows 11 Home x64 build 26200 ran on an Intel Core Ultra 9 275HX. The build used .NET SDK 10.0.404, runtime 10.0.15, official C# MCP SDK 2.4.0, Microsoft.Data.Sqlite 10.0.15 and SQLitePCLRaw 2.1.14 with embedded SQLite 3.54.0. Drivers included headed Edge 158.0.4370.45, Python 3.12.10, pywin32 311, Pillow 12.2.0 and official Python MCP 1.27.1. The application ran with a medium-integrity, non-elevated token. Child tests loaded the CLR from beside the executable with only Windows System32 on PATH. [Release identity](release.json) · [Dependency audit](dependency-audit.json)

## Executed gates

| Gate | Status | Observations |
| --- | --- | --- |
| Public MCP contract | **Passed, 30 checks** | Independent SDK session, six tools, both result representations and a real PNG thumbnail. The setup save/read check preserved the native clipboard. Covered 2026-07-28 discovery, 2025-11-25 SDK negotiation, a 2025-03-26 handshake, cancellation and clean EOF. [Receipts](contract.json) |
| Codex onboarding | **Passed, 7 checks** | Codex CLI 0.173.0-alpha.4.1 registered, listed and removed the executable in a new temporary profile. Local app-server discovery returned all six live tools. Zero model calls. [Receipts](contract-codex.json) |
| Cross-process storage | **Passed, 38 checks** | First migration, multiple writers, guarded replacement, retries, private workspace IDs, Unicode paging, search, protected data, quota, expiry, key failure and future schema. [Receipts](storage.json) |
| Storage fault injection | **Passed, 14 checks** | Source-linked fault suite killed a writer during migration and save, forced SQLite full-disk behavior and checked rollback. Watcher ownership survived transient database contention. [Receipts](storage-faults.json) |
| Native Windows clipboard | **Passed, 76 checks** | Independent producer and reader, real delayed rendering, privacy markers, 4K PNG, DIB orientation/padding/alpha, device-dependent bitmap, mixed HTML/text, strict capture and foreground watcher events. [Receipts and pixel hashes](native.json) |
| Windows worker fault injection | **Passed, 24 checks** | Guard expiry, cancellation, policy-marker failure, incomplete publication, stale sequence, and USER/GDI/handle counts across repeated owner lifetimes. [Receipts](worker-faults.json) |
| File handoff | **Passed, 37 checks** | Unicode names, ordered drops, duplicate basenames, cut-to-copy conversion, changed/missing sources, snapshot recovery, path restrictions, active leases, process death and restart. [Receipts](files.json) |
| File fault injection | **Passed, 13 checks** | Mid-write storage failure, no clipboard change after failed preflight, actual disk-space probe, staging ACL validation and concurrent lease fencing. [Receipts](file-faults.json) |
| Actual Windows UI handoff | **Passed, 5 confirmed pastes** | Native EDIT control, headed Edge trusted paste event and Explorer's real IExplorerBrowser shell folder view on a private Windows desktop. Includes a fresh server process. [Destination hashes](desktop.json) |
| Runtime isolation | **Passed, 6 checks** | Windows verified an AppContainer token with zero network capabilities. Offline startup and discovery succeeded, all six tools appeared, local runtime modules loaded and the disposable profile was removed. The separate direct-save probe returned `vault_unavailable` under this restricted token. [Receipts](portable.json) |
| SBOM and license inventory | **Passed, 9 checks** | Official CycloneDX 1.5 schema validation, 28 components plus the application, 416 runtime file hashes and 18 upstream license/notice texts. The ZIP contains the inventory, SBOM and Windows binary-specific license exceptions. [Receipts](sbom-validation.json) |

The release runner exited successfully. The counted verification suites above completed 253 assertions with zero failed assertions. The five desktop pastes and benchmark trials are counted separately. The standard-user contract run sampled the server's sockets 178 times and observed zero endpoints. Sampling cannot establish a packet trace between observations. [Integrated run](release.json) · [Network observations](contract.json)

## What arrived

The driver collected pixels in the headed browser, text in a Windows edit control and two selected files in an Explorer folder view. It saved all three by name and overwrote the OS clipboard with unrelated text. The receiving controls then pasted **files → image → text → image**, followed by the image again after process restart.

- The receiving Explorer view created two copies. Their SHA-256 values were `39e89b6cb745cc28784de489c3068a74cf0d5bf47919d0312323986ef170d9db` and `014ecaea1b378900f1212898c6ddb01565d81af1d0ef78df5e28d46e9caf7cfc`.
- All three browser pastes had trusted paste events and matching 3 × 2 RGBA pixels. The decoded SHA-256 was `affe35fecb58d496d015dddb0dd7f1d7883c4ceee41a461a9c3ea73560461467`. Separate native tests compared both advertised recipient formats and the retained original PNG, including a 4K fixture.
- The native edit control received the complete 34-scalar string, including CJK, emoji, CRLF, a tab and trailing spaces. UTF-8 SHA-256 was `568f8618ef13a8fd8817e59f44e141598af12cd0dd0e0559195d71cce76c31d0`.

## Paired driver benchmark

Each scenario had a warmup per route followed by five paired trials. Route order alternated. Both routes used the same sources, receivers and driver. Times include capture/stage calls, focus and destination verification. GUI calls count browser-protocol commands and dispatches to the native UI thread. Clipboard tool response bytes measure the actual JSON-RPC bytes returned to the fixture. The compact text column counts the client-visible UTF-8 fallback. Each save and stage returned metadata only.

| Scenario and route | Median ms | Source visits / revisits | Focus changes | GUI calls | Clipboard MCP calls | Wire bytes / compact text bytes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Nine pastes, ordinary Copy/Paste | 381.94 | 9 / 6 | 18 | 79 | 0 | 0 / 0 |
| Nine pastes, named slots | 327.61 | 3 / 0 | 12 | 55 | 12 | 11,050 / 3,858 |
| Single text paste, ordinary Copy/Paste | 0.82 | 1 / 0 | 2 | 3 | 0 | 0 / 0 |
| Single text paste, named slot | 16.14 | 1 / 0 | 2 | 3 | 2 | 1,558 / 522 |

Across 20 timed trials, all 100 requested pastes were correct and required zero retries. Source revisits fell from six to zero on the repeated-use route. Ordinary Copy/Paste was faster for the one-use control. These timings describe the local automation fixture. No language model participated. [Raw trials and measurement definitions](desktop.json)

## Coverage boundaries and repeat procedures

- **Foreground physical desktop and standalone Explorer window — unrun.** Interactive automated testing used a fresh private station with its own clipboard, real windows and live shell/browser engines. Windows 11 Home on this machine had no disposable interactive VM. The manual desktop gate uses the standalone Explorer window and actual UI driver in a disposable signed-in profile. [Exact collection and paste procedure](../docs/development.md)
- **Full persistence on a disconnected ordinary Windows installation — unrun.** The standard-user suites exercised persistence and paste with System32-only PATH. The zero-network AppContainer could discover tools but Windows or the vault ACL denied persistent storage. To finish this combination, copy the ZIP and checksum to an offline, disposable Windows 11 x64 profile, disconnect its VM network adapter, run the README checksum and extraction commands, set `$env:PATH="$env:SystemRoot\System32"` in a test PowerShell process, then use the extracted executable's absolute path for `doctor`, `save` and `stage`. Close and reopen the executable between stages. [User pairing recipe](../README.md)
- **Service session 0 — unrun.** The available test processes ran in a user logon. The code checks the session ID before creating a clipboard worker. On a separate service-test VM, invoke `agentclip doctor --json` under a noninteractive service account with its own writable private profile. Expect storage status and an unavailable clipboard. Run a direct text save and then a clipboard capture to verify their distinct outcomes.
- **Private editor objects and ZBrush — unrun.** Unity Hierarchy object copy, component transfer and ZBrush SubTool clipboard actions were outside the file import test. The six tools support standard Windows representations. [Application checks](../docs/development.md)

## Additional checks against the released executable

**Public quick install passed.** Stock Windows PowerShell 5.1 downloaded the pinned installer and public release under a standard user account. With only System32 on PATH, the installer found the desktop Codex executable and registered the server in a clean profile. Codex discovered all six tools and reported the stdio auth status as `unsupported`. The installed binary staged a named value into a real Windows edit control. The check also exercised a repeat install, an existing registration with different arguments, a corrupt download and preservation of an expandable user PATH in an isolated registry key. [Installer receipts](installer.json) · [Public release](https://github.com/ehwwpk/AgentClipboard/releases/tag/v1.0.0)

**The multi-client installer passed a cross-client handoff.** Windows PowerShell 5.1 fetched the pinned public setup script, release ZIP and Ollama adapter. Ollama 0.40.19 ran Qwen3 0.6B locally. Through the standalone adapter, the model called `clip_status`, saved `Copper 17`, and staged it. A Windows edit control pasted the exact text. Claude Code 2.1.334 discovered all six tools, and a fresh Claude Code session using Ollama called `clip_read` to read the same slot. Codex’s app server independently discovered all six tools, checked the workspace and read the same text. These checks used a private Windows window station and disposable client profiles. [Cross-client receipts](multi-client.json)

The installer also added the Claude Desktop stdio entry and preserved unrelated JSON settings and servers. A separate launch of Claude Desktop 18.19841.1 on Windows completed MCP initialization and received the response to its `tools/list` request. The desktop log recorded both request IDs and successful replies. The model-driven tool calls above ran in Claude Code and standalone Ollama. [Installer checks](../tests/portable/install-check.ps1)

**Agent setup prompt.** In three fresh Claude Code sessions with Qwen3 0.6B and an already registered local server, the copyable README prompt produced three real `clip_status` calls. All three replies reported the correct workspace and clipboard availability. Two returned JSON and one returned prose. The separate clean-profile installer check exercises the pinned command. [Setup prompt](../README.md#give-this-to-your-agent) · [Live harness check](../tests/portable/harnesses.py)

**Exported model handoff passed.** The test generated a tetrahedron OBJ and its MTL in a temporary folder. After the Explorer copy and snapshot, the fixture overwrote the clipboard and deleted both source files. Explorer restored both SHA-256 hashes. A separate Blender 4.5.9 LTS process and a fresh Unity 6000.3.8f1 project each imported four distinct positions, four triangles and the material named `AgentStone`. [Fixture source](../tests/interop/models.py) · [Model receipts](interop-models.json)

**Desktop Excel values passed.** Excel 16.0 build 20625 received the same saved 3 × 3 TSV at B4 and F4 with the quantities and costs stored as numbers. The adjacent column stayed empty and SUMPRODUCT returned 27. The Text-formatted ID retained its leading zeros. Excel converted the General-formatted ID to a number. Native Excel range copy preserved the test formula in Excel. Explicit AgentClipboard capture of that copied range returned `protected_clip`. [Excel receipts](interop-excel.json)

A 20 × 5 numeric write and full-range readback took a median **1.86 ms** with one direct Excel range assignment, **5.50 ms** with a previously saved slot and ordinary Excel Paste, and **302.33 ms** with individual Excel cell assignments. There was one warmup per route and five measured trials in rotating order. The named block's initial save took 70.96 ms. These are local driver timings with prepared data. [Samples and method](interop-excel.json)

