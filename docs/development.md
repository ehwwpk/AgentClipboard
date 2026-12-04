# Build and verification

The application targets Windows 11 x64. Build from a clean checkout with the .NET SDK pinned in `global.json` and PowerShell 7.2 or later. NuGet access is needed for the first locked restore. The resulting ZIP carries its runtime.

```powershell
pwsh -File .\scripts\package.ps1
```

The script restores from package locks, publishes a self-contained directory, includes exact upstream notices and generates an SBOM and binary inventory. It writes `artifacts\AgentClipboard-1.0.0-win-x64.zip` and `.zip.sha256`. It preserves the publish directory in a uniquely named build folder for inspection. The executable uses the official C# MCP SDK over stdin/stdout, Microsoft.Data.Sqlite, DPAPI, a hidden Windows STA window and WPF/WIC imaging. The portable distribution requires no development tools.

## Run the suites

The development tests use Python 3.12, the packages pinned in `tests/requirements.txt`, and the .NET SDK. Install developer dependencies in an environment of your choice. The interactive and native scripts use a freshly created private Windows window station with an independent clipboard. Windows must permit private station creation. A headed Edge installation and a normal Windows shell are required for the desktop suite.

```powershell
python -m pip install -r tests/requirements.txt
pwsh -File .\scripts\test-release.ps1
```

The script verifies the ZIP checksum, extracts into a new path containing spaces, records the application and ZIP hashes and runs cross-process storage, contract, Windows integration and desktop checks. Storage tests use disposable vaults. Native suites refuse the user's normal window station. Codex discovery uses an isolated temporary profile. The normal hosted CI job builds the ZIP and runs storage fault tests. A private workstation runs the explicit native and desktop suites.

For an ordinary storage-only check with the portable executable, run `python tests/storage/verify.py <absolute-exe-path>`. For just the desktop demonstration use the following command from the source directory.

```powershell
python tests/station.py -- python tests/desktop/verify.py "$agentClipExe" --golden-only --report evidence/local-desktop.json
```

Omit `--golden-only` for five paired trials per scenario, plus warmups. The ordinary route visits each required source at paste time. The named route collects each distinct source once. Both use the same GUI actions, validation and destination fixtures. Timings include each save/stage and receipt, focus transitions and destination verification. Each report contains the paired raw observations and medians.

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
python tests/station.py -- python tests/portable/install.py install.ps1 artifacts/AgentClipboard-1.0.0-win-x64.zip
```

The installer check uses the supplied archive. Add `--public-script <immutable installer URL>` to download the public installer, release archive and pinned client payload. It runs Windows PowerShell 5.1 with only System32 on PATH, disposable Codex and Claude profiles and an isolated registry branch. It verifies registration conflicts, repeat setup, workspace inheritance and preservation of existing Claude Desktop JSON.

To include real model-driven calls, supply a Claude Code executable and a running local Ollama endpoint with an installed tool-capable model. The examples below use PowerShell variables for the executable, endpoint and immutable installer URL.

```powershell
python tests/station.py -- python tests/portable/install.py install.ps1 artifacts/AgentClipboard-1.0.0-win-x64.zip --public-script $installerUrl --claude $claudeExe --ollama-endpoint $ollamaEndpoint --model qwen3:0.6b --report evidence/multi-client.json
python tests/contract/ollama_loop.py $agentClipExe
```

The live checks ask the local model to use both Claude Code’s MCP connection and the standalone PowerShell adapter. A native edit control independently reads back a model-issued paste. The offline contract check uses a scripted inference endpoint with the real server to exercise Unicode, tool discovery and error paths. Its source hash check also catches a stale installer pin after adapter edits.

The checked-in verification report lists the Windows build, browser, desktop surface, client versions and executed gates. Foreground Explorer and application-specific tests should identify their actual receiver.

