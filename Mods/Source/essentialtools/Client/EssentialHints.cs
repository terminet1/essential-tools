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

    void LoadHints(IClientContext context, IGameServices game) =>
        game.Overlay.RegisterRenderer("essentialtools.hints", DrawHints, priority: 2, drawWhenHidden: true);

    /// <summary>The strip: one line naming every window and the key that opens it.</summary>
    void DrawHints(IOverlayDraw ui)
    {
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
            ui.TextDisabled($"Panel {Key(0x2C)}/{Key(HudKey)}    Flasks {Key(FlaskKey)}    Spectres {Key(0x4C)}    Minimap {Key(MapKey)}");
            ui.TextDisabled($"Sort inventory {Key(SortInventoryKey)}    Sort stash {Key(SortStashKey)}    Pin {Key(PinKey)}");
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