# DHN Loadout

Windows launcher for our LAN group: game library, voting, suggestions and chat, backed by OneDrive for Business and Microsoft Lists.

There is no server and no app registration. Everyone signs in with their own Microsoft account and SharePoint permissions decide who can read or write what. Downloads are checked against SHA-256 before anything gets unpacked.

German and English UI.

## Build

.NET Framework 4.8, built with the .NET SDK (Windows desktop workload):

```
dotnet build Launcher/DHN.Launcher.csproj -c Release
```

The result is a single EXE in `Launcher/bin/Release/net48/`. The admin tools are part of the same EXE and only show up for the workspace owner.

To bake your workspace links into the EXE, copy `Microsoft365/dhn-workspace.example.json` to `Microsoft365/dhn-workspace.configured.json` and fill it in. That file is ignored by git. Without it the launcher asks for the links on first start.

## License

GPL-3.0, see [LICENSE](LICENSE). The CoD 4 profile code in `Launcher/Cod4Profile.cs` is based on [iwmtool](https://github.com/spmn/iwmtool) by spmn.
