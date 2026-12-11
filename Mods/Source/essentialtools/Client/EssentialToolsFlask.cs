using System.Diagnostics;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Mods.EssentialTools.Client;

/// <summary>
/// The Flask Master half of <c>Essential Tools</c>: an FPS/CPU readout and automatic flask use.
///
/// The flasks are driven from the player's own state, read through the SDK's own services — the life and
/// mana pools from <c>IWorldService.GetEntityLifePools</c>, the active buffs from
/// <c>IBuffsService.GetBuffs</c> — and the keys go out through the overlay's own synthetic input, so nothing
/// here injects, hooks or patches anything. Everything is configured from an ImGui panel drawn by LECE on the
/// game's own canvas.
///
/// Life flasks are used when life drops below a percentage, mana flasks when mana does, and utility flasks
/// when their effect runs out (a buff going away), with a minimum interval between presses so a held key can
/// never machine-gun a flask. The sort half's panel opens this one with its Flask Master button.
/// </summary>
public sealed partial class EssentialToolsClientMod
{
    // Virtual-key codes for the five flask slots.
    static readonly uint[] FlaskKeys = [0x31, 0x32, 0x33, 0x34, 0x35];   // '1'..'5'

    // 0 = unused, 1 = life, 2 = mana, 3 = utility.
    static readonly string[] KindNames = ["Unused", "Life", "Mana", "Utility"];

    bool _flaskOpen;              // hidden to begin with: the keys strip and the panel's button open it
    bool _flaskPinned;

    // The flasks.
    bool _autoFlask;
    readonly int[] _kind = new int[5];            // 0/1/2/3
    readonly int[] _lifePct = new int[5];         // life flasks: press below this
    readonly int[] _manaPct = new int[5];         // mana flasks: press below this
    readonly int[] _utilityMs = new int[5];       // utility flasks: the effect's length in ms
    readonly long[] _lastPress = new long[5];     // when each was last pressed
    readonly bool[] _effectSeen = new bool[5];    // the last tick each utility effect was up
    readonly bool[] _slotOn = new bool[5];        // this slot's flask is armed
    readonly string[] _name = new string[5];      // the name typed for this slot, used when nothing is equipped
    readonly string[] _live = new string[5];      // what the inventory says is in this slot right now
    readonly string[] _meta = new string[5];      // that item's metadata path, which is how it is identified
    long _scanAt;                                 // last inventory scan
    uint _flaskInvId;                             // the flask belt's inventory, found once and remembered
    int _minGapMs = 800;                          // never press the same flask more often than this
    bool _onlyInCombat;                           // when on, nothing is pressed while the character is dead

    // The FPS/CPU readout.
    int _fps;
    int _frameMs;
    int _frames;
    long _fpsWindowStart;
    double _cpuPct;
    long _cpuWindowStart;
    TimeSpan _cpuLast;

    string? _flaskFile;

    // The toggle key: the panel shows it, and Rebind changes it while the game runs. '.' by standard, because
    // the number keys and F1..F12 belong to the flasks and the game's own menus.
    int _keyVk = 0xBE;             // VK_OEM_PERIOD
    string _keyText = ".";

    /// <summary>The flask half's own state: its defaults, its file, and the key a previous session chose.
    /// The keybind itself is registered by the mod's Load, with the default; a remembered rebind is applied
    /// here so it survives without a second registration.</summary>
    void LoadFlask()
    {
        if (_context is not { } context) return;
        IGameServices game = context.Game;
        _flaskFile = Path.Combine(context.ModDataDirectory, "flasks.json");

        // Sensible defaults for the five slots, so the panel is useful before anything is configured.
        _kind[0] = 1; _lifePct[0] = 60;      // slot 1: life flask
        _kind[1] = 2; _manaPct[1] = 40;      // slot 2: mana flask
        _kind[2] = 3; _utilityMs[2] = 4000;  // slot 3: a utility flask
        _kind[3] = 3; _utilityMs[3] = 4000;  // slot 4: a utility flask
        for (int i = 0; i < 5; i++) { _name[i] = $"Flask {i + 1}"; _slotOn[i] = _kind[i] != 0; }
        LoadFlaskState();

        // A key chosen in an earlier session, applied to the binding this mod's Load registered.
        if (_keyVk != FlaskKey)
            game.Input.Keybinds.Rebind(FlaskKeybindId, KeyChord.FromKey(_keyVk), out var _);

        context.Logger.Info("Flask Master loaded (. opens the panel, or the sort panel's Flask Master button).");
    }




    // ---- the per-frame work ---------------------------------------------------------------------------

    void OnFrame(float _)
    {
        var ctx = _context;
        if (ctx is null) return;

        // FPS, over a one-second window.
        _frames++;
        long now = Environment.TickCount64;
        if (_fpsWindowStart == 0) { _fpsWindowStart = now; _cpuWindowStart = now; _cpuLast = Process.GetCurrentProcess().TotalProcessorTime; }
        if (now - _fpsWindowStart >= 1000)
        {
            _fps = _frames;
            _frameMs = _frames > 0 ? 1000 / Math.Max(1, _frames) : 0;
            _frames = 0;
            _fpsWindowStart = now;
        }

        // CPU, as this process's share of the machine over the same window.
        if (now - _cpuWindowStart >= 1000)
        {
            var cpu = Process.GetCurrentProcess().TotalProcessorTime;
            _cpuPct = Math.Min((cpu - _cpuLast).TotalMilliseconds / (now - _cpuWindowStart), Environment.ProcessorCount) * 100.0;
            _cpuLast = cpu;
            _cpuWindowStart = now;
        }

        // The flasks in the belt are identified whether or not auto use is on, so the panel always names them.
        ScanFlasks();
        if (!_autoFlask) return;
        var pools = ctx.Game.World.GetEntityLifePools(0);
        if (pools is null) return;

        // The "Only alive" guard: a corpse has no use for flasks.
        bool alive = pools.Life.Current > 0;
        if (_onlyInCombat && !alive) return;

        // The buffs, for the utility flasks: every active flask effect names its own slot, so "the effect ran
        // out" is exactly "this slot had a flask buff and now has none".
        var buffs = ctx.Game.Buffs.GetBuffs(pools.EntityId);
        bool[] effectOn = new bool[5];
        if (buffs is not null)
            foreach (var b in buffs)
                if (b.IsFlask && b.FlaskSlot is >= 0 and <= 4) effectOn[b.FlaskSlot] = true;

        for (int slot = 0; slot < 5; slot++)
        {
            int kind = _kind[slot];
            if (kind == 0 || !_slotOn[slot]) continue;
            if (now - _lastPress[slot] < _minGapMs) continue;

            // The effect's own history: having seen it on and now off is the "ran out" signal.
            bool expired = _effectSeen[slot] && !effectOn[slot];
            _effectSeen[slot] = effectOn[slot];

            bool press = kind switch
            {
                1 => Below(pools.Life, _lifePct[slot]),          // life flask
                2 => Below(pools.Mana, _manaPct[slot]),          // mana flask
                // Utility: used again the moment its effect is gone, and never faster than its own interval.
                3 => expired || (!effectOn[slot] && now - _lastPress[slot] >= _utilityMs[slot]),
                _ => false,
            };
            if (!press) continue;

            ctx.Game.Overlay.SendSyntheticInput(OverlaySyntheticInputKind.KeyPress, FlaskKeys[slot], 0, 0, 0);
            _lastPress[slot] = now;
        }
    }

    // ---- the flasks, read from the inventory -----------------------------------------------------------------

    /// <summary>Looks at the flask belt and records what is actually in each slot, by name and by metadata
    /// path. The metadata path is what identifies a flask — <c>.../Flasks/...Life...</c> is a life flask,
    /// <c>Mana</c> a mana flask, everything else utility — so a flask the player swaps in is picked up
    /// automatically. Runs at most twice a second, and the belt's inventory id is remembered after the first
    /// find so later scans are one read.</summary>
    void ScanFlasks()
    {
        if (_context is not { } ctx) return;
        long now = Environment.TickCount64;
        if (now - _scanAt < 500) return;
        _scanAt = now;
        try
        {
            if (_flaskInvId == 0)
            {
                for (uint id = 1; id <= 24; id++)
                {
                    var probe = ctx.Game.Inventory.GetInventory(id);
                    if (probe is null) continue;
                    foreach (var item in probe.Items)
                        if (IsFlask(item)) { _flaskInvId = probe.InventoryId; break; }
                    if (_flaskInvId != 0) break;
                }
            }

            var slots = new string[5];
            var metas = new string[5];
            if (_flaskInvId != 0 && ctx.Game.Inventory.GetInventory(_flaskInvId) is { } inv)
            {
                foreach (var item in inv.Items)
                    if (IsFlask(item) && item.GridX is >= 0 and <= 4)
                        { slots[item.GridX] = item.BaseName ?? ""; metas[item.GridX] = item.MetadataPath ?? ""; }
            }

            for (int i = 0; i < 5; i++)
            {
                if (string.IsNullOrEmpty(slots[i]))
                {
                    _live[i] = "";
                    _meta[i] = "";
                    continue;
                }
                if (_live[i] == slots[i]) continue;
                // A different flask in this slot: take its identity and its kind from the metadata.
                _live[i] = slots[i];
                _meta[i] = metas[i];
                _kind[i] = KindFromMeta(metas[i]);
                _slotOn[i] = _kind[i] != 0;
            }
        }
        catch (Exception e) { Crash("flask scan", e); }
    }

    static bool IsFlask(HoveredItemInfo item) =>
        (item.MetadataPath ?? "").Contains("Flask", StringComparison.OrdinalIgnoreCase);

    /// <summary>Life, mana, or utility, from the item's own metadata path.</summary>
    static int KindFromMeta(string meta) =>
        meta.Contains("Life", StringComparison.OrdinalIgnoreCase) ? 1
        : meta.Contains("Mana", StringComparison.OrdinalIgnoreCase) ? 2
        : 3;

    /// <summary>The title of a slot: the flask the inventory says is there, or the name typed for it when the
    /// slot is empty.</summary>
    string FlaskTitle(int slot) =>
        !string.IsNullOrEmpty(_live[slot]) ? _live[slot] : $"{(string.IsNullOrEmpty(_name[slot]) ? $"Flask {slot + 1}" : _name[slot])} (empty)";

    static bool Below(LifePoolSnapshot pool, int pct) =>
        pool.Maximum > 0 && (double)pool.Current / pool.Maximum * 100 < pct;

    // ---- the panel ------------------------------------------------------------------------------------

    void DrawFlask(IOverlayDraw ui)
    {
        try
        {
            // Hidden emits nothing: LECE writes the window command whatever the open flag says, so asking for a
            // window while hidden leaves an empty shell — the window you thought you closed.
            if (!_flaskOpen) return;
            bool open = true;
            var flags = OverlayWindowFlags.NoCollapse
                | (_flaskPinned ? OverlayWindowFlags.NoMove : OverlayWindowFlags.None);
            if (!ui.BeginWindow("Flask Master###lece_autoflask", ref open, flags))
            {
                // The title bar's X: remembered here, so the next frame emits nothing at all.
                _flaskOpen = false;
                ui.EndWindow();
                SaveFlask();
                return;
            }

            // ---- the readout ----
            ui.TextColored(0xFF40FF40u, $"{_fps} FPS");
            ui.SameLine();
            ui.TextDisabled($"({_frameMs} ms)");
            ui.SameLine();
            ui.TextColored(0xFF40C0FFu, $"CPU {_cpuPct:0}%");
            ui.SameLine();
            ui.TextDisabled("(this process)");
            ui.Separator();

            // ---- the flasks ----
            { bool was = _autoFlask; ui.Checkbox("Auto flask", ref _autoFlask); if (_autoFlask != was) SaveFlask(); }
            ui.SameLine();
            ui.SetNextItemWidth(160f * ui.Scale);
            ui.SliderInt("Press every", ref _minGapMs, 1, 5000, "%d ms");
            ui.SameLine();
            ui.TextDisabled($"({1000.0 / _minGapMs:0.0} keys/s)");
            ui.SameLine();
            { bool was = _onlyInCombat; ui.Checkbox("Only alive", ref _onlyInCombat); if (_onlyInCombat != was) SaveFlask(); }

            ui.BeginDisabled(!_autoFlask);
            // One block per flask, in belt order. Each block is titled with the flask the inventory says is
            // in that slot -- the name comes from what is equipped, so a swapped flask renames itself -- and
            // the block's checkbox is that flask's on/off.
            for (int slot = 0; slot < 5; slot++)
            {
                string title = FlaskTitle(slot);
                bool detected = !string.IsNullOrEmpty(_live[slot]);
                ui.TextColored(detected ? 0xFFFFD24Au : 0xFF808080u, $"{title}");
                ui.SameLine();
                ui.TextDisabled($"key {(char)('1' + slot)}");

                // The flask's own on/off: checked = on, unchecked = off.
                { bool was = _slotOn[slot]; ui.Checkbox($"Auto##on{slot}", ref _slotOn[slot]); if (_slotOn[slot] != was) SaveFlask(); }
                ui.SameLine();

                // What it is used for.
                for (int k = 0; k < 4; k++)
                {
                    if (k > 0) ui.SameLine();
                    ui.RadioButton($"{KindNames[k]}##k{slot}_{k}", ref _kind[slot], k);
                }

                // The threshold or the duration that kind needs, and when it last fired.
                ui.SetNextItemWidth(150f * ui.Scale);
                if (_kind[slot] == 1) ui.SliderInt($"Life %##l{slot}", ref _lifePct[slot], 1, 99, "%d%%");
                else if (_kind[slot] == 2) ui.SliderInt($"Mana %##m{slot}", ref _manaPct[slot], 1, 99, "%d%%");
                else if (_kind[slot] == 3) ui.SliderInt($"Effect ms##u{slot}", ref _utilityMs[slot], 500, 30000, "%d ms");
                else ui.TextDisabled("-");
                ui.SameLine();
                long age = Environment.TickCount64 - _lastPress[slot];
                ui.TextDisabled(age > 999999 ? "not yet" : $"last {age / 1000.0:0.0}s ago");

                ui.Separator();
            }
            ui.EndDisabled();

            ui.Separator();
            { bool was = _flaskPinned; ui.Checkbox("Pin", ref _flaskPinned); if (_flaskPinned != was) SaveFlask(); }
            ui.SameLine();
            if (ui.Button("Save", 80, 0)) SaveFlask();

            // The toggle key: type one and press Rebind; it takes effect without a restart or a reload.
            ui.TextDisabled("Toggle key");
            ui.SameLine();
            ui.BadgeChip(KeyName(_keyVk), 0x60405030u, 0xFFFFFFFFu);
            ui.SameLine();
            ui.SetNextItemWidth(90f * ui.Scale);
            ui.InputText("##key", ref _keyText, hint: "F1, 1, A", maxLength: 12);
            ui.SameLine();
            if (ui.Button("Rebind", 70, 0)) TryRebind();

            ui.EndWindow();
            SaveFlask();
        }
        catch (Exception e)
        {
            Crash("panel render", e);
        }
    }

    // ---- state ----------------------------------------------------------------------------------------

    /// <summary>The toggle key, changed while the game runs: the keybind registry rebinds in place, so the new key
    /// works immediately and the old one stops working immediately.</summary>
    void TryRebind()
    {
        if (_context is not { } ctx) return;
        if (!TryParseKey(_keyText, out int vk))
        {
            _keyText = KeyName(_keyVk);
            return;
        }
        _keyVk = vk;
        ctx.Game.Input.Keybinds.Rebind(FlaskKeybindId, KeyChord.FromKey(vk), out var _);
        SaveFlask();
    }

    static string KeyName(int vk) => vk switch
    {
        >= 0x70 and <= 0x7B => $"F{vk - 0x6F}",
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x60 and <= 0x69 => $"Num{vk - 0x60}",
        0xBE => ".", 0xBC => ",", 0xBA => ";", 0xBD => "-", 0xBB => "=", 0xBF => "/", 0xC0 => "`",
        0xDB => "[", 0xDD => "]", 0xDC => "\\", 0xDE => "'",
        _ => $"0x{vk:X2}",
    };

    static bool TryParseKey(string text, out int vk)
    {
        vk = 0;
        string s = (text ?? "").Trim();
        if (s.Length == 0) return false;
        if (s.StartsWith("F", StringComparison.OrdinalIgnoreCase) && s.Length >= 2
            && int.TryParse(s[1..], out int fn) && fn is >= 1 and <= 12)
        {
            vk = 0x6F + fn;
            return true;
        }
        char c = char.ToUpperInvariant(s[0]);
        if (c is >= '0' and <= '9') { vk = c; return true; }
        if (c is >= 'A' and <= 'Z') { vk = c; return true; }
        // The punctuation the panel's chip can name.
        if (c is '.' or ',' or ';' or '-' or '=' or '/' or '`' or '[' or ']' or '\\' or '\'')
        {
            vk = c switch
            {
                '.' => 0xBE, ',' => 0xBC, ';' => 0xBA, '-' => 0xBD, '=' => 0xBB,
                '/' => 0xBF, '`' => 0xC0, '[' => 0xDB, ']' => 0xDD, '\\' => 0xDC, _ => 0xDE,
            };
            return true;
        }
        return false;
    }

    void LoadFlaskState()
    {
        if (_flaskFile is null || !System.IO.File.Exists(_flaskFile)) return;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(_flaskFile));
            var root = doc.RootElement;
            if (root.TryGetProperty("enabled", out var en)) _autoFlask = en.GetBoolean();
            if (root.TryGetProperty("pinned", out var pn)) _flaskPinned = pn.GetBoolean();
            if (root.TryGetProperty("minGapMs", out var mg) && mg.TryGetInt32(out int mgv)) _minGapMs = Math.Clamp(mgv, 1, 5000);
            if (root.TryGetProperty("keyVk", out var keyElem) && keyElem.TryGetInt32(out int keyVk) && keyVk > 0) { _keyVk = keyVk; _keyText = KeyName(keyVk); }
            for (int i = 0; i < 5; i++)
            {
                if (root.TryGetProperty($"n{i}", out var n)) _name[i] = n.GetString() ?? _name[i];
                if (root.TryGetProperty($"on{i}", out var on) && (on.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)) _slotOn[i] = on.GetBoolean();
                if (root.TryGetProperty($"k{i}", out var k) && k.TryGetInt32(out int kv)) _kind[i] = Math.Clamp(kv, 0, 3);
                if (root.TryGetProperty($"l{i}", out var l) && l.TryGetInt32(out int lv)) _lifePct[i] = Math.Clamp(lv, 1, 99);
                if (root.TryGetProperty($"m{i}", out var m) && m.TryGetInt32(out int mv)) _manaPct[i] = Math.Clamp(mv, 1, 99);
                if (root.TryGetProperty($"u{i}", out var u) && u.TryGetInt32(out int uv)) _utilityMs[i] = Math.Clamp(uv, 500, 30000);
            }
        }
        catch (Exception)
        {
            // A corrupt file keeps the defaults; the panel is a convenience, not state that matters.
        }
    }

    static string Escape(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");

    void SaveFlask()
    {
        if (_flaskFile is null) return;
        try
        {
            var sb = new System.Text.StringBuilder("{");
            sb.Append("\"enabled\":").Append(_autoFlask ? "true" : "false");
            sb.Append(",\"pinned\":").Append(_flaskPinned ? "true" : "false");
            sb.Append(",\"minGapMs\":").Append(_minGapMs);
            sb.Append(",\"keyVk\":").Append(_keyVk);
            for (int i = 0; i < 5; i++)
            {
                sb.Append($",\"n{i}\":\"{Escape(_name[i])}\"");
                sb.Append($",\"on{i}\":").Append(_slotOn[i] ? "true" : "false");
                sb.Append($",\"k{i}\":{_kind[i]},\"l{i}\":{_lifePct[i]},\"m{i}\":{_manaPct[i]},\"u{i}\":{_utilityMs[i]}");
            }
            sb.Append('}');
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_flaskFile)!);
            System.IO.File.WriteAllText(_flaskFile, sb.ToString());
        }
        catch (Exception)
        {
            // Same reasoning: a failed remember is not worth raising over.
        }
    }

    // The crash log is the sort half's: one file per mod, written by its Crash(what, e).
}