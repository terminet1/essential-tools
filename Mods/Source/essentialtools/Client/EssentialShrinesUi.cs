using System.Text.Json;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Mods.EssentialTools.Client;

/// <summary>
/// The shrine panel: every shrine the game's data carries, each with its own on/off and how long it runs.
///
/// The panel does not decide anything: a box sends the request over the mod's bridge, and the server answers
/// with its own answer — what may be run, and what is running now — which is what is drawn. What runs is also
/// remembered locally, so the boxes show it before the answer arrives.
///
/// The effect itself is the game's own: the shrine's icon rides the area's Buffs component and its stats ride
/// the character's own sources, which is the same thing The Gull's Create Lesser Shrine and the shrine
/// effects on Blunderbore and Screams of the Desiccated do.
/// </summary>
public sealed partial class EssentialToolsClientMod
{
    bool _shrineOpen;
    bool _shrinePinned;
    string? _shrineFile;
    string _shrineSearch = "";
    string _shrineSearchShown = "";
    int _shrinePage;           // which page of the shrine list is drawn, 0-based
    readonly Dictionary<string, int> _shrines = new(StringComparer.Ordinal);   // shrine id -> seconds
    readonly Dictionary<string, int> _shrinesLive = new(StringComparer.Ordinal); // the server's answer
    IReadOnlyList<EssentialShrineInfo> _shrineAvailable = [];
    long _shrineAskedAt;
    bool _shrineUnlimited;      // run every shrine until it is turned off by hand

    void LoadShrines(IClientContext context, IGameServices game)
    {
        _shrineFile = Path.Combine(context.ModDataDirectory, "shrines.json");
        if (File.Exists(_shrineFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_shrineFile));
                foreach (var one in doc.RootElement.EnumerateObject())
                    if (one.Value.ValueKind == JsonValueKind.Number && one.Value.TryGetInt32(out int seconds))
                        _shrines[one.Name] = Math.Clamp(seconds, 5, 600);
            }
            catch (Exception) { /* a corrupt file keeps the defaults */ }
        }

        context.TrackDisposable(context.Net.On<EssentialShrineState>(
            state => OnGameThread(() =>
            {
                _shrineAvailable = state.Available;
                _shrinesLive.Clear();
                foreach (var run in state.Running) _shrinesLive[run.Id] = (int)Math.Max(0, run.EndsAtMs);
                SaveShrines();
            }), EssentialShrineProtocol.StateType));
        context.TrackDisposable(game.Input.Keybinds.Register(
            "essentialtools.shrines_panel", "Essential Tools: show or hide the shrines panel",
            KeyChord.FromKey(0x4B),                     // VK_K
            () => context.Scheduler.RunOnGameThread(() => { if (GuardKey(BoundKey("essentialtools.shrines_panel", 0x4B))) _shrineOpen = !_shrineOpen; }),
            allowWhenTextInputFocused: false, suppressGameInput: true));
    }

    void ShrineSync() => BridgeSend("shrine sync", () =>
    {
        if (_context is not { } ctx) return;
        _shrineAskedAt = Environment.TickCount64;
        ctx.Net.Send(new EssentialShrineReq(EssentialShrineProtocol.Sync), EssentialShrineProtocol.ReqType);
    });

    void ShrineSend(EssentialShrineInfo shrine, bool on)
    {
        if (_context is not { } ctx) return;
        int seconds = _shrines.TryGetValue(shrine.Id, out int set) ? set : shrine.DefaultSeconds;
        if (on) _shrines[shrine.Id] = seconds; else _shrines.Remove(shrine.Id);
        SaveShrines();
        try
        {
            ctx.Net.Send(new EssentialShrineReq(on ? EssentialShrineProtocol.On : EssentialShrineProtocol.Off, shrine.Id,
                on ? seconds : 0, on && _shrineUnlimited), EssentialShrineProtocol.ReqType);
        }
        catch (Exception e) { Crash($"shrines {shrine.Id}", e); }
    }

    void DrawShrines(IOverlayDraw ui)
    {
        if (!_shrineOpen) return;
        try
        {
            bool open = true;
            var flags = OverlayWindowFlags.NoCollapse
                | (_shrinePinned ? OverlayWindowFlags.NoMove : OverlayWindowFlags.None);
            if (!ui.BeginWindow("Shrines###lece_essentialtools_shrines", ref open, flags))
            {
                _shrineOpen = false;
                ui.EndWindow();
                SavePin();
                return;
            }

            // The state is asked for when the window opens: the server pushes what is running from then on.
            if (_shrineAvailable.Count == 0 || Environment.TickCount64 - _shrineAskedAt > 1000) ShrineSync();

            ui.TextDisabled("Each shrine is the game's own effect: its icon on the buff bar, and its stats on your character.");
            ui.SameLine();
            if (ui.SmallButton("Refresh")) ShrineSync();
            if (_shrineAvailable.Count > 0) ui.SameLine();
            if (_shrineAvailable.Count > 0)
            {
                // Unlimited: every shrine runs until it is turned off by hand; its timer is renewed at the
                // maximum every few seconds, so the effect never lapses.
                ui.Checkbox("Unlimited", ref _shrineUnlimited);
            }
            if (_shrineAvailable.Count > 0) ui.SameLine();
            if (_shrineAvailable.Count > 0 && ui.SmallButton("All off"))
                foreach (var s in _shrineAvailable) if (_shrines.ContainsKey(s.Id)) ShrineSend(s, false);

            ui.SetNextItemWidth(150f * ui.Scale);
            ui.InputText("##shrine_search", ref _shrineSearch, hint: "filter", maxLength: 48);
            if (_shrineAvailable.Count == 0)
                ui.TextDisabled(BridgeReady() ? "Waiting for the server's shrine list."
                    : "Waiting for an instance - the bridge answers inside one.");

            // Ten shrines to a page: 68 of them in one window is a window you have to hunt through. A new
            // filter starts again at the first page.
            List<EssentialShrineInfo> shown = [.. _shrineAvailable.Where(
                s => _shrineSearch.Length == 0 || s.Name.Contains(_shrineSearch, StringComparison.OrdinalIgnoreCase))];
            if (_shrineSearch != _shrineSearchShown) { _shrineSearchShown = _shrineSearch; _shrinePage = 0; }
            int pages = Math.Max(1, (shown.Count + PageSize - 1) / PageSize);
            _shrinePage = Math.Clamp(_shrinePage, 0, pages - 1);
            DrawPageBar(ui, _shrinePage, pages, shown.Count, "shrines", page => _shrinePage = page);

            ui.BeginTable("##shrines", 4, OverlayTableFlags.BordersInnerH | OverlayTableFlags.RowBg | OverlayTableFlags.SizingStretchProp);
            {
                ui.TableSetupColumn("Shrine", OverlayTableColumnFlags.WidthStretch, 3f);
                ui.TableSetupColumn("On", OverlayTableColumnFlags.WidthFixed, 40f);
                ui.TableSetupColumn("Seconds", OverlayTableColumnFlags.WidthFixed, 160f);
                ui.TableSetupColumn("For", OverlayTableColumnFlags.WidthFixed, 90f);

                foreach (var shrine in shown.Skip(_shrinePage * PageSize).Take(PageSize))
                {
                    bool on = _shrines.ContainsKey(shrine.Id) || _shrinesLive.ContainsKey(shrine.Id);
                    ui.TableNextRow(0u, 28f);

                    ui.TableNextColumn();
                    ui.TextColored(on ? 0xFF40FF40u : 0xFFC0C0C0u, shrine.Name);

                    ui.TableNextColumn();
                    { bool was = on; ui.Checkbox($"##sh_{shrine.Id}", ref on); if (on != was) ShrineSend(shrine, on); }

                    ui.TableNextColumn();
                    ui.BeginDisabled(_shrineUnlimited);
                    ui.SetNextItemWidth(150f * ui.Scale);
                    int seconds = _shrines.TryGetValue(shrine.Id, out int set) ? set : shrine.DefaultSeconds;
                    int before = seconds;
                    ui.SliderInt($"##ss_{shrine.Id}", ref seconds, 5, 600, "%d s");
                    ui.EndDisabled();
                    if (seconds != before)
                    {
                        _shrines[shrine.Id] = seconds;
                        SaveShrines();
                        // A new length of a running effect takes effect at once.
                        if (_shrinesLive.ContainsKey(shrine.Id)) ShrineSend(shrine, true);
                    }

                    ui.TableNextColumn();
                    // An endless effect is renewed before its timer can run out, so its countdown is always
                    // ticking: that is what "renews" says here.
                    ui.TextDisabled(_shrinesLive.TryGetValue(shrine.Id, out int leftMs)
                        ? (leftMs > 0 ? $"{leftMs / 1000}s left" : "renews")
                        : "off");
                }
                ui.EndTable();
            }

            ui.Separator();
            { bool was = _shrinePinned; ui.Checkbox("Pin", ref _shrinePinned); if (_shrinePinned != was) SavePin(); }
            ui.SameLine();
            if (ui.Button("Close", 70, 0)) _shrineOpen = false;

            ui.EndWindow();
        }
        catch (Exception e) { Crash("shrine panel render", e); }
    }

    void SaveShrines()
    {
        if (_shrineFile is null) return;
        try
        {
            var sb = new System.Text.StringBuilder("{");
            bool first = true;
            foreach (var (id, seconds) in _shrines)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(id).Append("\":").Append(seconds);
            }
            sb.Append('}');
            Directory.CreateDirectory(Path.GetDirectoryName(_shrineFile)!);
            File.WriteAllText(_shrineFile, sb.ToString());
        }
        catch (Exception) { /* a failed remember is not worth raising over */ }
    }
}