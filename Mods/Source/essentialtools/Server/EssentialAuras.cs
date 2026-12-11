using GameServer.Core.Protocol.Instance;
using GameServer.Modding;

namespace LocalExile.Mods.EssentialTools;

/// <summary>
/// The aura toggles: this mod's own aura system, built on the gems as its reference and riding the game's own
/// aura maths for the effect.
///
/// How a gem works, as the model: a gem's own stats at a level come from
/// <c>SkillCatalog.EffectStats(effectRow, level)</c> — GrantedEffects' stat set plus its per-level row, which is
/// what the gateway resolves when a gem of that level is used — and a reservation aura pays from those stats.
/// So each aura here is read the same way, at the level the panel chooses, with the mana, life and rage cost
/// keys zeroed: nothing is reserved, ever.
///
/// How a buff scales the character, as the effect rides it (the gateway's own steps, PlayerStatSteps.cs):
/// the raw <c>base_*</c> and <c>+%</c> keys are summed into a stat map; the auras' raw stats join at the Auras
/// step (<c>AuraCatalog.RawStats</c>, PlayerStatSteps.cs:348) and their pool-shaped ones — Determination's
/// armour, Discipline's energy shield, Grace's evasion, Haste's speeds, the purities' resistances — join again
/// where the pools are built (<c>AuraCatalog.Bonus</c>, Progression.cs:2045), so an aura scaled by
/// <c>Pools.AuraEffectPct</c> reaches the panel's armour, evasion, shield, life and resistance rows. Both of
/// those read <c>AffectingAuras</c>, which is <c>player.Auras</c>. So this mod puts its auras there — the
/// record with its own stats at the level chosen — and keeps them there: the gateway's reconcile drops an aura
/// whose skill id is not one of the character's gems (OwnAuras.cs:442), so a one-second pass puts this mod's
/// straight back. Nothing else is touched: no reservation is paid, no runtime is started, and the character's
/// own gem auras are left alone.
///
/// The icon is this mod's own, client side as well as server side: the aura's BuffDefinitions row, the action
/// hash of its effect and a pair of AddBuff records (the aura's ground art and its icon) over the world-record
/// channel the game itself uses, removed again with the matching RemoveBuff when the aura goes off.
/// </summary>
public sealed class EssentialAuras
{
    /// <summary>
    /// The aura toggles are off until the effect is fixed. The icon half is now right — the buffs ride the
    /// area's own Buffs component, which shapes the 0x1c1 tail from the row definition (a hand-built record
    /// sent no values for a recovery row's GrantedStats, and the client read past the message and crashed).
    /// What is left is the effect: an aura whose skill id is not one of the character's own gems is dropped by
    /// the gateway's aura reconcile (OwnAuras.cs:442, "!available.TryGetValue(a.SkillId, ...)"), and although
    /// the one-second pass puts it straight back, the character's stats are not rebuilt with it in place, so
    /// no armour, life, resistances or damage show. The next step is the one the Gateway gives a mod that
    /// cannot reach the character's own aura list: write the effect into the stat sum the reconcile itself
    /// reads — the pools are built from <c>AuraCatalog.Bonus</c> over <c>AffectingAuras</c>
    /// (Progression.cs:2045), so either an aura source the character really owns, or the same scaled values
    /// delivered through the documented <c>GameEvents.Stats</c> / <c>PlayerStatSources</c> hooks — and verify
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
    // One running aura: its level and the record the effect rides in.
    sealed record Running(int Level, AuraCatalog.Aura Aura);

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
        if (!Enabled) return;   // off until the effect is fixed (see the class doc)
        string id = _mod.Manifest.Id;
        _mod.Lifetime.Own(GameEvents.Command(id, "aura",
            "/aura <name> [level 1-25] - turn an aura on at a gem level, with no reservation; /aura <name> off; /aura list",
            Run));
        // One pass a second: this mod's auras are put back if the gateway's reconcile took them, and their
        // icons are re-sent when the area changed under them.
        _mod.Lifetime.Own(GameEvents.AreaTick.Add(id, GameEvents.Always(Keep)));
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
        if (!Enabled) return false;   // off until the effect is fixed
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
        var auras = RunningAuras(player).Select(a => new EssentialAuraRun(a.Key, a.Value.Aura.Name, a.Value.Level)).ToList();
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
                ? "Running: " + string.Join(", ", now.Select(a => $"{a.Value.Aura.Name} level {a.Value.Level}")) + "."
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

        RunningAuras(player)[effectId] = new Running(level, AuraRecord(player, effect, effectId, def.Name, level));
        // Straight away, so the effect shows now: the gateway's own aura maths reads this record when the
        // character's stats are next built, and the one-second pass keeps it there after that.
        player.Auras[SkillId(effectId)] = RunningAuras(player)[effectId].Aura;
        Game.RecomputePoolsAndSpeed(player);
        _ = Game.SendCharacterStats(player, PlayerStatChange.Auras);
        string answer = $"{def.Name} runs at level {level} (no reservation), scaled by your increased aura effect ({player.Pools.AuraEffectPct}%).";
        if (!await ShowAsync(player).ConfigureAwait(false)) return $"{def.Name} runs, but its icon could not be sent.";
        return answer;
    }

    async Task<string> HideAsync(Player player, string effectId)
    {
        if (!RunningAuras(player).Remove(effectId)) return $"{EssentialAuraList.Name(effectId)} is not running.";
        player.Auras.Remove(SkillId(effectId));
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

    /// <summary>The aura record the gateway's own aura maths reads: the effect row, the aura's own stats at the
    /// level (the gem's, costs zeroed), and the BuffDefinitions row that draws it. No reservation is paid: the
    /// flat and percent mana and life costs are zero, which is what <c>AuraCatalog.Required</c> divides.</summary>
    AuraCatalog.Aura AuraRecord(Player player, int effect, string effectId, string name, int level)
    {
        var own = new Dictionary<uint, int>();
        foreach (var (key, value) in Game.SkillsFor(player).EffectStats(effect, level)) own[key] = value;
        foreach (uint key in CostKeys) own[key] = 0;

        return new AuraCatalog.Aura(SkillId(effectId), effect, effectId, name, player.NextBuff++,
            AuraCatalog.BuffRow(effectId), 0, 0, Level: level, Quality: 0,
            SkillStats: [.. own.Select(kv => (kv.Key, kv.Value))], SupportEffectPct: 0, AffectsSelf: true);
    }

    /// <summary>One pass a second: this mod's auras are put back where the gateway's aura maths reads them if its
    /// reconcile took them, and their icons are re-sent after a new area. The gateway's own gem auras are never
    /// touched: a skill id this mod owns is only ever written for one of this mod's auras.</summary>
    async Task Keep(Player player, double seconds)
    {
        if (RunningAuras(player) is not { Count: > 0 } running) return;
        if (player.Closed || player.LeavingArea || player.PlayerLife == 0) return;
        if (!_seen.TryGetValue(player, out double last) || seconds - last >= ReassertSeconds)
        {
            _seen[player] = seconds;
            foreach (var (effectId, state) in running)
                if (!player.Auras.ContainsKey(state.Aura.SkillId)) player.Auras[state.Aura.SkillId] = state.Aura;
            await ShowAsync(player).ConfigureAwait(false);
        }
    }

    // ---- the icon: the area's own Buffs component ----

    /// <summary>Puts every running aura''s icon on the screen: the aura''s own BuffDefinitions row, the action
    /// hash of its effect, and the pair the gateway itself sends for an aura of the character''s own — the
    /// source that draws the ground art and the one the client''s buff bar shows.
    ///
    /// The records go through the area''s Buffs component rather than a hand-built one: the component owns the
    /// instance ids and shapes every 0x1c1 tail field to what the row''s reader expects (a recovery row''s
    /// values, the __col44 rows'' u82, the behaviour rows'' list), which a bare record cannot do — a missing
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