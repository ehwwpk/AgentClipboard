#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$Archive,
    [string]$InstallRoot = (Join-Path $env:LOCALAPPDATA 'Programs\AgentClipboard'),
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$')]
    [string]$Workspace = 'default',
    [switch]$NoRegister,
    [switch]$NoPath
)
$ErrorActionPreference = 'Stop'
$version = '1.0.0'
$expectedHash = 'ea94ccb5eb6379790e1b0ced32cfc041e1dc7bf57fb2d0bc7e41e7f332dd2d27'
$zipName = "AgentClipboard-$version-win-x64.zip"
$releaseUrl = "https://github.com/ehwwpk/copy_anything/releases/download/v$version/$zipName"
$architecture = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
if ($env:OS -ne 'Windows_NT' -or $architecture -ne 'AMD64') { throw 'This release requires Windows x64.' }

function Get-Sha256([string]$Path) {
    $file = [IO.File]::OpenRead($Path)
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($algorithm.ComputeHash($file)).Replace('-', '') }
    finally { $algorithm.Dispose(); $file.Dispose() }
}

function Assert-SameInstall([string]$Source, [string]$Installed) {
    $expected = @(Get-ChildItem -LiteralPath $Source -Recurse -File -Force)
    $actual = @(Get-ChildItem -LiteralPath $Installed -Recurse -File -Force)
    $mismatch = "Existing installation differs from the verified ZIP. Inspect it or choose another -InstallRoot: $Installed"
    if ($actual.Count -ne $expected.Count) { throw $mismatch }
    foreach ($file in $expected) {
        $relative = $file.FullName.Substring($Source.Length + 1)
        $counterpart = Get-Item -LiteralPath (Join-Path $Installed $relative) -ErrorAction SilentlyContinue
        if (!$counterpart -or $counterpart.Length -ne $file.Length -or
            (Get-Sha256 $file.FullName) -ne (Get-Sha256 $counterpart.FullName)) { throw $mismatch }
    }
}

function Find-Codex {
    $command = Get-Command codex -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { return $command.Source }
    if (Get-Command Get-AppxPackage -ErrorAction SilentlyContinue) {
        $package = Get-AppxPackage -Name OpenAI.Codex -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($package -and $package.InstallLocation) {
            $bundled = Join-Path $package.InstallLocation 'app\resources\codex.exe'
            if (Test-Path -LiteralPath $bundled -PathType Leaf) { return $bundled }
        }
    }
}

function Add-UserPath([string]$Directory) {
    # Read the raw value so entries such as %USERPROFILE% keep their expansion semantics.
    $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Environment')
    try {
        $raw = $key.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        if ($Directory -notin ($raw -split ';')) {
            $kind = [Microsoft.Win32.RegistryValueKind]::ExpandString
            if ('Path' -in $key.GetValueNames()) { $kind = $key.GetValueKind('Path') }
            $value = if ($raw) { "$Directory;$raw" } else { $Directory }
            $key.SetValue('Path', $value, $kind)
            if (-not ('AgentClipboardSetup.EnvironmentNotice' -as [type])) {
                Add-Type -Namespace AgentClipboardSetup -Name EnvironmentNotice -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
public static extern System.IntPtr SendMessageTimeout(System.IntPtr window, uint message, System.IntPtr wParam,
    string lParam, uint flags, uint timeout, out System.IntPtr result);
'@
            }
            $result = [IntPtr]::Zero
            [void][AgentClipboardSetup.EnvironmentNotice]::SendMessageTimeout([IntPtr]65535, 0x1A, [IntPtr]::Zero,
                'Environment', 2, 250, [ref]$result)
        }
    } finally { $key.Dispose() }
    if ($Directory -notin ($env:Path -split ';')) { $env:Path = "$Directory;$env:Path" }
}

$base = [IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($InstallRoot)).FullName
$destination = Join-Path $base $version
$scratchName = '.setup-' + [guid]::NewGuid().ToString('N')
$scratch = [IO.Directory]::CreateDirectory((Join-Path $base $scratchName)).FullName
try {
    $zip = Join-Path $scratch $zipName
    if ($Archive) {
        Copy-Item -LiteralPath $Archive -Destination $zip
    } else {
        $ProgressPreference = 'SilentlyContinue'
        $protocol = [Net.ServicePointManager]::SecurityProtocol
        try {
            [Net.ServicePointManager]::SecurityProtocol = $protocol -bor [Net.SecurityProtocolType]::Tls12
            Invoke-WebRequest -UseBasicParsing -Uri $releaseUrl -OutFile $zip
        } finally { [Net.ServicePointManager]::SecurityProtocol = $protocol }
    }
    if ((Get-Sha256 $zip) -ne $expectedHash) {
        throw "SHA-256 mismatch for $zipName. Obtain the official v$version release ZIP."
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $scratch)
    $source = Join-Path $scratch 'AgentClipboard'
    try {
        [IO.Directory]::Move($source, $destination)
    } catch [IO.IOException] {
        if (!(Test-Path -LiteralPath $destination -PathType Container)) { throw }
        Assert-SameInstall $source $destination
    }
} finally {
    $cleanup = Get-Item -LiteralPath $scratch -ErrorAction SilentlyContinue -Force
    if ($cleanup -and $cleanup.Name -eq $scratchName -and $cleanup.Parent.FullName -eq $base -and
        -not ($cleanup.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $cleanup.FullName -Recurse -Force
    }
}

$exe = Join-Path $destination 'agentclip.exe'
$actualVersion = & $exe --version
if ($LASTEXITCODE -ne 0 -or $actualVersion -ne $version) { throw 'Installed executable failed its version check.' }
if (!$NoPath) { Add-UserPath $destination }
$registration = 'skipped'
if (!$NoRegister) {
    $codexCommand = Find-Codex
    if ($codexCommand) {
        $records = & $codexCommand mcp list --json
        if ($LASTEXITCODE -ne 0) { throw 'Codex could not read its MCP configuration.' }
        $current = @(ConvertFrom-Json -InputObject ($records -join [Environment]::NewLine)) |
            Where-Object { $_.name -eq 'agentclipboard' } | Select-Object -First 1
        if ($current) {
            $registration = 'existing-configuration'
            if ($current.enabled -and $current.transport.type -eq 'stdio' -and $current.transport.command -eq $exe -and
                ($current.transport.args -join '|') -ceq "serve|--workspace|$Workspace") { $registration = 'enabled' }
            else { Write-Warning 'Codex kept its existing agentclipboard configuration. Use codex mcp get agentclipboard to inspect it.' }
        } else {
            & $codexCommand mcp add agentclipboard -- $exe serve --workspace $Workspace | Out-Host
            if ($LASTEXITCODE -ne 0) { throw 'Codex registration failed. The CLI is installed at the path printed below: ' + $exe }
            $registration = 'enabled'
        }
    } else {
        $registration = 'client-unavailable'
        Write-Host 'CLI ready. To connect another MCP client, use this executable with the argument serve.'
    }
}
[pscustomobject]@{ Version=$version; Executable=$exe; Codex=$registration; UserPathAddedOrPresent=(!$NoPath) }
