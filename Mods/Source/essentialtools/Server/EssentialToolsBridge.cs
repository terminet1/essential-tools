using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using GameServer.Core.Protocol.Instance;

namespace LocalExile.Mods.EssentialTools;

/// <summary>
/// The essentialtools half of the LECE <c>HostRuleset</c> (<c>0xA0</c>) <c>NMOD</c> envelope transport: the same framing the
/// overlay mod uses, so a client that speaks one speaks both. Encode/decode and the JSON helpers are the
/// envelope's own; the payload types are <see cref="EssentialToolsProtocol"/>'s.
///
/// Sends are gated on the client's <c>ClientHandshake</c>, so a client without the plugin never receives
/// <c>0x02C9</c> traffic.
/// </summary>
public sealed class EssentialToolsBridge
{
    sealed class ClientStatus
    {
        public bool HasPlugin;
    }

    readonly ConditionalWeakTable<Player, ClientStatus> _clients = new();
    readonly Dictionary<(ushort Hash, uint Seed, int W, int H), string> _gridCache = [];
    readonly Queue<(ushort Hash, uint Seed, int W, int H)> _gridOrder = new();
    readonly object _gridGate = new();
    // When each player was last sent a grid, so a re-request does not re-pack a whole area's walkability.
    readonly Dictionary<Player, (ushort Hash, uint Seed, long At)> _gridSeen = new(ReferenceEqualityComparer.Instance);

    /// <summary>The largest grid either side agrees on: the client refuses a dimension over this.</summary>
    public const int MaxGridDim = 2048;
    Action<string>? _log;
    int _readyCount;
    long _sequence;

    public int ReadyClientCount => Volatile.Read(ref _readyCount);

    public void SetLogger(Action<string>? log) => _log = log;

    public bool IsPluginReady(Player player) => _clients.TryGetValue(player, out var s) && s.HasPlugin;

    public void Remove(Player player)
    {
        if (_clients.TryGetValue(player, out var s) && s.HasPlugin) { s.HasPlugin = false; Interlocked.Decrement(ref _readyCount); }
        _clients.Remove(player);
    }

    public void Clear() { _clients.Clear(); Interlocked.Exchange(ref _readyCount, 0); }

    void MarkReady(Player player, bool ready)
    {
        ClientStatus status = _clients.GetOrCreateValue(player);
        if (status.HasPlugin == ready) return;
        status.HasPlugin = ready;
        if (ready) Interlocked.Increment(ref _readyCount); else Interlocked.Decrement(ref _readyCount);
    }

    /// <summary>One C→S ruleset action. Returns true when this mod consumed it.</summary>
    public async Task<bool> TryHandleAsync(Player player, byte[] message, Func<Player, string, string, Task<bool>> onMessage)
    {
        byte row;
        byte[] payload;
        try { (row, payload) = InstanceRulesets.ReadAction(message); }
        catch (InvalidDataException) { return false; }

        if (row != EssentialToolsProtocol.HostRulesetId) return false;
        if (!TryDecode(payload, out string channel, out string type, out string json)) return false;

        if (string.Equals(channel, EssentialToolsProtocol.SystemChannel, StringComparison.Ordinal)
            && string.Equals(type, EssentialToolsProtocol.ClientHandshakeType, StringComparison.Ordinal))
        {
            // The handshake names the installed mods; only mark this one ready when it is named.
            bool ready = NamesThisMod(json);
            bool first = ready && !IsPluginReady(player);
            MarkReady(player, ready);
            // The moment this mod is known, say so: the client half answers with the "connected" line it shows
            // (the overlay mod's own hello), and the panels that ride the bridge refresh from there.
            if (first) await SayHelloAsync(player).ConfigureAwait(false);
            return false;   // let another dual-side mod see the handshake too
        }

        if (!string.Equals(channel, EssentialToolsProtocol.ChannelName, StringComparison.Ordinal)) return false;

        MarkReady(player, true);
        return await onMessage(player, type, json).ConfigureAwait(false);
    }

    static bool NamesThisMod(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty("installedMods", out var mods)
                && !doc.RootElement.TryGetProperty("mods", out mods)) return false;
            if (mods.ValueKind != JsonValueKind.Array) return false;
            foreach (var entry in mods.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Object
                    && entry.TryGetProperty("id", out var id)
                    && id.ValueKind == JsonValueKind.String
                    && string.Equals(id.GetString(), EssentialToolsProtocol.ModId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>The mod's version, as the hello says it: the mod's own manifest, or the assembly's.</summary>
    public string ModVersion { get; set; } = EssentialToolsProtocol.ModId;

    /// <summary>The hello: this mod is here, the bridge is up. It is what the client half shows as the
    /// "connected to the bridge" line, and its cue to ask for the state the panels ride.</summary>
    public Task SayHelloAsync(Player player) => SendAsync(player, EssentialToolsProtocol.HelloAckType, w =>
    {
        w.WriteStartObject();
        w.WriteString("mod", EssentialToolsProtocol.ModId);
        w.WriteString("modVersion", ModVersion);
        w.WriteString("serverVersion", ModVersion);
        w.WriteEndObject();
    }, "0x02c9 essentialtools hello");

    public Task SendAsync(Player player, string messageType, Action<Utf8JsonWriter> writePayload, string? label = null)
    {
        if (player.Closed || player.LeavingArea || !IsPluginReady(player)) return Task.CompletedTask;
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buffer)) writePayload(w);
        string json = Encoding.UTF8.GetString(buffer.WrittenSpan);
        long seq = Interlocked.Increment(ref _sequence);
        byte[] envelope = Encode(EssentialToolsProtocol.ChannelName, messageType, json, seq);
        if (envelope.Length > 65_500)
        {
            _log?.Invoke($"Dropped oversized {messageType} frame ({envelope.Length} bytes > 65500).");
            return Task.CompletedTask;
        }
        return Program.Send(player, InstanceRulesets.Data(EssentialToolsProtocol.HostRulesetId, envelope),
            label ?? $"0x02c9 essentialtools {messageType}");
    }

    // ---- the envelope, byte for byte as the overlay mod's ----

    public static byte[] Encode(string channel, string messageType, string payloadJson, long sequence)
    {
        byte[] channelBytes = Encoding.UTF8.GetBytes(channel);
        byte[] typeBytes = Encoding.UTF8.GetBytes(messageType);
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payloadJson);

        int total = 4 + 2 + 2 + channelBytes.Length + 2 + typeBytes.Length + 4 + payloadBytes.Length + 8;
        byte[] buffer = new byte[total];
        Span<byte> span = buffer;
        int o = 0;
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), EssentialToolsProtocol.EnvelopeMagic); o += 4;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), EssentialToolsProtocol.ProtocolVersion); o += 2;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), (ushort)channelBytes.Length); o += 2;
        channelBytes.CopyTo(span.Slice(o, channelBytes.Length)); o += channelBytes.Length;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(o, 2), (ushort)typeBytes.Length); o += 2;
        typeBytes.CopyTo(span.Slice(o, typeBytes.Length)); o += typeBytes.Length;
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(o, 4), (uint)payloadBytes.Length); o += 4;
        payloadBytes.CopyTo(span.Slice(o, payloadBytes.Length)); o += payloadBytes.Length;
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(o, 8), sequence);
        return buffer;
    }

    public static bool TryDecode(ReadOnlySpan<byte> frame, out string channel, out string messageType, out string payloadJson)
    {
        channel = string.Empty;
        messageType = string.Empty;
        payloadJson = string.Empty;
        if (frame.Length < 22) return false;
        int o = 0;
        if (BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(o, 4)) != EssentialToolsProtocol.EnvelopeMagic) return false;
        o += 4;
        o += 2;   // protocol version
        ushort channelLen = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(o, 2)); o += 2;
        if (o + channelLen + 2 > frame.Length) return false;
        channel = Encoding.UTF8.GetString(frame.Slice(o, channelLen)); o += channelLen;
        ushort typeLen = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(o, 2)); o += 2;
        if (o + typeLen + 4 > frame.Length) return false;
        messageType = Encoding.UTF8.GetString(frame.Slice(o, typeLen)); o += typeLen;
        uint payloadLen = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(o, 4)); o += 4;
        if (o + (long)payloadLen + 8 > frame.Length) return false;
        payloadJson = Encoding.UTF8.GetString(frame.Slice(o, (int)payloadLen));
        return true;
    }

    // ---- the JSON helpers the same bridge uses ----

    public static string Str(JsonElement o, string name, string fallback = "") =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    public static int Int(JsonElement o, string name, int fallback = 0) =>
        o.TryGetProperty(name, out var v) && v.TryGetInt32(out int n) ? n : fallback;

    // ---- the minimap ----

    /// <summary>Builds the area's walkability as one bit per cell, deflated and base64'd, and sends it in
    /// chunks — the overlay mod's exact algorithm, so a grid that renders there renders here.</summary>
    public async Task SendMinimapAsync(Player player, string requestJson)
    {
        if (player.Closed || player.LeavingArea) return;
        // A player in the login screen has no layout yet.
        if (player.Layout is not { } layout) return;

        // One grid a second per player: packing a whole area's walkability costs real frame time, and the
        // client asks again on every area entry anyway.
        long now = Environment.TickCount64;
        if (_gridSeen.TryGetValue(player, out var seen)
            && seen.Hash == layout.Hash && seen.Seed == player.Seed && now - seen.At < 1000) return;
        _gridSeen[player] = (layout.Hash, player.Seed, now);

        // The grid is clamped, as the overlay mod's is (OverlayMod.cs:567): the client refuses a dimension
        // over 2048, and packing a whole 2277x1587 area for nothing costs milliseconds of frame time. What
        // exceeds the clamp is simply not drawn.
        int gw = Math.Clamp(layout.GridW, 0, MaxGridDim);
        int gh = Math.Clamp(layout.GridH, 0, MaxGridDim);

        string encoded = string.Empty;
        bool hasWalk = layout.Walkable is not null && gw > 0 && gh > 0;
        if (hasWalk)
        {
            var key = (layout.Hash, player.Seed, gw, gh);
            string? cached = null;
            lock (_gridGate) _gridCache.TryGetValue(key, out cached);
            if (cached is null)
            {
                byte[] bits = new byte[(gw * gh + 7) / 8];
                Func<int, int, bool> walkable = layout.Walkable!;
                int bitIdx = 0;
                for (int y = 0; y < gh; y++)
                    for (int x = 0; x < gw; x++)
                    {
                        if (walkable(x, y)) bits[bitIdx >> 3] |= (byte)(1 << (bitIdx & 7));
                        bitIdx++;
                    }

                using var ms = new MemoryStream(Math.Min(bits.Length, 8192));
                using (var ds = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                    ds.Write(bits, 0, bits.Length);
                encoded = Convert.ToBase64String(ms.GetBuffer(), 0, (int)ms.Length);

                lock (_gridGate)
                {
                    if (!_gridCache.ContainsKey(key))
                    {
                        if (_gridOrder.Count >= 16) _gridCache.Remove(_gridOrder.Dequeue());
                        _gridCache[key] = encoded;
                        _gridOrder.Enqueue(key);
                    }
                }
            }
        }

        int chunkSize = EssentialToolsProtocol.MinimapChunkChars;
        int chunkCount = Math.Max(1, (encoded.Length + chunkSize - 1) / chunkSize);
        for (int ci = 0; ci < chunkCount; ci++)
        {
            int start = ci * chunkSize;
            int len = Math.Min(chunkSize, Math.Max(0, encoded.Length - start));
            string slice = len > 0 ? encoded.Substring(start, len) : string.Empty;
            int idx = ci;
            await SendAsync(player, EssentialToolsProtocol.MinimapChunkType, w =>
            {
                w.WriteStartObject();
                w.WriteNumber("areaHash", layout.Hash);
                w.WriteString("areaId", layout.Id);
                w.WriteNumber("areaSeed", player.Seed);
                w.WriteNumber("gridW", gw);
                w.WriteNumber("gridH", gh);
                w.WriteNumber("spawnX", layout.SpawnX);
                w.WriteNumber("spawnY", layout.SpawnY);
                w.WriteBoolean("hasWalkable", hasWalk);
                w.WriteBoolean("serverGenerated", layout.ServerGenerated);
                w.WriteNumber("chunkIndex", idx);
                w.WriteNumber("chunkCount", chunkCount);
                w.WriteString("dataBase64", slice);
                w.WriteStartArray("markers");   // only the first chunk carries them
                w.WriteEndArray();
                w.WriteEndObject();
            }).ConfigureAwait(false);
        }
    }

    /// <summary>Moves a player to a cell, exactly as the game's own teleport does: clamp to the grid, snap to the
    /// nearest walkable cell, then the world record every other teleport sends.</summary>
    public static async Task<bool> TravelAsync(Player player, EssentialToolsTravelAction action)
    {
        if (player.PlayerLife == 0 || player.Layout is not { } layout) return false;
        int tx = Math.Clamp(action.X, 0, Math.Max(0, layout.GridW - 1));
        int ty = Math.Clamp(action.Y, 0, Math.Max(0, layout.GridH - 1));
        if (layout.Walkable is { } walk && !walk(tx, ty))
        {
            var near = layout.Near((tx, ty));
            tx = near.X;
            ty = near.Y;
        }
        using (Game.ProjectileMutation(player))
        {
            Interlocked.Increment(ref player.ActionCount);
            player.Walk.Teleport(tx, ty, Game.ProjectileWorldTime(player));
        }
        await Game.SendWorldRecord(player, player.Id, InstanceProtocol.Teleport(player.Id, tx, ty),
            $"0x01b7 essentialtools tp to ({tx}, {ty})").ConfigureAwait(false);
        return true;
    }
}