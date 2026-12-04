#requires -Version 5.1
<#
.SYNOPSIS
Use AgentClipboard from a local Ollama model that supports tool calling.
.PARAMETER Model
An installed model name from ollama list.
.PARAMETER Stdin
Read a UTF-8 prompt through standard input.
.PARAMETER Json
Return the model answer and the name and outcome of every tool call.
.EXAMPLE
agentclip-ollama -Model qwen3:0.6b -Prompt 'Use clip_status and tell me the workspace.' -Json
#>
[CmdletBinding(DefaultParameterSetName='Text')]
param(
    [Parameter(Mandatory,Position=0)][string]$Model,
    [Parameter(Mandatory,Position=1,ParameterSetName='Text')][string]$Prompt,
    [Parameter(Mandatory,ParameterSetName='Input')][switch]$Stdin,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$')][string]$Workspace,
    [uri]$Endpoint = 'http://127.0.0.1:11434',
    [switch]$Json
)
$ErrorActionPreference = 'Stop'
if (!$Endpoint.IsAbsoluteUri -or !$Endpoint.IsLoopback -or $Endpoint.Scheme -notin 'http','https' -or
    $Endpoint.UserInfo -or $Endpoint.Query -or $Endpoint.Fragment -or $Endpoint.AbsolutePath -ne '/') {
    throw 'Choose a local Ollama endpoint such as http://127.0.0.1:11434.'
}
if ($Model -match '(:cloud|[-:]cloud(-|$))' -or $Model -match '://') {
    throw 'Choose an installed local model for this clipboard client.'
}
$utf8 = New-Object System.Text.UTF8Encoding($false)
if ($Stdin) {
    $reader = [IO.StreamReader]::new([Console]::OpenStandardInput(),[Text.UTF8Encoding]::new($false,$true))
    try { $Prompt = $reader.ReadToEnd() } finally { $reader.Dispose() }
}
if ([string]::IsNullOrWhiteSpace($Prompt)) { throw 'Supply a prompt, or pass -Stdin with UTF-8 text on stdin.' }
Add-Type -AssemblyName System.Net.Http
$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false
$handler.UseProxy = $false
$http = [Net.Http.HttpClient]::new($handler)
$http.BaseAddress = $Endpoint
$http.Timeout = [TimeSpan]::FromMinutes(4)
$server = $null
$writer = $null
$nextId = 0

function Send-Ollama([string]$Path, $Body) {
    $content = [Net.Http.StringContent]::new((ConvertTo-Json -Compress -Depth 80 -InputObject $Body), $utf8, 'application/json')
    $response = $null
    try {
        $response = $http.PostAsync($Path,$content).GetAwaiter().GetResult()
        $raw = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        if (!$response.IsSuccessStatusCode) {
            if ($Path -eq 'api/show' -and [int]$response.StatusCode -eq 404) {
                throw "Model '$Model' is unavailable. Choose one from ollama list or pull it first."
            }
            throw "Ollama returned HTTP $([int]$response.StatusCode) for $Path."
        }
        return (ConvertFrom-Json -InputObject $raw)
    } finally {
        if ($response) { $response.Dispose() }
        $content.Dispose()
    }
}

function Send-Mcp($Message) {
    $writer.WriteLine((ConvertTo-Json -Compress -Depth 80 -InputObject $Message))
}

function Invoke-Mcp([string]$Method, $Parameters) {
    $script:nextId++
    $id = $script:nextId
    Send-Mcp @{jsonrpc='2.0';id=$id;method=$Method;params=$Parameters}
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while ($deadline.ElapsedMilliseconds -lt 30000) {
        $read = $server.StandardOutput.ReadLineAsync()
        if (!$read.Wait([int][Math]::Max(1,30000-$deadline.ElapsedMilliseconds))) { break }
        $line = $read.Result
        if ($null -eq $line) { throw "AgentClipboard exited during $Method." }
        $reply = ConvertFrom-Json -InputObject $line
        if ($reply.id -ne $id -or $reply.method) { continue }
        if ($reply.error) { throw "MCP $Method failed with code $($reply.error.code)." }
        return $reply.result
    }
    throw "AgentClipboard timed out during $Method."
}

# ProcessStartInfo on .NET Framework takes one Windows command-line string.
function Quote-Argument([string]$Value) {
    return '"' + [regex]::Replace($Value,'(\\*)("|$)',{
        param($match)
        if ($match.Groups[2].Value) { return $match.Groups[1].Value * 2 + '\"' }
        return $match.Groups[1].Value * 2
    }) + '"'
}

try {
    $modelInfo = Send-Ollama 'api/show' @{model=$Model}
    if ($modelInfo.remote_model -or $modelInfo.remote_host) { throw 'Choose a model stored locally for inference.' }
    if ('tools' -notin $modelInfo.capabilities) { throw "Model '$Model' does not advertise tool calling." }

    $descriptor = Join-Path $PSScriptRoot 'agentclipboard.mcp.json'
    if ((Split-Path $PSScriptRoot -Leaf) -eq 'bin') { $descriptor = Join-Path (Split-Path $PSScriptRoot) 'clients\agentclipboard.mcp.json' }
    $manifest = Get-Content -Raw -Encoding UTF8 -LiteralPath $descriptor | ConvertFrom-Json
    $definition = $manifest.mcpServers.agentclipboard
    $arguments = @($definition.args)
    if ($Workspace) {
        $position = [Array]::IndexOf($arguments,'--workspace')
        if ($position -ge 0) { $arguments[$position+1] = $Workspace }
        else { $arguments += @('--workspace',$Workspace) }
    }
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $definition.command
    $start.Arguments = ($arguments | ForEach-Object { Quote-Argument $_ }) -join ' '
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.StandardOutputEncoding = $utf8
    # .NET Framework's redirected stdin uses the console encoding even when stdout is UTF-8.
    $server = [Diagnostics.Process]::Start($start)
    $writer = [IO.StreamWriter]::new($server.StandardInput.BaseStream,$utf8,4096,$true)
    $writer.AutoFlush = $true
    $hello = Invoke-Mcp 'initialize' @{protocolVersion='2025-11-25';capabilities=@{};clientInfo=@{name='agentclipboard-ollama';version='1'}}
    Send-Mcp @{jsonrpc='2.0';method='notifications/initialized'}
    $byName = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $tools = [Collections.Generic.List[object]]::new()
    $parameters = @{}
    do {
        $catalog = Invoke-Mcp 'tools/list' $parameters
        foreach ($tool in $catalog.tools) {
            if (!$byName.Add($tool.name)) { throw 'MCP returned a duplicate tool.' }
            $tools.Add(@{type='function';function=@{name=$tool.name;description=$tool.description;parameters=$tool.inputSchema}})
        }
        $parameters = @{cursor=$catalog.nextCursor}
    } while ($catalog.nextCursor)
    $messages = [Collections.Generic.List[object]]::new()
    $messages.Add(@{role='system';content=($hello.instructions + [Environment]::NewLine +
        'Use the named tools for requested clipboard actions. Use the tool results for your answer. A successful stage makes the item available for the user or UI driver to paste.')})
    $messages.Add(@{role='user';content=$Prompt})
    $calls = [Collections.Generic.List[object]]::new()
    while ($true) {
        $reply = Send-Ollama 'api/chat' @{model=$Model;messages=$messages.ToArray();tools=$tools.ToArray();stream=$false;options=@{temperature=0}}
        $message = $reply.message
        if ($message.role -ne 'assistant') { throw 'Ollama returned an invalid assistant message.' }
        if (!$message.tool_calls) {
            $originalEncoding = [Console]::OutputEncoding
            try {
                [Console]::OutputEncoding = $utf8
                if ($Json) {
                    ConvertTo-Json -Depth 12 -InputObject ([ordered]@{model=$Model;answer=$message.content;calls=$calls.ToArray()})
                } else { Write-Output $message.content }
            } finally { [Console]::OutputEncoding = $originalEncoding }
            break
        }
        $messages.Add($message)
        foreach ($call in $message.tool_calls) {
            $name = $call.function.name
            if (!$byName.Contains($name)) { throw "Model requested an unknown clipboard tool: $name" }
            if ($calls.Count -ge 10) { throw 'Stopped after ten tool calls. Inspect the recorded clipboard state before retrying.' }
            $params = $call.function.arguments
            if ($null -eq $params) { $params = @{} }
            $result = Invoke-Mcp 'tools/call' @{name=$name;arguments=$params}
            $data = $result.structuredContent
            if ($null -eq $data) { throw "Missing AgentClipboard receipt for $name." }
            $calls.Add([ordered]@{tool=$name;ok=$data.ok;code=$data.code})
            $feedback = @{role='tool';tool_name=$name;content=(ConvertTo-Json -Compress -Depth 80 -InputObject $data)}
            $images = @($result.content | Where-Object { $_.type -eq 'image' })
            if ($images.Count -and 'vision' -in $modelInfo.capabilities) { $feedback.images = @($images | ForEach-Object { $_.data }) }
            elseif ($images.Count) { $feedback.content += ' The requested thumbnail requires a vision-capable model.' }
            $messages.Add($feedback)
        }
    }
} finally {
    if ($server) {
        try { if ($writer) { $writer.Dispose() }; $server.StandardInput.Close() } catch [IO.IOException] {}
        try { if (!$server.HasExited -and !$server.WaitForExit(2000)) { $server.Kill(); $server.WaitForExit() } }
        finally { $server.Dispose() }
    }
    $http.Dispose()
}
