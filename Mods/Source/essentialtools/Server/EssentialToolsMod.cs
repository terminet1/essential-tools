using GameServer.Core.Protocol.Instance;
using GameServer.Modding;
using System.Text.Json;

namespace LocalExile.Mods.EssentialTools;

/// <summary>
/// Auto Sort: tidies a character's inventory and stash tabs, one command at a time.
///
/// Items are grouped by family (currency first, then the currency families, gems, flasks, jewels, weapons,
/// armour, jewellery, and everything else last) and packed side by side so no gaps are left. A grid tab is
/// filled row by row; a slotted tab (currency, essence, fragment, map, divination, unique, delve, blight)
/// gives each item type its own slot.
///
/// Two orderings: <c>type</c> (base name, then item level) and <c>value</c> (rarity, then item level, then base
/// name), both still grouped by family so things stay organised.
///
/// Everything is read and written through LocalExile's public API (<see cref="PlayerInventories"/> and
/// <see cref="AccountStash"/>, reached through <c>global::Game.ItemsOf</c> / <c>global::Game.PersonalStashOf</c>):
/// no reflection, no patching, no state between runs.
///
/// The icon problem: a character's own grids are not panel inventories, so the client refuses 0xc1/0xc0 for
/// them and applies a 0xbf delta for an id it still knows as "update in place". The only sequence it redraws
/// is the one its own drag produces — out through the cursor, then back in — so the inventory and the
/// equipment rows are re-laid-out that way, one item at a time.
/// </summary>
public sealed class EssentialToolsMod : IMod, IDisposable
{
    // The character's grids: the main inventory and the expanded one. Equipment rows are not sorted.
    static readonly byte[] InventoryRows = [PlayerInventories.MainInventory, PlayerInventories.ExpandedInventory];

    // Emptyed in this order. PassiveJewels (23) is deliberately absent: taking a jewel out of the tree refunds
    // its subtree, which is a different operation.
    static readonly byte[] EquipmentRows =
    [
        PlayerInventories.BodyArmour, PlayerInventories.Weapon1, PlayerInventories.Offhand1, PlayerInventories.Helmet,
        PlayerInventories.Amulet, PlayerInventories.Ring1, PlayerInventories.Ring2, PlayerInventories.Gloves,
        PlayerInventories.Boots, PlayerInventories.Belt, PlayerInventories.Flask, PlayerInventories.Weapon2,
        PlayerInventories.Offhand2,
    ];

    sealed record Choices(int Attempts, string By)
    {
        public static Choices Clamp(Choices value) => value with
        {
            Attempts = Math.Clamp(value.Attempts, 1, 2000),
            By = value.By is "value" ? "value" : "type",
        };
    }

    Choices _choices = new(200, "type");

    readonly EssentialToolsBridge _bridge = new();
    EssentialSpectreMod? _spectres;
    EssentialShrines? _shrines;
    EssentialAuras? _auras;
    EssentialCharges? _charges;

    bool ByValue => _choices.By is "value";

    public void Load(IModContext mod)
    {
        _choices = Choices.Clamp(mod.Settings<Choices>());
        string id = mod.Manifest.Id;
        mod.Log("Essential Tools: sorting and the flasks are both in this mod; the flasks run entirely on the client half.");
        mod.Lifetime.Own(GameEvents.Command(id, "sort",
            "/sort <inventory|stash|all|tabs> [n|name] - group the items by type and pack them side by side",
            Run, "inventory", "stash", "all", "tabs"));
        mod.Lifetime.Own(GameEvents.Command(id, "unequip",
            "/unequip - move everything you are wearing back into your inventory", Unequip));
        mod.Lifetime.Own(GameEvents.Command(id, "destroy",
            "/destroy [confirm] - permanently delete the items in your inventory", Destroy));
        mod.Lifetime.Own(GameEvents.Command(id, "quad",
            "/quad - move everything in your inventory into your Quad Stash tab", Quad));
        mod.Lifetime.Own(GameEvents.Command(id, "equipbest",
            "/equipbest - equip the items with the best affixes", EquipBest));
        mod.Lifetime.Own(GameEvents.Command(id, "autopick",
            "/autopick [on|off] [radius] [gold on|off] [radius] - pick up currency from the floor as you walk over it", AutoPickCommand));
        mod.Lifetime.Own(GameEvents.AreaTick.Add(id, GameEvents.Always(AutoPickTick)));
        mod.Lifetime.Own(GameEvents.PlayerLeaving.Add(id, (left, _) =>
        {
            _picks.Remove(left);
            _bridge.Remove(left);
            return Task.CompletedTask;
        }));

        // The four other halves of this mod: the spectre library, the shrine effects, the auras and the charges.
        _spectres = new EssentialSpectreMod(mod, _bridge);
        _spectres.Load();
        _shrines = new EssentialShrines(mod, _bridge);
        _shrines.Load();
        _auras = new EssentialAuras(mod, _bridge);
        _auras.Load();
        _charges = new EssentialCharges(mod, _bridge);
        _charges.Load();

        // The LECE bridge: the client half asks for the area's walkability and asks to be moved, over the same
        // 0xA0 NMOD envelope the overlay mod uses. Its hello says this mod's version.
        _bridge.SetLogger(mod.Log);
        _bridge.ModVersion = mod.Manifest.Version;
        mod.Lifetime.Own(GameEvents.Packet(InstanceRulesets.ActionId).Add(id,
            (player, message) => _bridge.TryHandleAsync(player, message, OnBridgeMessageAsync)));
    }

    /// <summary>One bridge message from the client half. Returns true when this mod consumed it.</summary>
    async Task<bool> OnBridgeMessageAsync(Player player, string type, string json)
    {
        switch (type)
        {
            case EssentialToolsProtocol.MinimapReqType:
                await _bridge.SendMinimapAsync(player, json).ConfigureAwait(false);
                return true;

            // The spectre panel's buttons: lay, raise, unsummon, forget, favorite, scope.
            case EssentialSpectreProtocol.ReqType:
                return _spectres is { } spectres && await spectres.OnBridgeMessage(player, type, json).ConfigureAwait(false);

            // The shrine panel's boxes: run a shrine effect, or turn one off. The server answers with state.
            case EssentialShrineProtocol.ReqType:
                return _shrines is { } shrines && await shrines.OnBridgeMessage(player, type, json).ConfigureAwait(false);

            // The aura panel's boxes: run an aura at a level, or turn one off. The server answers with state.
            case EssentialAuraProtocol.ReqType:
                return _auras is { } auras && await auras.OnBridgeMessage(player, type, json).ConfigureAwait(false);

            // The charge boxes: how many of a type, for how long, or for ever. The server answers with state.
            case EssentialChargeProtocol.ReqType:
                return _charges is { } charges && await charges.OnBridgeMessage(player, type, json).ConfigureAwait(false);

            case EssentialToolsProtocol.TravelActionType:
                {
                    using var doc = JsonDocument.Parse(json);
                    var action = new EssentialToolsTravelAction(
                        EssentialToolsBridge.Int(doc.RootElement, "requestId"),
                        EssentialToolsBridge.Str(doc.RootElement, "action", "tp"),
                        EssentialToolsBridge.Int(doc.RootElement, "x"),
                        EssentialToolsBridge.Int(doc.RootElement, "y"));
                    bool ok = await EssentialToolsBridge.TravelAsync(player, action).ConfigureAwait(false);
                    await _bridge.SendAsync(player, nameof(EssentialToolsTravelAck), w =>
                    {
                        w.WriteStartObject();
                        w.WriteNumber("requestId", action.RequestId);
                        w.WriteString("action", action.Action);
                        w.WriteBoolean("ok", ok);
                        w.WriteString("message", ok ? "moved" : "refused");
                        w.WriteEndObject();
                    }).ConfigureAwait(false);
                    return true;
                }
        }
        return false;
    }

    public void Dispose()
    {
        // Corpses laid and not raised are used up, as when their player leaves.
        _spectres?.Release();
        _shrines?.Release();
        _auras?.Release();
        _charges?.Release();
    }

    async Task Run(Player player, string[] args)
    {
        var inventories = global::Game.ItemsOf(player);
        var catalog = global::Game.ItemsFor(player);

        // A full rebuild of a grid while the player is dragging an item out of it loses that item client-side.
        if (inventories.Items(PlayerInventories.Cursor).Count > 0)
        {
            await player.Commands!.Reply("Auto Sort: put the item you are holding back first, then /sort.");
            return;
        }

        string what = args.Length > 0 ? args[0].ToLowerInvariant() : "all";
        if (what is "tabs")
        {
            await player.Commands!.Reply(ListTabs(player));
            return;
        }

        int moved = 0;
        var changed = new List<string>();

        if (what is "inventory" or "all")
            foreach (byte row in InventoryRows)
                moved += await SortInventoryRow(player, inventories, catalog, row);

        if (what is "stash" or "all")
        {
            string? names = args.Length > 1 && !int.TryParse(args[1], out _) ? args[1] : null;
            moved += await SortStashTabs(player, catalog,
                args.Length > 1 && int.TryParse(args[1], out int only) ? only : -1, names, changed);
        }

        await player.Commands!.Reply(moved == 0
            ? (changed.Count == 0 ? "Auto Sort: nothing to do - everything is already grouped."
                                  : "Auto Sort: nothing to do - " + string.Join("; ", changed) + ".")
            : $"Auto Sort: moved {moved} item(s) - " + string.Join("; ", changed) + ".");
    }

    // ---- the character's inventories -------------------------------------------------------------------

    /// <summary>One item at a time, through the cursor: the sequence the client's own drag produces. Anything
    /// else is either refused for a core inventory or applied as "update in place", which is the icon that
    /// never moved. Items already at their cell send nothing at all.</summary>
    async Task<int> SortInventoryRow(Player player, PlayerInventories inventories, ItemCatalog catalog, byte row)
    {
        List<InventoryItem> held = [.. inventories.Items(row)];
        if (held.Count == 0) return 0;

        // The same item stacked first: every type with more than one stack is merged into as few full stacks as
        // it can make, through the cursor, so the icons move the way a drag does.
        int stacked = await StackRow(player, inventories, catalog, row).ConfigureAwait(false);
        held = [.. inventories.Items(row)];

        List<InventoryItem> order = [.. held.OrderBy(i => KeyOf(i.Item, catalog, ByValue))];

        uint rowInv = PlayerInventories.InventoryId(row);
        uint cursorInv = PlayerInventories.InventoryId(PlayerInventories.Cursor);
        var target = Program.PlayerOf(player);
        int moved = 0;
        foreach (var entry in order)
        {
            if (global::Game.ShapeOf(entry.Item) is not { } shape) continue;
            if (inventories.PickUp(row, entry.Id) is not { } taken) continue;
            await target.Send(InstanceItems.InventoryChange(rowInv, inventories.NextRevision(row), [entry.Id], []));
            await target.Send(InstanceItems.InventoryChange(cursorInv,
                inventories.NextRevision(PlayerInventories.Cursor), [], [taken]));
            if (inventories.FreeCell(row, shape.Width, shape.Height, global::Game.ShapeOf) is not { } free
                || inventories.Place(row, free.X, free.Y, global::Game.ShapeOf, out _) is not { Placed: { } placed })
            {
                // No room: it goes back where it was, so nothing is lost and nothing is left on the cursor.
                inventories.Place(row, entry.X, entry.Y, global::Game.ShapeOf, out _);
                await target.Send(InstanceItems.InventoryChange(cursorInv,
                    inventories.NextRevision(PlayerInventories.Cursor), [taken.Id], []));
                await target.Send(InstanceItems.InventoryChange(rowInv, inventories.NextRevision(row), [], [entry]));
                continue;
            }
            await target.Send(InstanceItems.InventoryChange(cursorInv,
                inventories.NextRevision(PlayerInventories.Cursor), [taken.Id], []));
            await target.Send(InstanceItems.InventoryChange(rowInv, inventories.NextRevision(row), [], [placed]));
            moved++;
        }
        return moved;
    }

    static string RowName(byte row) => row == PlayerInventories.ExpandedInventory ? "expanded inventory" : "inventory";

    /// <summary>Merges the stacks of one row's grid: each item type that appears more than once is stacked onto
    /// its fullest stacks, one item at a time through the cursor, so the client sees the same icons the game's
    /// own drag produces. Returns how many items were folded into other stacks.</summary>
    async Task<int> StackRow(Player player, PlayerInventories inventories, ItemCatalog catalog, byte row)
    {
        var groups = inventories.Items(row)
            .Where(i => catalog.ByHash(i.Item.TypeHash) is { MaxStack: > 1 })
            .GroupBy(i => i.Item.TypeHash)
            .Where(g => g.Count() > 1);
        uint rowInv = PlayerInventories.InventoryId(row);
        uint cursorInv = PlayerInventories.InventoryId(PlayerInventories.Cursor);
        var target = Program.PlayerOf(player);
        int folded = 0;

        foreach (var group in groups)
        {
            // The fullest stack stays where it is; the smaller ones are folded into it.
            List<InventoryItem> items = [.. group.OrderByDescending(i => i.Item.StackSize)];
            foreach (var entry in items.Skip(1))
            {
                if (inventories.PickUp(row, entry.Id) is not { } taken) continue;
                await target.Send(InstanceItems.InventoryChange(rowInv, inventories.NextRevision(row), [entry.Id], []));
                await target.Send(InstanceItems.InventoryChange(cursorInv,
                    inventories.NextRevision(PlayerInventories.Cursor), [], [taken]));

                // The server's own stacking: onto the stacks of this type that have room, fullest first.
                PlayerInventories.Stacking stacking = inventories.AddStacked(row, taken.Item, global::Game.ShapeOf);
                if (!stacking.Any)
                {
                    // No room anywhere: it goes back where it was, so nothing is lost and nothing is held.
                    inventories.Place(row, entry.X, entry.Y, global::Game.ShapeOf, out _);
                    await target.Send(InstanceItems.InventoryChange(cursorInv,
                        inventories.NextRevision(PlayerInventories.Cursor), [taken.Id], []));
                    await target.Send(InstanceItems.InventoryChange(rowInv, inventories.NextRevision(row), [], [entry]));
                    continue;
                }

                // The cursor has to be emptied, or the next pick-up is refused and the sort stops half-done:
                // this is the step the game's own merge move makes when a stack is dropped onto another
                // (ItemMoves.cs:207). What did not fit stays held as a smaller stack and goes back where it was.
                InventoryItem? back = null;
                if (stacking.Left > 0)
                {
                    inventories.SetStackSize(PlayerInventories.Cursor, taken.Id, stacking.Left);
                    back = inventories.Place(row, entry.X, entry.Y, global::Game.ShapeOf, out _) is { Placed: { } landed } ? landed : null;
                }
                else inventories.Remove(PlayerInventories.Cursor, taken.Id);

                // The row first, then the cursor: the game's own merge sequence (Items.cs:2975, SendMerged), which is the
                // one the client's icons follow.
                var added = new List<InventoryItem>(stacking.AddedItems);
                if (back is { } put) added.Add(put);
                await target.Send(InstanceItems.InventoryChange(rowInv, inventories.NextRevision(row),
                    stacking.RemovedIds, added));
                await target.Send(InstanceItems.InventoryChange(cursorInv,
                    inventories.NextRevision(PlayerInventories.Cursor), [taken.Id], []));
                folded++;
            }
        }
        return folded;
    }

    // ---- the stash -------------------------------------------------------------------------------------

    async Task<int> SortStashTabs(Player player, ItemCatalog catalog, int only, string? names, List<string> changed)
    {
        var stash = global::Game.PersonalStashOf(player);
        var rules = catalog.Stash;
        List<int> open = [.. player.Connection.StashTabsSent.Where(t => t >= 0 && t < stash.Count)];
        if (only >= 0) open = open.Contains(only) ? [only] : [];
        else if (names is { Length: > 0 }) open = [.. TabsByName(stash, open, names)];

        int moved = 0;
        foreach (int tab in open.OrderBy(t => t))
        {
            byte type = stash.TabType(tab) ?? 0;
            if (rules.Slotted(type)) { moved += await SortSlottedTab(player, stash, catalog, tab, changed); continue; }
            if (!StashRules.IsGrid(type)) continue;
            moved += await SortGridTab(player, stash, catalog, tab, changed);
        }
        if (open.Count == 0 && only < 0) changed.Add("no stash tab is open (open one first)");
        return moved;
    }

    /// <summary>A slotted tab: every item type goes to the slot the tab's layout gives it, and overflow merges
    /// into a stack. The rebuild pair is what a panel inventory accepts.</summary>
    async Task<int> SortSlottedTab(Player player, AccountStash stash, ItemCatalog catalog, int tab, List<string> changed)
    {
        var (_, inside) = stash.Inventory(tab);
        if (inside.Count == 0) return 0;
        List<InventoryItem> held = [.. inside];
        foreach (var entry in held.OrderBy(i => KeyOf(i.Item, catalog, ByValue)))
        {
            if (stash.CellFor(tab, entry.Item, global::Game.ShapeOf) is { } cell && cell == (entry.X, entry.Y)) continue;
            stash.Take(tab, entry.Id);
            stash.AddStacked(tab, entry.Item, global::Game.ShapeOf, out _);
        }
        var (slot, now) = stash.Inventory(tab);
        if (now.Count == 0) return 0;
        var target = Program.PlayerOf(player);
        await target.Send(InstanceInventories.RemoveInventory(stash.InventoryOf(tab), 0));
        await target.Send(InstanceInventories.AddInventory(stash.InventoryOf(tab), slot, 0, [.. now]));
        await target.Send(InstanceStash.TabLoaded((ushort)tab, stash.InventoryOf(tab), stash.StashKind));
        changed.Add($"stash tab {tab} ({stash.TypeOf(tab)})");
        return now.Count;
    }

    /// <summary>A grid tab: items ordered and packed row by row, as the inventory's grids are.</summary>
    async Task<int> SortGridTab(Player player, AccountStash stash, ItemCatalog catalog, int tab, List<string> changed)
    {
        var (slot, inside) = stash.Inventory(tab);
        if (inside.Count == 0) return 0;
        List<InventoryItem> held = [.. inside];

        // The same item stacked first: each type with more than one stack is folded into as few full stacks as
        // it can make. The tab is rebuilt whole afterwards, so the merge is the stash's own stacking.
        foreach (var group in held.Where(i => catalog.ByHash(i.Item.TypeHash) is { MaxStack: > 1 })
                     .GroupBy(i => i.Item.TypeHash).Where(g => g.Count() > 1))
        {
            List<InventoryItem> stacks = [.. group.OrderByDescending(i => i.Item.StackSize)];
            foreach (var entry in stacks.Skip(1))
            {
                stash.Take(tab, entry.Id);
                stash.AddStacked(tab, entry.Item, global::Game.ShapeOf, out _);
            }
        }
        held = [.. stash.Inventory(tab).Items];

        List<InventoryItem> order = [.. held.OrderBy(i => KeyOf(i.Item, catalog, ByValue))];
        var wanted = Pack(order, slot.Width, slot.Height, player, out int overflowed);
        if (overflowed == 0 && SameAs(wanted, held)) return 0;

        foreach (var entry in held) stash.Take(tab, entry.Id);
        foreach (var (entry, cell) in wanted) stash.Place(tab, cell.X, cell.Y, entry, global::Game.ShapeOf, out _);
        var (grid, now) = stash.Inventory(tab);
        var target = Program.PlayerOf(player);
        await target.Send(InstanceInventories.RemoveInventory(stash.InventoryOf(tab), 0));
        await target.Send(InstanceInventories.AddInventory(stash.InventoryOf(tab), grid, 0, [.. now]));
        await target.Send(InstanceStash.TabLoaded((ushort)tab, stash.InventoryOf(tab), stash.StashKind));
        changed.Add($"stash tab {tab} ({stash.TypeOf(tab)})" + (overflowed > 0 ? $" ({overflowed} left as they were)" : ""));
        return now.Count;
    }

    /// <summary>Rows of items in the given order, packed left to right and top to bottom. Whatever does not fit is
    /// returned last at the cells it already has, so nothing is ever dropped.</summary>
    static List<(InventoryItem Item, (byte X, byte Y) Cell)> Pack(List<InventoryItem> order, byte gridWidth, byte gridHeight,
        Player player, out int overflowed)
    {
        var packed = new List<(InventoryItem, (byte, byte))>(order.Count);
        overflowed = 0;
        byte x = 0, rowTop = 0, rowHeight = 0;
        bool wrapped = false;
        foreach (var entry in order)
        {
            var shape = global::Game.ShapeOf(entry.Item) ?? new PlayerInventories.Shape(1, 1, "");
            if (!wrapped && x > 0 && x + shape.Width > gridWidth) { x = 0; rowTop += rowHeight; rowHeight = 0; }
            if (wrapped || rowTop + shape.Height > gridHeight) { overflowed++; packed.Add((entry, (entry.X, entry.Y))); wrapped = true; continue; }
            packed.Add((entry, (x, rowTop)));
            x += shape.Width;
            rowHeight = Math.Max(rowHeight, shape.Height);
        }
        return packed;
    }

    static bool SameAs(List<(InventoryItem Item, (byte X, byte Y) Cell)> wanted, List<InventoryItem> held)
    {
        if (wanted.Count != held.Count) return false;
        for (int i = 0; i < wanted.Count; i++)
            if (wanted[i].Item.Id != held[i].Id || wanted[i].Cell != (held[i].X, held[i].Y)) return false;
        return true;
    }

    // ---- the order -------------------------------------------------------------------------------------

    /// <summary>By type: family, base name, best item first. By value: family, rarity, item level, base name.</summary>
    static (int Family, string Name, int Level) KeyOf(Item item, ItemCatalog items, bool byValue) =>
        items.ByHash(item.TypeHash) is not { } type
            ? (int.MaxValue, "", int.MaxValue)
            : byValue
                ? (FamilyOf(type), "", -(RarityRank(item.Rarity) * 1000) - item.ItemLevel)
                : (FamilyOf(type), type.Name, -item.ItemLevel);

    static int RarityRank(ItemRarity rarity) => rarity switch
    {
        ItemRarity.Unique => 3,
        ItemRarity.Rare => 2,
        ItemRarity.Magic => 1,
        _ => 0,
    };

    /// <summary>The item families, in the order they are laid out. Currency first, everything that is not gear last.</summary>
    static int FamilyOf(ItemCatalog.BaseType type)
    {
        string id = type.Id;
        if (id.StartsWith("Metadata/Items/Currency/", StringComparison.OrdinalIgnoreCase))
        {
            if (id.Contains("Divination", StringComparison.OrdinalIgnoreCase)) return 100;
            if (id.Contains("Essence", StringComparison.OrdinalIgnoreCase)) return 110;
            if (id.Contains("Fossil", StringComparison.OrdinalIgnoreCase)
                || id.Contains("Resonator", StringComparison.OrdinalIgnoreCase)
                || id.Contains("Delirium", StringComparison.OrdinalIgnoreCase)) return 120;
            if (id.Contains("Scarab", StringComparison.OrdinalIgnoreCase)) return 130;
            return 0;
        }
        if (id.StartsWith("Metadata/Items/Maps/", StringComparison.OrdinalIgnoreCase))
            return id.Contains("Fragment", StringComparison.OrdinalIgnoreCase) ? 150 : 140;
        if (id.StartsWith("Metadata/Items/Gems/", StringComparison.OrdinalIgnoreCase)) return 200;
        if (id.StartsWith("Metadata/Items/Flasks/", StringComparison.OrdinalIgnoreCase)) return 210;
        if (id.StartsWith("Metadata/Items/Jewels/", StringComparison.OrdinalIgnoreCase)) return 220;
        if (id.StartsWith("Metadata/Items/Weapons/", StringComparison.OrdinalIgnoreCase)) return 300;
        if (id.StartsWith("Metadata/Items/Armours/", StringComparison.OrdinalIgnoreCase))
        {
            if (id.Contains("Amulet", StringComparison.OrdinalIgnoreCase)
                || id.Contains("Ring", StringComparison.OrdinalIgnoreCase)
                || id.Contains("Belt", StringComparison.OrdinalIgnoreCase)) return 320;
            return 310;
        }
        return 400;
    }

    /// <summary>The open tabs whose name matches one of the comma-separated names, in the order they were named.
    /// A name matches exactly first (case-insensitive), then as a substring.</summary>
    static IEnumerable<int> TabsByName(AccountStash stash, IReadOnlyList<int> open, string names)
    {
        List<int> matched = [];
        foreach (string raw in names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string want = raw.Trim();
            if (want.Length == 0) continue;
            int? exact = open.FirstOrDefault(t => string.Equals(stash.NameOf(t), want, StringComparison.OrdinalIgnoreCase));
            List<int> hits = exact is { } e ? [e] : [.. open.Where(t => stash.NameOf(t).Contains(want, StringComparison.OrdinalIgnoreCase))];
            foreach (int tab in hits) if (!matched.Contains(tab)) matched.Add(tab);
        }
        return matched;
    }

    static byte RowOf(PlayerInventories inventories, uint id)
    {
        if (inventories.Items(PlayerInventories.Cursor).Any(i => i.Id == id)) return PlayerInventories.Cursor;
        foreach (byte row in InventoryRows) if (inventories.Items(row).Any(i => i.Id == id)) return row;
        return 0xff;
    }

    // ---- the other commands ----------------------------------------------------------------------------

    /// <summary>Everything worn goes back into the main inventory, through the cursor so the icons follow.</summary>
    async Task Unequip(Player player, string[] args)
    {
        var inventories = global::Game.ItemsOf(player);
        if (inventories.Items(PlayerInventories.Cursor).Count > 0)
        {
            await player.Commands!.Reply("Auto Sort: put the item you are holding back first, then /unequip.");
            return;
        }
        var target = Program.PlayerOf(player);
        int moved = 0;
        foreach (byte row in EquipmentRows)
        {
            foreach (var entry in inventories.Items(row))
            {
                if (global::Game.ShapeOf(entry.Item) is not { } shape) continue;
                if (inventories.PickUp(row, entry.Id) is not { } taken) continue;
                await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(row),
                    inventories.NextRevision(row), [entry.Id], []));
                await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(PlayerInventories.Cursor),
                    inventories.NextRevision(PlayerInventories.Cursor), [], [taken]));
                if (inventories.FreeCell(PlayerInventories.MainInventory, shape.Width, shape.Height, global::Game.ShapeOf)
                        is not { } free
                    || inventories.Place(PlayerInventories.MainInventory, free.X, free.Y, global::Game.ShapeOf, out _)
                        is not { Placed: { } placed })
                {
                    inventories.Place(row, entry.X, entry.Y, global::Game.ShapeOf, out _);
                    await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(PlayerInventories.Cursor),
                        inventories.NextRevision(PlayerInventories.Cursor), [taken.Id], []));
                    await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(row),
                        inventories.NextRevision(row), [], [entry]));
                    continue;
                }
                await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(PlayerInventories.Cursor),
                    inventories.NextRevision(PlayerInventories.Cursor), [taken.Id], []));
                await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(PlayerInventories.MainInventory),
                    inventories.NextRevision(PlayerInventories.MainInventory), [], [placed]));
                moved++;
            }
        }
        await player.Commands!.Reply(moved == 0
            ? "Auto Sort: nothing was equipped."
            : $"Auto Sort: unequipped {moved} item(s) into your inventory.");
    }

    /// <summary>Permanently deletes inventory items. Irreversible, so it takes two commands: the first says what
    /// would go, the second (/destroy confirm) does it. Equipped items, stashes and lockers are never touched.</summary>
    async Task Destroy(Player player, string[] args)
    {
        var inventories = global::Game.ItemsOf(player);
        if (inventories.Items(PlayerInventories.Cursor).Count > 0)
        {
            await player.Commands!.Reply("Auto Sort: put the item you are holding back first, then /destroy.");
            return;
        }
        List<InventoryItem> doomed = [.. inventories.Items(PlayerInventories.MainInventory),
            .. inventories.Items(PlayerInventories.ExpandedInventory)];
        if (doomed.Count == 0)
        {
            await player.Commands!.Reply("Auto Sort: your inventory and expanded inventory are already empty.");
            return;
        }
        if (!args.Contains("confirm", StringComparer.OrdinalIgnoreCase))
        {
            await player.Commands!.Reply($"Auto Sort: this permanently deletes {doomed.Count} item(s) from your " +
                "inventory, and it cannot be undone. Type /destroy confirm to do it.");
            return;
        }
        foreach (var entry in doomed) inventories.Remove(RowOf(inventories, entry.Id), entry.Id);
        var target = Program.PlayerOf(player);
        foreach (byte row in InventoryRows)
            await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(row),
                inventories.NextRevision(row), [.. doomed.Select(i => i.Id)], []));
        await player.Commands!.Reply($"Auto Sort: permanently deleted {doomed.Count} item(s).");
    }

    // ---- reporting -------------------------------------------------------------------------------------

    static string ListTabs(Player player)
    {
        var stash = global::Game.PersonalStashOf(player);
        var rules = global::Game.ItemsFor(player).Stash;
        List<string> tabs = [];
        foreach (int tab in player.Connection.StashTabsSent.Where(t => t >= 0 && t < stash.Count).OrderBy(t => t))
        {
            var (_, inside) = stash.Inventory(tab);
            byte type = stash.TabType(tab) ?? 0;
            string kind = rules.Slotted(type) ? "slotted" : StashRules.IsGrid(type) ? "grid" : "other";
            tabs.Add($"[{tab}] {stash.NameOf(tab)} ({stash.TypeOf(tab)}, {kind}, {inside.Count} items)");
        }
        return tabs.Count == 0
            ? "Auto Sort: no stash tab is open - open one, then /sort stash."
            : "Auto Sort: " + string.Join(" | ", tabs);
    }
    /// <summary>How good an item's affixes are: the number of prefixes and suffixes first, then how well each
    /// one is rolled inside its own range (0 = every stat at its minimum, 1 = every stat at a max roll).</summary>
    static double Score(Item item, ModCatalog mods)
    {
        int sides = 0;
        double total = 0;
        int stats = 0;
        for (int i = 0; i < item.Mods.Count; i++)
        {
            if (item.Mods[i].Section != ModSection.Explicit) continue;
            if (mods.ByHash(item.Mods[i].Hash) is not { } mod) continue;
            sides += mod.GenerationType is ItemRolls.Prefix or ItemRolls.Suffix ? 1 : 0;
            for (int s = 0; s < mod.Stats.Count && s < item.Mods[i].Values.Count; s++)
            {
                var (min, max) = mod.RangeAt(s);
                if (max <= min) continue;
                total += Math.Clamp((double)(item.Mods[i].Values[s] - min) / (max - min), 0, 1);
                stats++;
            }
        }
        return (sides * 2) + (stats == 0 ? 0 : total / stats);
    }

    /// <summary>The equipment row that takes an item of this class: the first one in the gear order.</summary>
    static byte? EquipmentSlotFor(PlayerInventories inventories, string? shapeClass)
    {
        if (string.IsNullOrEmpty(shapeClass)) return null;
        foreach (byte row in EquipmentRows)
            if (PlayerInventories.Accepts(row, shapeClass)) return row;
        return null;
    }

    /// <summary>Equips whichever item in the inventory has the best affixes for each slot, moving what it
    /// replaces back into the inventory. Nothing is equipped over a better item.</summary>
    async Task EquipBest(Player player, string[] args)
    {
        var inventories = global::Game.ItemsOf(player);
        var mods = global::Game.ItemsFor(player).Mods;
        if (inventories.Items(PlayerInventories.Cursor).Count > 0)
        {
            await player.Commands!.Reply("Auto Sort: put the item you are holding back first, then /equipbest.");
            return;
        }
        var target = Program.PlayerOf(player);
        int swapped = 0;
        foreach (byte row in InventoryRows)
        {
            foreach (var entry in inventories.Items(row))
            {
                if (global::Game.ShapeOf(entry.Item) is not { } shape) continue;
                if (EquipmentSlotFor(inventories, shape.Class) is not { } slot) continue;
                var worn = inventories.Items(slot).FirstOrDefault();
                if (worn is not null && Score(worn.Item, mods) >= Score(entry.Item, mods)) continue;

                // 1. What it replaces goes back into the inventory first, so the cursor is free.
                if (worn is not null)
                {
                    if (inventories.PickUp(slot, worn.Id) is not { } old) continue;
                    await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(slot),
                        inventories.NextRevision(slot), [worn.Id], []));
                    await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(PlayerInventories.Cursor),
                        inventories.NextRevision(PlayerInventories.Cursor), [], [old]));
                    if (inventories.FreeCell(PlayerInventories.MainInventory, shape.Width, shape.Height, global::Game.ShapeOf)
                            is { } park
                        && inventories.Place(PlayerInventories.MainInventory, park.X, park.Y, global::Game.ShapeOf, out _)
                            is { Placed: { } parked })
                    {
                        await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(PlayerInventories.Cursor),
                            inventories.NextRevision(PlayerInventories.Cursor), [old.Id], []));
                        await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(PlayerInventories.MainInventory),
                            inventories.NextRevision(PlayerInventories.MainInventory), [], [parked]));
                    }
                    else
                    {
                        // No room: it goes back on, and this item is skipped rather than losing the gear.
                        inventories.Place(slot, worn.X, worn.Y, global::Game.ShapeOf, out _);
                        await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(PlayerInventories.Cursor),
                            inventories.NextRevision(PlayerInventories.Cursor), [old.Id], []));
                        await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(slot),
                            inventories.NextRevision(slot), [], [worn]));
                        continue;
                    }
                }

                // 2. The better item goes on.
                if (inventories.PickUp(row, entry.Id) is not { } taken) continue;
                await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(row),
                    inventories.NextRevision(row), [entry.Id], []));
                await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(PlayerInventories.Cursor),
                    inventories.NextRevision(PlayerInventories.Cursor), [], [taken]));
                if (inventories.Place(slot, 0, 0, global::Game.ShapeOf, out _) is not { Placed: { } placed })
                {
                    inventories.Place(row, entry.X, entry.Y, global::Game.ShapeOf, out _);
                    await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(PlayerInventories.Cursor),
                        inventories.NextRevision(PlayerInventories.Cursor), [taken.Id], []));
                    await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(row),
                        inventories.NextRevision(row), [], [entry]));
                    continue;
                }
                await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(PlayerInventories.Cursor),
                    inventories.NextRevision(PlayerInventories.Cursor), [taken.Id], []));
                await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(slot),
                    inventories.NextRevision(slot), [], [placed]));
                swapped++;
            }
        }
        await player.Commands!.Reply(swapped == 0
            ? "Auto Sort: nothing better to equip."
            : $"Auto Sort: equipped {swapped} item(s) with the best affixes.");
    }

    /// <summary>Everything in the inventory goes into the Quad Stash, one item at a time, through the vanilla
    /// move path (ItemMoves.InventoryToStash), so each one lands in a free cell of its 24 x 24 grid.</summary>
    async Task Quad(Player player, string[] args)
    {
        var stash = global::Game.PersonalStashOf(player);
        var inventories = global::Game.ItemsOf(player);
        if (inventories.Items(PlayerInventories.Cursor).Count > 0)
        {
            await player.Commands!.Reply("Auto Sort: put the item you are holding back first, then /quad.");
            return;
        }
        int quad = -1;
        for (int t = 0; t < stash.Count; t++)
            if (AccountStash.Types.TryGetValue(stash.TabType(t) ?? 0, out var k) && k.Name == "QuadStash") { quad = t; break; }
        if (quad < 0)
        {
            await player.Commands!.Reply("Auto Sort: this account has no Quad Stash tab.");
            return;
        }
        if (!player.Connection.StashTabsSent.Contains(quad))
        {
            await player.Commands!.Reply("Auto Sort: open your Quad Stash in game first, then /quad.");
            return;
        }
        var target = Program.PlayerOf(player);
        int moved = 0;
        foreach (byte row in InventoryRows)
        {
            foreach (var entry in inventories.Items(row))
            {
                if (global::ItemMoves.InventoryToStash(stash, inventories, quad, entry.Id, global::Game.ShapeOf, out _)
                    is not { } transfer) continue;
                if (transfer.InventoryChanged.Count > 0 || transfer.InventoryAdded.Count > 0)
                {
                    await target.Send(InstanceItems.InventoryChange(PlayerInventories.InventoryId(row),
                        inventories.NextRevision(row),
                        [.. transfer.InventoryChanged.Select(i => i.Id)],
                        [.. transfer.InventoryChanged, .. transfer.InventoryAdded]));
                }
                if (transfer.TabChanged.Count > 0 || transfer.TabAdded.Count > 0)
                {
                    await target.Send(InstanceItems.InventoryChange(stash.InventoryOf(quad),
                        stash.NextRevision(quad),
                        [.. transfer.TabChanged.Select(i => i.Id)],
                        [.. transfer.TabChanged, .. transfer.TabAdded]));
                }
                moved++;
            }
        }
        await player.Commands!.Reply(moved == 0
            ? "Auto Sort: your inventory and expanded inventory are already empty."
            : $"Auto Sort: moved {moved} item(s) into the Quad Stash.");
    }
    /// <summary>Per-connection auto-pickup state, dropped when the connection goes.</summary>
    sealed class AutoPick
    {
        public bool On;
        public int Radius = 30;
        public bool Gold = true;
        // When each ground item was first seen, for the pickup delay (the ground keeps no drop time).
        public readonly Dictionary<uint, double> First = new();
    }

    readonly Dictionary<Player, AutoPick> _picks = [];

    AutoPick PickOf(Player player) => _picks.TryGetValue(player, out var found) ? found : _picks[player] = new();

    async Task AutoPickCommand(Player player, string[] args)
    {
        var state = PickOf(player);
        string action = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        switch (action)
        {
            case "on":
                state.On = true;
                if (args.Length > 1 && int.TryParse(args[1], out int r)) state.Radius = Math.Clamp(r, 1, 100);
                break;
            case "off":
                state.On = false;
                state.First.Clear();
                break;
            case "gold":
                if (args.Length > 1)
                {
                    string g = args[1].ToLowerInvariant();
                    if (g is "on") state.Gold = true;
                    else if (g is "off") state.Gold = false;
                    else { await player.Commands!.Reply("Auto Sort: /autopick gold on|off."); return; }
                }
                break;
            default:
                await player.Commands!.Reply(state.On
                    ? $"Auto Sort: auto pickup on, within {state.Radius} cells, gold {(state.Gold ? "on" : "off")}."
                    : "Auto Sort: auto pickup off.");
                return;
        }
        await player.Commands!.Reply(state.On
            ? $"Auto Sort: auto pickup on, within {state.Radius} cells, gold {(state.Gold ? "on" : "off")}."
            : "Auto Sort: auto pickup off.");
    }

    /// <summary>One area tick: everything this player wanted that is within the radius of where they stand goes
    /// into their inventory, the way the game's own gold auto-loot works. Follows Currency Aura's mechanism
    /// (LocalExile-Mods, currencyaura): the ground's own Within/Origin/Take, plus Game.TakeGroundStack and
    /// Game.SendPickup for stacks, so the party loot allocation and the saves stay the game's own.</summary>
    async Task AutoPickTick(Player player, double seconds)
    {
        if (!_picks.TryGetValue(player, out var state) || !state.On) return;
        if (player.Closed || player.LeavingArea || player.Paused || player.PlayerLife == 0) return;

        double now = player.Clock.Elapsed.TotalSeconds;
        var at = player.Walk.Position(now);
        var items = global::Game.ItemsFor(player);

        var nearby = player.Instance.Ground.Within(at.X, at.Y, state.Radius, _ => true);
        foreach (var (id, ground) in nearby) state.First.TryAdd(id, now);
        foreach (uint gone in state.First.Keys.Where(k => player.Instance.Ground.Get(k) is null).ToList())
            state.First.Remove(gone);

        foreach (var (id, ground) in nearby)
        {
            if (ground.PlayerDropped || items.ByHash(ground.Item.TypeHash) is not { } type || !Wanted(type, state))
                continue;
            var (by, shared) = player.Instance.Ground.Origin(id);
            if (!shared && !ReferenceEquals(by, player)) continue;
            // The world item has to be one this connection can remove: outside the area's frame, only one it
            // already has a create for.
            if (player.Connection.LockstepClient && !InAreaFrame(player)
                && !player.Connection.WorldOutput.Has(id)) continue;
            if (type.MaxStack > 1)
            {
                if (global::Game.TakeGroundStack(player, id, ground) is not { } pickup) continue;
                await global::Game.SendPickup(player, id, pickup);
            }
            else if (ground.Item.ItemLevel == 0 && ground.Item.Components.Count == 0)
            {
                continue;   // a gold drop of its own kind is not modelled here; only item types are picked up
            }
            else if (!await TakeOne(player, id, ground)) continue;
            if (!state.On) return;
        }
    }

    /// <summary>What the auto-pickup takes. Every currency the game can drop, the way Currency Aura's ground
    /// loot does: the currency item classes (StackableCurrency covers the orbs, essences, fossils, resonators,
    /// catalysts, oils, splinters and shards; Incubators is its own class), the scarab and fragment families,
    /// and the divination cards. The metadata path is checked too, so a row the classes have not named yet
    /// under <c>Metadata/Items/Currency/</c> is still currency. Gold is the choice: the server's own gold
    /// auto-loot still applies, and this picks the gold drop up as an item only while Gold is on.</summary>
    static bool Wanted(ItemCatalog.BaseType t, AutoPick c) => t.Quest is null
        && (t.Id.Contains("Gold", StringComparison.OrdinalIgnoreCase) ? c.Gold
            : t.Class switch
            {
                // The whole currency family: orb, essence, fossil, resonator, catalyst, oil, splinter, shard.
                "StackableCurrency" or "Incubators" => true,
                // Cards, scarabs and the fragment families, which are what these runs are for.
                "DivinationCard" => true,
                "MapFragment" or "MiscMapItem" or "Breachstone" or "VaultKey" or "NecropolisPack" => true,
                _ => t.Id.StartsWith("Metadata/Items/Currency/", StringComparison.OrdinalIgnoreCase),
            });

    static bool InAreaFrame(Player player) => global::GameArea.Current is { } area && ReferenceEquals(area, player.Area);

    /// <summary>An item that does not stack goes into the first free cell of the main inventory, then of the
    /// expanded one when the character has it, as the game's own pickup does; with no free cell it stays on the
    /// ground, and an item the party loot allocation gives to another player stays too.</summary>
    static async Task<bool> TakeOne(Player player, uint id, WorldItemObject ground)
    {
        if (player.Instance.Ground.AllocatedToOther(id, player)) return false;
        var items = global::Game.ItemsOf(player);
        var shape = global::Game.ShapeOf(ground.Item) ?? new PlayerInventories.Shape(1, 1, "");
        byte[] rows = global::Game.ExpandedInventoryGranted(player)
            ? [PlayerInventories.MainInventory, PlayerInventories.ExpandedInventory]
            : [PlayerInventories.MainInventory];
        InventoryItem placed;
        byte[] packet;
        uint inventory;
        using (global::Game.ProjectileMutation(player, advance: false, phase: "essentialtools pickup"))
        {
            byte row = 0;
            (byte X, byte Y)? free = null;
            foreach (byte r in rows)
                if (items.FreeCell(r, shape.Width, shape.Height, global::Game.ShapeOf) is { } f) { row = r; free = f; break; }
            if (free is not { } cell) return false;
            if (player.Instance.Ground.Take(id, ground) is null) return false;
            placed = global::Game.KeepOnGroundIfNotSaved(player, ground,
                () => items.Put(row, new InventoryItem(items.NewItemId(), cell.X, cell.Y, ground.Item)), id);
            inventory = PlayerInventories.InventoryId(row);
            packet = InstanceItems.InventoryChange(inventory, items.NextRevision(row), [], [placed]);
        }
        await global::Game.SendWorldRemoval(player, id, $"0x02bd remove world item 0x{id:x} (auto pickup)");
        await Program.Send(player, packet, $"0x00bf inventory {inventory}: add item {placed.Id} at ({placed.X}, {placed.Y})");
        return true;
    }
}