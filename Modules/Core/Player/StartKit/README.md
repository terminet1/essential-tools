# Starting kit

A new character's first login is **fully equipped**, and starts with gold. It is a module (`Modules/Core/Player/StartKit/`), so a
league enables it by listing `Core/Player/StartKit` in its `modules.json`; the shipped leagues that can be created in list it
(Standard, its SSF and Hardcore forms, and the Ruthless and Allflame ones). A user can add or remove it per league in
`data/league-modules.json`, like any other module.

## What a new character gets

| Slot | Item | |
|---|---|---|
| Boots | **Seven-League Step** | movement speed from the start, as its own text promises |
| Body armour | **Tabula Rassa** | a seven-socketed white, the classic teaching item |
| Helmet | **Goldrim** | resistances, so the first act is survivable |
| Gloves, belt, amulet, two rings | **rares** | rolled with affixes suitable for the character's own minimum level |
| Weapon | a **rare** of the class's own level-1 base | a wand for a Witch, a bow for a Ranger, a sceptre for a Templar, a dagger for a Shadow, a sword for Marauder, Duelist and Scion |
| Gold | **1,000,000** in the account's own | as `/set_gold` adds it |

The rares are rolled at the configured affix level: a character of level 1 gets level 1 affixes — the weakest tiers of
each modifier — exactly the way a level 1 gem gives level 1 values. Raise the setting and new characters get gear
with better affixes.

The three uniques come from the Gateway's own unique catalog (`Game.ModDrop`, which the admin item commands use); the
rares are rolled by its own `ItemRolls` at the chosen level; the gear is placed through `PlayerInventories.PlaceIncoming`,
which saves it, and the client is told with the same inventory-change record the game sends when an item is equipped.
The character's stats are recomputed afterwards, so the panel shows the gear's life, defences and speed from the first
frame.

The kit is given **once per character** — a flag in the character's own saved data — and `/startkit again` gives it
again (for a test or a re-roll); a slot that already holds something is left alone.

## Settings

`settings.json`, whose values the user's own `data/modules/startkit.json` overrides, and the Waypoint editor:

| Setting | Default | Means |
|---|---|---|
| `enabled` | `true` | whether a first login gets the kit at all |
| `gold` | `1000000` | the starting gold, `0` to `2000000000`, as `/set_gold` adds it |
| `affixLevel` | `1` | the level of the affixes the rares are rolled with, `1` to `25` |

## Commands

| Command | |
|---|---|
| `/startkit` | give the kit to this character if it has not had it |
| `/startkit again` | give it again, whatever the flag says |