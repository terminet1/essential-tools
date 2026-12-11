using GameServer.Core.Protocol.Instance;
using GameServer.Modding;
using static Program;

namespace GameServer.Modules.StartKit;

/// <summary>
/// The starting kit: a character's first login is fully equipped, and starts with gold.
///
/// What a new character gets, in every equipment slot:
/// * **Seven-League Step** in the boots — movement speed from the start, as its own text says;
/// * **Tabula Rasa** in the body armour — a seven-socketed white, the classic teaching item;
/// * **Goldrim** on the head — resistances to survive the first act with;
/// * **rares** everywhere else, with affixes suitable for the character's own minimum level: a level 1
///   character gets level 1 affixes, exactly the way a level 1 gem gives level 1 values
///   (<see cref="StartKitModule.AffixLevel"/>), and the bases suit the character's class — a wand for a
///   Witch, a bow for a Ranger, a sceptre for a Templar, a dagger for a Shadow, a sword for the rest;
/// * **gold** in the account's own, as <c>/set_gold</c> adds it.
///
/// The three uniques are created by the Gateway's own unique catalog (<c>Game.ModDrop</c>, which the admin
/// item commands use), and the rares by its own roll at the chosen affix level; the gear then goes straight
/// into the equipment rows through <see cref="PlayerInventories.PlaceIncoming"/>, which saves it, and the
/// client is told with the inventory change the game itself sends. The character's stats are recomputed, so
/// the gear's life, defences and speed are what the panel shows.
///
/// The kit is given once per character — a flag in its own saved data — and <c>/startkit again</c> gives it
/// again, for a test or a re-roll. It is a module, so a league enables it in its <c>modules.json</c>.
/// </summary>
public sealed class StartKitModule : IModule
{
    /// <summary>What the module lets a league's players tune.</summary>
    sealed record Choices(bool Enabled, int Gold, int AffixLevel)
    {
        public static Choices Clamp(Choices value) => value with
        {
            Gold = Math.Clamp(value.Gold, 0, 2_000_000_000),
            AffixLevel = Math.Clamp(value.AffixLevel, 1, 25),
        };
    }

    // The three uniques, and where each goes. Everything else is a rare.
    const string BootsUnique = "Seven-League Step";
    const string BodyUnique = "Tabula Rasa";
    const string HelmetUnique = "Goldrim";

    // The rares: the base for each slot, as BaseItemTypes ids. The weapon is the class's, below.
    const string GlovesBase = "Metadata/Items/Armours/Gloves/GlovesStr1";      // Iron Gauntlets
    const string BeltBase = "Metadata/Items/Belts/BeltAbyss";                 // Stygian Vise
    const string AmuletBase = "Metadata/Items/Amulet/AmuletVictor1";          // Jet Amulet
    const string RingBase = "Metadata/Items/Rings/MirrorRing";                // Ring

    // The level-1 bases of each class's weapon, so a fresh character holds what its class can use.
    static readonly Dictionary<int, string> WeaponByClass = new()
    {
        [1] = "Metadata/Items/Weapons/OneHandWeapons/OneHandMaces/OneHandMace1",  // Marauder: Driftwood Club
        [2] = "Metadata/Items/Weapons/TwoHandWeapons/Bows/Bow1",                  // Ranger: Crude Bow
        [3] = "Metadata/Items/Weapons/OneHandWeapons/Wands/Wand1",                // Witch: Driftwood Wand
        [4] = "Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/OneHandSword1",// Duelist: Rusted Sword
        [5] = "Metadata/Items/Weapons/OneHandWeapons/OneHandMaces/Sceptre1",      // Templar: Driftwood Sceptre
        [6] = "Metadata/Items/Weapons/OneHandWeapons/Daggers/Dagger1",            // Shadow: Glass Shank
        [7] = "Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/OneHandSword1",// Scion: Rusted Sword
    };

    // This character's own saved data, so the kit is given once and survives a relogin.
    const string GivenKey = "startkit.given";

    Choices _choices = new(true, 1_000_000, 1);
    int _affixLevel = 1;

    /// <inheritdoc/>
    public void Load(IModuleContext module)
    {
        string id = module.Manifest.Id;
        _choices = Choices.Clamp(module.Settings<Choices>());
        _affixLevel = _choices.AffixLevel;
        module.Lifetime.Own(GameEvents.PlayerEntered.Add(id, player => KitAsync(player, again: false)));
        module.Lifetime.Own(GameEvents.Command(id, "startkit",
            "/startkit [again] - give this character the starting gear and gold again (without: only once, on its first login)",
            (player, args) => KitAsync(player, again: args.Length > 0 && args[0].Equals("again", StringComparison.OrdinalIgnoreCase))));
        module.Log("The starting kit is on: every new character starts fully equipped, with gold.");
    }

    async Task KitAsync(Player player, bool again)
    {
        if (!_choices.Enabled) return;
        var store = WorldOf(player).CharacterData;
        if (!again && store.Get(GivenKey) is not null) return;
        store.Change(GivenKey, _ => "1");

        if (player.Closed || player.LeavingArea || player.PlayerLife == 0) return;

        string answer = await GiveAsync(player).ConfigureAwait(false);
        if (answer.Length > 0 && player.Commands is { } commands) await commands.Reply(answer).ConfigureAwait(false);
    }

    /// <summary>The kit itself: every slot's item, and the gold. Returns what to say back ("" when refused).</summary>
    async Task<string> GiveAsync(Player player)
    {
        var items = ItemsOf(player);
        var rolls = RollsFor(player);
        var rng = AreaRng(player);
        var packets = new List<byte>();
        var fitted = new List<string>();

        // Boots, body and head are the three uniques; the rest are rares at the chosen affix level.
        var plan = new List<(byte Row, string Query, bool Rare)>
        {
            (PlayerInventories.Boots, BootsUnique, false),
            (PlayerInventories.BodyArmour, BodyUnique, false),
            (PlayerInventories.Helmet, HelmetUnique, false),
            (PlayerInventories.Gloves, GlovesBase, true),
            (PlayerInventories.Belt, BeltBase, true),
            (PlayerInventories.Amulet, AmuletBase, true),
            (PlayerInventories.Ring1, RingBase, true),
            (PlayerInventories.Ring2, RingBase, true),
        };
        // The weapon is the class's own: a wand for a Witch, a bow for a Ranger, and so on.
        if (WeaponByClass.TryGetValue(SkillsFor(player).ClassFor(player.Character.ClassRow).IntegerId, out string? weapon))
            plan.Add((PlayerInventories.Weapon1, weapon, true));

        foreach (var (row, query, rare) in plan)
        {
            // The Gateway's own drop builder, as the admin item commands use it: a unique by its name, a base
            // by its id, at the item level the kit's gear is for.
            if (ModDrop(player, query, 1) is not { } drop) continue;
            Item item = drop.Item;
            if (rare && drop.Type.Components.Contains("Mods"))
                item = rolls.Roll(item, ItemRarity.Rare, rng, maxModLevel: _affixLevel);

            if (items.PlaceIncoming(row, 0, 0, item, ShapeOf, out _) is not { Placed: { } put })
            {
                // The slot is not empty: this character already wears something, so the kit's item stays out.
                continue;
            }
            uint inventory = PlayerInventories.InventoryId(row);
            packets.AddRange(InstanceItems.InventoryChange(inventory, items.NextRevision(row), [], [put]));
            fitted.Add(ItemsFor(player).ByHash(put.Item.TypeHash)?.Name ?? query);
        }

        if (packets.Count > 0)
            await Send(player, [.. packets], "0x00bf starting kit equipment").ConfigureAwait(false);

        // The gold, in the account's own, exactly as /set_gold adds it.
        uint gold = 0;
        if (_choices.Gold > 0) gold = PersonalStashOf(player).AddGold(_choices.Gold);

        // The new gear changes the character's defences and life: the panel has to say so.
        RecomputePoolsAndSpeed(player);
        await SendCharacterStats(player, PlayerStatChange.Build).ConfigureAwait(false);

        return fitted.Count == 0
            ? "The starting kit could not fit anything: your equipment slots are not empty."
            : $"Starting kit: {string.Join(", ", fitted)} and {gold:N0} gold.";
    }
}