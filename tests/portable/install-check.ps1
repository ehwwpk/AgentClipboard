#requires -Version 5.1
param([string]$Root, [string]$Installer, [string]$Archive, [string]$PublicScript, [switch]$PathProbe)
$ErrorActionPreference = 'Stop'
if (!$env:AGENTCLIP_TEST_STATION -or !$Root -or $env:CODEX_HOME -ne (Join-Path $Root 'codex')) {
    throw 'Run through tests/portable/install.py on its private station and disposable Codex profile.'
}
$parameters = @{InstallRoot=(Join-Path $Root 'Install with spaces');Workspace='interop';DataDirectory=(Join-Path $Root 'private vault')}
if ($PathProbe) {
    # Redirect HKCU in this process before invoking the actual user PATH installation path.
    Add-Type -Namespace Fixture -Name TestRegistry -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("advapi32.dll")]
public static extern int RegOverridePredefKey(System.IntPtr key, System.IntPtr replacement);
'@
    $owner = [Microsoft.Win32.Registry]::CurrentUser
    $branch = 'Software\AgentClipInstallFixture-' + [guid]::NewGuid().ToString('N')
    $fixture = $owner.CreateSubKey($branch)
    $virtual = $fixture.CreateSubKey('Environment')
    $virtual.SetValue('Path','%USERPROFILE%\Existing', [Microsoft.Win32.RegistryValueKind]::ExpandString)
    $virtual.Dispose()
    $hkcu = [IntPtr](-2147483647)
    try {
        if ([Fixture.TestRegistry]::RegOverridePredefKey($hkcu, $fixture.Handle.DangerousGetHandle()) -ne 0) {
            throw 'Could not isolate the registry.'
        }
        $result = & $Installer @parameters -Archive $Archive -NoRegister
        if ($result.Codex -ne 'skipped' -or (Get-Command agentclip -CommandType Application).Source -ne $result.Executable) {
            throw 'CLI PATH check failed.'
        }
        $virtual = $fixture.OpenSubKey('Environment')
        try {
            $raw = $virtual.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            if ($raw -ne ('%USERPROFILE%\Existing;' + (Split-Path $result.Executable)) -or
                $virtual.GetValueKind('Path') -ne [Microsoft.Win32.RegistryValueKind]::ExpandString) { throw 'User PATH changed unexpectedly.' }
        } finally { $virtual.Dispose() }
        $adapter = & $Installer @parameters -Archive $Archive -Clients Ollama
        if ($adapter.Ollama -ne 'adapter-installed' -or
            (Get-Command agentclip-ollama -CommandType ExternalScript).Source -ne (Join-Path (Split-Path $adapter.Executable) 'agentclip-ollama.ps1')) {
            throw 'The short Ollama command was not found on the installed PATH.'
        }
    } finally {
        if ([Fixture.TestRegistry]::RegOverridePredefKey($hkcu, [IntPtr]::Zero) -ne 0) { throw 'Registry restore failed.' }
        $fixture.Dispose()
        $owner.DeleteSubKeyTree($branch)
    }
    Write-Host 'PASS current and persistent command paths; existing expandable path preserved'
    return
}

if (Get-Command codex -CommandType Application -ErrorAction SilentlyContinue) { throw 'This check needs a shell without codex on PATH.' }
if ($PublicScript) {
    $setup = [scriptblock]::Create((Invoke-RestMethod -Uri $PublicScript))
    $install = & $setup @parameters -NoPath
} else {
    $install = & $Installer @parameters -Archive $Archive -NoPath
}
if ($install.Version -ne (& $install.Executable --version) -or $install.Codex -ne 'enabled') { throw 'Public archive or desktop Codex registration failed.' }
if ($install.InstalledVersion -ne $install.Version -or $install.LiveConnection -ne 'unverified' -or
    $install.WorkspaceSource -ne 'explicit') { throw 'The setup summary confused the installed version, live connection or workspace source.' }
if ($install.ClaudeDesktop -ne 'configured' -or $install.Ollama -ne 'adapter-installed') { throw 'Desktop or Ollama client setup failed.' }
if ($env:AGENTCLIP_QA_CLAUDE -and $install.ClaudeCode -ne 'registered') { throw 'Claude Code registration failed.' }
$desktopPath = Join-Path $env:APPDATA 'Claude\claude_desktop_config.json'
$beforeDesktop = [IO.File]::ReadAllText($desktopPath)
$desktop = ConvertFrom-Json -InputObject $beforeDesktop
if ($desktop.mcpServers.agentclipboard.command -ne $install.Executable -or $desktop.mcpServers.keep.command -ne 'keep.exe' -or
    !$beforeDesktop.Contains('12345678901234567890.123456789')) { throw 'Desktop data or numerical precision changed.' }
$codexCli = Join-Path (Get-AppxPackage OpenAI.Codex).InstallLocation 'app\resources\codex.exe'
& $codexCli mcp add zzz-fixture -- $install.Executable serve --workspace other --data-dir (Join-Path $Root 'unrelated vault') | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Could not seed a second stdio registration in the private Codex profile.' }
$retry = & $Installer @parameters -Archive $Archive -NoPath
if ($retry.Executable -ne $install.Executable -or $retry.Codex -ne 'enabled') { throw 'Repeated install was not idempotent.' }
$inherited = & $Installer -InstallRoot $parameters.InstallRoot -Archive $Archive -NoPath
if ($inherited.Workspace -ne 'interop' -or $inherited.WorkspaceSource -ne 'inherited' -or $inherited.Codex -ne 'enabled' -or $inherited.Ollama -ne 'adapter-installed') {
    throw 'Default setup did not inherit the existing workspace and data directory.'
}
$fresh = & $Installer -InstallRoot (Join-Path $Root 'second install') -Clients Codex,Ollama -Archive $Archive -NoPath -WarningAction SilentlyContinue
$freshArgs = (ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($fresh.McpConfig))).mcpServers.agentclipboard.args
if ($fresh.Codex -ne 'existing-configuration' -or $fresh.Workspace -ne 'interop' -or $freshArgs[-1] -ne $parameters.DataDirectory) {
    throw 'A new client did not inherit the correct binding from a multi-server Codex profile.'
}
$previous = & $codexCli mcp get agentclipboard --json | Out-String
$parameters.Workspace = 'other'
$conflict = & $Installer @parameters -Archive $Archive -NoPath -WarningAction SilentlyContinue
if ($conflict.Codex -ne 'existing-configuration' -or $previous -cne (& $codexCli mcp get agentclipboard --json | Out-String)) {
    throw 'Existing user configuration changed.'
}
if ($conflict.ClaudeDesktop -ne 'existing-configuration' -or $beforeDesktop -cne [IO.File]::ReadAllText($desktopPath)) { throw 'Desktop conflict changed configuration.' }
if ($conflict.Ollama -ne 'existing-configuration') { throw 'Ollama descriptor conflict was hidden.' }
if ($env:AGENTCLIP_QA_CLAUDE -and $conflict.ClaudeCode -ne 'existing-configuration') { throw 'Claude Code conflict was lost.' }
$bad = Join-Path $Root 'invalid.zip'
[IO.File]::WriteAllText($bad, 'invalid fixture')
try { & $Installer @parameters -Archive $bad -NoPath; throw 'Bad ZIP was accepted.' }
catch { if ($_.Exception.Message -notmatch '^SHA-256 mismatch') { throw } }
$checks = [ordered]@{
    powershell=$PSVersionTable.PSVersion.ToString()
    live_release_download=[bool]$PublicScript
    immutable_script_download=[bool]$PublicScript
    desktop_codex_without_path=$true
    repeat_install=$true
    existing_config_preserved=$true
    invalid_zip_refused=$true
    exe=$install.Executable
    version=$install.Version
    codex=$codexCli
    claude_code=$install.ClaudeCode
    desktop_json_preserved=$true
    inherited_workspace_and_data_directory=$true
    multiple_registered_codex_servers=$true
    descriptor=$install.McpConfig
}
$checks | ConvertTo-Json | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $Root 'result.json')
