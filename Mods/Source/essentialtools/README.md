# Essential Tools

**Version 1.5.0.** Two commands tidy a character's inventory and stash tabs: items grouped by type and packed side by side,
with no gaps. A grid tab (a normal, premium or quad stash tab, or the character's own inventory) is filled
row by row in that order; a slotted tab (currency, essence, fragment, map, divination, unique, delve,
blight) puts every item type into the slot the client's own layout gives it.
and the LECE client half adds the flasks. **Flask Master** is invoked from the sort panel's own **Flask Master**
button: an ImGui panel with an FPS/CPU readout and automatic flasks, each flask identified by the item the
inventory says is in its slot.

It reads and writes only through LocalExile's public API — `PlayerInventories` and `AccountStash`, reached
through `global::Game.ItemsOf` / `global::Game.PersonalStashOf` — never reflects, patches, or reaches into
the Gateway's internals, and holds no state between runs.
The flask half reads the player's own life and mana pools and buffs through the LECE SDK and sends the
flask keys through the overlay's own synthetic input, so it injects, hooks and patches nothing either.

---

## 1. Install and turn it on

The mod lives in `Mods/Source/essentialtools/` and builds to `Mods/Binaries/essentialtools/essentialtools.dll`:

```powershell
dotnet build Mods\Source\essentialtools\Server\EssentialTools.csproj
```

The client half builds to `Mods/Binaries/essentialtools/Client/essentialtools.Client.dll` and is copied into
the game's own `Client/Mods/essentialtools/` (its `mod.json` rides along):

```powershell
dotnet build Mods\Source\essentialtools\Client\EssentialTools.Client.csproj
Copy-Item Mods\Binaries\essentialtools\Client\essentialtools.Client.dll Client\Mods\essentialtools\ -Force
```

The running Gateway watches `Mods/Binaries/` and picks the new folder up by itself (about 0.4 s after the last
file is written), so **no server restart is needed** for a rebuild. It ships **off by default**:

| | |
|---|---|
| `/mod_enable essentialtools` | turn it on |
| `/mod_disable essentialtools` | turn it off |
| `/mod_reload essentialtools` | reload it after an edit |
| Waypoint → Mods | the same, with a toggle |

---

## 2. Flask Master (the other half of this mod)

Essential Tools is two features in one mod: **Auto Sort**, and **Flask Master**, which runs entirely on the
LECE client half. The sort panel's **Flask Master** button opens the flask panel; `.` toggles it from
anywhere. Closing either window closes it for good - nothing is left on the screen.

| Control | What it does |
|---|---|
| `Flask Master` button in the sort panel | opens the flask panel |
| `.` | the same, from anywhere (`Rebind` changes it live) |
| `Auto flask` | master switch: nothing is pressed while it is off |
| `Press every` | how often a key may be sent at all, 1 ms to 5000 ms |
| `Only alive` | nothing is pressed while the character is dead |

Each of the five flask slots is one block, titled with the flask the inventory says is actually in that slot
(the item's own name, read from the belt), so swapping a flask renames itself:

```
Divine Life Flask            key 1
[✓] Auto   Unused Life Mana Utility   [ Life % 60 ]   last 1.2s ago
```

* **checked = on, unchecked = off** - one per flask, respectively by flask order
* **Life** flasks are used while life is below the life percentage
* **Mana** flasks are used while mana is below the mana percentage
* **Utility** flasks are used again the moment their effect runs out: the SDK reports every active flask
  effect with its own slot (`ActiveBuffInfo.IsFlask` / `FlaskSlot`), so "the effect ran out" is exact, and
  the effect's own duration in milliseconds is the floor when no buff is reported at all

The panel's first line is an FPS and CPU readout, refreshed once a second. Everything is remembered in the
mod's own `flasks.json`; a fault anywhere lands in its `crash.log`.
## 3. Spectres (the Spectre Manager, in this mod's ImGui panel)

The Spectre Manager's library, its laying and its raising, with this mod's ImGui window instead of the game's own.
The sort panel's **Spectres** button opens it, and `L` toggles it from anywhere.

Every button is a server action, so the panel sends the request and draws the state the server sends back:

| Control | What it does |
|---|---|
| `Lay` | lays a spectral corpse of that spectre at your feet (outside town, while alive, at the area's level) |
| `Raise` | casts your own Raise Spectre gem on it, replacing a summoned spectre when you are at the limit |
| `Unsummon` | kills that spectre, the way the game does over the limit |
| `Fav` / `Unfav` | lists it first |
| `Forget` | removes it from the library (a second click confirms; it takes its stored corpses with it) |
| `Info` | its stats, skills and modifiers, base and summoned, in a second window |
| `This character` / `The account` | whose library this character uses, in this league |

The library itself is the game's own: every spectre the character raises is remembered, corpse-item spectres
with their stored items, and the game's own bank is imported once per character. `/spectres` says the same in
chat, and the saved library carries over from the Spectre Manager mod.


---

## 4. Shrines (every shrine the game's data carries)

The sort panel's **Shrines** button opens the shrine panel (`K`): 68 shrine effects, **ten to a page**,
each with its own on/off box and how long it runs.

* one row per shrine: its name, its box, and a **5-600 second** slider
* **Unlimited** runs an effect until it is turned off by hand - its timer is renewed at the maximum every
  few seconds, so the countdown on the buff bar never reaches zero and the grant cannot be taken away
* the effect is the game's own: the icon rides the area's Buffs component and the stats ride the character's
  own stat sources, so the numbers on the character sheet move
* `/shrine <id> [seconds]`, `/shrine off <id>`, `/shrine off all` and `/shrine list` do the same in chat
* the filter box narrows the list; `All off` turns everything off at once

## 5. Charges (endurance, frenzy and power)

The **Charges** section of the sort panel holds all three standard charges, each in its own block:

* a box that holds the charges, and how many of them - **typed, from 1 to 20** (the game's own maximum is
  three plus what a character's gear adds, so this is what an extra stack is for)
* a **5-600 second** duration slider
* a **For ever** box that renews the grant before it can run out, so the charges are held until you turn
  them off
* each charge does what the game's own per-charge stat says: attack and cast speed per Frenzy, physical and
  elemental damage reduction per Endurance, critical strike chance per Power - and the icon on the buff bar
  carries the number of charges as its stack count
* `/charge <endurance|frenzy|power> <count> [seconds|forever]`, `/charge <type> off` and `/charge list`

---

## 6. Auras (the gem's own effect, at the level you pick)

The sort panel's **Auras** button opens the aura panel: one row per aura the server models (Determination,
Grace, Discipline, Precision, Haste, Anger, Hatred, Wrath, Zealotry, Malevolence, Envy, Clarity, Vitality, the
four Purities, Pride, Arctic Armour, Tempest Shield and the Aspects), each with its own on/off and the gem
level it runs at, from 1 to 25.

What makes it the gem's effect rather than an approximation: the server reads the aura's own stats at that
level the same way the gateway resolves a gem of that level (`SkillCatalog.EffectStats`, the effect's stat set
plus its per-level row), then zeroes the mana, life and rage costs the gem's stats carry, so **nothing is ever
reserved**. The aura then goes where the server keeps a real one, so the character's own increased aura effect
gear and passives scale it, exactly as they scale a gem.

* checked = on at the level shown, unchecked = off
* the level slider re-applies at once while the aura runs
* `All off` turns every aura off
* `/aura <name> [level 1-25|off]` and `/aura list` say the same in chat
* the auras run again at their levels after a relogin

## 7. The commands

`/sort` with no arguments sorts everything it can reach.

| Command | What it touches |
|---|---|
| `/sort` | the inventory **and** every stash tab you have open |
| `/sort inventory` | the main inventory (row 0) and the expanded inventory (row 84) |
| `/sort stash` | every stash tab this connection has open |
| `/sort stash <tab>` | one tab, by its index |
| `/sort all` | the same as `/sort` on its own |
| `/sort tabs` | lists the open tabs with their index, type and item count |

`/sort tabs` is the one to type first — it names the tabs you can sort:

> `Auto Sort: [0] "" (NormalStash, grid, 41 items) | [3] Currency (CurrencyStash, slotted, 96 items) | [4] "" (QuadStash, grid, 210 items)`

`/sort stash 3` then sorts the currency tab on its own.


### The keys, and rebinding them

Every window has a key, and every one of them can be changed: the **Keys** block of the sort panel lists
them with the key they are on now, and clicking one captures the next key you press (`Esc` cancels, and
`Reset` puts the original key back). A rebind is saved to the client's own keybind file, so it survives a
restart, and the keys strip at the top-left reads the live chord - it never goes stale.

| Key | What it opens or does |
|---|---|
| `Y` | sort the inventory |
| `J` | sort every open stash tab |
| `G` or `,` | show or hide the sort panel |
| `P` | pin or unpin the panel |
| `M` | the minimap |
| `.` | the Flask Master panel |
| `L` | the spectre panel |
| `K` | the shrine panel |
| `O` | the aura panel |

None of them fires while the chat box has focus, so typing a command never toggles a window.

### What it says back

> `Auto Sort: moved 37 item(s) - inventory; stash tab 3 (CurrencyStash).`

or, when there was nothing to do:

> `Auto Sort: nothing to do - everything is already grouped.`

and when an item could not fit:

> `Auto Sort: moved 12 item(s) - inventory (2 left as they were).`

---

## 8. The order

Items are laid out **by family first, then by base type name, then best item first**. The families, in order:

| Order | Family | The metadata path it comes from |
|---:|---|---|
| 0 | **Currency** | `Metadata/Items/Currency/…` (anything not matched below) |
| 100 | Divination cards | `…/Currency/…Divination…` |
| 110 | Essences | `…/Currency/…Essence…` |
| 120 | Fossils, resonators, deliroids | `…/Currency/…Fossil… / …Resonator… / …Delirium…` |
| 130 | Scarabs | `…/Currency/…Scarab…` |
| 140 | Maps | `Metadata/Items/Maps/…` |
| 150 | Fragments | `…/Maps/…Fragment…` |
| 200 | Skill gems | `Metadata/Items/Gems/…` |
| 210 | Flasks | `Metadata/Items/Flasks/…` |
| 220 | Jewels and abyss jewels | `Metadata/Items/Jewels/…` |
| 300 | Weapons | `Metadata/Items/Weapons/…` |
| 310 | Armour (body, helmets, gloves, boots, shields, quivers) | `…/Armours/…` |
| 320 | Jewellery (amulets, rings, belts) | `…/Armours/…Amulet… / …Ring… / …Belt…` |
| 400 | Everything else (quest items, misc, anything unrecognised) | everything else |

So a mixed bag ends up as: currency along the top row, then cards, essences, fossils, scarabs, maps,
fragments, gems, flasks, jewels, then weapons, armour and jewellery, and the odd things at the end.

Within a family, items of the **same base type sit next to each other**, and a higher item level comes
first — so three Iron Greaves read worst-to-best from right to left rather than scattered.

---

## 9. What it does and does not touch

### It writes to

| | |
|---|---|
| The main inventory (row 0) | 12 × 5 |
| The expanded inventory (row 84) | 4 × 5 |
| Stash tabs **this connection has open** | open a tab first, then `/sort stash` |

### It never touches

| | Why |
|---|---|
| The cursor (row 12) | it is not part of any layout, and the player may be holding something |
| Equipment rows (body, weapons, flasks, jewels, …) | single-item slots: there is nothing to reorder |
| Stash tabs you have not opened | the client has no inventory registered for them, so a delta would be wrong |
| Sub-tabs of a unique or map tab | they are only visible through their parent |

Every item keeps its **id**. Nothing is merged, split, dropped or replaced — `Pack` returns whatever does
not fit at the cells it already has, and the report says how many that was.

### Nothing happens when nothing would move

The mod computes the whole layout first and compares it with what is already there. When nothing would move
it sends **no message at all** and answers `nothing to do - everything is already grouped`, so a stray
`/sort` never spams the client with inventory packets.

### How the icons actually move

The two kinds of grid take different messages, and this is the part that took the longest to get right.

**Stash tabs — a rebuild.** These are the panel's inventories; the client happily drops and rebuilds them, and
`0xc1` is documented as exactly that ("remove an inventory the client has … used to unload stash tabs the panel
no longer shows"):

```
S→C 0xc1  RemoveInventory(inventory, manager)     the client drops the grid it has
S→C 0xc0  AddInventory(inventory, slot, …)        the client builds the grid again, every item at its new cell
S→C 0xc8  TabLoaded(tab, …)                       the panel rebuilds its page
```

**The character's own inventories — the pick-up's own sequence.** The 117 core rows (the inventory panel, the
flask bar, equipment) are *not* panel inventories, and the client refuses `0xc1`/`0xc0` for them — a rebuild there
is silently ignored, which is why a relog always showed the sorted items while the icons stayed put. What the
client does honour is the very sequence its own pick-up uses (`Items.cs`, the 0x28 handler): the removals in one
message, then the additions in the next.

```
S→C 0xbf  InventoryChange(row, rev+1, [all old ids], [])      the grid empties
S→C 0xbf  InventoryChange(row, rev+2, [], [items at new cells])   they arrive back, at their new cells
```

A single combined delta is *not* enough: the client applies an addition for an id it still knows as "update in
place", so the item's data changes but its icon does not move. Letting the grid empty first makes every item a
fresh arrival, and fresh arrivals go to the cell in the message.

### Guard: put down what you are holding

Because the grid is emptied and rebuilt, a sort while the player is dragging an item out of it would lose the
dragged item client-side. `/sort` therefore refuses while the cursor holds anything:

> `Auto Sort: put the item you are holding back first, then /sort.`

---

## 10. How it works, and where to extend it

All the code is one file: `Mods/Source/essentialtools/Server/EssentialToolsMod.cs`.

### The flow

```
/sort stash 3
  ├─ resolve the tabs (only the ones player.Connection.StashTabsSent names)
  ├─ for each: read stash.Inventory(tab) → (grid, items)
  ├─ grid tab?     Pack() them row by row in sorted order → Compare → Take + Place → one delta
  └─ slotted tab?  AddStacked() each → each lands in its own slot → one delta
```

### The four places that matter

| | |
|---|---|
| **`SortStashTabs`** | which tabs run, and which of the two paths each one takes |
| **`SortInventoryRow` / `SortGridTab`** | the grid path: read → order → `Pack` → compare → rewrite → one `InventoryChange` |
| **`SortSlottedTab`** | the slotted path: `AddStacked` every item, which is what puts each type in its own slot and merges overflow |
| **`FamilyOf` / `KeyOf`** | **the order** — this is the one to change |

### Changing the order

`FamilyOf(ItemCatalog.BaseType)` returns the family number; `KeyOf(Item, ItemCatalog)` returns
`(family, base name, -item level, -stack size)`. To reorder, change the numbers in `FamilyOf`:

```csharp
// put maps before currency
if (id.StartsWith("Metadata/Items/Maps/", StringComparison.OrdinalIgnoreCase))
    return id.Contains("Fragment", ...) ? 150 : 5;
```

To sort by something else entirely (item level descending first, then family), change `KeyOf`'s tuple order
— the packing and the "already sorted" check both read the same key, so they stay in step automatically.

### The public API it rides on

| | |
|---|---|
| `Game.ItemsOf(player)` | `PlayerInventories` — the character's items |
| `Game.PersonalStashOf(player)` | `AccountStash` — the account's tabs |
| `Game.ItemsFor(player).Stash` | `StashRules` — which tab type is a grid, which is slotted |
| `AccountStash.Inventory(tab)` | the tab's grid **and** its items, with ids |
| `AccountStash.Take` / `Place` / `AddStacked` / `CellFor` | remove, place at a cell, place automatically, or the canonical slot |
| `PlayerInventories.Remove` / `Put` / `NextRevision` | remove, put back with the same id, and the revision |
| `InstanceItems.InventoryChange(inventory, revision, gone, now)` | the one S→C message per row or tab |

### Rebuilding while you play

`dotnet build` the project, then `/mod_reload essentialtools`, or leave it — the file watcher picks the new
`essentialtools.dll` up by itself. The player stays in game.

---

## 11. What deliberately is **not** in v1

These are the extensions worth writing next, in order.

### Currency is not spent, and stacks are not rebuilt

`Pack` moves items as they are — a stack of 5 and a stack of 3 of the same currency stay two items rather
than becoming a full stack and a remainder. `AddStacked` on the way in would merge them (the slotted path
already does); the grid path deliberately does not, because splitting a stack changes ids and can empty a
cell the player was dragging from.

### No item *filters*, only an order

`/sort` reorders what is there. It does not decide *where* an item goes — no "currencies to tab 3, maps to
tab 5" routing. That is a `KeyOf` that also returns a target row, and a rule for when to move between rows;
the plumbing (take from one row, place in another, two deltas) is already there.

### No automatic sorting

v1 only sorts on the command. Running it on an area change (`GameEvents.AreaGenerated` or `Tick`) would be a
loop with no way to stop it, and a full re-layout while the player is dragging an item is how items get lost —
so it stays manual until there is a reason to want it otherwise.

### Trade and guild stash tabs are out of scope

`/sort stash` sorts the **personal** stash (`Game.PersonalStashOf`). Trade and guild tabs have their own
inventory ids and visibility rules, and the API to reach them is a separate call — worth adding if you want
it, but the personal stash is where the clutter is.

---

## 12. Troubleshooting

| | |
|---|---|
| `The command /sort does not exist` | the mod is off — `/mod_enable essentialtools` |
| `no stash tab is open` | open the tab in game first (the client must have its inventory), then `/sort stash` |
| `nothing to do - everything is already grouped` | correct: the layout is computed and compared before anything moves |
| An item did not move | there was no room for it in the grid; the report says how many were left |
| The equipment did not reorder | by design — single-item slots are never touched |

Logs: `logs/live-gateway.log` (`[mods] essentialtools: ...`), or `[events] essentialtools <event> failed (skipped)` with a
stack trace if a subscriber throws — a failed command does not stop the connection or the other mods.

---

## 13. Compatibility

| | |
|---|---|
| LocalExile | `0.7.3-beta` (the version this was built against) |
| Depends on | the `Game` module (`depends: ["Game"]`) |
| Client | none — the mod is server-only, so it works with any client build LocalExile supports |
| Leagues | all (`leagues: "all"`) |
| Platform | Windows and Linux (no P/Invoke anywhere) |
