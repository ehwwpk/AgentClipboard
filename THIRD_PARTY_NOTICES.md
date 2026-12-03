# Third-party notices

AgentClipboard's original source is licensed under MIT. The portable Windows release includes the following components with their upstream terms.

| Component | License and provenance |
| --- | --- |
| .NET runtime and Windows Desktop/WPF | The runtime packs declare MIT. Microsoft assigns separate binary terms to the Windows files listed below. The packs' MIT texts and runtime, WPF and Windows Forms notices are in `LICENSES/`. [Microsoft's Windows binary license map](https://github.com/dotnet/core/blob/6c25b9da384e8d8a16fd12c79da8a8aa6bdfc6a1/license-information-windows.md) |
| Microsoft.Data.Sqlite, Microsoft.Extensions libraries and protected-data support | MIT from the .NET Foundation, Microsoft and contributors. The self-contained Windows Desktop runtime supplies the shipping implementation of System.Security.Cryptography.ProtectedData. The referenced NuGet package also appears in the build inventory. [EF Core](https://github.com/dotnet/efcore), [.NET Extensions](https://github.com/dotnet/extensions) |
| ModelContextProtocol and ModelContextProtocol.Core | Apache-2.0. Copyright Model Context Protocol, a Series of LF Projects, LLC. The SDK license and complete upstream third-party notices are included in `LICENSES/MCP-*`. [C# SDK](https://github.com/modelcontextprotocol/csharp-sdk/tree/4cbf42ef107763f0bc75c358af8cb2dfe47a769a) |
| SQLitePCLRaw managed provider, core, bundle and native packaging | Apache-2.0. Copyright 2014–2024 SourceGear, LLC. Both the license and upstream NOTICE are included. [SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw/tree/a89750630f7f00038489eb41952c6edd9d189f60) |
| SQLite engine inside e_sqlite3.dll | The SQLite authors dedicate their engine to the public domain. The DLL's embedded engine version and full source ID are read directly at packaging time. The SQLitePCLRaw distribution also carries its own package license and notices. [SQLite copyright](https://www.sqlite.org/copyright.html) |

## Windows binary terms

Microsoft's .NET Library License applies to `coreclr.dll`, `Microsoft.DiaSymReader.Native.amd64.dll`, `PresentationNative_cor3.dll`, `vcruntime140_cor3.dll` and `wpfgfx_cor3.dll`. The Windows SDK license applies to `D3DCompiler_47_cor3.dll`. These unmodified components are distributed with this Windows application under their accompanying terms. The texts are in `LICENSES/DotNet-Library-License.txt` and `LICENSES/Windows-SDK-License.rtf`. Microsoft documents application-local redistribution of the shader compiler. [Microsoft .NET Library License](https://dotnet.microsoft.com/en-us/dotnet_library_license.htm), [Windows SDK license](https://learn.microsoft.com/en-us/legal/windows-sdk/license), [Direct3D compiler redistribution](https://learn.microsoft.com/en-us/windows/win32/directx-sdk--august-2009-)

## Inventory

`SBOM.cdx.json` in the release is a CycloneDX 1.5 package and dependency inventory. It includes NuGet versions, archive hashes, individual Windows binary license exceptions and the SQLite engine's source ID. `BINARY-INVENTORY.json` maps the shipped runtime files to components, versions, licenses and SHA-256 hashes. Upstream license and notice sources and hashes are in `LICENSES/SOURCES.json`.
