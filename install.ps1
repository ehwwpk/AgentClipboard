#requires -Version 5.1
<#
.SYNOPSIS
Install the checksummed Windows release and connect local Codex, Claude and Ollama clients.
.EXAMPLE
.\install.ps1 -Workspace art -Clients ClaudeCode,Ollama
.EXAMPLE
.\install.ps1 -Archive .\AgentClipboard-2.1.0-win-x64.zip -NoRegister -NoPath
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
$version = '2.1.0'
$expectedHash = '57959d953ad328cf18ff57f45d96f1f30cb799370f0277d94e92d700f4dbf883'
$zipName = "AgentClipboard-$version-win-x64.zip"
$releaseUrl = "https://github.com/ehwwpk/AgentClipboard/releases/download/v$version/$zipName"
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
        $t = $current.transport
        if (!$current.enabled -or !(Test-LegacyBinding $t) -or $t.env -or $t.env_vars -or $t.cwd -or
            $null -ne $current.enabled_tools -or $null -ne $current.disabled_tools -or
            $null -ne $current.startup_timeout_sec -or $null -ne $current.tool_timeout_sec) { return 'existing-configuration' }
    }
    & $client mcp add agentclipboard -- $exe @launchArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Codex could not register AgentClipboard.' }
    return 'enabled'
}

function Test-ServerBinding($Server) {
    return ($null -ne $Server -and $Server.command -eq $exe -and (Test-Arguments $Server))
}

function Test-Arguments($Server) {
    if (($Server.type -and $Server.type -ne 'stdio') -or @($Server.args).Count -ne $launchArgs.Count) { return $false }
    for ($i=0; $i -lt $launchArgs.Count; $i++) { if ($Server.args[$i] -cne $launchArgs[$i]) { return $false } }
    return $true
}

function Test-LegacyBinding($Server) {
    return ($legacyVerified -and $Server.command -eq $legacyExe -and (Test-Arguments $Server))
}

function Update-LegacyJsonBinding([string]$Path, [string]$Original) {
    # Replace only the command string of this server. Preserve other clients' keys, formatting and number precision.
    foreach ($match in [regex]::Matches($Original,'(?<key>"(?:\\.|[^"\\])*")\s*:\s*(?<value>"(?:\\.|[^"\\])*")')) {
        $value = $match.Groups['value']
        if ((ConvertFrom-Json -InputObject ('[' + $match.Groups['key'].Value + ']')) -cne 'command' -or
            (ConvertFrom-Json -InputObject ('[' + $value.Value + ']')) -ne $legacyExe) { continue }
        $updated = $Original.Remove($value.Index,$value.Length).Insert($value.Index,(ConvertTo-Json -Compress -InputObject $exe))
        $parsed = ConvertFrom-Json -InputObject $updated
        if (Test-ServerBinding $parsed.mcpServers.agentclipboard) {
            Write-ClientFile $Path $updated -Expected $Original
            return
        }
    }
    throw 'Could not identify the previous launcher in the client configuration.'
}

function Register-ClaudeCode {
    $client = Find-ClaudeCode
    if (!$client) { return 'client-unavailable' }
    # Claude's CLI owns user-scope writes. Checking outside a project avoids local MCP overrides.
    Push-Location -LiteralPath $base
    try {
        $ErrorActionPreference = 'Continue'
        $folder = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { $env:USERPROFILE }
        $path = Join-Path $folder '.claude.json'
        if ([IO.File]::Exists($path)) {
            $original = [IO.File]::ReadAllText($path)
            $current = (ConvertFrom-Json -InputObject $original -ErrorAction Stop).mcpServers.agentclipboard
            if ($current) {
                if (Test-ServerBinding $current) { return 'registered' }
                if (Test-LegacyBinding $current) { Update-LegacyJsonBinding $path $original; return 'registered' }
                return 'existing-configuration'
            }
        }
        $null = & $client mcp get agentclipboard 2>&1
        if ($LASTEXITCODE -eq 0) { return 'existing-configuration' }
        $null = & $client mcp add --transport stdio --scope user agentclipboard -- $exe @launchArgs 2>&1
        if ($LASTEXITCODE -ne 0) {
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
            if (Test-LegacyBinding $existing.Value) { Update-LegacyJsonBinding $path $original; return 'configured' }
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

function Install-VerifiedFile([string]$Source, [string]$Target) {
    if ([IO.File]::Exists($Target) -and (Get-Sha256 $Source) -eq (Get-Sha256 $Target)) { return }
    $tmp = $Target + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        [IO.File]::Copy($Source,$tmp)
        if ([IO.File]::Exists($Target)) { [IO.File]::Replace($tmp,$Target,[Management.Automation.Language.NullString]::Value) }
        else { [IO.File]::Move($tmp,$Target) }
    } finally { if ([IO.File]::Exists($tmp)) { [IO.File]::Delete($tmp) } }
}

function Enable-Version {
    $pointer = Join-Path $binDir 'current.txt'
    $old = if ([IO.File]::Exists($pointer)) { [IO.File]::ReadAllText($pointer) }
    if ($old -and ($old -notmatch '^\d+\.\d+\.\d+$' -or [version]$old -gt [version]$version)) {
        throw 'A newer version or unrecognized launcher configuration already exists in this installation.'
    }
    $launcher = Join-Path $destination 'agentclip-launcher.exe'
    $installedHash = if ([IO.File]::Exists($exe)) { Get-Sha256 $exe }
    if ($installedHash -and $installedHash -ne (Get-Sha256 $launcher)) {
        if (!$old) { throw 'The launcher path already contains an unrecognized executable.' }
        # A running launcher may survive multiple upgrades. Both released launchers read bin/current.txt.
        $retainedHashes = @(
            '24c8bd97388a3ba8550f8df6c24d5a95263851b19db9b16a12ddae49c51f087f' # 1.1.0
            '1c87416b1c1cd98641d2313234d146b09a66459ce43fc0995ff58ac9450c78a9' # 1.2.0
        )
        $previous = Join-Path (Join-Path $base $old) 'agentclip-launcher.exe'
        if ($installedHash -notin $retainedHashes -and
            (!(Test-Path -LiteralPath $previous -PathType Leaf) -or $installedHash -ne (Get-Sha256 $previous))) {
            throw 'The installed launcher differs from its versioned copy.'
        }
    } else { Install-VerifiedFile $launcher $exe }
    Write-ClientFile $pointer $version
    if ((& $exe --version) -ne $version -or $LASTEXITCODE -ne 0) {
        if ($old) { Write-ClientFile $pointer $old -Expected $version }
        throw 'The stable launcher failed its runtime check.'
    }
}

function Get-UpdatedPath([string]$Value, [string]$Directory) {
    $entries = @($Value -split ';' | Where-Object { $_ -and
        !($legacyVerified -and $_.TrimEnd('\') -ieq (Split-Path $legacyExe)) -and
        !($migrateClientPath -and $_.TrimEnd('\') -ieq $clientDir) })
    if ($Directory -notin $entries) { $entries += $Directory }
    return ($entries -join ';')
}

function Add-UserPath([string]$Directory) {
    # Read the raw value so entries such as %USERPROFILE% keep their expansion semantics.
    $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Environment')
    try {
        $raw = $key.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        $value = Get-UpdatedPath $raw $Directory
        if ($value -cne $raw) {
            $kind = [Microsoft.Win32.RegistryValueKind]::ExpandString
            if ('Path' -in $key.GetValueNames()) { $kind = $key.GetValueKind('Path') }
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
    $env:Path = Get-UpdatedPath $env:Path $Directory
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

$actualVersion = & (Join-Path $destination 'agentclip.exe') --version
if ($LASTEXITCODE -ne 0 -or $actualVersion -ne $version) { throw 'Installed executable failed its version check.' }
$targets = [ordered]@{Codex='skipped';ClaudeCode='skipped';ClaudeDesktop='skipped';Ollama='skipped'}
$failures = [Collections.Generic.List[string]]::new()
$clientDir = Join-Path $base 'clients'
$binDir = [IO.Directory]::CreateDirectory((Join-Path $base 'bin')).FullName
$exe = Join-Path $binDir 'agentclip.exe'
$legacyRoot = Join-Path $base '1.0.0'
$legacyExe = Join-Path $legacyRoot 'agentclip.exe'
$legacyDll = Join-Path $legacyRoot 'agentclip.dll'
$legacyVerified = ([IO.File]::Exists($legacyExe) -and [IO.File]::Exists($legacyDll) -and
    (Get-Sha256 $legacyExe) -eq 'd3e1d6ffe1866b712853c21ca925eec02c09747230a59e9dfa2022aa78beb53e' -and
    (Get-Sha256 $legacyDll) -eq '40f4cdf43d69dff62bd5d8c9ec82c79eadb55cf3b621cd145614f376ff982360')
$migrateClientPath = $false
$manifestPath = Join-Path $clientDir 'agentclipboard.mcp.json'
$installLock = [Threading.Mutex]::new($false,'Local\AgentClipboardUserSetup-v1')
$locked = $false
$workspaceSource = if ($PSBoundParameters.ContainsKey('Workspace')) { 'explicit' } else { 'default' }
try {
    try { $locked = $installLock.WaitOne(60000) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) { throw 'Another AgentClipboard setup is running. Rerun after it finishes.' }
    Enable-Version
    if (!$NoPath) { Add-UserPath $binDir }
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
                    # Windows PowerShell emits a JSON array as one pipeline item. Enumerate the parsed records.
                    $registeredServers = ConvertFrom-Json -InputObject ($records -join [Environment]::NewLine)
                    $codexRecord = $registeredServers | Where-Object { $_.name -eq 'agentclipboard' } | Select-Object -First 1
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
                $workspaceSource = 'inherited'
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
            $originalManifest = [IO.File]::ReadAllText($manifestPath)
            $savedConfig = ConvertFrom-Json -InputObject $originalManifest
            if (Test-LegacyBinding $savedConfig.mcpServers.agentclipboard) {
                Update-LegacyJsonBinding $manifestPath $originalManifest
                $savedConfig = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($manifestPath))
            }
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
                        $adapter = Join-Path $destination 'clients\ollama.ps1'
                        Install-VerifiedFile $adapter (Join-Path $clientDir 'agentclip-ollama.ps1')
                        Install-VerifiedFile $adapter (Join-Path $binDir 'agentclip-ollama.ps1')
                        $migrateClientPath = $true
                        if (!$NoPath) { Add-UserPath $binDir }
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
[pscustomobject]@{Version=$version;InstalledVersion=(& $exe --version);LiveConnection='unverified';Executable=$exe;Workspace=$Workspace;WorkspaceSource=$workspaceSource;Codex=$targets.Codex;ClaudeCode=$targets.ClaudeCode;
    ClaudeDesktop=$targets.ClaudeDesktop;Ollama=$targets.Ollama;McpConfig=$(if (!$NoRegister) { $manifestPath });UserPathAddedOrPresent=(!$NoPath)}
if ($failures.Count) { throw ('Installed the CLI. Rerun setup for: ' + ($failures -join ', ')) }
