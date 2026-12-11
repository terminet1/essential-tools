using System.Text;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Mods.EssentialTools.Client;

/// <summary>
/// The spectre half of Essential Tools: the library the Spectre Manager feature built, driven from an ImGui
/// panel. The wire contract (<c>EssentialSpectres.cs</c>, compiled into both halves) is the Spectre Manager
/// mod's own, so the library, the laying and the raising behave exactly as they do there; the panel is this
/// mod's ImGui window rather than the game's own, and every button sends the same request.
///
/// The panel does nothing of its own: lay, raise, unsummon, forget, favorite and scope are all server-side
/// actions, so the panel sends the request and the state that comes back is what it draws.
/// </summary>
public sealed partial class EssentialToolsClientMod
{
    /// <summary>How many spectres a page of the panel lists.</summary>
    const int SpectrePageSize = 10;
    bool _spectreOpen;
    int _spectrePage;             // which ten of the library this page shows
    bool _spectrePinned;
    string _spectreSearch = "";
    readonly EssentialSpectreAssembler _spectres = new();
    EssentialSpectreState? _spectreState;
    EssentialSpectreInfo? _spectreInfo;
    bool _spectreInfoOpen;           // the info window is up until it is closed
    int _spectreConfirm;              // the library number whose Forget is waiting for a second click
    long _spectreStateAt;             // when the state last arrived, so a stale one is not drawn as fresh

    void LoadSpectres(IClientContext context, IGameServices game)
    {
        context.TrackDisposable(context.Net.On<EssentialSpectreState>(
            state => OnGameThread(() =>
            {
                if (_spectres.Add(state) is { } whole)
                {
                    _spectreState = whole;
                    _spectreStateAt = Environment.TickCount64;
                    // The server can ask for the panel to open (/spectres panel).
                    if (whole.OpenPanel) _spectreOpen = true;
                }
            }), EssentialSpectreProtocol.StateType));
        context.TrackDisposable(context.Net.On<EssentialSpectreInfo>(
            info => OnGameThread(() => { _spectreInfo = info; _spectreInfoOpen = true; }),
            EssentialSpectreProtocol.InfoType));
        context.TrackDisposable(game.Input.Keybinds.Register(
            EssentialSpectreProtocol.ToggleKeybindId, "Essential Tools: show or hide the spectre panel",
            KeyChord.FromKey(0x4C),                     // VK_L
            () => context.Scheduler.RunOnGameThread(() => { if (GuardKey(BoundKey(EssentialSpectreProtocol.ToggleKeybindId, 0x4C))) _spectreOpen = !_spectreOpen; }),
            allowWhenTextInputFocused: false, suppressGameInput: true));
    }

    /// <summary>One button's request. The server answers with the state again, so nothing is drawn locally.</summary>
    void Spectre(string action, int number = 0, uint id = 0, uint replace = 0, string value = "", string variety = "")
    {
        if (_context is not { } ctx) return;
        try
        {
            ctx.Net.Send(new EssentialSpectreRequest(action, number, id, replace, value, variety),
                EssentialSpectreProtocol.ReqType);
        }
        catch (Exception e) { Crash($"spectres {action}", e); }
    }

    void DrawSpectres(IOverlayDraw ui)
    {
        try
        {
            if (!_spectreOpen) return;
            bool open = true;
            var flags = OverlayWindowFlags.NoCollapse
                | (_spectrePinned ? OverlayWindowFlags.NoMove : OverlayWindowFlags.None);
            if (!ui.BeginWindow("Spectres###lece_essentialtools_spectres", ref open, flags))
            {
                _spectreOpen = false;
                ui.EndWindow();
                SavePin();
                return;
            }

            // A connection's state is asked for when the window opens: the server pushes it from then on. Once a second
            // while it is open, so a re-connect or a server reload is picked up.
            if (_spectreState is null || Environment.TickCount64 - _spectreStateAt > 1000)
            {
                _spectreStateAt = Environment.TickCount64;
                Spectre(EssentialSpectreProtocol.List);
            }

            var state = _spectreState;
            if (state is null)
            {
                ui.TextDisabled("Waiting for the spectre library (the server half answers every button).");
                ui.EndWindow();
                return;
            }

            // The scope, the search and the refresh.
            if (ui.RadioButton("This character##scope", !state.Shared)) Spectre(EssentialSpectreProtocol.Scope, value: "character");
            ui.SameLine();
            if (ui.RadioButton("The account##scope", state.Shared)) Spectre(EssentialSpectreProtocol.Scope, value: "account");
            ui.SameLine();
            ui.SetNextItemWidth(150f * ui.Scale);
            ui.InputText("##spectre_search", ref _spectreSearch, hint: "filter by name", maxLength: 64);
            ui.SameLine();
            if (ui.SmallButton("Refresh")) Spectre(EssentialSpectreProtocol.List);

            // The library, one row per spectre, with the buttons the panel has. Ten rows to a page, and the
            // page buttons go between them.
            var filter = new EssentialSpectreFilter(_spectreSearch);
            var shown = state.Entries.Where(e => filter.Matches(e.Name) || filter.Matches(e.Variety)).ToList();
            int pages = Math.Max(1, (shown.Count + SpectrePageSize - 1) / SpectrePageSize);
            if (_spectrePage >= pages) _spectrePage = pages - 1;
            if (_spectrePage < 0) _spectrePage = 0;
            var page = shown.Skip(_spectrePage * SpectrePageSize).Take(SpectrePageSize).ToList();

            ui.TextDisabled($"Library ({state.Entries.Count}) - raise with your own Raise Spectre gem; L lays a corpse");
            if (pages > 1)
            {
                ui.SameLine();
                ui.BeginDisabled(_spectrePage <= 0);
                if (ui.SmallButton("< Prev")) _spectrePage--;
                ui.EndDisabled();
                ui.SameLine();
                ui.TextDisabled($"{_spectrePage + 1}/{pages}");
                ui.SameLine();
                ui.BeginDisabled(_spectrePage >= pages - 1);
                if (ui.SmallButton("Next >")) _spectrePage++;
                ui.EndDisabled();
            }

            ui.BeginTable("##spectres", 6, OverlayTableFlags.BordersInnerH | OverlayTableFlags.RowBg | OverlayTableFlags.SizingStretchProp);
            {
                ui.TableSetupColumn("#", OverlayTableColumnFlags.WidthFixed, 30f);
                ui.TableSetupColumn("Spectre", OverlayTableColumnFlags.WidthStretch, 3f);
                ui.TableSetupColumn("Spawn", OverlayTableColumnFlags.WidthFixed, 74f);
                ui.TableSetupColumn("Raise", OverlayTableColumnFlags.WidthFixed, 74f);
                ui.TableSetupColumn("Keep", OverlayTableColumnFlags.WidthFixed, 112f);
                ui.TableSetupColumn("Remove", OverlayTableColumnFlags.WidthFixed, 96f);

                foreach (var e in page)
                {
                    ui.TableNextRow(0u, 28f);

                    ui.TableNextColumn();
                    ui.TextColored(0xFFFFD24Au, e.Number.ToString());

                    ui.TableNextColumn();
                    string label = e.Favorite ? $"* {e.Name}" : e.Name;
                    if (e.Item) label += $"  [{e.Stored} stored, {e.Available} free]";
                    ui.Text(label.Length > 60 ? label[..57] + "..." : label);

                    // Lay a spectral corpse at the player's feet: the server refuses while in town or dead.
                    ui.TableNextColumn();
                    if (ui.SmallButton($"Lay##lay{e.Number}")) Spectre(EssentialSpectreProtocol.Lay, e.Number, variety: e.Variety);

                    // Raise it: the mod casts the player's own gem on the corpse, replacing one when at the limit.
                    ui.TableNextColumn();
                    ui.BeginDisabled(!state.CanRaise);
                    if (ui.SmallButton($"Raise##raise{e.Number}")) Spectre(EssentialSpectreProtocol.Raise, e.Number, variety: e.Variety);
                    ui.EndDisabled();

                    // Favorite (listed first) and forget (a second click confirms).
                    ui.TableNextColumn();
                    if (ui.SmallButton(e.Favorite ? $"Unfav##fav{e.Number}" : $"Fav##fav{e.Number}"))
                        Spectre(EssentialSpectreProtocol.Favorite, e.Number, variety: e.Variety);
                    ui.SameLine();
                    if (_spectreConfirm == e.Number)
                    {
                        if (ui.SmallButton($"Sure?##forget{e.Number}"))
                        {
                            Spectre(EssentialSpectreProtocol.Forget, e.Number, variety: e.Variety);
                            _spectreConfirm = 0;
                        }
                    }
                    else if (ui.SmallButton($"Forget##forget{e.Number}")) _spectreConfirm = e.Number;

                    // The info window: the spectre's stats and skills, base and summoned.
                    ui.TableNextColumn();
                    if (ui.SmallButton($"Info##info{e.Number}")) Spectre(EssentialSpectreProtocol.Info, e.Number, variety: e.Variety);
                }
                ui.EndTable();
            }

            // The spectres standing now, each with its own unsummon.
            if (state.Summoned is { Count: > 0 } summoned)
            {
                ui.Separator();
                ui.TextDisabled($"Summoned ({summoned.Count} of {state.Limit}) - Unsummon kills one, as the game does over the limit");
                foreach (var s in summoned)
                {
                    ui.Text(s.Name.Length > 44 ? s.Name[..41] + "..." : s.Name);
                    ui.SameLine();
                    if (ui.SmallButton($"Unsummon##un{s.Id}")) Spectre(EssentialSpectreProtocol.Unsummon, id: s.Id);
                }
            }

            if (state.Message.Length > 0)
            {
                ui.Separator();
                ui.TextDisabled(state.Message);
            }

            ui.Separator();
            { bool was = _spectrePinned; ui.Checkbox("Pin", ref _spectrePinned); if (_spectrePinned != was) SavePin(); }
            ui.SameLine();
            ui.TextDisabled("L opens or hides");
            ui.SameLine();
            if (ui.Button("Close", 70, 0)) _spectreOpen = false;

            ui.EndWindow();

            // The info window: the last spectre asked about, with the Base and Summoned columns.
            DrawSpectreInfo(ui);
        }
        catch (Exception e) { Crash("spectre panel render", e); }
    }

    void DrawSpectreInfo(IOverlayDraw ui)
    {
        var info = _spectreInfo;
        if (info is null || !_spectreInfoOpen) return;
        bool open = true;
        if (!ui.BeginWindow($"{info.Title}###lece_essentialtools_spectre_info", ref open, OverlayWindowFlags.NoCollapse))
        {
            _spectreInfoOpen = false;
            _spectreInfo = null;
            ui.EndWindow();
            return;
        }
        ui.TextDisabled(info.Subtitle);
        ui.Separator();
        if (info.Stats.Count > 0)
        {
            ui.Text("Stats");
            ui.BeginTable("##spectre_stats", 3, OverlayTableFlags.BordersInnerH | OverlayTableFlags.RowBg | OverlayTableFlags.SizingStretchProp);
            {
                ui.TableSetupColumn("Stat", OverlayTableColumnFlags.WidthStretch, 2f);
                ui.TableSetupColumn("Base", OverlayTableColumnFlags.WidthFixed, 90f);
                ui.TableSetupColumn("Summoned", OverlayTableColumnFlags.WidthFixed, 90f);
                foreach (var row in info.Stats)
                {
                    ui.TableNextRow(0u, 22f);
                    ui.TableNextColumn();
                    ui.TextDisabled(row.Heading ? row.Name.ToUpperInvariant() : row.Name);
                    ui.TableNextColumn();
                    ui.Text(row.Base);
                    ui.TableNextColumn();
                    ui.Text(row.Summoned);
                }
                ui.EndTable();
            }
        }
        if (info.Skills.Count > 0)
        {
            ui.Separator();
            ui.Text("Skills");
            ui.BeginTable("##spectre_skills", 3, OverlayTableFlags.BordersInnerH | OverlayTableFlags.RowBg | OverlayTableFlags.SizingStretchProp);
            {
                ui.TableSetupColumn("Skill", OverlayTableColumnFlags.WidthStretch, 2f);
                ui.TableSetupColumn("Base", OverlayTableColumnFlags.WidthFixed, 90f);
                ui.TableSetupColumn("Summoned", OverlayTableColumnFlags.WidthFixed, 90f);
                foreach (var row in info.Skills)
                {
                    ui.TableNextRow(0u, 22f);
                    ui.TableNextColumn();
                    ui.TextDisabled(row.Heading ? row.Name.ToUpperInvariant() : row.Name);
                    ui.TableNextColumn();
                    ui.Text(row.Base);
                    ui.TableNextColumn();
                    ui.Text(row.Summoned);
                }
                ui.EndTable();
            }
        }
        if (info.Modifiers.Count > 0)
        {
            ui.Separator();
            ui.Text("Modifiers");
            foreach (var line in info.Modifiers) ui.TextDisabled(line);
        }
        if (info.Note.Length > 0)
        {
            ui.Separator();
            ui.TextDisabled(info.Note);
        }
        ui.Separator();
        if (ui.Button("Close", 80, 0)) { _spectreInfoOpen = false; _spectreInfo = null; }
        _spectreInfoOpen = open;
        ui.EndWindow();
    }
}