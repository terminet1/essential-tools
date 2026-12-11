namespace LocalExile.Mods.EssentialTools;

/// <summary>
/// The essentialtools channel and its wire messages, compiled into both the server and the client half with no
/// cross-assembly reference (the same pattern the overlay mod uses: a DTO file in the mod's root).
///
/// The transport is LECE's own <c>HostRuleset</c> (<c>0xA0</c>) <c>NMOD</c> envelope over S→C 0x02C9 / C→S 0x02CA:
/// u32 BE magic, u16 BE version, u16 BE channel length, channel, u16 BE type length, type, u32 BE payload
/// length, payload JSON, i64 BE sequence. The client reaches it through the SDK's typed channel
/// (<c>INetChannel.Send</c>/<c>On</c>), so the framing is the shim's, and the server side mirrors the same
/// envelope with the framework's own ruleset-action write.
/// </summary>
public static class EssentialToolsProtocol
{
    public const string ModId = "essentialtools";
    public const string ChannelName = "essentialtools";

    // The envelope the shim and the server agree on.
    public const byte HostRulesetId = 0xA0;
    public const uint EnvelopeMagic = 0x4E4D4F44;   // "NMOD"
    public const ushort ProtocolVersion = 1;
    public const string SystemChannel = "__host";
    public const string ClientHandshakeType = "ClientHandshake";

    public const string MinimapReqType = nameof(EssentialToolsMinimapReq);
    public const string MinimapChunkType = nameof(EssentialToolsMinimapChunk);
    public const string TravelActionType = nameof(EssentialToolsTravelAction);

    /// <summary>The server's hello, sent the moment the client's handshake names this mod. It is the client
    /// half's cue that the bridge is up, and what the "connected to the bridge" line shows.</summary>
    public const string HelloAckType = nameof(EssentialToolsHello);

    /// <summary>Maximum base64 characters per minimap chunk, to stay well under the 65,535-byte ruleset frame cap.</summary>
    public const int MinimapChunkChars = 36_000;
}

/// <summary>"Send me the walkability of the area I am in."</summary>
public sealed record EssentialToolsMinimapReq(ushort ExpectedHash = 0);

/// <summary>One chunk of the area's walkability, one bit per cell, deflated and base64'd, plus the area's
/// markers. The client reassembles the chunks and decodes them into the grid it draws.</summary>
public sealed record EssentialToolsMinimapChunk(
    ushort AreaHash,
    string AreaId,
    uint AreaSeed,
    int GridW,
    int GridH,
    int SpawnX,
    int SpawnY,
    bool HasWalkable,
    bool ServerGenerated,
    int ChunkIndex,
    int ChunkCount,
    string DataBase64,
    IReadOnlyList<EssentialToolsMarker> Markers);

public sealed record EssentialToolsMarker(int X, int Y, string Kind, string Label, ushort DestHash = 0);

/// <summary>"Move me to this cell." The server side is the only half that may move a player.</summary>
public sealed record EssentialToolsTravelAction(int RequestId, string Action, int X = 0, int Y = 0);

public sealed record EssentialToolsTravelAck(int RequestId, string Action, bool Ok, string Message);

/// <summary>The bridge is up: this mod's server half answered the client's handshake.</summary>
public sealed record EssentialToolsHello(string Mod, string ModVersion, string ServerVersion);