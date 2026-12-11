using System.IO;
using System.IO.Compression;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Mods.EssentialTools.Client;

/// <summary>
/// LECE client half of <c>Essential Tools</c>: a key, a toolbar button, a Dear ImGui panel, a minimap and a currency
/// tracker, plus the Flask Master panel that the sort panel's own button invokes (see EssentialToolsFlask.cs).
///
/// All four windows are drawn by LECE on the game's own ImGui canvas (<c>IOverlayService.RegisterRenderer</c>) -
/// the game's renderer and its input, not an injected one - and each keeps running with <c>drawWhenHidden</c>, so
/// a key or the title bar shows or hides them and each pins independently.
///
/// The currency tracker deliberately reads the SDK's own inventory (IInventoryService) rather than a bridge, and
/// travelling sends the game's own /tp, so there is no new protocol to desync. Every other control sends a chat
/// line, which is the same command the typing path uses.
/// </summary>
public sealed partial class EssentialToolsClientMod : IClientMod
{
    // Bare keys, no modifier. None is one of the game's own default binds, and allowWhenTextInputFocused is
    // false so typing in chat never triggers a command key.
    const string SortInvKeybindId = "essentialtools_sort_inventory";
    const string SortStashKeybindId = "essentialtools_sort_stash";
    const string HudKeybindId = "essentialtools_hud";
    const string PinKeybindId = "essentialtools_pin";
    const string MapKeybindId = "essentialtools_map";
    const int SortInventoryKey = 0x59;   // VK_Y
    const int SortStashKey = 0x4A;       // VK_J
    const int HudKey = 0x47;             // VK_G
    const int PinKey = 0x50;             // VK_P
    const int MapKey = 0x4D;             // VK_M

    // ',' toggles the panel the way the overlay mod's Insert does: one key, the window goes away and comes
    // back. It is a second binding for the same switch, so either key works.
    const string PanelToggleKeybindId = "essentialtools_panel_toggle";
    const int PanelToggleKey = 0xBC;     // VK_OEM_COMMA

    // '.' toggles the Flask Master panel, the other half of this mod (see EssentialToolsFlask.cs).
    const string FlaskKeybindId = "essentialtools_flask_panel";
    const int FlaskKey = 0xBE;           // VK_OEM_PERIOD

    // The toolbar's own buttons are small; the tooltip carries the explanation.
    const int ToolbarOrder = 10;
    const float ToolbarWidth = 34, ToolbarHeight = 22, ToolbarSpacing = 6;

    // C→S chat input, the message the client sends for a typed line.
    const ushort ChatOpcode = 0x0015;

    // ImGui packs colour as A<<24 | B<<16 | G<<8 | R.
    const uint Walkable = 0u;            // transparent on floor
    const uint Blocked = 0x50FFFFFFu;    // pale grey on not-floor
    const uint MonsterTint = 0xFF3030FFu; // red
    const uint OtherTint = 0xFFFFC040u;  // amber

    // The main inventory and the expanded one, as inventory ids (row + 1).
    static readonly uint[] TrackedInventories = [1, 85];

    IClientContext? _context;
    ISlotAttachment? _button;

    // The panel.
    bool _hudOpen;                // hidden to begin with: the keys strip says how to bring it back
    bool _pinned;               // NoMove. Off to begin with: a window you cannot drag is a window you cannot place.
    bool _autoPick = false;     // the auto-pickup checkbox: on while it is checked
    int _autoPickRadius = 30;   // 1..100, the radius it picks up inside
    bool _autoPickGold = true;  // whether gold is picked up at all
    int _goldRadius = 30;       // 1..100, gold gets its own radius
    string _tabs = "";          // the text box: stash tab names, comma separated

    // The minimap: its own window, so it pins and hides independently of the panel. The walkability arrives
    // over the bridge exactly as the overlay mod's does — the server sends the whole area's grid, one bit per
    // cell, deflated and base64'd, in chunks; the client reassembles it into a texture and draws that.
    bool _mapOpen = true;
    bool _mapPinned;
    bool _mapFollow = true;     // keep the player centred
    bool _mapEntities = true;   // show entity pointers
    bool _mapTileGrid = true;   // the 23-cell tile grid
    OverlayTextureHandle _mapTex;
    ushort _mapHash;
    uint _mapSeed;
    ushort _mapReqHash;
    uint _mapReqSeed;
    ushort _mapChunkHash;
    uint _mapChunkSeed;
    int _mapChunkCount;
    string _mapAreaId = "";
    int _mapGridW, _mapGridH, _mapSpawnX, _mapSpawnY;
    readonly Dictionary<int, string> _mapChunks = [];
    IReadOnlyList<EssentialToolsMarker> _mapMarkers = [];
    bool _mapSizedOnce;            // the map's first size and position, so a later drag sticks
    long _mapDrawnAt;            // the last time the drawn box was logged
    float _mapZoom = 3f;
    float _mapPanX, _mapPanY;
    float _mapCanvasW = 620f, _mapCanvasH = 360f;

    // The pickup toasts: each pickup is one line at the bottom-left, and leaves five seconds after it landed.
    bool _trackOn;
    bool _trackPrimed;          // the first snapshot that has items only sets the baseline, so nothing owned counts
    long _lastTrackScan;        // the last pass over the inventory
    readonly Dictionary<uint, int> _trackBaseline = [];   // item id -> stack count at the baseline

    string? _stateFile;
    string? _crashLog;

    public void Load(IClientContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        IGameServices game = context.Game;
        _stateFile = Path.Combine(context.ModDataDirectory, "window.json");
        _crashLog = Path.Combine(context.ModDataDirectory, "crash.log");
        LoadPin();

        // Keys: Y sorts the inventory, J sorts the stash, G and , show or hide the panel, P pins it, M the minimap,
        // . the flasks, L the spectres, K the shrines. None of them fires while the chat box has focus, so
        // typing a command or a message never toggles a window. The sort keys do not suppress the game's own
        // input either, because blocking them left the client's input system mid-drag, and the inventory
        // stopped answering clicks after a sort by key (the toolbar button, which sends the same command
        // without touching a keybind, never did).
        context.TrackDisposable(game.Input.Keybinds.Register(
            SortInvKeybindId, "Essential Tools: sort your inventory",
            KeyChord.FromKey(SortInventoryKey),
            () => context.Scheduler.RunOnGameThread(() => { if (GuardKey(BoundKey(SortInvKeybindId, SortInventoryKey))) Ask("/sort inventory"); }),
            allowWhenTextInputFocused: false, suppressGameInput: false));
        context.TrackDisposable(game.Input.Keybinds.Register(
            SortStashKeybindId, "Essential Tools: sort every open stash tab",
            KeyChord.FromKey(SortStashKey),
            () => context.Scheduler.RunOnGameThread(() => { if (GuardKey(BoundKey(SortStashKeybindId, SortStashKey))) Ask("/sort stash"); }),
            allowWhenTextInputFocused: false, suppressGameInput: false));
        context.TrackDisposable(game.Input.Keybinds.Register(
            HudKeybindId, "Essential Tools: show or hide the panel",
            KeyChord.FromKey(HudKey),
            () => context.Scheduler.RunOnGameThread(() => { if (GuardKey(BoundKey(HudKeybindId, HudKey))) _hudOpen = !_hudOpen; }),
            allowWhenTextInputFocused: false, suppressGameInput: true));
        context.TrackDisposable(game.Input.Keybinds.Register(
            PinKeybindId, "Essential Tools: pin or unpin the panel",
            KeyChord.FromKey(PinKey),
            () => context.Scheduler.RunOnGameThread(() => { if (GuardKey(BoundKey(PinKeybindId, PinKey))) { _pinned = !_pinned; SavePin(); } }),
            allowWhenTextInputFocused: false, suppressGameInput: true));
        context.TrackDisposable(game.Input.Keybinds.Register(
            MapKeybindId, "Essential Tools: show or hide the minimap",
            KeyChord.FromKey(MapKey),
            () => context.Scheduler.RunOnGameThread(() => { if (GuardKey(BoundKey(MapKeybindId, MapKey))) _mapOpen = !_mapOpen; }),
            allowWhenTextInputFocused: false, suppressGameInput: true));
        context.TrackDisposable(game.Input.Keybinds.Register(
            PanelToggleKeybindId, "Essential Tools: show or hide the panel (the overlay's Insert, on ,)",
            KeyChord.FromKey(PanelToggleKey),
            () => context.Scheduler.RunOnGameThread(() => { if (GuardKey(BoundKey(PanelToggleKeybindId, PanelToggleKey))) _hudOpen = !_hudOpen; }),
            allowWhenTextInputFocused: false, suppressGameInput: true));
        context.TrackDisposable(game.Input.Keybinds.Register(
            FlaskKeybindId, "Flask Master: show or hide the flask panel",
            KeyChord.FromKey(FlaskKey),
            () => context.Scheduler.RunOnGameThread(() => { if (GuardKey(BoundKey(FlaskKeybindId, FlaskKey))) _flaskOpen = !_flaskOpen; }),
            allowWhenTextInputFocused: false, suppressGameInput: true));
        _button = game.Screens.RegisterSlotButton(
            ScreenSlot.InventoryToolbar, "essentialtools", "Sort",
            () => context.Scheduler.RunOnGameThread(() =>
            {
                // With the panel hidden there is nothing to click, so the toolbar button brings it back instead.
                if (_hudOpen) Ask("/sort"); else { _hudOpen = true; SavePin(); }
            }),
            new SlotAttachmentOptions(ToolbarOrder, ToolbarWidth, ToolbarHeight, ToolbarSpacing,
                "Essential Tools: sort everything, or open the panel when it is hidden"));
        context.TrackDisposable(_button);

        // The tracker reads the inventory once per frame while it is on, and the flasks read the belt.
        game.Lifecycle.Frame += _ =>
        {
            // The pickup toasts: one pass every tenth of a second is plenty, and keeps the per-frame cost
            // at zero when they are off.
            if (_trackOn && _context is { } ctx && Environment.TickCount64 - _lastTrackScan >= 100)
            {
                _lastTrackScan = Environment.TickCount64;
                TrackInventory(ctx);
            }
            OnFrame(_);
        };
        context.TrackDisposable(context.Net.On<EssentialToolsMinimapChunk>(
            chunk => OnGameThread(() => OnMinimapChunk(chunk)), EssentialToolsProtocol.MinimapChunkType));
        game.Lifecycle.AreaEntered += _ => OnGameThread(RequestMinimap);

        // The six windows. drawWhenHidden keeps each live, so a key can bring it back.
        game.Overlay.RegisterRenderer("essentialtools.hud", Draw, priority: 10, drawWhenHidden: true);
        game.Overlay.RegisterRenderer("essentialtools.flask", DrawFlask, priority: 8, drawWhenHidden: true);
        game.Overlay.RegisterRenderer("essentialtools.map", DrawMap, priority: 5, drawWhenHidden: true);
        game.Overlay.RegisterRenderer("essentialtools.shrines", DrawShrines, priority: 4, drawWhenHidden: true);
        game.Overlay.RegisterRenderer("essentialtools.auras", DrawAuras, priority: 3, drawWhenHidden: true);
        game.Overlay.RegisterRenderer("essentialtools.spectres", DrawSpectres, priority: 3, drawWhenHidden: true);
        LoadHints(context, game);
        LoadFlask();
        LoadSpectres(context, game);
        LoadShrines(context, game);
        LoadAuras(context);
        LoadCharges(context);
        LoadToasts(context, game);
        context.Logger.Info("Essential Tools client half loaded (Y inventory, J stash, G/, panel, P pin, M minimap, . flasks, L spectres, K shrines, O auras).");
    }

    public void Unload()
    {
        // Everything registered goes through the context, which releases it on unload.
        _button = null;
        _context = null;
    }

    // ---- the panel ------------------------------------------------------------------------------------

    /// <summary>LECE rolls a renderer back and can disable the mod when one throws, so every window is drawn
    /// through a guard: a fault is logged and the window is left alone rather than taken away.</summary>
    void Draw(IOverlayDraw ui)
    {
        try { DrawCore(ui); }
        catch (Exception e) { _context?.Logger.Warn($"panel render failed (left open): {e.Message}"); }
    }

    void DrawMap(IOverlayDraw ui)
    {
        try { DrawMapCore(ui); }
        catch (Exception e) { _context?.Logger.Warn($"minimap render failed (left open): {e.Message}"); }
    }

    void DrawCore(IOverlayDraw ui)
    {
        // Hidden means nothing is emitted at all: LECE writes the window command whatever the open flag says,
        // so calling BeginWindow while hidden leaves an empty shell on screen — the window you thought you
        // closed. The overlay mod hides the same way, by not drawing the window any more.
        if (!_hudOpen) return;

        bool open = true;
        // Pinned means NoMove: the window cannot be dragged, so it stays exactly where it was put.
        var flags = OverlayWindowFlags.NoCollapse | (_pinned ? OverlayWindowFlags.NoMove : OverlayWindowFlags.None);
        if (!ui.BeginWindow("Auto Sort###lece_essentialtools", ref open, flags))
        {
            // The title bar's X: it is reported by the close event, and is remembered here so the next frame
            // emits nothing. This frame's shell is the last thing drawn.
            _hudOpen = false;
            ui.EndWindow();
            SavePin();
            return;
        }

        // What a new character does first, in order: the panel says it, so nobody has to be told.
        ui.TextDisabled("New here? Open this panel with G. Then, in order:");
        ui.BulletText("Y sorts your inventory, J sorts an open stash tab");
        ui.BulletText(". opens the flask panel, L the spectres, K the shrines, O the auras");
        ui.BulletText("Run a shrine (K) or hold charges (below) before you start a map");
        ui.BulletText("Every key can be changed in the Keys block below");
        ui.Separator();

        if (ui.Button("Sort inventory", 180, 0)) Ask("/sort inventory");
        ui.SameLine();
        ui.TextDisabled("Y");
        if (ui.Button("Sort stash", 180, 0)) Ask("/sort stash");
        ui.SameLine();
        ui.TextDisabled("J");
        if (ui.Button("Sort everything", 180, 0)) Ask("/sort");
        ui.Separator();

        ui.Text("Stash tabs by name, comma separated:");
        ui.InputText("##tabs", ref _tabs, hint: "Currency, Maps, Fragments", maxLength: 512);
        ui.BeginDisabled(_tabs.Trim().Length == 0);
        if (ui.Button("Sort these tabs", 180, 0)) Ask($"/sort stash {_tabs.Trim()}");
        ui.EndDisabled();
        ui.Separator();

        // Auto pickup: on while the box is checked, and its own radius. Gold is a separate choice with its own
        // radius, because the two need different answers.
        if (ui.Checkbox("Auto pickup", ref _autoPick))
        {
            Ask(_autoPick ? "/autopick on " + _autoPickRadius : "/autopick off");
            SavePin();
        }
        ui.BeginDisabled(!_autoPick);
        ui.SliderInt("Radius", ref _autoPickRadius, 1, 100, "%d cells");
        { bool was = _autoPickGold; ui.Checkbox("Pick up gold", ref _autoPickGold); if (_autoPickGold != was) SavePin(); }
        ui.SameLine();
        ui.TextDisabled("(its own radius)");
        ui.SliderInt("Gold radius", ref _goldRadius, 1, 100, "%d cells");
        ui.EndDisabled();

        // The server only needs telling when something actually changed: it keeps its own per-connection state.
        if (_autoPick && ui.Button("Apply auto pickup", 180, 0))
            Ask($"/autopick on {_autoPickRadius}" + (_autoPickGold ? $" gold on {_goldRadius}" : " gold off"));
        ui.Separator();

        if (ui.Button("Unequip all", 180, 0)) Ask("/unequip");
        ui.SameLine();
        ui.TextDisabled("into your inventory");
        if (ui.Button("Destroy inventory", 180, 0)) Ask("/destroy");
        ui.SameLine();
        ui.TextDisabled("asks twice - it cannot be undone");
        if (ui.Button(_pinned ? "Unpin window" : "Pin window", 180, 0)) { _pinned = !_pinned; SavePin(); }

        // The three feature buttons, together: flasks, spectres, shrines.
        ui.Separator();
        if (ui.Button("Flask Master", 180, 0)) _flaskOpen = !_flaskOpen;
        ui.SameLine();
        ui.TextDisabled("auto flasks, FPS and CPU - opens the flask panel (.)");
        if (ui.Button("Spectres", 180, 0)) _spectreOpen = !_spectreOpen;
        ui.SameLine();
        ui.TextDisabled("the spectre library: lay, raise, unsummon (L)");
        if (ui.Button("Shrines", 180, 0)) _shrineOpen = !_shrineOpen;
        ui.SameLine();
        ui.TextDisabled("the shrine effects: run one on yourself for a while (K)");
        if (ui.Button("Auras", 180, 0)) _auraOpen = !_auraOpen;
        ui.SameLine();
        ui.TextDisabled("aura toggles at a gem level, no reservation (O)");

        // The charges: endurance, frenzy and power, each its own box, count, duration and for-ever box.
        ui.SeparatorText("Charges");
        DrawCharges(ui);

        // The keys: click a bind, press the key, done. Reset puts it back.
        ui.Separator();
        ui.TextDisabled("Toggle keys - click one, press the new key (Esc cancels):");
        foreach (var bind in ToggleBinds)
        {
            DrawBindRow(ui, bind);
        }

        // The other two windows, and the tracker's switch.
        ui.Separator();
        if (ui.Checkbox("Minimap", ref _mapOpen)) SavePin();
        ui.SameLine();
        { bool was = _mapPinned; ui.Checkbox("Pin minimap", ref _mapPinned); if (_mapPinned != was) SavePin(); }
        ui.SameLine();
        ui.TextDisabled("M");
        if (ui.Checkbox("Pickup toasts", ref _trackOn))
        {
            // Turning it on starts from the inventory as it is now: what is already owned never counts, and
            // the first snapshot that has items in it sets the baseline.
            if (_trackOn) { _trackPrimed = false; _trackBaseline.Clear(); }
            SavePin();
        }
        ui.SameLine();
        ui.TextDisabled("each pickup is a line at the bottom-left");
        DrawToastLife(ui);
        { bool was = _hintsOn; ui.Checkbox("Keys strip", ref _hintsOn); if (_hintsOn != was) SavePin(); }

        ui.EndWindow();
    }

    // ---- the minimap ---------------------------------------------------------------------------------

    /// <summary>The minimap: its own window, drawn from the SDK's own terrain snapshot as a table of coloured
    /// cells with a chip per entity — the SDK has no line or rectangle primitives, and this is the same
    /// vocabulary the overlay mod draws its own grids with. Clicking a cell travels there.</summary>
    /// <summary>Runs on the game thread; every UI touch and every network callback goes through this.</summary>
    void OnGameThread(Action action) => _context?.Scheduler.RunOnGameThread(action);

    /// <summary>Asks the server half for the walkability of the area the player is in.</summary>
    void RequestMinimap()
    {
        if (_context is not { } ctx) return;
        _mapReqHash = ctx.Game.Lifecycle.CurrentArea?.Hash16 ?? 0;
        _mapReqSeed = ctx.Game.Lifecycle.CurrentArea?.AreaSeed ?? 0;
        _mapChunks.Clear();
        _mapChunkCount = 0;
        try { ctx.Net.Send(new EssentialToolsMinimapReq(_mapReqHash), EssentialToolsProtocol.MinimapReqType); }
        catch (Exception e) { Crash($"minimap request", e); }
    }

    /// <summary>One chunk of the area's grid. The chunks are reassembled, inflated, and turned into a texture:
    /// the overlay mod's exact decode, so a grid that renders there renders here.</summary>
    void OnMinimapChunk(EssentialToolsMinimapChunk chunk)
    {
        if (chunk.ChunkCount <= 0 || chunk.ChunkCount > 128 || chunk.ChunkIndex < 0 || chunk.ChunkIndex >= chunk.ChunkCount)
            return;
        if (chunk.ChunkIndex == 0)
        {
            _mapChunks.Clear();
            _mapChunkHash = chunk.AreaHash;
            _mapChunkSeed = chunk.AreaSeed;
            _mapChunkCount = chunk.ChunkCount;
            _mapMarkers = chunk.Markers;
        }
        else if (_mapChunkCount == 0 || chunk.AreaHash != _mapChunkHash || chunk.AreaSeed != _mapChunkSeed
                 || chunk.ChunkCount != _mapChunkCount)
        {
            return;
        }
        _mapChunks[chunk.ChunkIndex] = chunk.DataBase64;
        if (_context is { } trace)
            trace.Logger.Info($"minimap chunk {chunk.ChunkIndex + 1}/{chunk.ChunkCount} for {chunk.AreaId} " +
                $"grid {chunk.GridW}x{chunk.GridH} walk={chunk.HasWalkable} chars={chunk.DataBase64.Length} " +
                $"held={_mapChunks.Count}");
        if (_mapChunks.Count < _mapChunkCount || _context is not { } ctx) return;

        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < _mapChunkCount; i++)
            if (_mapChunks.TryGetValue(i, out string? part)) sb.Append(part);
        _mapChunks.Clear();
        _mapChunkCount = 0;

        if (chunk.HasWalkable && (chunk.GridW is <= 0 or > 2048 || chunk.GridH is <= 0 or > 2048))
        {
            ctx.Logger.Warn($"Rejected invalid minimap grid dimensions {chunk.GridW}x{chunk.GridH}.");
            return;
        }

        _mapHash = chunk.AreaHash;
        _mapSeed = chunk.AreaSeed;
        _mapAreaId = chunk.AreaId;
        _mapGridW = Math.Clamp(chunk.GridW, 0, 2048);
        _mapGridH = Math.Clamp(chunk.GridH, 0, 2048);
        _mapSpawnX = chunk.SpawnX;
        _mapSpawnY = chunk.SpawnY;
        ctx.Logger.Info($"minimap accepted {_mapAreaId} {_mapGridW}x{_mapGridH} spawn ({_mapSpawnX},{_mapSpawnY}) " +
            $"walk={chunk.HasWalkable} base64={sb.Length}");

        if (!chunk.HasWalkable || _mapGridW <= 0 || _mapGridH <= 0 || sb.Length == 0)
        {
            if (_mapTex.IsValid) { ctx.Game.Overlay.DestroyTexture(_mapTex); _mapTex = default; }
            return;
        }

        try
        {
            byte[] compressed = Convert.FromBase64String(sb.ToString());
            int bitBytes = (_mapGridW * _mapGridH + 7) / 8;
            byte[] bits = new byte[bitBytes];
            using (var ms = new MemoryStream(compressed))
            using (var ds = new DeflateStream(ms, CompressionMode.Decompress))
            {
                int read = 0;
                while (read < bitBytes)
                {
                    int n = ds.Read(bits, read, bitBytes - read);
                    if (n <= 0) break;
                    read += n;
                }
            }

            // Flip Y on upload so the game's north (+Y) draws toward the top of the canvas.
            int w = _mapGridW, h = _mapGridH;
            byte[] rgba = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                int dstRow = (h - 1 - y) * w * 4;
                int rowBit = y * w;
                for (int x = 0; x < w; x++)
                {
                    int bi = rowBit + x;
                    bool walk = (bits[bi >> 3] & (1 << (bi & 7))) != 0;
                    int o = dstRow + (x * 4);
                    if (walk) { rgba[o] = 58; rgba[o + 1] = 88; rgba[o + 2] = 114; rgba[o + 3] = 255; }
                    else { rgba[o] = 18; rgba[o + 1] = 21; rgba[o + 2] = 27; rgba[o + 3] = 255; }
                }
            }
            _mapTex = ctx.Game.Overlay.CreateOrUpdateTexture((uint)w, (uint)h, rgba, _mapTex);
        }
        catch (Exception e)
        {
            Crash("minimap decode", e);
        }
    }

    /// <summary>The entities over the map, the overlay mod's own taxonomy and colours (OverlayResearchPages.cs:333):
    /// monsters red, NPCs green, a waypoint the accent blue, a transition the gold and everything else the muted
    /// grey, each as a filled circle in its cell.</summary>
    void DrawMapEntities(IOverlayDraw ui, float x0, float y0)
    {
        if (_context is not { } ctx) return;
        foreach (var e in ctx.Game.World.GetEntities(new WorldEntityQuery(MaxResults: 300)))
        {
            float ex = x0 + ((e.GridX + 0.5f) * _mapZoom);
            float ey = y0 + ((_mapGridH - 0.5f - e.GridY) * _mapZoom);
            uint col = e.Kind switch
            {
                WorldEntityKind.Monster => 0xFF3030FFu,      // monsters red
                WorldEntityKind.Npc => 0xFF40FF40u,          // NPCs green
                WorldEntityKind.MinimapIcon => 0xFFFFC000u,  // waypoints and the map's own icons
                WorldEntityKind.AreaTransition => 0xFF40C0FFu, // a transition
                _ => 0xFFC0C0C0u,                            // everything else
            };
            ui.CanvasCircle(ex, ey, e.Kind == WorldEntityKind.Monster ? 4f : 3f, col, true);
        }
    }

    void DrawMapCore(IOverlayDraw ui)
    {
        // Same rule as the panel: hidden emits nothing, so there is no empty shell left behind.
        if (!_mapOpen) return;

        // A resizable window, not an auto-sized one: the window keeps the size it was dragged to and the
        // canvas fills whatever the window holds, so dragging the corner resizes the map.
        var flags = OverlayWindowFlags.NoCollapse
            | (_mapPinned ? OverlayWindowFlags.NoMove : OverlayWindowFlags.None);
        if (_context is { })
        {
            float scale = ui.Scale > 0 ? ui.Scale : 1f;
            // A floor it cannot be dragged under, and the size it appears at the first time it is shown.
            ui.SetNextWindowSizeConstraints(340f * scale, 200f * scale, 2400f, 1600f);
            if (!_mapSizedOnce)
            {
                ui.SetNextWindowSize(700f * scale, 460f * scale, OverlayCond.FirstUseEver);
                _mapSizedOnce = true;
            }
        }

        bool open = true;
        if (!ui.BeginWindow("Minimap###lece_essentialtools_map", ref open, flags))
        {
            _mapOpen = false;
            ui.EndWindow();
            SavePin();
            return;
        }

        // The controls, then the canvas.
        if (ui.Checkbox("Follow", ref _mapFollow)) SavePin();
        ui.SameLine();
        if (ui.Checkbox("Entities", ref _mapEntities)) SavePin();
        ui.SameLine();
        { bool was = _mapTileGrid; ui.Checkbox("Grid", ref _mapTileGrid); if (_mapTileGrid != was) SavePin(); }
        ui.SameLine();
        { bool was = _mapPinned; ui.Checkbox("Pin", ref _mapPinned); if (_mapPinned != was) SavePin(); }
        ui.SameLine();
        ui.SetNextItemWidth(120f * ui.Scale);
        float prevZoom = _mapZoom;
        ui.SliderFloat("Zoom", ref _mapZoom, 0.4f, 8f, "%.1fx");
        if (MathF.Abs(_mapZoom - prevZoom) > 0.0001f && prevZoom > 0.0001f)
        {
            float ratio = _mapZoom / prevZoom;
            _mapPanX *= ratio;
            _mapPanY *= ratio;
        }
        ui.SameLine();
        if (ui.SmallButton("Reload")) RequestMinimap();
        ui.SameLine();
        if (ui.SmallButton("Centre")) { _mapPanX = 0f; _mapPanY = 0f; _mapFollow = true; }

        var local = _context?.Game.World.GetLocalPlayer();
        float focusX = _mapFollow ? local?.GridX ?? _mapSpawnX : _mapSpawnX;
        float focusY = _mapFollow ? local?.GridY ?? _mapSpawnY : _mapSpawnY;

        string meta = _mapGridW > 0
            ? $"{_mapAreaId} ({_mapGridW}x{_mapGridH}) - drag to pan, wheel to zoom, right-click to travel"
            : "Waiting for the server's area layout (Reload).";
        ui.TextDisabled(meta);

        OverlayCanvasInput canvas = ui.BeginCanvas("lece_essentialtools_map", -1f, -1f, 0xFF151515u);
        if (canvas.Width > 0f) _mapCanvasW = canvas.Width;
        if (canvas.Height > 0f) _mapCanvasH = canvas.Height;
        float cw = _mapCanvasW, ch = _mapCanvasH;

        if (canvas.IsHovered && canvas.Wheel != 0f)
        {
            float oldZ = _mapZoom;
            _mapZoom = Math.Clamp(_mapZoom * MathF.Pow(1.15f, canvas.Wheel), 0.4f, 8f);
            float ratio = _mapZoom / oldZ;
            _mapPanX *= ratio;
            _mapPanY *= ratio;
        }
        if (canvas.IsDragging && (canvas.DragDeltaX != 0f || canvas.DragDeltaY != 0f))
        {
            _mapFollow = false;
            _mapPanX += canvas.DragDeltaX;
            _mapPanY += canvas.DragDeltaY;
        }

        if (_mapGridW > 0 && _mapGridH > 0)
        {
            float baseX = _mapFollow
                ? (cw * 0.5f) - ((focusX + 0.5f) * _mapZoom)
                : (cw * 0.5f) - (_mapGridW * 0.5f * _mapZoom) + _mapPanX;
            float baseY = _mapFollow
                ? (ch * 0.5f) - ((_mapGridH - 0.5f - focusY) * _mapZoom)
                : (ch * 0.5f) - (_mapGridH * 0.5f * _mapZoom) + _mapPanY;
            float x0 = baseX, y0 = baseY;
            float x1 = x0 + (_mapGridW * _mapZoom);
            float y1 = y0 + (_mapGridH * _mapZoom);

            // The terrain itself.
            if (_mapTex.IsValid)
            {
                ui.CanvasImage(_mapTex, x0, y0, x1, y1, 0xFFFFFFFFu, 0f, 0f, 1f, 1f);
                if (Environment.TickCount64 - _mapDrawnAt > 1000)
                {
                    _mapDrawnAt = Environment.TickCount64;
                    _context?.Logger.Info($"minimap drawn {_mapAreaId} {_mapGridW}x{_mapGridH} at zoom {_mapZoom:0.0} " +
                        $"follow={_mapFollow} focus ({focusX:0.0},{focusY:0.0}) box ({x0:0.0},{y0:0.0})-({x1:0.0},{y1:0.0}) " +
                        $"canvas {cw:0.0}x{ch:0.0} tex={_mapTex.IsValid}");
                }
            }
            else ui.CanvasRect(x0, y0, x1, y1, 0x60808080u, false, 1f);

            // The 23-cell tile grid, the way the game's own map is divided. Its own checkbox switches it off.
            if (_mapTileGrid && _mapZoom >= 0.8f)
            {
                uint grid = 0x1FFFFFFFu;
                for (int gx = 0; gx <= _mapGridW; gx += 23)
                    ui.CanvasLine(x0 + (gx * _mapZoom), y0, x0 + (gx * _mapZoom), y1, grid, 1f);
                for (int gy = 0; gy <= _mapGridH; gy += 23)
                    ui.CanvasLine(x0, y0 + ((_mapGridH - gy) * _mapZoom), x1, y0 + ((_mapGridH - gy) * _mapZoom), grid, 1f);
            }

            // The entities, drawn by their own function: the overlay mod's taxonomy and colours.
            if (_mapEntities) DrawMapEntities(ui, x0, y0);

            // The player's own position, as the overlay mod draws it: a yellow triangle.
            if (local is { } me)
                ui.CanvasTriangle(x0 + ((me.GridX + 0.5f) * _mapZoom),
                    y0 + ((_mapGridH - 0.5f - me.GridY) * _mapZoom) - 6f,
                    x0 + ((me.GridX + 0.5f) * _mapZoom) - 5f,
                    y0 + ((_mapGridH - 0.5f - me.GridY) * _mapZoom) + 5f,
                    x0 + ((me.GridX + 0.5f) * _mapZoom) + 5f,
                    y0 + ((_mapGridH - 0.5f - me.GridY) * _mapZoom) + 5f,
                    0xFFFFC000u, true);

            // Hovering tells you the cell, and right-clicking travels there through the bridge.
            if (canvas.IsHovered)
            {
                int hx = (int)MathF.Floor((canvas.MouseX - x0) / _mapZoom);
                int hy = _mapGridH - 1 - (int)MathF.Floor((canvas.MouseY - y0) / _mapZoom);
                if (hx >= 0 && hx < _mapGridW && hy >= 0 && hy < _mapGridH)
                {
                    ui.CanvasText(8f, 8f, 0xFFFFFFFFu, $"Cursor: ({hx}, {hy})");
                    if (canvas.RightClicked)
                        _context?.Net.Send(new EssentialToolsTravelAction(0, "tp", hx, hy), EssentialToolsProtocol.TravelActionType);
                }
            }
        }
        else
        {
            ui.CanvasText(16f, 16f, 0x60808080u, "Waiting for server area layout...");
        }
        ui.EndCanvas();
        ui.EndWindow();
        SavePin();
    }

    static string Marker(WorldEntitySnapshot e) => e.Kind switch
    {
        WorldEntityKind.Monster => "M",
        WorldEntityKind.Npc => "N",
        WorldEntityKind.Chest => "C",
        WorldEntityKind.Player => "P",
        WorldEntityKind.WorldItem => "I",
        WorldEntityKind.AreaTransition => "T",
        _ => "."
    };

    // ---- the pickup toasts -----------------------------------------------------------------------------

    /// <summary>What has been picked up: reads the character''s own inventories and counts each increase, so it
    /// works with no bridge and no server change. The first snapshot that actually holds the character''s items
    /// only sets the baseline, so nothing already owned is ever counted.</summary>
    void TrackInventory(IClientContext ctx)
    {
        if (!_trackOn) return;
        ScanInventory(ctx);
    }

    /// <summary>One pass over the main and expanded inventory: every stack that grew since the baseline counts as
    /// picked up, and the amount is the difference. A new item id counts its whole stack.</summary>
    void ScanInventory(IClientContext ctx)
    {
        var inv = ctx.Game.Inventory;
        int seen = 0;
        foreach (uint inventoryId in TrackedInventories)
        {
            foreach (var it in inv.GetInventoryItems(inventoryId))
            {
                seen++;
                int now = (int)it.StackSize;
                if (!_trackPrimed) { _trackBaseline[it.ItemId] = now;
                    continue; }
                if (!_trackBaseline.TryGetValue(it.ItemId, out int before))
                {
                    if (now > 0) Add(it, now);
                    _trackBaseline[it.ItemId] = now;
                }
                else if (now > before)
                {
                    Add(it, now - before);
                    _trackBaseline[it.ItemId] = now;
                }
                else if (now < before)
                {
                    _trackBaseline[it.ItemId] = now;
                }
            }
        }
        // Only what is picked up from now on counts: the baseline is taken from the first snapshot that
        // actually has the character's items in it. An empty inventory is not a baseline — a login or a
        // relogin arrives with everything the character already owns, and that is exactly what must not be
        // counted, so the priming waits for the snapshot instead of treating it as new pickups.
        if (!_trackPrimed && seen > 0) _trackPrimed = true;

        // One line per item, stacked: the same item renews its line and counts up by what was picked up, and a
        // different one starts a new line.
        void Add(HoveredItemInfo item, int amount) =>
            AddToast(item.BaseName, 0xFF40FF40u, item.ItemId.ToString(), amount);
    }

    // ---- state ----------------------------------------------------------------------------------------

    void LoadPin()
    {
        if (_stateFile is null || !File.Exists(_stateFile)) return;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(_stateFile));
            var root = doc.RootElement;
            _pinned = Bool(root, "pinned", _pinned);
            _autoPick = Bool(root, "autoPick", _autoPick);
            _autoPickGold = Bool(root, "gold", _autoPickGold);
            _autoPickRadius = Int(root, "radius", _autoPickRadius, 1, 100);
            _toastSeconds = Int(root, "toastSeconds", _toastSeconds, 1, 30);
            _hintsOn = Bool(root, "hintsOn", _hintsOn);
            _goldRadius = Int(root, "goldRadius", _goldRadius, 1, 100);
            _mapOpen = Bool(root, "mapOpen", _mapOpen);
            _mapPinned = Bool(root, "mapPinned", _mapPinned);
            if (root.TryGetProperty("mapZoom", out var mz) && mz.TryGetSingle(out float z)) _mapZoom = Math.Clamp(z, 0.4f, 8f);
            _mapFollow = Bool(root, "mapFollow", _mapFollow);
            _mapEntities = Bool(root, "mapEntities", _mapEntities);
            _mapTileGrid = Bool(root, "mapTileGrid", _mapTileGrid);
            _trackOn = Bool(root, "trackOn", _trackOn);
        }
        catch (Exception)
        {
            // A corrupt or half-written file keeps the default; the state is a convenience, not something that matters.
        }
    }

    static bool Bool(System.Text.Json.JsonElement root, string name, bool fallback) =>
        root.TryGetProperty(name, out var v)
        && v.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False
            ? v.GetBoolean()
            : fallback;

    static int Int(System.Text.Json.JsonElement root, string name, int fallback, int min, int max) =>
        root.TryGetProperty(name, out var v) && v.TryGetInt32(out var got) ? Math.Clamp(got, min, max) : fallback;

    void SavePin()
    {
        if (_stateFile is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_stateFile)!);
            File.WriteAllText(_stateFile, System.Text.Json.JsonSerializer.Serialize(new
            {
                pinned = _pinned,
                autoPick = _autoPick,
                radius = _autoPickRadius,
                gold = _autoPickGold,
                goldRadius = _goldRadius,
                mapOpen = _mapOpen,
                mapPinned = _mapPinned,
                mapZoom = _mapZoom,
                mapFollow = _mapFollow,
                mapEntities = _mapEntities,
                mapTileGrid = _mapTileGrid,
                trackOn = _trackOn,
                toastSeconds = _toastSeconds,
                hintsOn = _hintsOn
            }));
        }
        catch (Exception)
        {
            // Same reasoning: a failed remember is not worth raising over.
        }
    }

    /// <summary>C→S 0x15's payload: a compact wide string then a trailing u8 0 (Agents/docs/protocol/10-chat-and-commands.md g1).
    /// One byte per code point under 0x80, 0x80 + UTF-16LE up to 0xFFFF, 0xC0 + u32 LE above it.</summary>
    static byte[] ChatWire(string text)
    {
        var w = new List<byte>(text.Length + 4)
        {
            (byte)(text.Length >> 8),
            (byte)text.Length
        };
        foreach (char c in text)
        {
            if (c < 0x80)
            {
                w.Add((byte)c);
            }
            else if (c < 0x10000)
            {
                w.Add(0x80);
                w.Add((byte)(c & 0xff));
                w.Add((byte)(c >> 8));
            }
            else
            {
                w.Add(0xC0);
                w.Add((byte)c);
                w.Add((byte)(c >> 8));
                w.Add(0);
                w.Add(0);
            }
        }
        w.Add(0);   // the u8 every capture has at the end
        return w.ToArray();
    }

    // When a bridge send last failed: outside an instance the shim refuses the packet, and retrying that on
    // every frame wrote a 25 MB crash log in two hours. One refusal is written down and tried again five
    // seconds later, so the panel simply says it is waiting instead.
    long _bridgeFailedAt;

    /// <summary>Whether the mod's bridge can be spoken to: the same handshake the minimap's, the spectres' and
    /// the shrines' requests are gated on. Outside an instance (the menu, the login screen) it cannot.</summary>
    bool BridgeReady() => _context is { } ctx && ctx.Net is { IsHandshakeComplete: true };

    /// <summary>Sends over the mod's bridge with a backoff. A refused send is one line in the crash log, not one
    /// per frame, and the next attempt is five seconds later.</summary>
    void BridgeSend(string what, Action send)
    {
        if (!BridgeReady()) return;
        long now = Environment.TickCount64;
        if (_bridgeFailedAt != 0 && now - _bridgeFailedAt < 5000) return;
        try
        {
            send();
            _bridgeFailedAt = 0;
        }
        catch (Exception e)
        {
            _bridgeFailedAt = now;
            Crash(what, e);
        }
    }

    /// <summary>Appends a crash line to the mod's own folder. LECE's log scrolls, and a renderer fault can take the
    /// window with it, so anything that goes wrong also lands on disk with the time, what it was doing and the
    /// stack trace — that is what makes a client-only failure diagnosable after the fact.</summary>
    void Crash(string what, Exception e)
    {
        try
        {
            if (_crashLog is null) return;
            Directory.CreateDirectory(Path.GetDirectoryName(_crashLog)!);
            File.AppendAllText(_crashLog,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] essentialtools: {what} failed: {e.GetType().Name}: {e.Message}\r\n{e.StackTrace}\r\n\r\n");
        }
        catch (Exception)
        {
            // A crash log that cannot be written must not itself crash the mod.
        }
    }

    /// <summary>Sends the command; the server's own reply lands in chat where a typed command would put it.
    /// Chat.SendLine is a native shim call and returns ErrNotSupportedOnPlatform on some builds, and a throw
    /// from a renderer gets the whole window rolled back and the mod disabled — so this never throws, and falls
    /// back to a local line so the click at least answers.</summary>
    void Ask(string command)
    {
        if (_context is not { } context) return;
        try
        {
            // The raw channel is the send that works on this build: Chat.SendLine is a native shim call that
            // returns ErrNotSupportedOnPlatform here, and 0x15 over the connection is exactly what typing sends.
            if (context.Net is { IsHandshakeComplete: true } net)
                net.SendRaw(ChatOpcode, ChatWire(command));
            else
                context.Game.Chat.SendLine(command);
        }
        catch (Exception e)
        {
            try { context.Game.Chat.AddLocalMessage("Auto Sort", command, 0xFFFFFFFFu); }
            catch (Exception) { /* nothing left to try; the log line below is the last resort */ }
            context.Logger.Warn($"could not send '{command}' through chat; it was echoed locally.");
            Crash($"send '{command}' through chat", e);
        }
    }
}