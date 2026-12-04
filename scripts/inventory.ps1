#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishDir,
    [Parameter(Mandatory)][string]$ProjectDir
)

$ErrorActionPreference = 'Stop'
$publish = (Resolve-Path -LiteralPath $PublishDir).Path
$project = (Resolve-Path -LiteralPath $ProjectDir).Path
$repo = Split-Path $PSScriptRoot -Parent
$assets = Get-Content -Raw -LiteralPath (Join-Path $project 'obj/project.assets.json') | ConvertFrom-Json -AsHashtable
$deps = Get-Content -Raw -LiteralPath (Join-Path $publish 'agentclip.deps.json') | ConvertFrom-Json -AsHashtable
$target = $deps.targets[$deps.runtimeTarget.name]
$properties = ([xml](Get-Content -Raw -LiteralPath (Join-Path $project 'AgentClip.csproj'))).Project.PropertyGroup
$linked = Join-Path $project "obj/Release/$($properties.TargetFramework)/$($properties.RuntimeIdentifier)/linked"
$locks = Get-Content -Raw -LiteralPath (Join-Path $project 'packages.lock.json') | ConvertFrom-Json -AsHashtable
$resolvedLock = @{}
foreach ($framework in $locks.dependencies.Values) {
    foreach ($entry in $framework.GetEnumerator()) {
        $resolvedLock["$($entry.Key)/$($entry.Value.resolved)"] = $entry.Value.contentHash
    }
}

function Save-Json([string]$FileName, $Object) {
    $json = ConvertTo-Json -Depth 30 -InputObject $Object
    [IO.File]::WriteAllText((Join-Path $publish $FileName), $json + [char]10, [Text.UTF8Encoding]::new($false))
}
function License([string]$Id) {
    switch ($Id) {
        'LicenseRef-DotNet-Library' { return @{license=[ordered]@{name='Microsoft .NET Library License';url='https://dotnet.microsoft.com/en-us/dotnet_library_license.htm'}} }
        'LicenseRef-Windows-SDK' { return @{license=[ordered]@{name='Microsoft Windows SDK License';url='https://learn.microsoft.com/en-us/legal/windows-sdk/license'}} }
        'LicenseRef-SQLite-Public-Domain' { return @{license=[ordered]@{name='SQLite public-domain dedication';url='https://www.sqlite.org/copyright.html'}} }
        { $_ -in 'MIT','Apache-2.0' } { return @{license=@{id=$Id}} }
        default { throw "Review the license expression before packaging: $Id" }
    }
}
function Property([string]$Name,[string]$Value) { return [ordered]@{name=$Name;value=$Value} }

$destination = Join-Path $publish 'LICENSES'
[IO.Directory]::CreateDirectory($destination) | Out-Null
$licenseRoot = Join-Path $repo 'LICENSES'
$sourceFile = Join-Path $licenseRoot 'SOURCES.json'
foreach ($source in (Get-Content -Raw -LiteralPath $sourceFile | ConvertFrom-Json)) {
    if ([IO.Path]::GetFileName($source.file) -ne $source.file) { throw 'Invalid checked-in license path' }
    $original = Join-Path $licenseRoot $source.file
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $original).Hash -ne $source.sha256) {
        throw "Upstream license bytes changed: $($source.file)"
    }
    Copy-Item -LiteralPath $original -Destination (Join-Path $destination $source.file) -Force
}
Copy-Item -LiteralPath $sourceFile -Destination $destination -Force
Copy-Item -LiteralPath (Join-Path $repo 'THIRD_PARTY_NOTICES.md') -Destination $publish -Force

$entries = [Collections.Generic.List[object]]::new()
$relations = @{}
$refFor = @{}
$ids = @{}
$partsByFile = @{}
$exceptions = @{
    'coreclr.dll'='LicenseRef-DotNet-Library'
    'Microsoft.DiaSymReader.Native.amd64.dll'='LicenseRef-DotNet-Library'
    'PresentationNative_cor3.dll'='LicenseRef-DotNet-Library'
    'vcruntime140_cor3.dll'='LicenseRef-DotNet-Library'
    'wpfgfx_cor3.dll'='LicenseRef-DotNet-Library'
    'D3DCompiler_47_cor3.dll'='LicenseRef-Windows-SDK'
}

function Add-Asset([string]$Relative,[string]$Owner,[string]$Original) {
    $key = $Relative.Replace('\','/')
    if (!$partsByFile.ContainsKey($key)) { $partsByFile[$key] = [Collections.Generic.List[object]]::new() }
    $partsByFile[$key].Add(@{owner=$Owner;original=$Original})
}
function Package-Directory([string]$Id,[string]$Version) {
    foreach ($base in $assets.packageFolders.Keys) {
        $dir = Join-Path $base ($Id.ToLowerInvariant() + '/' + $Version)
        if (Test-Path -LiteralPath $dir -PathType Container) { return $dir }
    }
    throw "Missing restored package: $Id $Version"
}

$appKey = @($deps.libraries.Keys | Where-Object { $deps.libraries[$_].type -eq 'project' })
if ($appKey.Count -ne 1) { throw 'Expected one application in the published .deps.json' }
$appName,$appVersion = $appKey[0].Split('/')
$appRef = "urn:agentclipboard:application:$appVersion"
$app = [ordered]@{type='application';'bom-ref'=$appRef;name='AgentClipboard';version=$appVersion;licenses=@(License 'MIT')}
$ids[$appRef] = @{name='AgentClipboard';version=$appVersion;license='MIT'}
$relations[$appRef] = [Collections.Generic.HashSet[string]]::new()
$refFor[$appName] = $appRef

$keys = @(@($assets.libraries.Keys) + @($deps.libraries.Keys) | Sort-Object -Unique)
foreach ($key in $keys) {
    if ($key -eq $appKey[0]) { continue }
    $name,$version = $key.Split('/')
    $pack = $name.StartsWith('runtimepack.',[StringComparison]::Ordinal)
    $id = if ($pack) { $name.Substring('runtimepack.'.Length) } else { $name }
    $dir = Package-Directory $id $version
    [xml]$xml = Get-Content -Raw -LiteralPath (Join-Path $dir ($id.ToLowerInvariant()+'.nuspec'))
    $meta = $xml.package.metadata
    if ($meta.id -ne $id -or $meta.version -ne $version) { throw "Mismatched cached nuspec: $key" }
    $expression = $meta.license.InnerText
    $licenses = @(License $expression)
    $purl = "pkg:nuget/$($id.ToLowerInvariant())@$version"
    $archive = Join-Path $dir ($id.ToLowerInvariant()+'.'+$version+'.nupkg')
    $archiveHash = (Get-FileHash -Algorithm SHA512 -LiteralPath $archive).Hash.ToLowerInvariant()
    $expected = [Convert]::ToHexString([Convert]::FromBase64String((Get-Content -Raw -LiteralPath ($archive+'.sha512')).Trim()))
    if ($expected -ne $archiveHash) { throw "Cached NuGet archive checksum mismatch: $key" }
    # NuGet's lock hash is the signed-package content hash; its archive digest includes the repository signature.
    $properties = [Collections.Generic.List[object]]::new()
    if (!$pack) {
        if (!$resolvedLock.ContainsKey($key) -or $resolvedLock[$key] -cne $assets.libraries[$key].sha512) {
            throw "Project restore does not match packages.lock.json: $key"
        }
        $properties.Add((Property 'agentclipboard:nuget-locked-content-sha512-base64' $resolvedLock[$key]))
    }
    $component = [ordered]@{type=if ($pack) {'framework'} else {'library'};'bom-ref'=$purl;name=$id;version=$version;
        purl=$purl;supplier=@{name=[string]$meta.authors};licenses=$licenses;hashes=@([ordered]@{alg='SHA-512';content=$archiveHash});
        externalReferences=@([ordered]@{type='distribution';url="https://www.nuget.org/packages/$id/$version"},
            [ordered]@{type='vcs';url=[string]$meta.repository.url})}
    if ($meta.copyright) { $component.copyright=[string]$meta.copyright }
    if ($meta.repository.commit) { $properties.Add((Property 'agentclipboard:source-commit' $meta.repository.commit)) }
    if ($pack) { $properties.Add((Property 'agentclipboard:windows-file-licenses' 'See the native file components and BINARY-INVENTORY.json for Microsoft binary exceptions.')) }
    if (!$target.Contains($key)) {
        $component.scope='excluded'
        $properties.Add((Property 'agentclipboard:usage' 'Build input. No runtime component under this package name appears in the published dependency manifest.'))
    }
    if ($properties.Count) { $component.properties=$properties.ToArray() }
    $entries.Add($component)
    $ids[$purl]=@{name=$id;version=$version;license=$expression}
    $refFor[$name]=$purl
    $relations[$purl]=[Collections.Generic.HashSet[string]]::new()
    if ($pack) {
        [xml]$files = Get-Content -Raw -LiteralPath (Join-Path $dir 'data/RuntimeList.xml')
        foreach ($item in $files.FileList.File) {
            $leaf = [IO.Path]::GetFileName([string]$item.Path)
            $relative = if ($item.Culture) { $item.Culture+'/'+$leaf } else { $leaf }
            Add-Asset $relative $purl (Join-Path $dir $item.Path)
        }
    } elseif ($target.Contains($key)) {
        foreach ($kind in 'runtime','native','resources') {
            foreach ($path in $target[$key][$kind].Keys) {
                $leaf = [IO.Path]::GetFileName($path)
                $locale = $target[$key][$kind][$path].locale
                $relative = if ($locale) { $locale+'/'+$leaf } else { $leaf }
                Add-Asset $relative $purl (Join-Path $dir $path)
            }
        }
    }
}

foreach ($e in $target.GetEnumerator()) {
    $name = $e.Key.Split('/')[0]
    $ref = $refFor[$name]
    foreach ($depName in $e.Value.dependencies.Keys) {
        if (!$refFor.ContainsKey($depName)) { throw "Unresolved published dependency: $depName" }
        $null=$relations[$ref].Add($refFor[$depName])
    }
    if ($name.StartsWith('runtimepack.')) { $null=$relations[$appRef].Add($ref) }
}

if (!('AgentClipboardPackaging.SQLiteVersion' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace AgentClipboardPackaging {
    public static class SQLiteVersion {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Entry();
        public static string[] Read(string fullPath) {
            IntPtr module=NativeLibrary.Load(fullPath);
            try {
                string ReadExport(string name) => Marshal.PtrToStringUTF8(
                    Marshal.GetDelegateForFunctionPointer<Entry>(NativeLibrary.GetExport(module,name))());
                return new[] {ReadExport("sqlite3_libversion"), ReadExport("sqlite3_sourceid")};
            } finally {NativeLibrary.Free(module);}
        }
    }
}
'@
}
$engineVersion,$sourceId = [AgentClipboardPackaging.SQLiteVersion]::Read((Join-Path $publish 'e_sqlite3.dll'))
$engineRef = "pkg:generic/sqlite@$engineVersion"
$entries.Add([ordered]@{type='library';'bom-ref'=$engineRef;name='SQLite engine';version=$engineVersion;purl=$engineRef;
    licenses=@(License 'LicenseRef-SQLite-Public-Domain');properties=@(Property 'agentclipboard:sqlite-source-id' $sourceId);
    externalReferences=@([ordered]@{type='website';url='https://www.sqlite.org/'})})
$relations[$engineRef]=[Collections.Generic.HashSet[string]]::new()
$null=$relations[$refFor['SQLitePCLRaw.lib.e_sqlite3']].Add($engineRef)

$binaries=[Collections.Generic.List[object]]::new()
$codeFiles=Get-ChildItem -LiteralPath $publish -Recurse -File |
    Where-Object { $_.Extension -in '.dll','.exe','.pdb' -or $_.Name -in 'agentclip.deps.json','agentclip.runtimeconfig.json' } |
    Sort-Object FullName
foreach ($file in $codeFiles) {
    $relative=[IO.Path]::GetRelativePath($publish,$file.FullName).Replace('\','/')
    $digest=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $originalDigest=$null
    if ($relative -in 'agentclip.dll','agentclip.exe','agentclip-wic.dll','agentclip-launcher.exe','agentclip.deps.json','agentclip.runtimeconfig.json','agentclip.pdb') {
        $owner=$appRef
    } else {
        $owner=$null
        foreach ($candidate in $partsByFile[$relative]) {
            if ((Get-FileHash -LiteralPath $candidate.original -Algorithm SHA256).Hash -eq $digest) {
                $owner=$candidate.owner
                break
            }
        }
        if (!$owner) {
            # ILLink rewrites managed assemblies. Match the exact linker output to the published
            # file and require a unique locked upstream assembly with the same identity.
            $linkedFile=Join-Path $linked $relative
            if (!(Test-Path -LiteralPath $linkedFile -PathType Leaf) -or
                (Get-FileHash -LiteralPath $linkedFile).Hash -ne $digest) { throw "Unmapped published binary: $relative" }
            $identity=[Reflection.AssemblyName]::GetAssemblyName($linkedFile).FullName
            $origins=@($partsByFile[$relative] | Where-Object {
                [Reflection.AssemblyName]::GetAssemblyName($_.original).FullName -ceq $identity
            })
            if ($origins.Count -ne 1) { throw "Ambiguous linker input for $relative" }
            $owner=$origins[0].owner
            $originalDigest=(Get-FileHash -LiteralPath $origins[0].original).Hash.ToLowerInvariant()
        }
    }
    $license=$ids[$owner].license
    $version=$file.VersionInfo.FileVersion
    if ($exceptions.ContainsKey($relative)) {
        $license=$exceptions[$relative]
        $fileRef="urn:agentclipboard:windows-file:$relative"
        $entries.Add([ordered]@{type='file';'bom-ref'=$fileRef;name=$relative;version=$version;
            hashes=@([ordered]@{alg='SHA-256';content=$digest});licenses=@(License $license)})
        $relations[$fileRef]=[Collections.Generic.HashSet[string]]::new()
        $null=$relations[$owner].Add($fileRef)
    }
    $row=[ordered]@{path=$relative;sha256=$digest;bytes=$file.Length;component=$ids[$owner].name;version=$ids[$owner].version;license=$license}
    if ($originalDigest) { $row.transformation='ILLink'; $row.upstream_sha256=$originalDigest }
    if ($version) { $row.fileVersion=$version }
    if ($relative -eq 'e_sqlite3.dll') { $row.embeddedEngine=[ordered]@{version=$engineVersion;sourceId=$sourceId;license='LicenseRef-SQLite-Public-Domain'} }
    $binaries.Add($row)
}
$graph=foreach ($ref in ($relations.Keys | Sort-Object)) { [ordered]@{ref=$ref;dependsOn=@($relations[$ref] | Sort-Object)} }
Save-Json 'BINARY-INVENTORY.json' ([ordered]@{platform='win-x64';files=$binaries.ToArray()})
Save-Json 'SBOM.cdx.json' ([ordered]@{bomFormat='CycloneDX';specVersion='1.5';version=1;metadata=@{component=$app};
    components=$entries.ToArray();dependencies=@($graph)})
Write-Host "Inventoried $($binaries.Count) runtime files and $($entries.Count) components. SQLite $engineVersion."
