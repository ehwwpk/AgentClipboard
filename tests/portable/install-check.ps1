#requires -Version 5.1
param([string]$Root, [string]$Installer, [string]$Archive, [string]$PublicScript, [switch]$PathProbe)
$ErrorActionPreference = 'Stop'
if (!$env:AGENTCLIP_TEST_STATION -or !$Root -or $env:CODEX_HOME -ne (Join-Path $Root 'codex')) {
    throw 'Run through tests/portable/install.py on its private station and disposable Codex profile.'
}
$parameters = @{InstallRoot=(Join-Path $Root 'Install with spaces');Workspace='interop'}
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
            if ($raw -ne ((Split-Path $result.Executable) + ';%USERPROFILE%\Existing') -or
                $virtual.GetValueKind('Path') -ne [Microsoft.Win32.RegistryValueKind]::ExpandString) { throw 'User PATH changed unexpectedly.' }
        } finally { $virtual.Dispose() }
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
    $install = & $Installer @parameters -NoPath
}
if ($install.Version -ne '1.0.0' -or $install.Codex -ne 'enabled') { throw 'Public archive or desktop Codex registration failed.' }
$retry = & $Installer @parameters -Archive $Archive -NoPath
if ($retry.Executable -ne $install.Executable -or $retry.Codex -ne 'enabled') { throw 'Repeated install was not idempotent.' }
$codexCli = Join-Path (Get-AppxPackage OpenAI.Codex).InstallLocation 'app\resources\codex.exe'
$previous = & $codexCli mcp get agentclipboard --json | Out-String
$parameters.Workspace = 'other'
$conflict = & $Installer @parameters -Archive $Archive -NoPath -WarningAction SilentlyContinue
if ($conflict.Codex -ne 'existing-configuration' -or $previous -cne (& $codexCli mcp get agentclipboard --json | Out-String)) {
    throw 'Existing user configuration changed.'
}
$bad = Join-Path $Root 'invalid.zip'
[IO.File]::WriteAllText($bad, 'invalid fixture')
try { & $Installer @parameters -Archive $bad -NoPath; throw 'Bad ZIP was accepted.' }
catch { if ($_.Exception.Message -notmatch '^SHA-256 mismatch') { throw } }
$checks = [ordered]@{
    powershell=$PSVersionTable.PSVersion.ToString()
    live_release_download=$true
    immutable_script_download=[bool]$PublicScript
    desktop_codex_without_path=$true
    repeat_install=$true
    existing_config_preserved=$true
    invalid_zip_refused=$true
    exe=$install.Executable
    codex=$codexCli
}
$checks | ConvertTo-Json | Set-Content -Encoding UTF8 -LiteralPath (Join-Path $Root 'result.json')
