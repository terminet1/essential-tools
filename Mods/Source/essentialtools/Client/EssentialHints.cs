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

    // Every key this mod answers, declared as a passthrough hotkey. While one of the mod's own windows has
    // focus the overlay owns the keyboard and the game stops dispatching keys to the keybind registry — which
    // is what stopped a second window being toggled once one was open. A passthrough hotkey still reaches the
    // game, and the game hands it back to the mod through PassthroughHotkeyPressed; the overlay mod does the
    // same for its own F7/F8/F9 binds (OverlayClientMod.cs:651). The keybinds stay registered as well, for the
    // frames where they do reach the registry, and the guard stops one press being answered twice.
    static readonly ushort[] PassthroughKeys =
    [
        (ushort)SortInventoryKey, (ushort)SortStashKey, (ushort)HudKey, (ushort)PinKey,
        (ushort)MapKey, (ushort)PanelToggleKey, (ushort)FlaskKey, 0x4C, 0x4B,
    ];

    long _keyAnsweredAt;

    /// <summary>What each key does, in one place, so both paths answer the same way.</summary>
    void AnswerKey(ushort vk)
    {
        if (vk == SortInventoryKey) { Ask("/sort inventory"); return; }
        if (vk == SortStashKey) { Ask("/sort stash"); return; }
        if (vk == HudKey || vk == PanelToggleKey) { _hudOpen = !_hudOpen; SavePin(); return; }
        if (vk == PinKey) { _pinned = !_pinned; SavePin(); return; }
        if (vk == MapKey) { _mapOpen = !_mapOpen; SavePin(); return; }
        if (vk == FlaskKey) { _flaskOpen = !_flaskOpen; return; }
        if (vk == 0x4C) { _spectreOpen = !_spectreOpen; return; }
        if (vk == 0x4B) { _shrineOpen = !_shrineOpen; return; }
    }

    /// <summary>A key the overlay let through to the game: the game hands it back here, so a key that never
    /// reached the registry is still answered.</summary>
    void OnPassthroughKey(ushort vk)
    {
        long now = Environment.TickCount64;
        if (now - _keyAnsweredAt < 80) return;   // the keybind already answered this press
        _keyAnsweredAt = now;
        AnswerKey(vk);
    }

    void LoadHints(IClientContext context, IGameServices game)
    {
        // The keys the overlay must let through to the game, and the game hand back to this mod.
        game.Overlay.PassthroughHotkeyPressed += OnPassthroughKey;
        game.Overlay.RegisterRenderer("essentialtools.hints", DrawHints, priority: 2, drawWhenHidden: true);
    }

    /// <summary>The strip: one line naming every window and the key that opens it, and the frame's declaration
    /// of the keys that must reach the game even while this mod's own windows hold the keyboard.</summary>
    void DrawHints(IOverlayDraw ui)
    {
        // Declared every frame, whether or not the strip itself is drawn: the keys are the overlay's to pass
        // through, and the strip's own checkbox is only about showing the hint line.
        try
        {
            ui.SetPassthroughHotkeys(PassthroughKeys);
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
            ui.TextDisabled($"Panel {Key(0x2C)}/{Key(HudKey)}    Flasks {Key(FlaskKey)}    Spectres {Key(0x4C)}    Shrines {Key(0x4B)}    Minimap {Key(MapKey)}");
            ui.TextDisabled($"Sort inventory {Key(SortInventoryKey)}    Sort stash {Key(SortStashKey)}    Pin {Key(PinKey)}    Pickup toasts: panel");
            ui.EndWindow();
        }
        catch (Exception e) { Crash("hints strip", e); }
    }

    /// <summary>A virtual key as it reads on the strip, the way the overlay's own VkLabel does.</summary>
    static string Key(int vk) => vk switch
    {
        >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        0x2D => "Ins", 0x24 => "Home", 0x2E => "Del", 0x21 => "PgUp", 0x22 => "PgDn",
        _ => $"0x{vk:X2}",
    };
}