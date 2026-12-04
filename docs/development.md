# Build and verification

The application targets Windows 11 x64. A build needs the .NET SDK pinned in `global.json`, PowerShell 7.2 or later, MSVC x64 build tools and a Windows SDK with WIC headers. NuGet access is needed for the first locked restore. End users only need the release ZIP.

```powershell
pwsh -File .\scripts\package.ps1
```

The script restores from package locks, builds the WIC bridge and stable launcher, and trims unused managed code with .NET ILLink. JSON serialization uses generated type metadata. The self-contained ZIP includes upstream notices, an SBOM and a binary inventory with hashes for the original inputs and shipped linker outputs. It writes `artifacts\AgentClipboard-2.1.0-win-x64.zip` and `.zip.sha256`. The application uses the C# MCP SDK over stdin/stdout, Microsoft.Data.Sqlite with WAL, DPAPI, a Windows STA message window and native Windows Imaging Component codecs.

## Run the suites

The development tests use Python 3.12, the packages pinned in `tests/requirements.txt`, and the .NET SDK. Install developer dependencies in an environment of your choice. The interactive and native scripts use a freshly created private Windows window station with an independent clipboard. Windows must permit private station creation. A headed Edge installation and a normal Windows shell are required for the desktop suite.

```powershell
python -m pip install -r tests/requirements.txt
pwsh -File .\scripts\test-release.ps1
```

The script verifies the ZIP checksum, extracts into a new path containing spaces, records executable and managed hashes and runs storage, MCP, native clipboard, desktop and portable checks. Storage tests use disposable vaults. Native suites require a separate window station. Codex discovery uses an isolated temporary profile. Hosted Windows CI also builds from source, checks storage faults and cross-process access, exercises native clipboard formats and verifies the Ollama adapter. Edge, Office and editor interoperability have separate workstation receipts.

The named-folder checks use a second, never-displayed desktop for their own Yes/No dialogs. The fixture checks the window owner before responding and grants only its disposable project folders. A noninteractive runner verifies refusal. To compare a closed-source handoff using two independent agent sessions per route, run:

```powershell
$python = (Get-Command python).Source
python tests/station.py -- $python tests/desktop/handoff_benchmark.py $agentClipExe --codex $codexCli --model gpt-6.2-sol --pairs 3 --report handoff.json
```

To keep an actual old MCP connection open across an upgrade, run `python tests/portable/live_upgrade.py OLD_INSTALLER OLD_ZIP NEW_INSTALLER NEW_ZIP`. The fixture checks both connections and the slot's original ID and text in a disposable installation.

For an ordinary storage-only check with the portable executable, run `python tests/storage/verify.py <absolute-exe-path>`. For just the desktop demonstration use the following command from the source directory.

```powershell
python tests/station.py -- python tests/desktop/verify.py "$agentClipExe" --golden-only --report evidence/local-desktop.json
```

Omit `--golden-only` for five paired trials per scenario, plus warmups. The ordinary route visits each required source at paste time. The named route collects each distinct source once. Both use the same GUI actions, validation and destination fixtures. Timings include each save/stage and receipt, focus transitions and destination verification. Each report contains the paired raw observations and medians.

For model-driven measurements, use an authenticated Codex CLI with a model available to that account. Each trial gets one user prompt, a private desktop, a fresh vault, and GUI tools for copying a source and pasting into a verified destination. The fixture records tool calls, errors, source revisits, time and the client’s reported token usage. Five counterbalanced pairs run for each scenario. Provider inference rounds are unavailable in the CLI receipts.

```powershell
python tests/station.py -- python tests/desktop/model_benchmark.py "$agentClipExe" --codex "$codexCli" --model gpt-6.2-sol --pairs 5 --report model-trials.json
```

## Repeat on a target desktop

Use a disposable interactive Windows profile for a foreground acceptance run. Keep both UI driver and server in that logon. Use two disposable directories for source files and their receiving copies.

1. In a headed browser, copy a texture as an image. Save it as `stone_albedo`. Copy a Unicode phrase from a native editor and save it as `generation_prompt`. Select two known files in Explorer, copy and save them as `mesh_files`.
2. Record both source files' SHA-256 hashes. Copy unrelated text. Focus the empty Explorer folder, stage `mesh_files` and press Ctrl+V. Hash the two copies and confirm the originals still exist.
3. Focus an image-paste destination, stage `stone_albedo`, paste and compare decoded RGBA. Focus the text editor, stage `generation_prompt` and verify the exact characters. Repeat the image paste.
4. Exit and restart the MCP server in the same workspace. Stage and paste `stone_albedo` again. Run the two-direction sentinel test in the README with the actual UI driver.
5. To assess another Unity operation, record the Unity version, specific field or asset operation and what arrived. The model check below covers importing delivered files.

## Optional application checks

Run these from the checkout on a Windows machine with the selected desktop applications installed. Supply the actual executable paths. The Excel and Explorer fixtures use private Windows clipboards. The model check opens a new temporary project in each editor.

```powershell
python tests/station.py -- python tests/interop/excel.py "$agentClipExe" "$excelExe" --report evidence/interop-excel.json
python tests/interop/models.py "$agentClipExe" --blender "$blenderExe" --unity "$unityExe" --unity-version 6000.3.8f1 --report evidence/interop-models.json
python tests/station.py -- python tests/interop/producers.py "$agentClipExe" --java "$javaExe" --vscode "$codeExe" --report producers.json
python tests/station.py -- python tests/portable/install.py install.ps1 artifacts/AgentClipboard-2.1.0-win-x64.zip
```

The installer check uses the supplied archive. Add `--public-script <immutable installer URL>` to fetch the public installer and its release ZIP. It runs Windows PowerShell 5.1 with only System32 on PATH, disposable client profiles and an isolated registry branch. Add `--previous-installer <1.0.0 installer> --previous-archive <1.0.0 ZIP>` to install the old release, save a named slot, upgrade and verify its unchanged ID through Codex. Include the original adapter next to the old installer under `clients/ollama.ps1`.

To include real model-driven calls, supply a Claude Code executable and a running local Ollama endpoint with an installed tool-capable model. The examples below use PowerShell variables for the executable, endpoint and immutable installer URL.

```powershell
python tests/station.py -- python tests/portable/install.py install.ps1 artifacts/AgentClipboard-2.1.0-win-x64.zip --public-script $installerUrl --claude $claudeExe --ollama-endpoint $ollamaEndpoint --model qwen3:0.6b --report multi-client.json
python tests/contract/ollama_loop.py $agentClipExe
```

The live checks ask the local model to use both Claude Code’s MCP connection and the standalone PowerShell adapter. A native edit control independently reads back the model-staged text through Paste. The offline contract check uses a scripted inference endpoint and the real MCP server to exercise Unicode, tool discovery and error paths.

The checked-in verification report lists the Windows build, browser, desktop surface, client versions and executed gates. Foreground Explorer and application-specific tests should identify their actual receiver.

