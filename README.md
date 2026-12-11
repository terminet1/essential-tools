# Essential Tools

Auto Sort and Flask Master in one LocalExile mod, plus the StartKit module and the leagues that enable it.
Version 1.2.0.

| | |
|---|---|
| `Mods/Source/essentialtools/` | the mod's source: server half (`Server/`), LECE client half (`Client/`), the shared wire contracts in its root |
| `Modules/Core/Player/StartKit/` | the server module's source: a new character starts fully equipped (Seven-League Step, Tabula Rasa, Goldrim, rares rolled at the configured affix level) with gold |
| `Leagues/*/modules.json` | the leagues that list `Core/Player/StartKit` |
| `Release/` | the compiled halves, laid out as they land in a LocalExile install |

## Install from the compiled halves

Copy each of these over your LocalExile tree, then restart the Gateway (for the module) and the client
(for the client half):

| From | To |
|---|---|
| `Release/Mods/Binaries/essentialtools/` | `Mods/Binaries/essentialtools/` |
| `Release/Client/Mods/essentialtools/` | `Client/Mods/essentialtools/` |
| `Release/Modules/Core/Player/StartKit/` | `Modules/Core/Player/StartKit/` |

The Gateway compiles the mod's server scripts itself and hot-reloads `Mods/Binaries/`; the module loads from
its own `bin/` when a league that lists it starts, and the league lists are read once at Gateway startup, so a
restart is what makes a newly listed module load.

## Build it yourself

```
dotnet build Mods/Source/essentialtools/Server/EssentialTools.csproj
dotnet build Mods/Source/essentialtools/Client/EssentialTools.Client.csproj
dotnet build Modules/Core/Player/StartKit/StartKit.csproj
```

The mod's own README is `Mods/Source/essentialtools/README.md`, and the module's is
`Modules/Core/Player/StartKit/README.md`.

## What each part does

* **Auto Sort** - `/sort inventory|stash|all|tabs`, `/unequip`, `/destroy`, `/quad`, `/equipbest`, and
  `/autopick` for ground pickup within a radius; a panel with the pickup toggles, a bridge-backed minimap
  (the overlay mod's own chunked walkability), pickup toasts at the centre of the screen, and a keys strip.
* **Flask Master** - life, mana and utility flasks used from the player's own pools and buffs, each flask
  identified by what the inventory says is in its slot, with an FPS/CPU readout.
* **Spectres** - the Spectre Manager's library, laying, raising and unsummoning, driven from an ImGui panel
  with pages of ten.
* **Auras** - each modelled aura at a gem level 1-25, no reservation, scaled by the character's own aura
  effect; the buff icon rides the area's own Buffs component.
* **StartKit** - a new character's first login is fully equipped, with gold.
