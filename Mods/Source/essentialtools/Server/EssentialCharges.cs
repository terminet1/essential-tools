using GameServer.Modding;

namespace LocalExile.Mods.EssentialTools;

/// <summary>
/// The three standard charges — Endurance, Frenzy and Power — granted at will, in the number the player asks
/// for, for as long as the panel's slider says, or for ever (renewed before it can run out).
///
/// What a charge is, as the game models it: a character's own <c>base_minimum_*_charges</c> affix stat
/// ("1 Minimum Endurance Charge", Grand Spectrum's per-jewel one — <c>Charges.LimitsOf</c> reads it) holds that
/// many of a type whatever else happens, the count the client's charge bar shows is <c>current_*_charges</c>, and
/// what each charge does is the character's own per-charge stat × the number held (<c>ChargeEffects.Inherent</c>
/// over <c>ChargeEffects.PerCharge</c>). So the grant is those three things, added through the same two official
/// hooks the shrine half uses:
/// * the icon and its countdown through the area's <c>Buffs</c> component — <c>player.Area.Buffs.Set</c>, with the
///   number of charges as the icon's stack count, which is what the game's own charge buffs carry;
/// * the stats through <c>GameEvents.PlayerStatSources</c>, the documented hook whose changes reach the
///   character's pools, so a Frenzy Charge's attack and cast speed and a Power Charge's critical strike chance
///   actually move.
///
/// The charge's duration is the panel's own, not the game's ten seconds: an endless one is renewed at the
/// longest timer there is before it can run out, every few seconds, so its countdown is always ticking and
/// nothing can take it away (the same rule the shrine half's Unlimited box follows).
/// </summary>
public sealed class EssentialCharges
{
    readonly IModContext _mod;

    // What each player has running: charge type -> (how many, until). Weak on the connection, like the shrines'.
    readonly Dictionary<Player, Dictionary<ChargeType, (int Count, double Until)>> _on = new(ReferenceEqualityComparer.Instance);
    // When each player's endless charges were last renewed, so the renewal runs every few seconds and not every tick.
    readonly Dictionary<Player, double> _renewed = new(ReferenceEqualityComparer.Instance);
    readonly EssentialToolsBridge _bridge;

    // The BuffDefinitions row that draws each charge (endurance_charge, frenzy_charge, power_charge: the rows
    // Charges.cs names for their CancelOnDeath). Resolved once, from the client's own table.
    readonly Dictionary<ChargeType, ushort> _rows = [];

    // How often an endless charge is renewed. Its timer is put back to the longest one there is, well before it
    // can reach zero.
    const double RenewSeconds = 5;

    public EssentialCharges(IModContext mod, EssentialToolsBridge bridge)
    {
        _mod = mod;
        _bridge = bridge;
    }

    /// <summary>The panel asks for the state when it opens; a new connection is answered too.</summary>
    void Welcome(Player player) => _ = SendStateAsync(player);

    public void Load()
    {
        string id = _mod.Manifest.Id;
        foreach (ChargeType type in Charges.Types)
            if (BuffRows.Find($"{Charges.Name(type)}_charge") is ushort row && row > 0) _rows[type] = row;
        if (_rows.Count == 0)
        {
            _mod.Log("Essential Tools: the charge buff rows are not in this client's data, so no charge can be drawn.");
            return;
        }

        _mod.Lifetime.Own(GameEvents.Command(id, "charge",
            "/charge <endurance|frenzy|power> <count> [seconds|forever] - hold that many charges; /charge <type> off; /charge list",
            Run));
        // The stats every running charge adds to the character's own sources: the hook whose changes reach the pools.
        _mod.Lifetime.Own(GameEvents.PlayerStatSources.Add(id, AddStats));
        // One area tick: what ran out ends and its buff goes with it, and an endless one is renewed.
        _mod.Lifetime.Own(GameEvents.AreaTick.Add(id, GameEvents.Always(Expire)));
        _mod.Lifetime.Own(GameEvents.PlayerLeaving.Add(id, (player, _) =>
        {
            _on.Remove(player);
            _renewed.Remove(player);
            return Task.CompletedTask;
        }));
        _mod.Lifetime.Own(GameEvents.PlayerEntered.Add(id, player => { Welcome(player); return Task.CompletedTask; }));
        _mod.Log($"Essential Tools: {_rows.Count} charge type(s) available with /charge and the panel: " +
            string.Join(", ", _rows.Keys.Select(t => Charges.Name(t))) + ".");
    }

    public void Release()
    {
        _on.Clear();
        _renewed.Clear();
    }

    // ---- the chat command, the same state the panel drives ----

    async Task Run(Player player, string[] args)
    {
        if (args.Length == 0)
        {
            await Reply(player, "Usage: /charge <endurance|frenzy|power> <count> [seconds|forever]; /charge <type> off; /charge list.");
            return;
        }
        if (args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            await Reply(player, _rows.Count == 0 ? "No charge type is available." :
                "Charge types: " + string.Join(", ", _rows.Keys.Select(t => Charges.Name(t))) +
                $"; from 1 to {EssentialChargeProtocol.MaxCharges} charges.");
            return;
        }
        if (Charges.Parse(args[0]) is not { } type)
        {
            await Reply(player, $"\"{args[0]}\" is not a charge type: endurance, frenzy or power.");
            return;
        }
        if (!_rows.ContainsKey(type))
        {
            await Reply(player, $"The {Charges.Name(type)} charge cannot be drawn in this client's data.");
            return;
        }
        if (args.Length > 1 && args[1].Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            await Reply(player, Drop(player, type));
            return;
        }
        if (args.Length < 2 || !int.TryParse(args[1], out int count))
        {
            await Reply(player, "How many charges? A number from 1 to " + EssentialChargeProtocol.MaxCharges + ".");
            return;
        }
        bool forever = args.Length > 2 && args[2].Equals("forever", StringComparison.OrdinalIgnoreCase);
        int seconds = Charges.BaseDurationMs / 1000;
        if (!forever && args.Length > 2 && !int.TryParse(args[2], out seconds))
        {
            await Reply(player, $"The seconds must be a number from 1 to {EssentialChargeProtocol.MaxSeconds}, or \"forever\".");
            return;
        }
        await Reply(player, Grant(player, type, count, seconds, forever));
    }

    // ---- the grant ----

    /// <summary>Holds <paramref name="count"/> charges of a type for this many seconds, or without an end when
    /// <paramref name="unlimited"/>. Charges already held of the type are replaced, which is what a second grant
    /// of the same type does.</summary>
    public string Grant(Player player, ChargeType type, int count, int seconds, bool unlimited = false)
    {
        if (player.Closed || player.LeavingArea) return "You cannot take charges on now.";
        if (!_rows.TryGetValue(type, out ushort row)) return $"The {Charges.Name(type)} charge cannot be drawn.";
        if (count <= 0) return Drop(player, type);
        count = Math.Clamp(count, 1, EssentialChargeProtocol.MaxCharges);
        if (!unlimited) seconds = Math.Clamp(seconds, 1, EssentialChargeProtocol.MaxSeconds);

        if (!_on.TryGetValue(player, out var running)) _on[player] = running = [];
        running[type] = (count, unlimited ? double.PositiveInfinity : AreaTime(player) + seconds);
        if (unlimited) _renewed[player] = AreaTime(player);

        // The icon and its countdown, through the area's own Buffs component: the charge's row, the number of
        // charges as its stack count, and the longest timer when it is endless (the tick renews it).
        player.Area.Buffs.Set(player.Id, new Buff(row, player.Id, Stacks: (ushort)count,
            U68: unlimited ? Buff.Seconds(EssentialChargeProtocol.MaxSeconds) : Buff.Seconds(seconds)));
        Invalidated(player);
        _mod.Log($"{player.Connection.Remote} {count} {Charges.Name(type)} charge(s) for {(unlimited ? "ever" : seconds + "s")}");
        return unlimited ? $"{count} {Charges.Name(type)} charge(s), until you turn them off."
                         : $"{count} {Charges.Name(type)} charge(s) for {seconds} seconds.";
    }

    /// <summary>Takes a type's charges away, icon and stats together.</summary>
    public string Drop(Player player, ChargeType type)
    {
        bool had = _on.TryGetValue(player, out var running) && running.Remove(type);
        if (_rows.TryGetValue(type, out ushort row))
            player.Area.Buffs.Clear(player.Id, row, player.Id);
        if (had)
        {
            if (running!.Count == 0) _on.Remove(player);
            Invalidated(player);
            _mod.Log($"{player.Connection.Remote} {Charges.Name(type)} charges off");
        }
        return had ? $"{Charges.Name(type)} charges off." : $"No {Charges.Name(type)} charges are held.";
    }

    // ---- the effect ----

    /// <summary>What each of the character's own per-charge stats becomes, × the charges held: the row that
    /// carries the per-charge stat and the stat it adds to, exactly as <c>ChargeEffects.PerCharge</c> maps them
    /// (<c>ChargeEffects.Inherent</c> is where the per-charge value comes from). The one inherent per-charge stat
    /// with no plain stat to become — "more damage per Frenzy Charge" — is left out, as the game's own expansion
    /// leaves it out of the sources.</summary>
    static IReadOnlyList<(uint Stat, ChargeType Type, int Per, uint Target)> Effects() =>
    [
        .. ChargeEffects.Inherent.SelectMany(own => ChargeEffects.PerCharge
            .Where(rule => rule.Stat == own.Stat && !rule.Special && !rule.PerMaximum)
            .SelectMany(rule => rule.Targets.Select(target => (own.Stat, Type: rule.Type!.Value, own.Value, Target: target))))];

    static readonly IReadOnlyList<(uint Stat, ChargeType Type, int Per, uint Target)> PerCharge = Effects();

    /// <summary>The count each type's granted charges add to the character's own sources: the count the client's
    /// charge bar reads, the minimum the character's own affix stat holds, and what each charge does.</summary>
    Dictionary<uint, int> AddStats(Player player, Dictionary<uint, int> sources)
    {
        if (!_on.TryGetValue(player, out var running) || running.Count == 0 || _rows.Count == 0) return sources;
        foreach (var (type, (count, _)) in running)
        {
            if (count <= 0) continue;
            string name = Charges.Name(type);
            // The count the client's charge bar shows.
            uint current = Stat.Of($"current_{name}_charges");
            sources[current] = sources.GetValueOrDefault(current) + count;
            // The minimum the character holds whatever else happens: the "N Minimum X Charges" affix stat, which
            // is what a granted charge is in the game's own model (Grand Spectrum's version is the same stat).
            uint minimum = Stat.Of($"base_minimum_{name}_charges");
            sources[minimum] = sources.GetValueOrDefault(minimum) + count;
            // What each charge does, per the character's own per-charge stats.
            foreach (var (_, kind, per, target) in PerCharge)
                if (kind == type)
                    sources[target] = sources.GetValueOrDefault(target) + per * count;
        }
        return sources;
    }

    /// <summary>One tick: charges whose seconds are up go, with their buff, and the endless ones are renewed
    /// before their timer can run out.</summary>
    async Task Expire(Player player, double _)
    {
        if (!_on.TryGetValue(player, out var running) || running.Count == 0) return;
        double now = AreaTime(player);
        foreach (var type in running.Where(k => now >= k.Value.Until).Select(k => k.Key).ToList())
        {
            if (!running.Remove(type, out var ended)) continue;
            if (_rows.TryGetValue(type, out ushort row)) player.Area.Buffs.Clear(player.Id, row, player.Id);
        }

        // The endless ones: their buff is put back to the longest timer there is every few seconds, so the
        // countdown never reaches zero and the grant cannot be taken away by a reconcile.
        bool endless = false;
        foreach (var (type, (count, until)) in running)
        {
            if (!double.IsPositiveInfinity(until)) continue;
            endless = true;
            double last = _renewed.TryGetValue(player, out var at) ? at : 0;
            if (now - last < RenewSeconds) continue;
            _renewed[player] = now;
            if (_rows.TryGetValue(type, out ushort row))
                player.Area.Buffs.Set(player.Id, new Buff(row, player.Id, Stacks: (ushort)count,
                    U68: Buff.Seconds(EssentialChargeProtocol.MaxSeconds)));
        }
        if (endless) _renewed.TryAdd(player, now);

        if (running.Count == 0) _on.Remove(player);
        if (player.Closed || player.LeavingArea) return;
        await Task.CompletedTask.ConfigureAwait(false);
    }

    static void Invalidated(Player player)
    {
        // The buff's stats are in the character's sum now, so the pools and the panel have to follow.
        RecomputePoolsAndSpeed(player);
        _ = SendCharacterStats(player, PlayerStatChange.Panel);
    }

    static Task Reply(Player player, string message) => player.Commands?.Reply(message) ?? Task.CompletedTask;

    // ---- the bridge: the panel's boxes ----

    /// <summary>One bridge message from the panel. What may be run and what is running always go back, so the
    /// panel draws the server's own answer.</summary>
    public async Task<bool> OnBridgeMessage(Player player, string type, string json)
    {
        if (type != EssentialChargeProtocol.ReqType) return false;
        if (EssentialChargeWire.Read(json) is not { } req) return false;

        switch (req.Action)
        {
            case EssentialChargeProtocol.On:
                if (Charges.Parse(req.Kind) is { } on && _rows.ContainsKey(on))
                    Grant(player, on, req.Count is > 0 ? req.Count : 1,
                        req.Seconds is > 0 ? req.Seconds : Charges.BaseDurationMs / 1000, req.Unlimited);
                break;
            case EssentialChargeProtocol.Off:
                if (Charges.Parse(req.Kind) is { } off) Drop(player, off);
                break;
        }
        await SendStateAsync(player).ConfigureAwait(false);
        return true;
    }

    /// <summary>What may be run, and what is running now.</summary>
    public async Task SendStateAsync(Player player)
    {
        var available = new List<EssentialChargeInfo>();
        foreach (var (type, _) in _rows)
            available.Add(new EssentialChargeInfo(Charges.Name(type), ChargeLabel(type), Charges.BaseDurationMs / 1000));
        var running = new List<EssentialChargeRun>();
        if (_on.TryGetValue(player, out var on))
        {
            double now = AreaTime(player);
            running.AddRange(on.Select(k => new EssentialChargeRun(Charges.Name(k.Key), ChargeLabel(k.Key),
                k.Value.Count, double.IsPositiveInfinity(k.Value.Until) ? 0 : (long)((k.Value.Until - now) * 1000))));
        }
        await _bridge.SendAsync(player, EssentialChargeProtocol.StateType,
            w => w.WriteRawValue(EssentialChargeWire.Json(new EssentialChargeState(available, running))),
            "0x02c9 essentialtools charges").ConfigureAwait(false);
    }

    /// <summary>The name the panel shows for a charge type: the type's own word, capitalised.</summary>
    static string ChargeLabel(ChargeType type) => Charges.Name(type) switch
    {
        "endurance" => "Endurance Charges",
        "frenzy" => "Frenzy Charges",
        _ => "Power Charges",
    };
}