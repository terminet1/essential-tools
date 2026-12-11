using GameServer.Core;
using GameServer.Core.World;

namespace LocalExile.Mods.EssentialTools;

/// <summary>The info window's figures, from the game's own minion calculations (GolemModifiers, GolemPools.Calculate,
/// GolemAbilities) run on a spectre record nothing spawns, as Raise Spectre builds one before it spawns the body. Base: the
/// monster at the spectre level alone. Summoned: with the player's gem, supports and stats; a summoned spectre's live
/// values (its auras and buffs now).</summary>
static class EssentialSpectreReport
{
    const int MaxModifiers = 150;   // one message holds 64 KB
    static readonly Lock Gate = new();
    static StatDescriptions? _descriptions;
    static readonly IReadOnlyDictionary<uint, int> Nothing = new Dictionary<uint, int>();
    static readonly DamageType[] Resisted = [DamageType.Fire, DamageType.Cold, DamageType.Lightning, DamageType.Chaos];

    static StatDescriptions Descriptions { get { lock (Gate) return _descriptions ??= StatDescriptions.Load(); } }

    /// <summary>One spectre's figures: its stats, pools and skills, and the owner stats it reads (armour).</summary>
    sealed record Figures(byte Level, MonsterModEffects Effects, double Life, double EnergyShield,
        IReadOnlyDictionary<uint, int> Player, IReadOnlyList<GolemState.Ability> Abilities);

    /// <summary>A library spectre: the Summoned column as the player's Raise Spectre would raise it now (none without one).</summary>
    public static EssentialSpectreInfo Library(Player player, string varietyId, string name, ushort? raiseSkill, bool item)
    {
        if (Monsters.Find(varietyId) is not { } variety)
            return new(name, "This monster is not in the game data.", [], [], []);
        _ = Descriptions; // the first load parses the whole table: not while holding the player's gate
        using (ProjectileMutation(player, advance: false))
        using (new PlayerStatScope(player, fresh: true))
        {
            var gem = raiseSkill is { } skill ? SupportedSkill(player, skill) : null;
            int effect = gem?.Effect ?? SkillsFor(player).EffectRow("RaiseSpectre");
            byte level = (byte)Math.Clamp(gem is null ? InstancePacks(player)?.AreaLevel ?? 1 : gem.Stats.GetValueOrDefault(Stat.RaisedSpectreLevel), 1, 100);
            var baseFigures = Compute(player, variety, level, NewGolem(effect, raiseSkill ?? 0, variety.Id), Nothing);
            Figures? summoned = null;
            if (gem is not null)
            {
                var playerStats = new Dictionary<uint, int>(CharacterPlayerStats(player));
                var golem = NewGolem(gem.Effect, raiseSkill!.Value, variety.Id);
                golem.GemLevel = gem.Level;
                golem.Quality = gem.Quality;
                golem.Own = new(gem.Stats);
                golem.Player = playerStats;
                // Auras and offerings are the owner's, alike on every minion: taken from one standing now.
                if (player.Summons.Fighters.Values.FirstOrDefault(f => !f.Monster.Dead) is { } standing)
                {
                    golem.Auras = new(standing.Auras);
                    golem.Utility = new(standing.Utility);
                }
                summoned = Compute(player, variety, level, golem, playerStats);
            }
            string note = gem is null ? "Socket a usable Raise Spectre to see the Summoned values."
                : "Summoned: raised now with your Raise Spectre, supports, passives and gear"
                  + (player.Summons.Fighters.Count > 0 ? ", and the auras your minions have now." : "; auras show once a minion stands.")
                  + (item ? " Corpse-item spectres also roll random species modifiers, not counted." : "");
            return Info(player, variety, name, $"Spectre level {level}" + (gem is null ? "" : $" (Raise Spectre level {gem.Level})"),
                baseFigures, summoned, note);
        }
    }

    /// <summary>A summoned spectre: its live values; null when it is gone.</summary>
    public static EssentialSpectreInfo? Summoned(Player player, uint id, string name)
    {
        _ = Descriptions; // as in Library
        using (ProjectileMutation(player, advance: false))
        using (new PlayerStatScope(player, fresh: true))
        {
            if (!player.Summons.Fighters.TryGetValue(id, out var g) || g.Monster is not { Dead: false, Variety: { } variety } m) return null;
            var live = new Figures(m.Level, m.Effects, m.MaxLife, g.MaximumShield, g.Player, g.Abilities);
            var baseFigures = Compute(player, variety, m.Level, NewGolem(g.Definition.Effect, g.Source, variety.Id), Nothing);
            return Info(player, variety, name, $"Spectre level {m.Level}, summoned", baseFigures, live,
                "Summoned: this spectre's values now, with every aura, buff and charge on it.");
        }
    }

    static GolemState.Golem NewGolem(int effect, ushort source, string variety) =>
        new(0, null!, new GolemCatalog.Definition(effect, "RaiseSpectre", "Spectre", variety, 0, [], false, false, false), source);

    static Figures Compute(Player player, MonsterCatalog.Variety variety, byte level, GolemState.Golem golem, IReadOnlyDictionary<uint, int> playerStats)
    {
        var effects = GolemModifiers(player, golem, playerStats).Effects;
        var pools = GolemPools.Calculate(Monsters, variety, level, golem, playerStats, effects);
        var abilities = GolemAbilities(player, variety, level, golem, playerStats);
        return new(level, effects, pools.MaximumLife, pools.MaximumEnergyShield, golem.Player, abilities);
    }

    static EssentialSpectreInfo Info(Player player, MonsterCatalog.Variety variety, string name, string subtitle, Figures b, Figures? s, string note)
    {
        var stats = new List<EssentialSpectreInfoRow>();
        void Row(string label, Func<Figures, string> value) => stats.Add(new(label, value(b), s is null ? "-" : value(s)));
        Row("Life", f => N(f.Life));
        Row("Energy shield", f => N(f.EnergyShield));
        Row("Armour", f => N(Armour(f)));
        Row("Evasion", f => N(Evasion(f)));
        foreach (var type in Resisted) Row($"{type} resistance", f => Resistance(variety, f, type));
        Row("Accuracy", f => N(f.Effects.Accuracy(Monsters.BaseAccuracy(f.Level) ?? 0)));
        Row("Critical strike chance", f => $"{Signed(f.Effects[Stat.CriticalStrikeChancePlusPct])}% increased");
        Row("Critical strike multiplier", f => $"{CriticalMultiplier(f)}%");
        Row("Damage", f => $"{Signed(f.Effects[Stat.DamagePlusPct])}% increased");
        Row("Attack speed", f => $"{Signed(f.Effects[Stat.AttackSpeedPlusPct] + f.Effects[Stat.AttackAndCastSpeedPlusPct])}%");
        Row("Cast speed", f => $"{Signed(f.Effects[Stat.BaseCastSpeedPlusPct] + f.Effects[Stat.AttackAndCastSpeedPlusPct])}%");
        Row("Movement speed", f => $"{Signed(f.Effects.MovementPct)}%");

        var skills = new List<EssentialSpectreInfoRow>();
        foreach (var a in b.Abilities)
        {
            var other = s?.Abilities.FirstOrDefault(x => x.Effect == a.Effect);
            skills.AddRange(SkillRows(player, a, b, other, s));
        }
        // A skill only the summoned spectre has (granted by a support).
        foreach (var a in s?.Abilities.Where(x => b.Abilities.All(y => y.Effect != x.Effect)) ?? [])
            skills.AddRange(SkillRows(player, a, null, a, s).Select(r => r.Heading ? r : r with { Summoned = r.Base, Base = "-" }));

        var modifiers = s is null ? [] : EssentialSpectreWording.WordAll(s.Effects.Stats.OrderBy(p => p.Key).Select(p => (Stats.Name(p.Key), p.Value)),
            Descriptions.For, Bookkeeping);
        if (modifiers.Count > MaxModifiers) modifiers = [.. modifiers.Take(MaxModifiers), $"... and {modifiers.Count - MaxModifiers} more."];
        if (s is not null && modifiers.Count == 0) modifiers.Add("No modifiers.");
        return new(name, subtitle, stats, skills, modifiers, note);
    }

    /// <summary>A skill's heading and figures. <paramref name="b"/>/<paramref name="bf"/> null: only the summoned has it
    /// (its figures then come in the Base column, the caller moves them).</summary>
    static IEnumerable<EssentialSpectreInfoRow> SkillRows(Player player, GolemState.Ability a, Figures? bf, GolemState.Ability? s, Figures? sf)
    {
        var first = bf ?? sf!;
        yield return new($"{SkillName(a)} ({(a.Attack.Spell ? "spell" : "attack")}{(a.Projectile is not null ? ", projectile" : "")})", Heading: true);
        string Of(GolemState.Ability? x, Func<GolemState.Ability, string> value) => x is null ? "-" : value(x);
        foreach (var type in DamageTypes.ConversionOrder)
        {
            if (a.Attack.Damage[type].IsZero && (s is null || s.Attack.Damage[type].IsZero)) continue;
            yield return new($"{type} damage", Range(a.Attack.Damage[type]), Of(s, x => Range(x.Attack.Damage[type])));
        }
        yield return new("Use time", Seconds(a.Attack.Seconds), Of(s, x => Seconds(x.Attack.Seconds)));
        yield return new("Critical strike chance", Crit(a, first), Of(s, x => Crit(x, sf!)));
        yield return new("Hit damage per second", Dps(a, first), Of(s, x => Dps(x, sf!)));
        if (a.Cooldown > 0 || s?.Cooldown > 0) yield return new("Cooldown", Seconds(a.Cooldown), Of(s, x => Seconds(x.Cooldown)));
        if (a.Radius > 0 || s?.Radius > 0) yield return new("Area radius", N(a.Radius), Of(s, x => N(x.Radius)));
        yield return new("Range", N(a.Attack.Range), Of(s, x => N(x.Attack.Range)));
    }

    /// <summary>The Raise Spectre gem's own figures (cast time, cost, the spectre level shown above): not the spectre's modifiers.</summary>
    static readonly HashSet<string> Bookkeeping = new(StringComparer.Ordinal)
    {
        "casting_spell", "base_spell_cast_time_ms", "virtual_base_spell_cast_time_ms", "hundred_times_casts_per_second",
        "mana_cost", "base_mana_cost", "raised_spectre_level", "infinite_minion_duration",
    };

    /// <summary>The skill's shown name; monster skills often have none, then their id spaced ("Blood Chieftain Summon Monkeys").</summary>
    static string SkillName(GolemState.Ability a) =>
        ClientTables.TableOrNull("GrantedEffects")?.Row(a.Effect)?.IntOrNull("ActiveSkill") is int active
        && ClientTables.TableOrNull("ActiveSkills")?.Row(active)?.Text("DisplayedName") is { Length: > 0 } name
        && !name.StartsWith("[DNT]", StringComparison.Ordinal) ? name : EssentialSpectreWording.Spaced(a.Id);

    static double Armour(Figures f)
    {
        var e = f.Effects;
        if (e[Stat.MinionsHaveNoArmourOrEnergyShield] != 0) return 0;
        // GolemArmour (GolemDamage.cs), for a spectre (not a golem).
        return Math.Max(0L, (long)f.Player.GetValueOrDefault(Stat.MinionPhysicalDamageReductionRating) + e[Stat.BasePhysicalDamageReductionRating])
            * Math.Max(0, 1 + e[Stat.PhysicalDamageReductionRatingPlusPct] / 100.0)
            * Math.Max(0, 1 + e[Stat.BasaltFlaskArmourPlusPctFinal] / 100.0)
            * Math.Max(0, 1 + e[Stat.DeterminationAuraArmourPlusPctFinal] / 100.0)
            * Math.Max(0, 1 + e[Stat.ArmourPlusPctFinalFromSeismicCryBuff] / 100.0);
    }

    static double Evasion(Figures f)
    {
        var e = f.Effects;
        int evasion = (Monsters.BaseEvasion(f.Level) ?? 0) + e[Stat.BaseEvasionRating];
        return Math.Max(0, Math.Round(evasion * (1 + e[Stat.EvasionRatingPlusPct] / 100.0)) * (1 + e[Stat.GraceAuraEvasionRatingPlusPctFinal] / 100.0));
    }

    static string Resistance(MonsterCatalog.Variety variety, Figures f, DamageType type)
    {
        int max = Math.Min(DamageModel.MaxResistCap, f.Effects.MaximumResistance(type));
        int value = (Monsters.BaseResistance(variety, f.Level, type) ?? 0) + f.Effects.Resistance(type);
        return value > max ? $"{max}% ({value}%, max {max}%)" : $"{value}% (max {max}%)";
    }

    static readonly uint CriticalMultiplierPlus = Stat.Of("critical_strike_multiplier_+");

    /// <summary>As a minion's critical hit scales (GolemCombat: 130% plus its multiplier stats; per-target ones left out).</summary>
    static int CriticalMultiplier(Figures f) =>
        MonsterModEffects.CriticalMultiplier + f.Effects[Stat.BaseCriticalStrikeMultiplierPlus] + f.Effects[CriticalMultiplierPlus];

    static int CritChance(GolemState.Ability a, Figures f) => GolemCriticalChance(a, new MonsterModSet([], [], f.Effects));

    static string Crit(GolemState.Ability a, Figures f) => $"{EssentialSpectreWording.Number(CritChance(a, f) / 100.0)}%";

    /// <summary>Average hit times the critical strike factor over the use time: before the enemy's defences and ailments.</summary>
    static string Dps(GolemState.Ability a, Figures f)
    {
        if (a.Attack.Seconds <= 0 || a.Attack.Damage.IsZero) return "-";
        double chance = CritChance(a, f) / 10_000.0;
        double factor = 1 + (chance * Math.Max(0, CriticalMultiplier(f) - 100) / 100.0);
        return N(a.Attack.Damage.AverageTotal * factor / Math.Max(a.Attack.Seconds, a.Cooldown));
    }

    static string Range(DamageRange r) => r.IsZero ? "-" : $"{N(r.Min)}-{N(r.Max)}";

    static string Seconds(double seconds) => seconds <= 0 ? "-" : $"{EssentialSpectreWording.Number(seconds)} s";

    static string N(double value) => Math.Round(value).ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    static string Signed(int value) => value >= 0 ? $"+{value}" : $"{value}";
}
