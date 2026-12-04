[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$source = Join-Path (Split-Path $PSScriptRoot -Parent) 'src\native'
if (!(Get-Command cl.exe -ErrorAction SilentlyContinue) -or $env:VSCMD_ARG_TGT_ARCH -ne 'x64') {
    $finder = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'
    $vs = & $finder -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (!$vs) { throw 'Building requires the Visual Studio C++ x64 tools and Windows SDK.' }
    $toolsVersion = (Get-Content -Raw -LiteralPath (Join-Path $vs 'VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt')).Trim()
    $vc = Join-Path $vs "VC\Tools\MSVC\$toolsVersion"
    $kits = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots' -Name KitsRoot10).KitsRoot10
    $sdk = Get-ChildItem -LiteralPath (Join-Path $kits 'Include') -Directory |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'um\wincodec.h') } |
        Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    if (!$sdk) { throw 'The Windows SDK headers are required to build.' }
    $env:INCLUDE = "$vc\include;$($sdk.FullName)\um;$($sdk.FullName)\shared;$($sdk.FullName)\ucrt;$($sdk.FullName)\winrt"
    $env:LIB = "$vc\lib\x64;$kits\Lib\$($sdk.Name)\um\x64;$kits\Lib\$($sdk.Name)\ucrt\x64"
    $env:Path = "$vc\bin\Hostx64\x64;$env:Path"
}
$out = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
Push-Location -LiteralPath $out
try {
    $flags = @('/nologo','/std:c++17','/O2','/MT','/EHsc','/W4','/WX','/guard:cf','/utf-8')
    & cl.exe @flags /LD (Join-Path $source 'wic.cpp') /Fe:agentclip-wic.dll /link /Brepro windowscodecs.lib ole32.lib
    if ($LASTEXITCODE) { throw 'Windows Imaging Component bridge build failed.' }
    & cl.exe @flags (Join-Path $source 'launcher.cpp') /Fe:agentclip-launcher.exe /link /Brepro
    if ($LASTEXITCODE) { throw 'Stable launcher build failed.' }
} finally { Pop-Location }
