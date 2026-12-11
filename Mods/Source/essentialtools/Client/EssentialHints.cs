using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Mods.EssentialTools.Client;

/// <summary>
/// The keys strip: a fixed, title-bar-less line that says which key opens what, the way the overlay mod's own
/// HUD strip says <c>F9=Pass  F8=Next  Ins=Overlay</c> (OverlayResearchPages.cs:851).
///
/// It is drawn by its own renderer with <c>drawWhenHidden</c>, so it stays on the screen while every window is
/// hidden — which is the point now that the panel and the flasks start hidden. A click-through
/// <c>HudStrip</c> window anchored to the top-left corner, one line per group, and a checkbox on the main panel
/// takes it away for anyone who does not want it.
/// </summary>
public sealed partial class EssentialToolsClientMod
{
    bool _hintsOn = true;

    // The keys the panel lets a player rebind, in the order they are listed. Each entry is the keybind id, the
    // label the panel shows, and the key it starts on. The strip and the panel's own buttons both read the
    // registry, so a rebind shows up in both without a restart.
    static readonly (string Id, string Label, int Key)[] ToggleBinds =
    [
        ("essentialtools_sort_inventory", "Sort inventory", 0x59),
        ("essentialtools_sort_stash", "Sort stash", 0x4A),
        ("essentialtools_hud", "Panel", 0x47),
        ("essentialtools_panel_toggle", "Panel (,)", 0x2C),
        ("essentialtools_pin", "Pin", 0x50),
        ("essentialtools_map", "Minimap", 0x4D),
        ("essentialtools_flask_panel", "Flask Master", 0xBE),
        ("essentialtools.spectres_panel", "Spectres", 0x4C),
        ("essentialtools.shrines_panel", "Shrines", 0x4B),
        ("essentialtools.auras_panel", "Auras", 0x4F),
    ];

    // The bind being captured, if any: the overlay's own hotkey capture, the way OverlayClientMod binds F7-F9.
    string? _captureId;
    string? _captureConflict;

    // Every key this mod answers, declared as a passthrough hotkey. While one of the mod's own windows has
    // focus the overlay owns the keyboard and the game stops dispatching keys to the keybind registry — which
    // is what stopped a second window being toggled once one was open. A passthrough hotkey still reaches the
    // game, and the game hands it back to the mod through PassthroughHotkeyPressed; the overlay mod does the
    // same for its own F7/F8/F9 binds (OverlayClientMod.cs:651). The keybinds stay registered as well, for the
    // frames where they do reach the registry, and the guard stops one press being answered twice.
    static readonly ushort[] PassthroughKeys =
    [
        (ushort)SortInventoryKey, (ushort)SortStashKey, (ushort)HudKey, (ushort)PinKey,
        (ushort)MapKey, (ushort)PanelToggleKey, (ushort)FlaskKey, 0x4C, 0x4B, 0x4F,
    ];

    long _keyAnsweredAt;
    int _keyAnsweredVk = -1;

    /// <summary>One press, one answer. Both paths can deliver the same press - the keybind registry when the
    /// keyboard is the game's, and the passthrough when one of this mod's windows holds it - and whichever
    /// arrives first must not be undone by the other a frame later: that is what made the shrines key open and
    /// close the panel in the same frame, so nothing seemed to happen. The window is kept on the key itself, so
    /// two different keys pressed one after the other are both answered, and a rebind keeps working because the
    /// key is read back from the registry.</summary>
    bool GuardKey(int vk)
    {
        long now = Environment.TickCount64;
        if (vk == _keyAnsweredVk && now - _keyAnsweredAt < 250) return false;
        _keyAnsweredVk = vk;
        _keyAnsweredAt = now;
        return true;
    }

    /// <summary>The key a bind sits on right now: the registry's own chord, or the key it starts on. Read live,
    /// so a rebind moves the guard with it.</summary>
    int BoundKey(string id, int fallback)
    {
        var chord = _context?.Game.Input.Keybinds.GetBinding(id);
        return chord is { } c && c.VirtualKey > 0 ? c.VirtualKey : fallback;
    }

    /// <summary>What each key does, in one place, so both paths answer the same way.</summary>
    void AnswerKey(ushort vk)
    {
        if (!GuardKey(vk)) return;
        if (vk == SortInventoryKey) { Ask("/sort inventory"); return; }
        if (vk == SortStashKey) { Ask("/sort stash"); return; }
        if (vk == HudKey || vk == PanelToggleKey) { _hudOpen = !_hudOpen; SavePin(); return; }
        if (vk == PinKey) { _pinned = !_pinned; SavePin(); return; }
        if (vk == MapKey) { _mapOpen = !_mapOpen; SavePin(); return; }
        if (vk == FlaskKey) { _flaskOpen = !_flaskOpen; return; }
        if (vk == 0x4C) { _spectreOpen = !_spectreOpen; return; }
        if (vk == 0x4B) { _shrineOpen = !_shrineOpen; return; }
        if (vk == 0x4F) { _auraOpen = !_auraOpen; return; }
    }

    /// <summary>A key the overlay let through to the game: the game hands it back here, so a key that never
    /// reached the registry is still answered.</summary>
    void OnPassthroughKey(ushort vk) => AnswerKey(vk);

    void LoadHints(IClientContext context, IGameServices game)
    {
        // The keys the overlay must let through to the game, and the game hand back to this mod.
        game.Overlay.PassthroughHotkeyPressed += OnPassthroughKey;
        // The overlay's hotkey capture: while a bind is being set, the next key the player presses comes here.
        game.Overlay.HotkeyCaptured += OnHotkeyCaptured;
        game.Overlay.RegisterRenderer("essentialtools.hints", DrawHints, priority: 2, drawWhenHidden: true);
    }

    /// <summary>A key pressed while a bind is being set: it becomes that bind's new chord, saved to the
    /// registry's own file, and the strip and the panel read it from there — so a rebind shows up everywhere.</summary>
    void OnHotkeyCaptured(ushort vk)
    {
        if (_captureId is not { } id) return;
        _captureId = null;
        if (vk is 0x1B) { _captureConflict = null; return; }   // Escape cancels
        // A bare modifier is never a bind: the key would be held, not pressed.
        if (vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5) return;
        if (_context is not { } ctx) return;
        ctx.Game.Input.Keybinds.Rebind(id, KeyChord.FromKey(vk), out var conflicts);
        _captureConflict = conflicts is { Count: > 0 }
    ? string.Join("; ", conflicts.Select(c => c.Message))
    : null;
        // The passthrough list is the mod's own declaration, and a rebind moves the key it names.
        SavePin();
    }

    /// <summary>The panel's rebind row: the bind's current key, a button that captures the next one, and Reset.
    /// The overlay mod's own pattern (OverlayResearchPages.cs:828), one row per bind.</summary>
    void DrawBindRow(IOverlayDraw ui, (string Id, string Label, int Key) bind)
    {
        string label = BindLabel(bind.Id, bind.Key);
        bool capturing = _captureId == bind.Id;
        if (ui.Button(capturing ? $"{bind.Label}: [...]###cap_{bind.Id}" : $"{bind.Label}: {label}###cap_{bind.Id}", 180, 0))
            _captureId = capturing ? null : bind.Id;
        ui.SameLine();
        if (ui.Button($"Reset###rst_{bind.Id}", 60, 0) && _context is { } ctx)
        {
            ctx.Game.Input.Keybinds.ResetBinding(bind.Id);
            _captureId = null;
        }
        if (_captureConflict is { } conflict && _captureId == bind.Id)
        {
            ui.SameLine();
            ui.TextColored(0xFFFF8080u, conflict);
        }
    }

    // How many rows a paged list shows. The shrine and aura lists are long enough that one window holds a window
// you have to hunt through, so both are paged, ten to a page.
    const int PageSize = 10;

    /// <summary>The paging strip above a paged list: which rows of how many are drawn, and the two ends. The
    /// page is the caller's own state, moved through the callback, so a list that re-pages itself (a new filter)
    /// only has to put its counter back.</summary>
    void DrawPageBar(IOverlayDraw ui, int page, int pages, int total, string what, Action<int> set)
    {
        if (pages <= 1)
        {
            ui.TextDisabled($"{total} {what}.");
            return;
        }
        ui.BeginDisabled(page <= 0);
        if (ui.SmallButton($"<##pg_{what}")) set(Math.Max(0, page - 1));
        ui.EndDisabled();
        ui.SameLine();
        ui.TextDisabled($"{what} {page * PageSize + 1}-{Math.Min(total, (page + 1) * PageSize)} of {total}" +
            $" - page {page + 1} of {pages}");
        ui.SameLine();
        ui.BeginDisabled(page >= pages - 1);
        if (ui.SmallButton($">##pg_{what}")) set(Math.Min(pages - 1, page + 1));
        ui.EndDisabled();
    }

    /// <summary>The bind's current key, as it reads on the strip and in the panel: the registry's own chord, or
    /// the key it starts on when nothing has overridden it.</summary>
    string BindLabel(string id, int fallback) =>
        _context?.Game.Input.Keybinds.GetBinding(id)?.ToString() ?? Key(fallback);

    /// <summary>The strip reads the same live chords, so a rebind shows up there without a restart.</summary>
    string Key(int vk) => vk switch
    {
        >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        0x2D => "Ins", 0x24 => "Home", 0x2E => "Del", 0x21 => "PgUp", 0x22 => "PgDn",
        0x2C => ",", 0xBE => ".",
        _ => $"0x{vk:X2}",
    };

    /// <summary>The strip: one line naming every window and the key that opens it, and the frame's declaration
    /// of the keys that must reach the game even while this mod's own windows hold the keyboard.</summary>
    void DrawHints(IOverlayDraw ui)
    {
        // Declared every frame, whether or not the strip itself is drawn: the keys are the overlay's to pass
        // through, and the strip's own checkbox is only about showing the hint line.
        try
        {
            ui.SetPassthroughHotkeys(PassthroughKeys);
            ui.SetHotkeyCapture(_captureId is not null);
        }
        catch (Exception e) { Crash("hints strip", e); }
        if (!_hintsOn) return;
        try
        {
            var state = _context?.Game.Overlay.GetState();
            float scale = Math.Max(0.5f, ui.Scale);
            float w = state?.DisplayWidth > 0 ? state!.DisplayWidth : 1920f;

            ui.SetNextWindowPos(16f * scale, 16f * scale, OverlayCond.Always, 0f, 0f);
            ui.SetNextWindowBgAlpha(0.88f);
            ui.BeginWindow("##lece_essentialtools_hints", OverlayWindowFlags.HudStrip);
            ui.TextColored(0xFFFFD24Au, "Essential Tools");
            // Two lines, every window and its key, in the order they sit on the panel.
            ui.TextDisabled($"Panel {BindLabel(PanelToggleKeybindId, 0x2C)}/{BindLabel(HudKeybindId, HudKey)}    Flasks {BindLabel(FlaskKeybindId, FlaskKey)}    Spectres {BindLabel(EssentialSpectreProtocol.ToggleKeybindId, 0x4C)}    Shrines {BindLabel("essentialtools.shrines_panel", 0x4B)}    Auras {BindLabel("essentialtools.auras_panel", 0x4F)}    Minimap {BindLabel(MapKeybindId, MapKey)}");
            ui.TextDisabled($"Sort inventory {BindLabel(SortInvKeybindId, SortInventoryKey)}    Sort stash {BindLabel(SortStashKeybindId, SortStashKey)}    Pin {BindLabel(PinKeybindId, PinKey)}    Pickup toasts: the panel (Keys to rebind)");
            ui.EndWindow();
        }
        catch (Exception e) { Crash("hints strip", e); }
    }
}
    /// <summary>A virtual key as it reads on the strip, the way the overlay's own VkLabel does.</summary>