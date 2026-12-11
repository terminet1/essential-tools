using System.Text;
using System.Text.Json;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Mods.EssentialTools.Client;

/// <summary>
/// The aura half of Essential Tools' panel: every aura the server models, each with its own on/off and the
/// gem level it runs at (1..25), opened from the sort panel's Auras button.
///
/// The panel does not decide anything: a box or a slider sends the request over the mod's bridge, and the
/// server answers with what is actually running. What is drawn is that answer, so the panel and the game
/// never disagree ÔÇö and when the panel opens it asks for the state once (which needs the LECE handshake the
/// shim sends, like every other bridge message in this mod). What runs is also remembered locally, so the
/// boxes are shown before the answer arrives.
///
/// The effect itself is the server's: the aura's own stats at the level chosen, the way a gem of that level
/// resolves them, with the costs zeroed so nothing is reserved and the character's own increased aura effect
/// scaling the rest.
/// </summary>
/// <summary>
/// The aura toggles: the panel, its own key (O), and the Auras button in the sort panel. One word
    /// raises or lowers the whole half: AuraPanelEnabled. The server half reads the same flag.
    /// </summary>
public sealed partial class EssentialToolsClientMod
{
    /// <summary>The same flag the server half checks, so the two halves switch together.</summary>
    public readonly bool AuraPanelEnabled = true;

    bool _auraOpen;
    bool _auraPinned;
    string _auraSearch = "";
    string _auraSearchShown = "";
    int _auraPage;            // which page of the list is drawn, 0-based
    // What the server says is running, and what this client last sent (shown before the answer arrives).
    readonly Dictionary<string, int> _auras = new(StringComparer.OrdinalIgnoreCase);
    bool _auraLive;               // the server's answer is in, so the local copy is not drawn
    long _auraAskedAt;         // when the state was last asked for
    string? _auraFile;

    void LoadAuras(IClientContext context)
    {
        if (!AuraPanelEnabled) return;
        // O opens the panel, like L does the spectres' and . the flasks'.
        context.TrackDisposable(context.Game.Input.Keybinds.Register(
            "essentialtools.auras_panel", "Essential Tools: show or hide the aura panel",
            KeyChord.FromKey(0x4F),                     // VK_O
            () => context.Scheduler.RunOnGameThread(() => { if (GuardKey(BoundKey("essentialtools.auras_panel", 0x4F))) _auraOpen = !_auraOpen; }),
            allowWhenTextInputFocused: false, suppressGameInput: true));
        _auraFile = Path.Combine(context.ModDataDirectory, "auras.json");
        if (File.Exists(_auraFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_auraFile));
                foreach (var one in doc.RootElement.EnumerateObject())
                    if (one.Value.ValueKind == JsonValueKind.Number && one.Value.TryGetInt32(out int level))
                        _auras[one.Name] = Math.Clamp(level, 1, 25);
            }
            catch (Exception) { /* a corrupt file keeps the defaults: nothing is running */ }
        }

        context.TrackDisposable(context.Net.On<EssentialAuraState>(
            state => OnGameThread(() =>
            {
                _auras.Clear();
                foreach (var run in state.Auras) _auras[run.EffectId] = Math.Clamp(run.Level, 1, 25);
                _auraLive = true;
                SaveAuras();
            }), EssentialAuraProtocol.StateType));
    }

    void SaveAuras()
    {
        if (_auraFile is null) return;
        try
        {
            var sb = new StringBuilder("{");
            bool first = true;
            foreach (var (name, level) in _auras)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(name).Append("\":").Append(level);
            }
            sb.Append('}');
            Directory.CreateDirectory(Path.GetDirectoryName(_auraFile)!);
            File.WriteAllText(_auraFile, sb.ToString());
        }
        catch (Exception) { /* a failed remember is not worth raising over */ }
    }

    /// <summary>Asks the server half what is running. Sends are gated on the client's handshake, exactly as
    /// the minimap's and the spectres' are, so the answer is the server's own state.</summary>
    void AuraSync() => BridgeSend("aura sync", () =>
    {
        if (_context is not { } ctx) return;
        _auraAskedAt = Environment.TickCount64;
        ctx.Net.Send(new EssentialAuraReq(EssentialAuraProtocol.Sync), EssentialAuraProtocol.ReqType);
    });

    void AuraSend(AuraDef def, int level)
    {
        if (_context is not { } ctx) return;
        EssentialAuraReq req = level > 0
            ? new EssentialAuraReq(EssentialAuraProtocol.On, def.Name, level)
            : new EssentialAuraReq(EssentialAuraProtocol.Off, def.Name);
        try
        {
            // Drawn at once, so the box answers the click; the server's state confirms or corrects it.
            if (level > 0) _auras[def.EffectId] = level; else _auras.Remove(def.EffectId);
            _auraLive = false;
            SaveAuras();
            ctx.Net.Send(req, EssentialAuraProtocol.ReqType);
        }
        catch (Exception e) { Crash($"auras {def.Name}", e); }
    }

    void DrawAuras(IOverlayDraw ui)
    {
        if (!AuraPanelEnabled) return;
        try
        {
            if (!_auraOpen) return;
            bool open = true;
            var flags = OverlayWindowFlags.NoCollapse
                | (_auraPinned ? OverlayWindowFlags.NoMove : OverlayWindowFlags.None);
            if (!ui.BeginWindow("Auras###lece_essentialtools_auras", ref open, flags))
            {
                _auraOpen = false;
                ui.EndWindow();
                SavePin();
                return;
            }

            // The state is asked for when the window opens: the server pushes what is running from then on.
            // Once a second while it is open, so a re-connect or a server reload is picked up.
            if (!_auraLive || Environment.TickCount64 - _auraAskedAt > 1000) AuraSync();

            ui.TextDisabled("Each aura is the gem's own effect at the level chosen here, with no reservation, scaled by your increased aura effect.");
            ui.SameLine();
            if (ui.SmallButton("All off"))
                foreach (var def in EssentialAuraList.All)
                    if (_auras.ContainsKey(def.EffectId)) AuraSend(def, 0);
            ui.SameLine();
            if (ui.SmallButton("Refresh")) AuraSync();
            ui.SetNextItemWidth(160f * ui.Scale);
            ui.InputText("##aura_search", ref _auraSearch, hint: "filter", maxLength: 48);
            if (!_auraLive) ui.TextDisabled(BridgeReady() ? "(waiting for the server's answer)"
                : "(waiting for an instance - the bridge answers inside one)");

            // Ten auras to a page, the way the shrine panel pages its list: a long list in one window is a
            // window you have to hunt through. A new filter starts again at the first page.
            List<AuraDef> shown = [.. EssentialAuraList.All.Where(
                d => _auraSearch.Length == 0 || d.Name.Contains(_auraSearch, StringComparison.OrdinalIgnoreCase))];
            if (_auraSearch != _auraSearchShown) { _auraSearchShown = _auraSearch; _auraPage = 0; }
            int pages = Math.Max(1, (shown.Count + PageSize - 1) / PageSize);
            _auraPage = Math.Clamp(_auraPage, 0, pages - 1);
            DrawPageBar(ui, _auraPage, pages, shown.Count, "auras", page => _auraPage = page);

            // One row per aura on this page: its box, then the level it runs at while it is checked.
            ui.BeginTable("##auras", 3, OverlayTableFlags.BordersInnerH | OverlayTableFlags.RowBg | OverlayTableFlags.SizingStretchProp);
            {
                ui.TableSetupColumn("Aura", OverlayTableColumnFlags.WidthStretch, 3f);
                ui.TableSetupColumn("On", OverlayTableColumnFlags.WidthFixed, 40f);
                ui.TableSetupColumn("Level", OverlayTableColumnFlags.WidthFixed, 160f);

                foreach (var def in shown.Skip(_auraPage * PageSize).Take(PageSize))
                {
                    bool on = _auras.ContainsKey(def.EffectId);
                    ui.TableNextRow(0u, 26f);

                    ui.TableNextColumn();
                    ui.TextColored(on ? 0xFF40FF40u : 0xFFC0C0C0u, def.Name);

                    ui.TableNextColumn();
                    AuraToggle(ui, def);

                    ui.TableNextColumn();
                    if (on) ui.TextDisabled($"level {_auras[def.EffectId]}");
                    else ui.TextDisabled("off");
                }
                ui.EndTable();
            }

            ui.Separator();
            { bool was = _auraPinned; ui.Checkbox("Pin", ref _auraPinned); if (_auraPinned != was) SavePin(); }
            ui.SameLine();
            if (ui.Button("Close", 70, 0)) _auraOpen = false;

            ui.EndWindow();
        }
        catch (Exception e) { Crash("aura panel render", e); }
    }

    /// <summary>One aura's box: checked runs it at the level beside it, unchecked turns it off. Both are
    /// requests, and the server's answer is what the panel settles on.</summary>
    void AuraToggle(IOverlayDraw ui, AuraDef def)
    {
        bool on = _auras.ContainsKey(def.EffectId);
        { bool was = on; ui.Checkbox($"##aura_{def.EffectId}", ref on); if (on != was) AuraSend(def, on ? 20 : 0); }

        ui.SameLine();
        ui.SetNextItemWidth(150f * ui.Scale);
        int level = _auras.TryGetValue(def.EffectId, out int found) ? found : 20;
        int before = level;
        ui.SliderInt($"##level_{def.EffectId}", ref level, 1, 25, "level %d");
        if (level != before) AuraSend(def, level);
    }
}