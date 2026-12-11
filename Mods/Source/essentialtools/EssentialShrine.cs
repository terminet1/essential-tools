namespace LocalExile.Mods.EssentialTools;

/// <summary>The shrine half's messages over the mod's own channel, compiled into both halves.</summary>
public static class EssentialShrineProtocol
{
    public const string ReqType = nameof(EssentialShrineReq);
    public const string StateType = nameof(EssentialShrineState);

    public const string Sync = "sync";
    public const string On = "on";
    public const string Off = "off";

    /// <summary>The longest a shrine effect may be asked to run.</summary>
    public const int MaxSeconds = 3600;
}

/// <summary>Client-to-server: run the shrine <paramref name="Id"/> for <paramref name="Seconds"/> (0: off), or
/// ask for the state and the catalogue (<see cref="EssentialShrineProtocol.Sync"/>). <paramref name="Unlimited"/>
/// runs it until it is turned off by hand.</summary>
public sealed record EssentialShrineReq(string Action, string Id = "", int Seconds = 0, bool Unlimited = false);

/// <summary>One shrine the server may run: its Shrines row id, the name the client shows, and the duration its
/// row carries. The catalogue is the game's own (<c>ShrineCatalog</c>), so nothing here is invented.</summary>
public sealed record EssentialShrineInfo(string Id, string Name, int DefaultSeconds);

/// <summary>One shrine effect running now, with when it ends (0: while the player stays in the area).</summary>
public sealed record EssentialShrineRun(string Id, string Name, long EndsAtMs);

/// <summary>Server-to-client: what may be run, and what is running now.</summary>
public sealed record EssentialShrineState(IReadOnlyList<EssentialShrineInfo> Available,
    IReadOnlyList<EssentialShrineRun> Running);

public static class EssentialShrineWire
{
    public static string Json(EssentialShrineReq req)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("{\"action\":\"").Append(req.Action).Append('"');
        if (req.Id.Length > 0) sb.Append(",\"id\":\"").Append(Escape(req.Id)).Append('"');
        sb.Append(",\"seconds\":").Append(req.Seconds);
        if (req.Unlimited) sb.Append(",\"unlimited\":true");
        sb.Append('}');
        return sb.ToString();
    }

    public static string Json(EssentialShrineState state)
    {
        var sb = new System.Text.StringBuilder("{\"available\":[");
        bool first = true;
        foreach (var s in state.Available)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"id\":\"").Append(Escape(s.Id)).Append('"');
            sb.Append(",\"name\":\"").Append(Escape(s.Name)).Append('"');
            sb.Append(",\"seconds\":").Append(s.DefaultSeconds).Append('}');
        }
        sb.Append("],\"running\":[");
        first = true;
        foreach (var r in state.Running)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"id\":\"").Append(Escape(r.Id)).Append('"');
            sb.Append(",\"name\":\"").Append(Escape(r.Name)).Append('"');
            sb.Append(",\"endsAtMs\":").Append(r.EndsAtMs).Append('}');
        }
        sb.Append("]}");
        return sb.ToString();
    }

    public static EssentialShrineReq? Read(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            var root = doc.RootElement;
            if (!root.TryGetProperty("action", out var action) || action.ValueKind != System.Text.Json.JsonValueKind.String)
                return null;
            string Text(string name) => root.TryGetProperty(name, out var s) && s.ValueKind == System.Text.Json.JsonValueKind.String
                ? s.GetString() ?? "" : "";
            int Sec() => root.TryGetProperty("seconds", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.Number
                && s.TryGetInt32(out int v) ? v : 0;
            bool Unlimited() => root.TryGetProperty("unlimited", out var u)
                && u.ValueKind == System.Text.Json.JsonValueKind.True;
            return new EssentialShrineReq(action.GetString()!, Text("id"), Sec(), Unlimited());
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
}