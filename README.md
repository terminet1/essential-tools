# Essential Tools

Auto Sort and Flask Master in one LocalExile mod, plus the StartKit module and the leagues that enable it.

| | |
|---|---|
| `Mods/Source/essentialtools/` | the mod: server half (`Server/`), LECE client half (`Client/`), the shared wire contracts in its root |
| `Modules/Core/Player/StartKit/` | the server module: a new character starts fully equipped (Seven-League Step, Tabula Rasa, Goldrim, rares rolled at the configured affix level) with gold |
| `Leagues/*/modules.json` | the leagues that list `Core/Player/StartKit` |

The mod's own README is `Mods/Source/essentialtools/README.md`, and the module's is
`Modules/Core/Player/StartKit/README.md`.

## Building

```
dotnet build Mods/Source/essentialtools/Server/EssentialTools.csproj
dotnet build Mods/Source/essentialtools/Client/EssentialTools.Client.csproj
dotnet build Modules/Core/Player/StartKit/StartKit.csproj
```

The Gateway compiles the mod's server scripts into `Mods/Binaries/essentialtools/` and loads the module from
its own `bin/` when a listed league starts; the client half goes to `Client/Mods/essentialtools/`.
