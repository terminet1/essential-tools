# Essential Tools

Auto Sort and Flask Master in one LocalExile mod, plus the StartKit starting-gear module and the leagues that
list it. Version 1.2.0.

- **Author** S1CKGAMIN
- **Mod id** `essentialtools` (server half `essentialtools.dll`, client half `essentialtools.Client.dll`)
- **Module id** `StartKit`
- **Client build** 3.29.3d and 3.29.3c; **SDK** LECE 1.6.11+; **runtime** .NET 10

| | |
|---|---|
| `Mods/Source/essentialtools/` | the mod's source: server half (`Server/`), LECE client half (`Client/`), the shared wire contracts in its root |
| `Modules/Core/Player/StartKit/` | the server module's source |
| `Leagues/*/modules.json` | the leagues that list `Core/Player/StartKit` |
| `Release/` | the compiled halves, laid out exactly as they land in a LocalExile install |

### Status

| Feature | |
|---|---|
| Auto Sort, pickup, toasts, flasks, minimap, spectres, StartKit | working |
| **Auras** | **partially working — see section 9.** The icon shows and nothing crashes, but the character's stats may not change yet |

Everything else is usable; the auras are the one part still being finished, and they are marked as such wherever they
appear in this document.

### Credits

Essential Tools stands on the work of the mods it takes from, and their authors keep theirs:

| Feature taken from | Mod | Author |
|---|---|---|
| the spectre library, its laying, raising, unsummoning and the info window (section 8) | **Spectre Manager** (`spectremanager`) | **PonyWarrior** |
| the minimap's walkability chunks, the toast pattern the pickup feed uses, the ImGui vocabulary and the HUD strip (sections 5, 7) | **In-Game Overlay** (`overlay`) | **evrydayjunglist** |
| the ground pickup's loot rules (section 4) | **Currency Aura** (`currencyaura`) | **EveryDayEngineering** |

The Spectre Manager's own code (its library book, its report and its wording) is ported into this mod's server
half with its authors' comments intact; the overlay mod's minimap protocol, chunk framing and window patterns
are mirrored so a client that speaks one speaks both. Their mods are the best place to read about what each
piece does, and they — not this mod — are the ones to thank for it.

---

## 1. Install from the compiled halves

No build needed. Copy each of these over your LocalExile tree, keeping the paths:

| From | To |
|---|---|
| `Release/Mods/Binaries/essentialtools/` | `Mods/Binaries/essentialtools/` |
| `Release/Client/Mods/essentialtools/` | `Client/Mods/essentialtools/` |
| `Release/Modules/Core/Player/StartKit/` | `Modules/Core/Player/StartKit/` |

Then:

1. **Restart the Gateway.** It compiles the mod's server scripts into `Mods/Binaries/` (about a second after the
   last file lands) and hot-reloads them, but a league's module list is read once at startup — the StartKit
   module only loads after a restart.
2. **Restart the client.** The client half is a LECE plugin, loaded once at game start.
3. In game, enable the mod if you have not: `/mod_enable essentialtools`, or Waypoint → Mods.

The module's part is per-league: a league lists it in `Leagues/<name>/modules.json`, and the sixteen playable
leagues shipped here do. To add or remove it per league without touching the files, put it in
`data/league-modules.json` — `{"Standard": {"add": ["Core/Player/StartKit"]}}` or `remove`.

### Build it yourself

```
dotnet build Mods/Source/essentialtools/Server/EssentialTools.csproj
dotnet build Mods/Source/essentialtools/Client/EssentialTools.Client.csproj
dotnet build Modules/Core/Player/StartKit/StartKit.csproj
```

---

## 2. The keys

`Start Hidden`. The panel and Flask Master open nothing at login — the keys strip in the top-left corner says
which key opens what, and stays on screen while every window is closed (a checkbox on the panel turns it off).

| Key | Opens |
|---|---|
| `Y` | sort the inventory |
| `J` | sort every open stash tab |
| `G` or `,` | show or hide the main panel |
| `P` | pin or unpin the panel (`NoMove`) |
| `M` | show or hide the minimap |
| `.` | show or hide Flask Master |
| `L` | show or hide the spectre library |
| `O` | show or hide the auras panel |

`G`, `P` and `M` collide with stock Path of Exile binds (Atlas, PassiveTree, Microtransactions); the sort keys
`Y` and `J` do not suppress the game's own input, because blocking them left the client's input system
mid-drag and the inventory stopped answering clicks. Every bind lives in `Client/Mods/keybinds.json` and can be
changed there.

The inventory's own toolbar also carries a **Sort** button, which sorts everything (or opens the panel when it
is hidden) without touching a keybind.

---

## 3. Auto Sort

| Command | |
|---|---|
| `/sort` | the inventory **and** every stash tab you have open |
| `/sort inventory` | the inventory and the expanded one only |
| `/sort stash [n]` | every open tab, or only tab `n` |
| `/sort stash <names>` | comma-separated tab names, or a substring that matches one |
| `/sort tabs` | list the open tabs |
| `/unequip` | move everything you are wearing back into your inventory |
| `/destroy [confirm]` | permanently delete the inventory's items (asked twice — it cannot be undone) |
| `/quad` | move everything in your inventory into the 24×24 Quad Stash tab |
| `/equipbest` | equip the items with the best affixes |

Items are grouped by family (currency first, then the currency families, gems, flasks, jewels, weapons,
armour, and so on) and packed side by side; a slotted tab (currency, essence, fragment, map, divination,
unique, delve, blight) puts each type into the slot the client's own layout gives it. The order is a setting:

| Setting | Values | Default |
|---|---|---|
| `by` | `type` or `value` | `type` |

`by type` groups identical base types together, best item first. `by value` puts uniques, then rares, then
magics, then normals first, still grouped by family.

Items move one at a time through the cursor, in the exact sequence the client's own drag produces, so the icons
move on screen. A sort while you are holding an item is refused with “put the item you are holding back first”.

---

## 4. Auto pickup

The panel's **Auto pickup** checkbox drives `/autopick`, which picks up what you walk over:

| Control | |
|---|---|
| `Auto pickup` | the master switch |
| `Radius` | 1..100 cells |
| `Pick up gold` | its own on/off, with **Gold radius** beside it (1..100) |

It takes every currency the game can drop, the way Currency Aura's ground loot does: the currency item classes
(`StackableCurrency` covers orbs, essences, fossils, resonators, catalysts, oils, splinters and shards;
`Incubators` is its own class), the scarab and fragment families, divination cards, and gold while its box is
ticked. Stacks honour the party's loot allocation, and items the client has no create for outside the area's
frame are left alone.

---

## 5. Pickup toasts

A transient strip at the centre of the screen (the overlay mod's own pattern, at the opposite corner to its).

- **each item is one line**, keyed on its item id: picking up three Scroll Fragments shows `+3 Scroll Fragment`,
  and four more makes it `+7` — the count is what was picked up, not how many times
- a different item starts a new line; a **renewed stack restarts its own countdown**
- lines leave **one by one, oldest first**, each five seconds after it was registered (the default)
- the strip **rises a few pixels** when a new line appears, eased out over 160 ms
- **Toast seconds** (1–30 s) sets the lifetime, saved with the rest of the window state
- only what is picked up counts: the first inventory snapshot that actually holds the character's items sets
  the baseline, so nothing already owned is ever listed — a login's existing inventory never registers

---

## 6. Flask Master

The sort panel's **Flask Master** button (or `.`) opens it.

| Control | |
|---|---|
| `Auto flask` | the master switch |
| `Press every` | 1..5000 ms — how often a key may be sent at all |
| `Only alive` | nothing is pressed while the character is dead |

Each of the five flask slots is one block, titled with **the flask the inventory says is actually in that slot**
(the item's own name, read from the belt), so swapping a flask renames itself. Its checkbox is that flask's own
on/off — checked = on, unchecked = off.

- **Life** flasks are pressed while life is below the life percentage
- **Mana** flasks while mana is below the mana percentage
- **Utility** flasks are pressed again the moment their effect runs out: the SDK reports every active flask
  effect with its own slot (`ActiveBuffInfo.IsFlask` / `FlaskSlot`), so “the effect ran out” is exact, and the
  effect's own duration is the floor when no buff is reported at all

The level slider re-applies at once while an aura... while a flask runs. Toggle key binds (`VK_*`-style text)
are accepted live: type one and press Rebind, and the change survives in the mod's own `flasks.json`.

The panel's first line is an FPS and CPU readout, refreshed once a second.

---

## 7. Minimap

Its own window (`M`, or the panel's checkbox), drawn from the walkability the server sends:

- the server reads the area's grid one bit per cell, deflates and base64s it, and sends it in chunks — the
  overlay mod's own algorithm, so a grid that renders there renders here
- **Follow** keeps the player centred, **Entities** shows them (monsters red, the rest amber), **Zoom** scales
  the grid, **Reload** re-requests, **Centre** resets
- the window is **resizable**, with a floor of 340×200 scaled pixels and a first-use size of 700×460
- **drag** pans, **wheel** zooms, **right-click** travels to that cell through the bridge (the game's own
  teleport: clamp to the grid, snap to the nearest walkable cell, refused while dead)
- the request fires on area entry, so a new area re-requests automatically

Areas wider or taller than 2048 cells show their top-left 2048² — the clamp both halves agree on.

---

## 8. Spectres

The Spectre Manager's library, laying, raising and unsummoning, with this mod's ImGui panel instead of the
game's own. The sort panel's **Spectres** button (or `L`) opens it.

- the list is **paginated at ten rows**, with `< Prev` / `Next >` on the header line
- each row: **Lay** (a spectral corpse at your feet), **Raise** (casts your own gem on it, replacing a summoned
  spectre at the limit), **Fav** / **Forget** (two clicks), **Info** (its stats, skills and modifiers, base and
  summoned, in a second window)
- the library is the game's own: every spectre you raise is remembered, corpse-item spectres with their stored
  items, and the game's bank is imported once per character
- scope radios switch between this character's library and the account's, in this league
- saved libraries carry over from the Spectre Manager mod

The chat commands say the same thing: `/spectres`, `/spectres <number or name>`, `/spectres forget <number>`,
`/spectres fav <number>`, `/spectres scope character|account`.

---

## 9. Auras

> **Not fully working.** The aura's buff icon appears on the character and nothing crashes, but the effect on
> the character's stats does not apply yet — armour, life, resistances and damage do not move. The mechanism is
> right (see below) and the remaining step is documented at the end of this section; everything else in the mod
> is unaffected by it.

Each aura the server models, at the gem level you pick. The sort panel's **Auras** button (or `O`) opens it.

- 26 auras: Determination, Grace, Discipline, Precision, Haste, Anger, Hatred, Wrath, Zealotry, Malevolence,
  Envy, Clarity, Vitality, the four Purities, Pride, Arctic Armour, Tempest Shield, the Aspects, Temporal Rift
- one row per aura: its checkbox (**checked = on at the level shown**) and a **1–25 level slider** that
  re-applies while it runs; **All off** turns everything off
- what makes it the gem's effect rather than an approximation: the aura's own stats are read at that level the
  way the gateway resolves a gem of that level (`SkillCatalog.EffectStats`), the mana, life and rage cost keys
  are zeroed, and the record goes where the gateway's own aura maths reads it — so the character's increased
  aura effect gear and passives scale it, exactly as they scale a gem
- the **buff icon** rides the area's own Buffs component with the aura's BuffDefinitions row and its action
  hash, which is the same pair the gateway sends for an aura of the character's own
- nothing is ever reserved

`/aura <name> [level 1-25|off]` and `/aura list` say the same in chat. The auras run again after a relogin.

**Known limitation.** The gateway's aura reconcile drops an aura whose skill id is not one of the character's
own gems; the mod puts it straight back each second, and the buff icon shows, but the character's *stats* are
not yet rebuilt with it in place — so the panel's armour, life and resistance rows may not move. The next step
is to deliver the same scaled values through the documented `GameEvents.Stats` / `PlayerStatSources` hooks.

---

## 10. StartKit (the module)

A new character's first login is fully equipped:

| Slot | Item |
|---|---|
| Boots | **Seven-League Step** — movement speed from the start |
| Body armour | **Tabula Rasa** — a seven-socketed white |
| Helmet | **Goldrim** — resistances, so the first act is survivable |
| Gloves, belt, amulet, two rings | **rares** with affixes suitable for the character's own minimum level |
| Weapon | a **rare** of the class's own level-1 base — a wand for a Witch, a bow for a Ranger, a sceptre for a Templar, a dagger for a Shadow, a sword for Marauder, Dueler and Scion |
| Gold | **1,000,000** in the account's own, as `/set_gold` adds it |

The rares are rolled at the configured affix level: a character of level 1 gets level 1 affixes — the weakest
tiers of each modifier — exactly the way a level 1 gem gives level 1 values.

| Setting | Values | Default |
|---|---|---|
| `enabled` | true/false | true |
| `gold` | 0..2,000,000,000 | 1,000,000 |
| `affixLevel` | 1..25 | 1 |

The kit is given once per character (a flag in its own saved data); `/startkit` gives it by hand, and
`/startkit again` forces it. A slot that already holds something is left alone, and the chat line names
everything that fitted.

---

## 11. Where the state lives

| File | |
|---|---|
| `Client/Mods/keybinds.json` | every bind, and the user's overrides of them |
| `<mod data dir>/window.json` | the panel's pin, the pickup toggles and radii, the minimap's state, the toast seconds, the keys-strip switch |
| `<mod data dir>/flasks.json` | Flask Master's slots, thresholds, intervals and key |
| `<mod data dir>/auras.json` | which auras the panel last asked for, and at what level |
| `<mod data dir>/crash.log` | every client-side failure, with a stack trace |
| `data/modules/startkit.json` | the module's own settings |

## 12. Troubleshooting

| | |
|---|---|
| Nothing loads at all | `/mod_enable essentialtools`, and check `logs/live-gateway.log` for `loaded essentialtools` |
| The module never gives the kit | the league must list `Core/Player/StartKit`, and the Gateway must have restarted after the list changed: look for `[modules] StartKit: The starting kit is on` |
| The bridge panels say nothing | the client's `ClientHandshake` names the installed mods; without a `connected to the bridge` toast, the server half is not talking to this client |
| The minimap is empty | `logs/live-gateway.log` shows `0x02c9 essentialtools EssentialToolsMinimapChunk`; a client-side failure lands in the mod's `crash.log` |
| Sorting with the key stops clicks | use the toolbar button, or rebind `Y`; the sort keys no longer suppress the game's input |

Server logs: `logs/live-gateway.log`. Client logs: `logs/nativemods-shim.log`.

## 13. How it is built

The mod follows LocalExile's modding rules: official hooks only, no reflection, patching or injected anything,
a strict `Server/`↔`Client/` boundary, and the wire contracts as `.cs` files in the mod's own root compiled into
both halves with no cross-assembly reference.

- **Server** (`GameServer.Modding` + the Game module): the sorts, the pickup, the spectres, the auras, and the
  bridge. It rides the LECE `HostRuleset` (`0xA0`) `NMOD` envelope over S→C `0x02C9` / C→S `0x02CA` — the same
  framing the overlay mod uses, so a client that speaks one speaks both — gated on the client's handshake.
- **Client** (LECE, Dear ImGui on the game's own canvas): the panels, the toasts, the keys strip, the pickups
  counted straight off the character's own inventories. Renderers are registered with `drawWhenHidden`, and a
  window that is hidden emits nothing, so closing one leaves nothing on screen.
- **StartKit** is an ordinary module: it depends on `Core/Game`, its id is its folder's name, and a league
  enables it in `modules.json`.