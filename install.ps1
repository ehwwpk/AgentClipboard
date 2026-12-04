#requires -Version 5.1
<#
.SYNOPSIS
Install the checksummed Windows release and connect local Codex, Claude and Ollama clients.
.EXAMPLE
.\install.ps1 -Workspace art -Clients ClaudeCode,Ollama
.EXAMPLE
.\install.ps1 -Archive .\AgentClipboard-1.0.0-win-x64.zip -NoRegister -NoPath
#>
[CmdletBinding()]
param(
    [string]$Archive,
    [string]$InstallRoot = (Join-Path $env:LOCALAPPDATA 'Programs\AgentClipboard'),
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$')]
    [string]$Workspace = 'default',
    [string]$DataDirectory,
    [ValidateSet('Codex','ClaudeCode','ClaudeDesktop','Ollama')][string[]]$Clients = @('Codex','ClaudeCode','ClaudeDesktop','Ollama'),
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

function Find-ClaudeCode {
    $command = Get-Command claude -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { return $command.Source }
    foreach ($candidate in @((Join-Path $env:USERPROFILE '.local\bin\claude.exe'),(Join-Path $env:APPDATA 'npm\claude.cmd'))) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
    }
    $bundled = Join-Path $env:APPDATA 'Claude\claude-code'
    if (Test-Path -LiteralPath $bundled -PathType Container) {
        $versions = Get-ChildItem -LiteralPath $bundled -Directory | Sort-Object -Descending -Property {
            $versionNumber = [version]'0.0'
            if ([version]::TryParse($_.Name,[ref]$versionNumber)) { $versionNumber } else { [version]'0.0' }
        }
        foreach ($folder in $versions) {
            $binary = Get-ChildItem -LiteralPath $folder.FullName -Filter 'claude.exe' -File -Depth 1 | Select-Object -First 1
            if ($binary) { return $binary.FullName }
        }
    }
}

function Register-Codex {
    $client = $codexClient
    if (!$client) { return 'client-unavailable' }
    $current = $codexRecord
    if ($current) {
        if ($current.enabled -and (Test-ServerBinding $current.transport)) { return 'enabled' }
        return 'existing-configuration'
    }
    & $client mcp add agentclipboard -- $exe @launchArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Codex could not register AgentClipboard.' }
    return 'enabled'
}

function Test-ServerBinding($Server) {
    return (($null -eq $Server.type -or $Server.type -eq 'stdio') -and $Server.command -eq $exe -and
        @($Server.args).Count -eq $launchArgs.Count -and ($Server.args -join '|') -ceq ($launchArgs -join '|'))
}

function Register-ClaudeCode {
    $client = Find-ClaudeCode
    if (!$client) { return 'client-unavailable' }
    # Claude's CLI owns user-scope writes. Checking outside a project avoids local MCP overrides.
    Push-Location -LiteralPath $base
    try {
        $ErrorActionPreference = 'Continue'
        $details = (& $client mcp get agentclipboard 2>&1 | Out-String)
        if ($LASTEXITCODE -eq 0) {
            if ($details -match ('(?im)^\s*Command:\s*' + [regex]::Escape($exe) + '\s*$') -and
                $details -cmatch ('(?m)^\s*Args:\s*' + [regex]::Escape(($launchArgs -join ' ')) + '\s*$')) { return 'registered' }
            return 'existing-configuration'
        }
        if ($details -notmatch '(?i)No MCP server (named|found)') { throw 'Claude Code could not inspect its MCP configuration.' }
        $added = (& $client mcp add --transport stdio --scope user agentclipboard -- $exe @launchArgs 2>&1 | Out-String)
        if ($LASTEXITCODE -ne 0) {
            if ($added -match '(?i)already exists') { return 'existing-configuration' }
            throw 'Claude Code could not register the user-scope MCP server.'
        }
        return 'registered'
    } finally { Pop-Location }
}

function Write-ClientFile([string]$Path, [string]$Content, [switch]$CreateOnly, [string]$Expected) {
    if ([IO.File]::Exists($Path) -and [IO.File]::ReadAllText($Path) -ceq $Content) { return }
    $tmp = $Path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        [IO.File]::WriteAllText($tmp,$Content,[Text.UTF8Encoding]::new($false))
        if ($CreateOnly) { [IO.File]::Move($tmp,$Path) }
        elseif ([IO.File]::Exists($Path)) {
            if ($PSBoundParameters.ContainsKey('Expected') -and [IO.File]::ReadAllText($Path) -cne $Expected) {
                throw 'The configuration changed while setup was running. Rerun setup.'
            }
            [IO.File]::Replace($tmp,$Path,[Management.Automation.Language.NullString]::Value)
        } elseif ($PSBoundParameters.ContainsKey('Expected')) {
            throw 'The configuration was removed while setup was running. Rerun setup.'
        } else { [IO.File]::Move($tmp,$Path) }
    } finally { if ([IO.File]::Exists($tmp)) { [IO.File]::Delete($tmp) } }
}

function Register-ClaudeDesktop {
    $folder = Join-Path $env:APPDATA 'Claude'
    if (!(Test-Path -LiteralPath $folder -PathType Container)) {
        if (!(Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'AnthropicClaude\claude.exe') -PathType Leaf)) { return 'client-unavailable' }
        [void][IO.Directory]::CreateDirectory($folder)
    }
    $path = Join-Path $folder 'claude_desktop_config.json'
    $entry = ConvertTo-Json -Compress -Depth 8 -InputObject $binding
    if (![IO.File]::Exists($path)) {
        Write-ClientFile $path $manifest -CreateOnly
        return 'configured'
    }
    # Insert only the new JSON member. Existing text, number precision and application preferences survive.
    $original = [IO.File]::ReadAllText($path)
    try { $config = ConvertFrom-Json -InputObject $original -ErrorAction Stop }
    catch { throw 'Claude Desktop configuration contains invalid JSON. Its original file was preserved.' }
    if ($null -eq $config -or $config -isnot [pscustomobject] -or !$original.TrimStart().StartsWith('{')) {
        throw 'Claude Desktop configuration must be a JSON object.'
    }
    $member = $config.PSObject.Properties['mcpServers']
    if ($member) {
        if ($member.Value -isnot [pscustomobject]) { throw 'Claude Desktop mcpServers must be a JSON object.' }
        $existing = $member.Value.PSObject.Properties['agentclipboard']
        if ($existing) {
            if (Test-ServerBinding $existing.Value) { return 'configured' }
            return 'existing-configuration'
        }
        # Walk JSON tokens to locate the top-level mcpServers object, including escaped property names.
        $depth = 0
        $found = $false
        $position = -1
        foreach ($token in [regex]::Matches($original,'"(?:\\.|[^"\\])*"|[{}\[\]:,]')) {
            if ($found -and $token.Value -eq '{') { $position = $token.Index + 1; break }
            if ($depth -eq 1 -and $token.Value.StartsWith('"')) {
                $found = ((ConvertFrom-Json -InputObject ('[' + $token.Value + ']')) -ceq 'mcpServers') -and
                    $original.Substring($token.Index + $token.Length).TrimStart().StartsWith(':')
            }
            if ($token.Value -in '{','[') { $depth++ }
            if ($token.Value -in '}',']') { $depth-- }
        }
        if ($position -lt 0) { throw 'Could not safely locate Claude Desktop mcpServers.' }
        $addition = '"agentclipboard":' + $entry
    } else {
        $position = $original.IndexOf('{') + 1
        $addition = '"mcpServers":{"agentclipboard":' + $entry + '}'
    }
    if (!$original.Substring($position).TrimStart().StartsWith('}')) { $addition += ',' }
    $updated = $original.Insert($position,$addition)
    $parsed = ConvertFrom-Json -InputObject $updated -ErrorAction Stop
    if (!(Test-ServerBinding $parsed.mcpServers.agentclipboard) -or [IO.File]::ReadAllText($path) -cne $original) {
        throw 'Claude Desktop configuration changed during setup. Rerun the installer.'
    }
    Write-ClientFile $path $updated -Expected $original
    return 'configured'
}

function Install-OllamaClient {
    # The source blob is content-addressed so the one-command installer also pins its optional client.
    $blob = '3481d6c90e17824e35ca1308cdbe9206e72be78c'
    $sha = '5dd51835a07637007ae3eff0fcaa310272c5144f6cbd92674743106a12003cff'
    $file = Join-Path $clientDir 'agentclip-ollama.ps1'
    if (![IO.File]::Exists($file) -or (Get-Sha256 $file) -ne $sha) {
        $tmp = Join-Path $clientDir ('ollama-' + [guid]::NewGuid().ToString('N') + '.tmp')
        try {
            $local = if ($PSScriptRoot) { Join-Path $PSScriptRoot 'clients\ollama.ps1' }
            if ($local -and [IO.File]::Exists($local) -and (Get-Sha256 $local) -eq $sha) { [IO.File]::Copy($local,$tmp) }
            else {
                $ProgressPreference = 'SilentlyContinue'
                $source = Invoke-RestMethod -UseBasicParsing -Uri "https://api.github.com/repos/ehwwpk/copy_anything/git/blobs/$blob" -Headers @{Accept='application/vnd.github+json'}
                if ($source.sha -ne $blob -or $source.encoding -ne 'base64') { throw 'Unexpected GitHub source response.' }
                [IO.File]::WriteAllBytes($tmp,[Convert]::FromBase64String($source.content))
            }
            if ((Get-Sha256 $tmp) -ne $sha) { throw 'Ollama client SHA-256 mismatch.' }
            if ([IO.File]::Exists($file)) { [IO.File]::Replace($tmp,$file,[Management.Automation.Language.NullString]::Value) }
            else { [IO.File]::Move($tmp,$file) }
        } finally { if ([IO.File]::Exists($tmp)) { [IO.File]::Delete($tmp) } }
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
$targets = [ordered]@{Codex='skipped';ClaudeCode='skipped';ClaudeDesktop='skipped';Ollama='skipped'}
$failures = [Collections.Generic.List[string]]::new()
$clientDir = Join-Path $base 'clients'
$manifestPath = Join-Path $clientDir 'agentclipboard.mcp.json'
$installLock = [Threading.Mutex]::new($false,'Local\AgentClipboardUserSetup-v1')
$locked = $false
try {
    try { $locked = $installLock.WaitOne(60000) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) { throw 'Another AgentClipboard setup is running. Rerun after it finishes.' }
    if (!$NoPath) { Add-UserPath $destination }
    if (!$NoRegister) {
        [void][IO.Directory]::CreateDirectory($clientDir)
        $codexClient = $null
        $codexRecord = $null
        if ('Codex' -in $Clients) {
            try {
                $codexClient = Find-Codex
                if ($codexClient) {
                    $records = & $codexClient mcp list --json
                    if ($LASTEXITCODE -ne 0) { throw 'Codex could not read its MCP configuration.' }
                    $codexRecord = @(ConvertFrom-Json -InputObject ($records -join [Environment]::NewLine)) |
                        Where-Object { $_.name -eq 'agentclipboard' } | Select-Object -First 1
                }
            } catch { $targets.Codex='failed'; $failures.Add('Codex'); Write-Warning 'Codex could not read its MCP configuration.' }
        }
        $known = @()
        $profiles = @($manifestPath)
        if ('ClaudeDesktop' -in $Clients) { $profiles += Join-Path $env:APPDATA 'Claude\claude_desktop_config.json' }
        if ('ClaudeCode' -in $Clients) {
            $claudeHome = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { $env:USERPROFILE }
            $profiles += Join-Path $claudeHome '.claude.json'
        }
        if ($codexRecord.enabled -and $codexRecord.transport.type -eq 'stdio' -and
            [IO.Path]::GetFileName($codexRecord.transport.command) -ieq 'agentclip.exe') { $known = @($codexRecord.transport.args) }
        foreach ($profilePath in $profiles) {
            if ($known.Count) { break }
            if (![IO.File]::Exists($profilePath)) { continue }
            try {
                $previous = (ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($profilePath))).mcpServers.agentclipboard
                if ($previous.command -and [IO.Path]::GetFileName($previous.command) -ieq 'agentclip.exe' -and $previous.args) {
                    $known = @($previous.args)
                }
            } catch { continue }
        }
        if (!$PSBoundParameters.ContainsKey('Workspace')) {
            $i = [Array]::IndexOf($known,'--workspace')
            if ($i -ge 0 -and $i+1 -lt $known.Count -and $known[$i+1] -match '^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$') {
                $Workspace = $known[$i+1]
            }
        }
        if (!$PSBoundParameters.ContainsKey('DataDirectory')) {
            $i = [Array]::IndexOf($known,'--data-dir')
            if ($i -ge 0 -and $i+1 -lt $known.Count -and [IO.Path]::IsPathRooted($known[$i+1])) {
                $DataDirectory = $known[$i+1]
            }
        }
        $launchArgs = @('serve','--workspace',$Workspace)
        if ($DataDirectory) {
            $launchArgs += @('--data-dir',$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DataDirectory))
        }
        $binding = [ordered]@{command=$exe;args=$launchArgs}
        $manifest = ConvertTo-Json -Depth 8 -InputObject @{mcpServers=@{agentclipboard=$binding}}
        $manifestMatches = $true
        if (![IO.File]::Exists($manifestPath)) { Write-ClientFile $manifestPath $manifest -CreateOnly }
        else {
            $savedConfig = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($manifestPath))
            $manifestMatches = Test-ServerBinding $savedConfig.mcpServers.agentclipboard
            if (!$manifestMatches) {
                Write-Warning 'The portable MCP configuration kept its existing binding. Its path is in the setup result.'
            }
        }
        foreach ($target in ($Clients | Select-Object -Unique)) {
            if ($targets[$target] -eq 'failed') { continue }
            try {
                switch ($target) {
                    'Codex' { $targets.Codex = Register-Codex }
                    'ClaudeCode' { $targets.ClaudeCode = Register-ClaudeCode }
                    'ClaudeDesktop' { $targets.ClaudeDesktop = Register-ClaudeDesktop }
                    'Ollama' {
                        Install-OllamaClient
                        if (!$NoPath) { Add-UserPath $clientDir }
                        $targets.Ollama = if ($manifestMatches) { 'adapter-installed' } else { 'existing-configuration' }
                    }
                }
                if ($targets[$target] -eq 'existing-configuration') { Write-Warning "$target kept its existing agentclipboard registration." }
            } catch {
                $targets[$target] = 'failed'
                $failures.Add($target)
                Write-Warning ("{0} setup failed. {1}" -f $target,$_.Exception.Message)
            }
        }
    }
} finally { if ($locked) { $installLock.ReleaseMutex() }; $installLock.Dispose() }
[pscustomobject]@{Version=$version;Executable=$exe;Workspace=$Workspace;Codex=$targets.Codex;ClaudeCode=$targets.ClaudeCode;
    ClaudeDesktop=$targets.ClaudeDesktop;Ollama=$targets.Ollama;McpConfig=$(if (!$NoRegister) { $manifestPath });UserPathAddedOrPresent=(!$NoPath)}
if ($failures.Count) { throw ('Installed the CLI. Rerun setup for: ' + ($failures -join ', ')) }
