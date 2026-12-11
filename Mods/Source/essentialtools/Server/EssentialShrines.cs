using GameServer.Modding;

namespace LocalExile.Mods.EssentialTools;

/// <summary>
/// The shrine effects: every shrine the game's own data carries, runnable at will from the panel.
///
/// What a shrine is, taken from the game's own catalogue (<c>ShrineCatalog</c>): each Shrines row's player buff
/// is a BuffTemplates row, whose BuffDefinitions row is the icon the client shows and whose <c>GrantedStats</c>
/// are the stats the player gets while it runs. The Catalo's doc names the references for "an item grants a
/// shrine effect": **The Gull** creates a lesser shrine, and **Blunderbore** and **Screams of the Desiccated**
/// (a unique belt) carry shrine effects of their own — so this is the same thing those items do, without
/// needing the item.
///
/// The grant is the game's own grant path, in two halves:
/// * the icon and its countdown through the area's <c>Buffs</c> component — <c>player.Area.Buffs.Set</c>, which
///   shapes the 0x1c1 record from the row definition (a hand-built record crashed the client);
/// * the stats through <c>GameEvents.PlayerStatSources</c>, the documented hook whose changes reach the
///   character's pools, which is the part the previous aura attempt got wrong: it added raw stats to the map,
///   where <c>ClassAttributes</c> replaces the pool-shaped ones with the pools' own values.
///
/// An effect ends when its seconds are up (or the player leaves the area), and the buff is removed with the
/// matching <c>Buffs.Clear</c>. An endless effect (the panel's Unlimited box) is not a buff without a timer:
/// its icon carries the longest timer there is and is renewed before that timer can run out, every few
/// seconds, so its countdown is always ticking and the effect is permanent in practice — and if the
/// gateway's own reconcile ever takes the icon, the next renewal puts it straight back.
/// </summary>
public sealed class EssentialShrines
{
    readonly IModContext _mod;

    // What each player has running: shrine id -> (definition, ends at). Clearing is per-player state, so it is
    // weak-keyed on the connection and dropped with it.
    readonly Dictionary<Player, Dictionary<string, (ShrineCatalog.ShrineDefinition Definition, double Until)>> _on = new(ReferenceEqualityComparer.Instance);
    // When each player's endless effects were last renewed, so the renewal runs every few seconds and not
    // every tick. Weak on the connection, like the running state above.
    readonly Dictionary<Player, double> _renewed = new(ReferenceEqualityComparer.Instance);
    readonly EssentialToolsBridge _bridge;

    // How often an endless effect's buff is renewed. Its timer is put back to the longest one there is, well
    // before it can reach zero.
    const double RenewSeconds = 5;

    public EssentialShrines(IModContext mod, EssentialToolsBridge bridge)
    {
        _mod = mod;
        _bridge = bridge;
    }

    /// <summary>The panel asks for the state when it opens; a new connection is answered too.</summary>
    void Welcome(Player player) => _ = SendStateAsync(player);

    public void Load()
    {
        string id = _mod.Manifest.Id;
        _mod.Lifetime.Own(GameEvents.Command(id, "shrine",
            "/shrine <id> [seconds] - run a shrine effect on yourself; /shrine list; /shrine off <id>; /shrine off all",
            Run));
        // The stats every running shrine effect puts into the character's sum: the hook whose changes reach
        // the pools, so life, defences and resistances actually move.
        _mod.Lifetime.Own(GameEvents.PlayerStatSources.Add(id, AddStats));
        // One area tick: what ran out ends, and its buff goes with it.
        _mod.Lifetime.Own(GameEvents.AreaTick.Add(id, GameEvents.Always(Expire)));
        _mod.Lifetime.Own(GameEvents.PlayerLeaving.Add(id, (player, _) =>
        {
            _on.Remove(player);
            _renewed.Remove(player);
            return Task.CompletedTask;
        }));
        _mod.Lifetime.Own(GameEvents.PlayerEntered.Add(id, player => { Welcome(player); return Task.CompletedTask; }));
        _mod.Log($"Essential Tools: {ShrineCatalog.All.Count} shrine effects available with /shrine and the Shrines panel.");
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
            await Reply(player, "Usage: /shrine <id> [seconds]; /shrine list; /shrine off <id>; /shrine off all.");
            return;
        }
        string what = string.Join(' ', args).Trim();
        if (what.Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            await Reply(player, Available());
            return;
        }
        if (what.Equals("off all", StringComparison.OrdinalIgnoreCase))
        {
            _on.Remove(player);
            Invalidated(player);
            await Reply(player, "Every shrine effect is off.");
            return;
        }
        if (what.StartsWith("off ", StringComparison.OrdinalIgnoreCase))
        {
            string id = what[4..].Trim();
            await Reply(player, _on.TryGetValue(player, out var running) && running.Remove(id)
                ? $"{ShrineCatalog.Find(id)?.Name ?? id} is off."
                : $"No shrine effect named \"{id}\" is running.");
            Invalidated(player);
            return;
        }

        string[] parts = what.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string shrineId = parts[0];
        int seconds = ShrineCatalog.Find(shrineId)?.Duration ?? 60;
        if (parts.Length > 1)
        {
            if (!int.TryParse(parts[1], out seconds))
            {
                await Reply(player, $"The seconds must be a number from 1 to {EssentialShrineProtocol.MaxSeconds}.");
                return;
            }
        }
        await Reply(player, Grant(player, shrineId, seconds));
        Invalidated(player);
    }

    static string Available()
    {
        if (ShrineCatalog.All.Count == 0) return "This server's shrine data is empty, so no shrine effect can be run.";
        return "Shrine effects: " + string.Join(", ", ShrineCatalog.All.Select(s => $"{s.Id} ({s.Duration}s)")) + ".";
    }

    // ---- the grant ----

    /// <summary>Runs the shrine effect for this many seconds, or without an end when <paramref name="unlimited"/>.
    /// An effect that is already running is restarted, which is what a second shrine of the same row does in a map.</summary>
    public string Grant(Player player, string shrineId, int seconds, bool unlimited = false)
    {
        if (player.Closed || player.LeavingArea) return "You cannot take a shrine effect on now.";
        if (ShrineCatalog.Find(shrineId) is not { } shrine) return $"No shrine effect named \"{shrineId}\"; /shrine list names them.";
        if (!unlimited) seconds = Math.Clamp(seconds, 1, EssentialShrineProtocol.MaxSeconds);

        if (!_on.TryGetValue(player, out var running)) _on[player] = running = new(StringComparer.Ordinal);
        // An endless effect has no end time, so the tick never expires it.
        running[shrine.Id] = (shrine, unlimited ? double.PositiveInfinity : AreaTime(player) + seconds);
        if (unlimited) _renewed[player] = AreaTime(player);

        // The icon and its countdown, through the area's own Buffs component. An endless one carries the
        // longest timer there is, and the tick renews it before that timer can run out.
        player.Area.Buffs.Set(player.Id, new Buff(shrine.BuffRow, player.Id,
            U68: unlimited ? Buff.Seconds(EssentialShrineProtocol.MaxSeconds) : Buff.Seconds(seconds)));
        Invalidated(player);

        string stats = shrine.Stats.Count == 0 ? "no stats" : string.Join(", ", shrine.Stats.Select(s => $"0x{s.Key:x}={s.Value}"));
        _mod.Log($"{player.Connection.Remote} shrine {shrine.Id} for {(unlimited ? "ever" : seconds + "s")} ({stats})");
        return unlimited ? $"{shrine.Name} runs until you turn it off." : $"{shrine.Name} runs for {seconds} seconds.";
    }

    // ---- what is running ----

    /// <summary>The stats of every running shrine effect, added to the character's own sources: this is the hook
    /// the character's pools are built from, so a shrine's life, defences and resistances reach the character.</summary>
    Dictionary<uint, int> AddStats(Player player, Dictionary<uint, int> sources)
    {
        if (!_on.TryGetValue(player, out var running) || running.Count == 0) return sources;
        sources[Stat.HasShrineEffect] = 1;
        foreach (var (key, value) in running.Values.SelectMany(v => v.Definition.Stats))
            sources[key] = sources.GetValueOrDefault(key) + value;
        return sources;
    }

    /// <summary>One tick: an effect whose seconds are up ends and its buff goes with it, and an endless effect's
    /// buff is renewed before its timer can run out.</summary>
    async Task Expire(Player player, double _)
    {
        if (!_on.TryGetValue(player, out var running) || running.Count == 0) return;
        double now = AreaTime(player);
        foreach (var id in running.Where(k => now >= k.Value.Until).Select(k => k.Key).ToList())
        {
            if (!running.Remove(id, out var ended)) continue;
            player.Area.Buffs.Clear(player.Id, ended.Definition.BuffRow, player.Id);
        }

        // The endless ones: their buff is put back to the longest timer there is every few seconds, so the
        // countdown on the buff bar never reaches zero and the effect cannot be taken away by a reconcile.
        bool endless = false;
        foreach (var (_, (def, until)) in running)
        {
            if (!double.IsPositiveInfinity(until)) continue;
            endless = true;
            double last = _renewed.TryGetValue(player, out var at) ? at : 0;
            if (now - last < RenewSeconds) continue;
            _renewed[player] = now;
            player.Area.Buffs.Set(player.Id, new Buff(def.BuffRow, player.Id,
                U68: Buff.Seconds(EssentialShrineProtocol.MaxSeconds)));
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

    /// <summary>One bridge message from the Shrines panel. The catalogue and what is running always go back, so
    /// the panel draws the server's own answer.</summary>
    public async Task<bool> OnBridgeMessage(Player player, string type, string json)
    {
        if (type != EssentialShrineProtocol.ReqType) return false;
        if (EssentialShrineWire.Read(json) is not { } req) return false;

        switch (req.Action)
        {
            case EssentialShrineProtocol.On:
                if (ShrineCatalog.Find(req.Id) is { } shrine)
                    Grant(player, shrine.Id, req.Seconds is > 0 ? req.Seconds : shrine.Duration, req.Unlimited);
                break;
            case EssentialShrineProtocol.Off:
                if (_on.TryGetValue(player, out var running) && running.Remove(req.Id))
                    Invalidated(player);
                break;
        }
        await SendStateAsync(player).ConfigureAwait(false);
        return true;
    }

    /// <summary>What may be run, and what is running now.</summary>
    public async Task SendStateAsync(Player player)
    {
        var available = ShrineCatalog.All.Select(s => new EssentialShrineInfo(s.Id, s.Name, s.Duration)).ToList();
        var running = new List<EssentialShrineRun>();
        if (_on.TryGetValue(player, out var on))
        {
            double now = AreaTime(player);
            running.AddRange(on.Select(k => new EssentialShrineRun(k.Key, k.Value.Definition.Name,
                double.IsPositiveInfinity(k.Value.Until) ? 0 : (long)((k.Value.Until - now) * 1000))));
        }
        await _bridge.SendAsync(player, EssentialShrineProtocol.StateType,
            w => w.WriteRawValue(EssentialShrineWire.Json(new EssentialShrineState(available, running))),
            "0x02c9 essentialtools shrines").ConfigureAwait(false);
    }
}