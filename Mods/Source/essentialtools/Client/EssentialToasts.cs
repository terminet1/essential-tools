using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Mods.EssentialTools.Client;

/// <summary>
/// The toasts: transient lines at the bottom-middle of the screen.
///
/// The pickup tracker is the first user of them: each pickup is one line, and each line leaves five seconds
/// after it was registered, one by one, so a run of pickups scrolls away. The bridge's hello and its loss are
/// lines too, which is how you can see at a glance that the server half is talking to this one.
///
/// The pattern is the overlay mod's own (<c>AddToast</c>/<c>DrawToasts</c> in OverlayClientMod.cs): a list of
/// expiring entries, a snapshot taken under a lock so the 500-FPS render path allocates nothing, and a
/// title-bar-less strip anchored to a corner with <c>HudStrip</c>. The renderer runs with
/// <c>drawWhenHidden</c>, so a line still appears and expires while the panel itself is closed.
/// </summary>
public sealed partial class EssentialToolsClientMod
{
    /// <summary>One line: its text, its colour, the moment it leaves, and — for a pickup — the item whose stacks
    /// it counts (<see cref="Key"/>) and how many it has counted (<see cref="Count"/>).</summary>
    sealed record ToastEntry(string Text, uint Color, long ExpiresAtMs, string Key = "", int Count = 0);

    /// <summary>How far the strip rises when a line appears, and how long the rise takes.</summary>
    const float ToastRise = 12f;
    const long ToastRiseMs = 160;

    // When the last new line appeared, so the strip's rise is measured from it.
    long _toastRiseAt;

    // How long a line stays, in seconds, as the main window's slider sets it. 5 by default.
    int _toastSeconds = 5;
    long ToastMs => _toastSeconds * 1000L;

    readonly List<ToastEntry> _toasts = [];
    readonly List<ToastEntry> _toastSnap = [];
    readonly Lock _toastGate = new();

    void LoadToasts(IClientContext context, IGameServices game)
    {
        // The bridge answered: the line says so, and the panels that ride the bridge refresh from here.
        context.TrackDisposable(context.Net.On<EssentialToolsHello>(
            m => OnGameThread(() =>
            {
                _hello = m;
                AddToast($"Essential Tools connected to the bridge (server {m.ServerVersion})", 0xFF40FF40u);
                _spectreStateAt = 0;
                ShrineSync();
            }), EssentialToolsProtocol.HelloAckType));
        game.Lifecycle.Disconnected += _ => OnGameThread(() =>
            AddToast("Essential Tools lost the server bridge.", 0xFFFF8040u));

        // Its own renderer, at its own priority, and drawn even while the panel is hidden.
        game.Overlay.RegisterRenderer("essentialtools.toasts", DrawToasts, priority: 1, drawWhenHidden: true);
    }

    /// <summary>The server's hello, once it has arrived: the bridge is up.</summary>
    EssentialToolsHello? _hello;

    /// <summary>One line at the bottom-left. The newest is the lowest, and the oldest leaves first.</summary>
    /// <summary>One line at the bottom-middle. The newest is the lowest, and the oldest leaves first.
    ///
    /// A line with a <paramref name="key"/> is a stack: the same key renews the line that is already there —
    /// its count goes up and its lifetime starts again — instead of piling up a second one. A different key is
    /// a new line, and a new line is what makes the strip rise a few pixels.</summary>
    void AddToast(string text, uint color, string key = "", int amount = 1, long? lifetimeMs = null)
    {
        long now = Environment.TickCount64;
        long exp = now + (lifetimeMs ?? ToastMs);
        lock (_toastGate)
        {
            if (key.Length > 0)
            {
                for (int i = _toasts.Count - 1; i >= 0; i--)
                {
                    if (_toasts[i].Key != key || _toasts[i].ExpiresAtMs <= now) continue;
                    // The count is what was picked up, not how many times: four more scrolls on a running
                    // line make it five more, not one more.
                    var grown = _toasts[i] with { Count = _toasts[i].Count + amount, ExpiresAtMs = exp, Text = text };
                    _toasts.RemoveAt(i);
                    _toasts.Add(grown);   // the renewed stack is the newest line
                    return;
                }
            }
            _toasts.Add(new ToastEntry(text, color, exp, key, key.Length > 0 ? amount : 0));
            _toastRiseAt = now;
            while (_toasts.Count > 8) _toasts.RemoveAt(0);
        }
    }

    /// <summary>The main window's slider: how long a line stays, in seconds. It saves with the rest of the
    /// window's state, and a line already on the screen keeps the lifetime it was added with.</summary>
    void DrawToastLife(IOverlayDraw ui)
    {
        ui.SetNextItemWidth(150f * ui.Scale);
        if (ui.SliderInt("Toast seconds", ref _toastSeconds, 1, 30, "%d s")) SavePin();
    }

    void DrawToasts(IOverlayDraw ui)
    {
        _toastSnap.Clear();
        lock (_toastGate)
        {
            if (_toasts.Count == 0) return;
            long now = Environment.TickCount64;
            for (int i = _toasts.Count - 1; i >= 0; i--)
                if (_toasts[i].ExpiresAtMs <= now) _toasts.RemoveAt(i);
            if (_toasts.Count == 0) return;
            for (int i = 0; i < _toasts.Count; i++) _toastSnap.Add(_toasts[i]);
        }

        var state = _context?.Game.Overlay.GetState();
        float scale = Math.Max(0.5f, ui.Scale);
        float w = state?.DisplayWidth > 0 ? state!.DisplayWidth : 1920f;
        float h = state?.DisplayHeight > 0 ? state!.DisplayHeight : 1080f;
        // The strip rises a few pixels when a new line appears, and settles: eased out over 160 ms, measured from the
        // last new line.
        float age = Math.Clamp((Environment.TickCount64 - _toastRiseAt) / (float)ToastRiseMs, 0f, 1f);
        float rise = (1f - (age * age * (3f - (2f * age)))) * ToastRise * scale;   // smoothstep, out

        // The middle of the screen: centred both ways, and it rises a few pixels when a new line appears.
        ui.SetNextWindowPos(w * 0.5f, (h * 0.5f) + rise, OverlayCond.Always, 0.5f, 0.5f);
        ui.SetNextWindowBgAlpha(0.92f);
        ui.BeginWindow("##lece_essentialtools_toasts", OverlayWindowFlags.HudStrip);
        for (int i = 0; i < _toastSnap.Count; i++)
        {
            var t = _toastSnap[i];
            // A pickup counts what it has picked up: "+3 Scroll Fragment", one line however often it lands.
            ui.TextColored(t.Color, t.Key.Length > 0 ? $"+{t.Count} {t.Text}" : t.Text);
        }
        ui.EndWindow();
    }
}