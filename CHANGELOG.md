## 1.5.1 - the Gateway no longer crashes when an aura runs

A hotfix for the one bug in 1.5.0 that could take the whole server down.

* **Fixed - the stack overflow.** `EssentialAuras.AddSources` called
  `Game.CharacterStatSources(player)` to read each aura's own named effect stat. That call builds the
  character's sources, which runs the `PlayerStatSources` hook, which called the same function again, and
  again: infinite recursion, `Stack overflow.`, and the Gateway process died - which is why a player saw
  *"failed to connect to an instance"*. The named effect term is now read out of the `sources` the hook is
  handed (they are the character's raw sources), so nothing is built twice.
* **Fixed - the 25 MB crash log.** The aura, shrine and charge syncs retried their bridge send on every
  frame when the shim refused it (outside an instance it refuses every one), writing a full stack trace per
  attempt. The three now go through one `BridgeSend`: gated on the handshake, a refusal is written once and
  retried five seconds later, and the panels say *"waiting for an instance"* instead of retrying.
# Changelog

Every released version of **Essential Tools** (`essentialtools`: the `essentialtools.dll` server half and the
`essentialtools.Client.dll` LECE client half), with what changed, what was fixed and why.

## 1.5.0 — the aura half rebuilt, charges, rebinding, and the sort that finally stacks

The biggest release so far: four features and four fixes.

### Added

* **Charges** — a **Charges** section in the sort panel holds all three standard charges, each in its own
  block: a box that holds them, **how many of them typed from 1 to 20**, a **5-600 second** duration slider,
  and a **For ever** box that renews the grant before it can run out. Endurance, Frenzy and Power are
  completely separate. Each charge does what the game's own per-charge stat says — attack and cast speed per
  Frenzy, physical and elemental damage reduction per Endurance, critical strike chance per Power — and the
  icon on the buff bar carries the number of charges as its stack count. The count itself rides
  `current_*_charges`, and the charges a character holds whatever else happens ride the same
  `base_minimum_*_charges` affix stat a "1 Minimum Endurance Charge" item mod uses.
  `/charge <endurance|frenzy|power> <count> [seconds|forever]`, `/charge <type> off`, `/charge list`.
* **Rebinding** — the sort panel has a **Keys** block: every toggle with the key it is on now, a capture
  button (`Esc` cancels) and `Reset`. A rebind is saved to the client's own keybind file, so it survives a
  restart, conflicts are reported with the registry's own message, and the keys strip reads the live chord
  instead of the constant, so a rebind shows up there without a restart.
* **The minimap's entities, the overlay mod's way** — monsters red, NPCs green, waypoints and the map's own
  icons amber, an area transition cyan, everything else grey, each drawn as its own function so the zoom,
  follow, pan, reload and centre are untouched. The player's marker is the overlay's yellow triangle.
* **A Grid checkbox** in the minimap's control row switches the 23-cell tile grid off (persisted with the
  rest of the window's state, and still only drawn at 0.8× zoom and above when it is on).
* **Ten rows a page** — the shrine list (68 rows) and the aura list (26 rows) are paged, ten to a page, with
  a paging strip that says which rows of how many are drawn. A new filter starts again at the first page.

### Fixed

* **Sort finally stacks the same item.** The stacking pass left the folded item on the cursor, so the second
  fold of the same type was refused (the cursor was full) and the next `/sort` told you to put the item you
  were holding back first. The cursor is now emptied the way the game's own merge move empties it
  (`ItemMoves.cs:207`), and what did not fit goes back to the cell it came from.
* **Every toggle key answers the first time it is pressed.** Only the passthrough path checked the guard, so
  when a passthrough delivery arrived before the keybind's, the keybind answered the same press again and
  the window opened and closed in one frame — nothing appeared to happen (that was the shrines key). Both
  paths now go through one per-key guard, and the key is read back from the registry so a rebind keeps
  working.
* **The auras actually move the character.** The first aura attempt put its stats on the stat *map*, where
  `ClassAttributes` replaces the pool-shaped rows with the pools' own values, so the panel's armour and
  shield never changed. The rebuilt half uses the shrine half's own two-part grant: the icon through the
  area's `Buffs` component, and the stats through `GameEvents.PlayerStatSources`, the documented hook whose
  changes reach the pools.
* The aura panel's key no longer fires while the chat box has focus, like every other key in the mod.

## 1.4.0 — sort stacks, unlimited shrines, and keys that answer while a window holds the keyboard

* **Unlimited shrine effects** — a checkbox beside each shrine's slider runs that effect until it is turned
  off by hand, with no countdown on the buff bar and no expiry tick.
* **Every toggle key declared as a passthrough hotkey** (the overlay mod's own mechanism), so a second
  window can be toggled while one of the mod's own windows holds the keyboard — which is what stopped it
  before. One `AnswerKey` answers both paths, with a guard so a single press is not answered twice.
* **The keys strip names every key**, shrines included, and says where the pickup toasts live.
* Sort gained a first pass that folds the same item type into as few full stacks as it can (superseded by
  the fix in 1.5.0 above, which is the one that actually works).

## 1.3.1 — no keybind fires while the chat box has focus

* Every keybind is registered with `allowWhenTextInputFocused: false`, so typing a command or a message
  never toggles a window.
* The sort keys do not suppress the game's own input either: blocking them left the client's input system
  mid-drag and the inventory stopped answering clicks after a sort by key (the toolbar button, which sends
  the same command without touching a keybind, never did).

## 1.3.0 — the shrine effects replace the aura toggles

* **68 shrine effects**, each runnable from the panel or `/shrine <id> [seconds]`, with the icon through the
  area's own `Buffs` component (a hand-built `InstanceEntities.AddBuff` crashed the client) and the stats
  through `GameEvents.PlayerStatSources`.
* **The aura toggles were taken out** rather than left half-working: the grant path was wrong. Their grounds
  stay in the git history (`2ea29ea`), and 1.5.0 brings them back on the shrine half's footing.
* The pickup toasts count what was *picked up* rather than what the inventory contains, expire one by one
  after the time you set, stack the same item id into one line, and take their baseline only from the first
  non-empty inventory snapshot, so nothing you already owned ever counts.

## 1.2.0 — the compiled halves as a release

* The server half and the client half attached to a GitHub release, so a player installs the dlls rather
  than building.
* A fully detailed README: every feature, its keys, its settings, its state files and its troubleshooting.

## 1.0.0 — Essential Tools (Auto Sort + Flask Master), the StartKit module and its leagues

* **Auto Sort**: items grouped by family, then base type, then best first, packed side by side so no gaps
  are left; a grid tab filled row by row, a slotted tab's own layout for every item type. Two orderings
  (`type` and `value`), the sort key and the toolbar button, `/unequip`, `/destroy`, `/quad`,
  `/equipbest`, `/autopick`.
* **Flask Master** on the client half: automatic flasks with an FPS/CPU readout, its own key and its own
  panel.
* **The Spectre Manager**, ported in as this mod's own panel: lay, raise, unsummon, forget, favorite, scope.
* **The minimap**, the currency tracker, and the keys strip.
* **StartKit** shipped here at first; from `44715a3` on it lives in its own repository
  (`terminet1/startkit-module`), because a module is not a mod.