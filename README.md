# Infinite Stash 1.1.0

Client and server mod for a local SPT 5.0.1 installation. See [INSTALL.txt](INSTALL.txt) for setup, settings, profile backups and removal.

## Build from source

Use Windows with the .NET 10 targeting pack and the .NET 10 or 11 SDK. The release was built with SDK 11.0.101 for net10.0. Start SPT 5.0.1 once to generate the BepInEx interop assemblies, then close the game and the server.

From the directory containing Infinite-stash.slnx, run these commands in PowerShell. Enter the game directory containing EscapeFromTarkov.exe, BepInEx and SPT_Runtime.

```powershell
$env:SptRoot = Read-Host "SPT game folder"
dotnet build Infinite-stash.slnx -c Release
```

For Visual Studio, set the SptRoot environment variable before launching the IDE or create an untracked Directory.Build.local.props next to Directory.Build.props. Replace the example path with your installation.

```xml
<Project>
  <PropertyGroup>
    <SptRoot>D:\SPT</SptRoot>
  </PropertyGroup>
</Project>
```

The build reads references from your SPT installation. It writes the following files under the repository and leaves the game directory unchanged.

| Build output | Destination relative to the game directory |
| --- | --- |
| `infinitestash/bin/Release/net10.0/InfiniteStash.Client.dll` | `BepInEx/plugins/InfiniteStash/` |
| `Infinite stash/bin/Release/net10.0/InfiniteStash.Server.dll` | `SPT_Runtime/user/mods/InfiniteStash/` |

Copy LICENSE and INSTALL.txt to the client destination. Zip the two directory trees with BepInEx and SPT_Runtime at the archive root. Exclude configuration files, local build paths, game libraries, profiles and build intermediates.

## License

[MIT](LICENSE). The project uses the game and SPT assemblies provided by the local installation.
