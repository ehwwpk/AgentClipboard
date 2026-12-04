[CmdletBinding()]
param([string]$ZipPath, [string]$EvidenceDirectory, [string]$ExtractionDirectory)
$ErrorActionPreference='Stop'
$repo = Split-Path $PSScriptRoot -Parent
if (!$ZipPath) {
    $version = ([xml](Get-Content -Raw (Join-Path $repo 'src\AgentClip\AgentClip.csproj'))).Project.PropertyGroup.Version
    $ZipPath=Join-Path $repo "artifacts\AgentClipboard-$version-win-x64.zip"
}
if (!$EvidenceDirectory) { $EvidenceDirectory=Join-Path $repo 'evidence' }
$zip=(Resolve-Path -LiteralPath $ZipPath).Path
$expected=((Get-Content -LiteralPath "$zip.sha256" -Raw).Trim() -split '\s+')[0]
$hash=(Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($hash -ne $expected) { throw 'Release checksum mismatch' }
[IO.Directory]::CreateDirectory($EvidenceDirectory) | Out-Null
$extraction=if ($ExtractionDirectory) { [IO.Path]::GetFullPath($ExtractionDirectory) } else {
    Join-Path (Split-Path $zip -Parent) ('Extracted Release '+[guid]::NewGuid().ToString('N'))
}
if (Test-Path -LiteralPath $extraction) { throw 'Choose a new extraction directory.' }
[IO.Compression.ZipFile]::ExtractToDirectory($zip,$extraction)
$release=Join-Path $extraction 'AgentClipboard'
$exe=Join-Path $release 'agentclip.exe'
$python=(Get-Command python -CommandType Application | Select-Object -First 1).Source
$dotnet=Join-Path $repo '.tools\dotnet\dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet=(Get-Command dotnet -CommandType Application | Select-Object -First 1).Source }
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_NOLOGO='1'
function Run-Check([string]$program,[string[]]$paramsForCheck) {
    & $program @paramsForCheck
    if ($LASTEXITCODE) { throw "Verification command failed with exit code $LASTEXITCODE" }
}
function Report-Path([string]$name) { Join-Path $EvidenceDirectory "$name.json" }
Push-Location $repo
try {
    foreach ($suite in @('storage/StorageChecks','files/FaultChecks','native/WorkerChecks')) {
        $project="tests/$suite.csproj"
        Run-Check $dotnet @('restore',$project,'--locked-mode')
        Run-Check $dotnet @('build',$project,'-c','Release','--no-restore')
    }
    Run-Check $dotnet @('run','--no-build','-c','Release','--project','tests/storage/StorageChecks.csproj','--','--evidence',(Report-Path 'storage-faults'))
    Run-Check $python @('scripts/check_inventory.py',$release,'--evidence',(Report-Path 'inventory'))
    Run-Check $python @('tests/storage/verify.py',$exe,'--evidence',(Report-Path 'storage'))
    Run-Check $python @('tests/delivery/verify.py',$exe,'--evidence',(Report-Path 'delivery'))
    $folderCases=@(Run-Check $python @('tests/folders/verify.py',$exe) | Where-Object { $_ -like 'PASS *' } | ForEach-Object { $_.Substring(5) })
    if (!$folderCases.Count) { throw 'The folder suite produced no receipts.' }
    [ordered]@{status='passed';passed=$folderCases.Count;cases=$folderCases} | ConvertTo-Json |
        Set-Content -LiteralPath (Report-Path 'folders') -Encoding utf8NoBOM
    foreach ($suite in @('files','native','contract','desktop')) {
        $targetArgs = if ($suite -eq 'native') { @('--exe',$exe) } else { @($exe) }
        Run-Check $python (@('tests/station.py','--',$python,"tests/$suite/verify.py") + @($targetArgs) + @('--report',(Report-Path $suite)))
    }
    Run-Check $python @('tests/contract/onboarding.py',$exe,'--report',(Report-Path 'contract-codex'))
    Run-Check $python @('tests/portable/verify.py','--exe',$exe,'--report',(Report-Path 'portable'))
    Run-Check $python @('tests/station.py','--',$dotnet,'run','--project','tests/files/FaultChecks.csproj','--no-build','-c','Release','--',(Report-Path 'file-faults'))
    $workerOutput=@(Run-Check $python @('tests/station.py','--',$dotnet,'run','--project','tests/native/WorkerChecks.csproj','--no-build','-c','Release','--','--private-station'))
    $workerCases=@($workerOutput | Where-Object { $_ -like 'PASS *' } | ForEach-Object { $_.Substring(5) })
    if ($workerCases.Count -eq 0) { throw 'The native worker suite produced no case receipts' }
    [ordered]@{status='passed';passed=$workerCases.Count;cases=$workerCases} | ConvertTo-Json |
        Set-Content -LiteralPath (Report-Path 'worker-faults') -Encoding utf8NoBOM
    $record=[ordered]@{ zip=[IO.Path]::GetFileName($zip);zip_sha256=$hash;zip_bytes=(Get-Item -LiteralPath $zip).Length
        assembly_product_version=(Get-Item -LiteralPath (Join-Path $release 'agentclip.dll')).VersionInfo.ProductVersion
        executable_sha256=(Get-FileHash -LiteralPath $exe).Hash.ToLowerInvariant()
        managed_sha256=(Get-FileHash -LiteralPath (Join-Path $release 'agentclip.dll')).Hash.ToLowerInvariant()
        windows_build=[Environment]::OSVersion.Version.ToString();release_suites='passed' }
    $record | ConvertTo-Json | Set-Content -LiteralPath (Report-Path 'release') -Encoding utf8NoBOM
    Write-Output "Verified $exe"
} finally { Pop-Location }

