[CmdletBinding()]
param([string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repo 'artifacts' }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null
$dotnet = Join-Path $repo '.tools\dotnet\dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$project = Join-Path $repo 'src\AgentClip'
$version = ([xml](Get-Content (Join-Path $project 'AgentClip.csproj') -Raw)).Project.PropertyGroup.Version
$buildRoot = Join-Path $OutputDirectory ('build-' + [guid]::NewGuid().ToString('N'))
$releaseDir = Join-Path $buildRoot 'AgentClipboard'
function Invoke-Sdk([string[]]$Arguments) {
    & $dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "The .NET SDK exited with code $LASTEXITCODE" }
}
Push-Location $repo
try {
    Invoke-Sdk @('restore',$project,'--locked-mode','--runtime','win-x64')
    Invoke-Sdk @('publish',$project,'-c','Release','-r','win-x64','--self-contained','true','--no-restore',
        '-p:ContinuousIntegrationBuild=true','-p:DebugType=None','-p:DebugSymbols=false','-warnaserror','-o',$releaseDir)
    foreach ($name in 'README.md','CHANGELOG.md','CONTRIBUTING.md','LICENSE') {
        Copy-Item -LiteralPath (Join-Path $repo $name) -Destination $releaseDir
    }
    # Source and verification receipts live on GitHub. Keep the portable README's links usable after extraction.
    $readme = Join-Path $releaseDir 'README.md'
    $webRoot = "https://github.com/ehwwpk/AgentClipboard/blob/v$version/"
    $portableReadme = [regex]::Replace([IO.File]::ReadAllText($readme), '\]\((?=(?:evidence/|tests/))', "]($webRoot")
    # The public installer pins this ZIP's digest after publication. Never embed the previous installer in the ZIP.
    $quickInstall = 'https://github.com/ehwwpk/AgentClipboard#quick-install'
    $portableReadme = $portableReadme.Replace('](install.ps1)', "]($quickInstall)")
    $portableReadme = [regex]::Replace($portableReadme, '(?s)<!-- release-installer:start -->.*?<!-- release-installer:end -->',
        "Run the [pinned Windows installer]($quickInstall) to connect your clients. To use this extracted copy directly, run ``.\agentclip.exe doctor`` in PowerShell.")
    [IO.File]::WriteAllText($readme,$portableReadme,[Text.UTF8Encoding]::new($false))
    Copy-Item -LiteralPath (Join-Path $repo 'docs'),(Join-Path $repo 'examples'),(Join-Path $repo 'clients') -Destination $releaseDir -Recurse
    & (Join-Path $PSScriptRoot 'inventory.ps1') -PublishDir $releaseDir -ProjectDir $project
    $versionText = & (Join-Path $releaseDir 'agentclip.exe') --version
    if ($LASTEXITCODE -ne 0 -or $versionText -ne $version) { throw 'Published executable version check failed' }
    $zipName = "AgentClipboard-$version-win-x64.zip"
    $tempZip = Join-Path $buildRoot $zipName
    [IO.Compression.ZipFile]::CreateFromDirectory($releaseDir,$tempZip,[IO.Compression.CompressionLevel]::Optimal,$true)
    $zip = Join-Path $OutputDirectory $zipName
    [IO.File]::Move($tempZip,$zip,$true)
    $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$zip.sha256","$hash  $zipName" + [Environment]::NewLine,[Text.UTF8Encoding]::new($false))
    Write-Output "Portable release $zip"
    Write-Output "SHA-256 $hash"
} finally { Pop-Location }

