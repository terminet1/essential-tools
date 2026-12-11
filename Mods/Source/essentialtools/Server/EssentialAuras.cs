using GameServer.Core.Protocol.Instance;
using GameServer.Modding;

namespace LocalExile.Mods.EssentialTools;

/// <summary>
/// The aura toggles: every aura the Gateway's own catalogue models, turned on at the gem level the player
/// picks (1..25), with no reservation cost and scaled by the player's own increased aura effect.
///
/// How a skill gem works, as the model: a gem's own stats at a level come from
/// <c>SkillCatalog.EffectStats(effectRow, level)</c> - GrantedEffects' stat set plus its per-level row, which is
/// what the gateway resolves when a gem of that level is used. So each aura's effect is read the same way, at
/// the level the panel chooses, with the mana, life and rage cost keys zeroed: nothing is ever reserved.
///
/// The grant is the shrine half's own two-part path, which is what the first attempt at this feature got
/// wrong - it put the stats on the stat map, where <c>ClassAttributes</c> replaces the pool-shaped ones with
/// the pools' own values, so the panel's armour and shield never moved:
/// * the icon and its countdown through the area's <c>Buffs</c> component, the safe emitter that shapes the
///   0x1c1 record from the row definition;
/// * the stats through <c>GameEvents.PlayerStatSources</c>, the documented hook whose changes reach the
///   character's pools, scaled by the character's own aura effect plus the aura's own named effect stat.
///
/// The two pool-shaped families the Gateway models as pools are delivered as their raw stat keys on the same
/// hook, which is how their pools are built.
/// </summary>
public sealed class EssentialAuras
{
    /// <summary>
    /// The aura toggles are off until the effect is fixed. The icon half is now right ÔÇö the buffs ride the
    /// area's own Buffs component, which shapes the 0x1c1 tail from the row definition (a hand-built record
    /// sent no values for a recovery row's GrantedStats, and the client read past the message and crashed).
    /// What is left is the effect: an aura whose skill id is not one of the character's own gems is dropped by
    /// the gateway's aura reconcile (OwnAuras.cs:442, "!available.TryGetValue(a.SkillId, ...)"), and although
    /// the one-second pass puts it straight back, the character's stats are not rebuilt with it in place, so
    /// no armour, life, resistances or damage show. The next step is the one the Gateway gives a mod that
    /// cannot reach the character's own aura list: write the effect into the stat sum the reconcile itself
    /// reads ÔÇö the pools are built from <c>AuraCatalog.Bonus</c> over <c>AffectingAuras</c>
    /// (Progression.cs:2045), so either an aura source the character really owns, or the same scaled values
    /// delivered through the documented <c>GameEvents.Stats</c> / <c>PlayerStatSources</c> hooks ÔÇö and verify
    /// the pool rows (armour, evasion, shield) actually move, since ClassAttributes replaces those ids with
    /// the pools' values afterwards.
    ///
    /// Turning it on is one word: set this to true and rebuild both halves.
    /// </summary>
    public readonly bool Enabled = true;

    // This mod's own buff identity: high, and never one of the game's own skill ids.
    const ushort SkillIdBase = 0x7E01;
    // How often this mod's auras are put back if the gateway's reconcile takes them out.
    const double ReassertSeconds = 1;

    // The buff records this mod's own system owns, per player and aura.
    sealed record Buffs(ushort Source, ushort Icon);
    // One running aura: its level, and the raw stat keys its effect adds (the gem's own stats at that
    // level, costs zeroed). The mod owns its own state, so nothing the gateway's reconcile owns can drop it.
    sealed record Running(int Level, IReadOnlyList<(uint Key, int Value)> Stats);

    readonly IModContext _mod;
    readonly EssentialToolsBridge _bridge;

    // What each player turned on, and at what level, so it survives a relogin.
    readonly Dictionary<Player, Dictionary<string, Running>> _on = new(ReferenceEqualityComparer.Instance);
    // The buff instances of each running aura, so they can be removed again.
    readonly Dictionary<Player, Dictionary<string, Buffs>> _shown = new(ReferenceEqualityComparer.Instance);
    // When each player was last put back, for the one-second pass.
    readonly Dictionary<Player, double> _seen = new(ReferenceEqualityComparer.Instance);

    public EssentialAuras(IModContext mod, EssentialToolsBridge bridge)
    {
        _mod = mod;
        _bridge = bridge;
    }

    public void Load()
    {
        string id = _mod.Manifest.Id;
        _mod.Lifetime.Own(GameEvents.Command(id, "aura",
            "/aura <name> [level 1-25] - turn an aura on at a gem level, with no reservation; /aura <name> off; /aura list",
            Run));
        // The character's own sources: every running aura's stats ride here, the hook whose changes reach
        // the pools, so life, defences and resistances actually move.
        _mod.Lifetime.Own(GameEvents.PlayerStatSources.Add(id, AddSources));
        _mod.Lifetime.Own(GameEvents.PlayerEntered.Add(id, player =>
        {
            _seen.Remove(player);
            _ = ShowAsync(player);
            _ = SendStateAsync(player);
            return Task.CompletedTask;
        }));
        _mod.Lifetime.Own(GameEvents.PlayerLeaving.Add(id, (player, _) =>
        {
            _on.Remove(player);
            _shown.Remove(player);
            _seen.Remove(player);
            return Task.CompletedTask;
        }));
        _mod.Log($"Essential Tools: {EssentialAuraList.All.Count} auras available with /aura and the Auras panel (levels 1-25, no reservation).");
    }

    public void Release() { _on.Clear(); _seen.Clear(); }

    // ---- the client half's panel, over the mod's bridge ----

    public async Task<bool> OnBridgeMessage(Player player, string type, string json)
    {
        if (type != EssentialAuraProtocol.ReqType) return false;
        if (EssentialAuraWire.Read(json) is not { } req) return false;

        switch (req.Action)
        {
            case EssentialAuraProtocol.Sync:
                break;
            case EssentialAuraProtocol.On:
                if (EssentialAuraList.Find(req.Name) is { } def && req.Level > 0)
                    await SetAsync(player, def, Math.Clamp(req.Level, 1, 25)).ConfigureAwait(false);
                break;
            case EssentialAuraProtocol.Off:
                if (EssentialAuraList.Find(req.Name) is { } gone)
                    await SetAsync(player, gone, 0).ConfigureAwait(false);
                break;
        }
        await SendStateAsync(player).ConfigureAwait(false);
        return true;
    }

    /// <summary>What is running, as the panel draws it.</summary>
    async Task SendStateAsync(Player player)
    {
        if (RunningAuras(player) is not { Count: > 0 }) return;
        var auras = RunningAuras(player).Select(a => new EssentialAuraRun(a.Key, EssentialAuraList.Name(a.Key), a.Value.Level)).ToList();
        await _bridge.SendAsync(player, EssentialAuraProtocol.StateType,
            w => w.WriteRawValue(EssentialAuraWire.Json(new EssentialAuraState(auras))),
            "0x02c9 essentialtools auras").ConfigureAwait(false);
    }

    // ---- the chat command, the same state ----

    async Task Run(Player player, string[] args)
    {
        if (args.Length == 0)
        {
            await Reply(player, "Usage: /aura <name> [level 1-25|off]; /aura list; the names: " +
                string.Join(", ", EssentialAuraList.All.Select(a => a.Name)) + ".");
            return;
        }
        string query = string.Join(' ', args).Trim();
        if (query.Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            await Reply(player, RunningAuras(player) is { Count: > 0 } now
                ? "Running: " + string.Join(", ", now.Select(a => $"{EssentialAuraList.Name(a.Key)} level {a.Value.Level}")) + "."
                : "No aura is running. /aura <name> [level 1-25] turns one on.");
            return;
        }

        string[] parts = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string name = parts[0];
        int level = 20;
        bool off = false;
        if (parts.Length > 1)
        {
            if (parts[1].Equals("off", StringComparison.OrdinalIgnoreCase)) off = true;
            else if (!int.TryParse(parts[1], out level)) { await Reply(player, "The level must be a number from 1 to 25 (or off)."); return; }
        }
        level = Math.Clamp(level, 1, 25);

        if (EssentialAuraList.Find(name) is not { } def)
        {
            await Reply(player, $"No aura named \"{name}\"; /aura list names them.");
            return;
        }
        await Reply(player, await SetAsync(player, def, off ? 0 : level).ConfigureAwait(false));
        await SendStateAsync(player).ConfigureAwait(false);
    }

    Dictionary<string, Running> RunningAuras(Player player) => _on.TryGetValue(player, out var found)
        ? found : _on[player] = new(StringComparer.Ordinal);

    // ---- the activation ----

    async Task<string> SetAsync(Player player, AuraDef def, int level)
    {
        if (level == 0) return await HideAsync(player, def.EffectId).ConfigureAwait(false);

        if (player.Closed || player.LeavingArea || player.PlayerLife == 0) return "You cannot take an aura on now.";
        if (!AuraRow(player, def.EffectId, out int effect, out string effectId))
            return $"{def.Name} is not one of the auras this mod models.";

        RunningAuras(player)[effectId] = new Running(level, AuraStats(player, effect, level));
        // Straight away, so the effect shows now: the character's sources carry it from the next build on,
        // and the pools are recomputed so the panel follows.
        Game.RecomputePoolsAndSpeed(player);
        _ = Game.SendCharacterStats(player, PlayerStatChange.Auras);
        string answer = $"{def.Name} runs at level {level} (no reservation), scaled by your increased aura effect ({player.Pools.AuraEffectPct}%).";
        if (!await ShowAsync(player).ConfigureAwait(false)) return $"{def.Name} runs, but its icon could not be sent.";
        return answer;
    }

    async Task<string> HideAsync(Player player, string effectId)
    {
        if (!RunningAuras(player).Remove(effectId)) return $"{EssentialAuraList.Name(effectId)} is not running.";
        await HideBuffAsync(player, effectId).ConfigureAwait(false);
        Game.RecomputePoolsAndSpeed(player);
        _ = Game.SendCharacterStats(player, PlayerStatChange.Auras);
        return $"{EssentialAuraList.Name(effectId)} is off.";
    }

    static bool AuraRow(Player player, string effectId, out int effect, out string resolved)
    {
        var skills = Game.SkillsFor(player);
        effect = skills.EffectRow(effectId);
        resolved = effect >= 0 ? skills.EffectId(effect) ?? "" : "";
        return effect >= 0 && AuraCatalog.Supported(resolved);
    }

    /// <summary>The aura's own stats at the level: the gem's, read the way the gateway resolves a gem of that
    /// level, with the mana, life and rage cost keys zeroed so nothing is ever reserved.</summary>
    static IReadOnlyList<(uint Key, int Value)> AuraStats(Player player, int effect, int level)
    {
        var own = new Dictionary<uint, int>();
        foreach (var (key, value) in Game.SkillsFor(player).EffectStats(effect, level)) own[key] = value;
        foreach (uint key in CostKeys) own[key] = 0;
        return [.. own.Select(kv => (kv.Key, kv.Value))];
    }

    /// <summary>The stats every running aura adds to the character's own sources, scaled by the character's own
    /// increased aura effect. This is the hook the character's pools are built from, which is the part the first
    /// attempt at this feature got wrong: adding the same keys to the stat map let ClassAttributes replace the
    /// pool-shaped ones with the pools' own values, so nothing moved.</summary>
    Dictionary<uint, int> AddSources(Player player, Dictionary<uint, int> sources)
    {
        if (!_on.TryGetValue(player, out var running) || running.Count == 0) return sources;

        var skills = Game.SkillsFor(player);
        // The named effect term is read out of the sources the hook was handed: they ARE the character's raw
        // sources. Calling CharacterStatSources here instead would build the sources again, run this same hook
        // again and recurse until the stack overflows - which is exactly what it did.
        int generic = player.Pools.AuraEffectPct;

        foreach (var (effectId, state) in running)
        {
            int level = state.Level;
            if (!AuraRow(player, effectId, out int effect, out string id)) continue;
            int effectPct = generic + AuraCatalog.PerAuraEffectPctFor(id, sources);
            // The gateway's own aura maths: the aura's stats at the level, scaled by the aura effect.
            foreach (var (key, value) in AuraCatalog.RawStats(
                [AuraFor(effectId, effect, level, skills)], effectPct, skills, Stats))
                sources[key] = sources.GetValueOrDefault(key) + value;
        }
        return sources;
    }

    /// <summary>The record the gateway's own aura maths reads: the effect row, the aura's own stats at the level
    /// (the gem's, costs zeroed), and the BuffDefinitions row that draws it.</summary>
    AuraCatalog.Aura AuraFor(string effectId, int effect, int level, SkillCatalog skills)
    {
        var own = new Dictionary<uint, int>();
        foreach (var (key, value) in skills.EffectStats(effect, level)) own[key] = value;
        foreach (uint key in CostKeys) own[key] = 0;
        return new AuraCatalog.Aura(SkillId(effectId), effect, effectId, EssentialAuraList.Name(effectId),
            0, AuraCatalog.BuffRow(effectId), 0, 0, Level: level, Quality: 0,
            SkillStats: [.. own.Select(kv => (kv.Key, kv.Value))], SupportEffectPct: 0, AffectsSelf: true);
    }
    // ---- the icon: the area's own Buffs component ----

    /// <summary>Puts every running aura''s icon on the screen: the aura''s own BuffDefinitions row, the action
    /// hash of its effect, and the pair the gateway itself sends for an aura of the character''s own ÔÇö the
    /// source that draws the ground art and the one the client''s buff bar shows.
    ///
    /// The records go through the area''s Buffs component rather than a hand-built one: the component owns the
    /// instance ids and shapes every 0x1c1 tail field to what the row''s reader expects (a recovery row''s
    /// values, the __col44 rows'' u82, the behaviour rows'' list), which a bare record cannot do ÔÇö a missing
    /// tail makes the client read past the message and crash.</summary>
    public async Task<bool> ShowAsync(Player player)
    {
        if (player.Closed || player.LeavingArea || player.PlayerLife == 0) return false;
        if (RunningAuras(player) is not { Count: > 0 } running) return true;

        var skills = Game.SkillsFor(player);
        var buffs = player.Area.Buffs;

        foreach (var (effectId, _) in running)
        {
            if (!AuraRow(player, effectId, out int effect, out string id)) continue;
            ushort row = AuraCatalog.BuffRow(id);
            ushort skillId = SkillId(id);
            ushort? action = skills.ActionHash(effect);
            buffs.Set(player.Id, new Buff(row, player.Id, skillId, AuraSource: true, DisplayState: 0));
            if (action is ushort hash)
                buffs.Set(player.Id, new Buff(row, player.Id, skillId, ActiveSkill: (skillId, hash)));
        }
        return true;
    }

    async Task HideBuffAsync(Player player, string effectId)
    {
        if (!AuraRow(player, effectId, out _, out string id)) return;
        ushort row = AuraCatalog.BuffRow(id);
        player.Area.Buffs.Clear(player.Id, row, player.Id, auraSource: true);
        player.Area.Buffs.Clear(player.Id, row, player.Id);
        await Task.CompletedTask.ConfigureAwait(false);
    }
    static ushort SkillId(string effectId)
    {
        int index = 0;
        for (int i = 0; i < EssentialAuraList.All.Count; i++) if (EssentialAuraList.All[i].EffectId == effectId) { index = i; break; }
        return (ushort)(SkillIdBase + index);
    }

    // The cost keys the gem's stats carry, zeroed so nothing is ever paid.
    static readonly uint[] CostKeys =
    [
        Stat.BaseManaCost, Stat.ManaCost, Stat.BaseLifeCost, Stat.LifeCost,
        Stat.BaseRageCost, Stat.TotalBaseRageCost,
    ];

    static Task Reply(Player player, string message) => player.Commands?.Reply(message) ?? Task.CompletedTask;
}