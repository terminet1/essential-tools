namespace LocalExile.Mods.EssentialTools;

/// <summary>The charge half's messages over the mod's own channel, compiled into both halves.</summary>
public static class EssentialChargeProtocol
{
    public const string ReqType = nameof(EssentialChargeReq);
    public const string StateType = nameof(EssentialChargeState);

    public const string Sync = "sync";
    public const string On = "on";
    public const string Off = "off";

    /// <summary>The longest a granted charge may be asked to last.</summary>
    public const int MaxSeconds = 3600;

    /// <summary>The most charges of one type a player may ask for. The game's own maximum is three plus the
    /// maximum-charge mods a character has, so a granted stack above it is what the ask is for.</summary>
    public const int MaxCharges = 20;
}

/// <summary>Client-to-server: grant the <paramref name="Kind"/> of charge (endurance, frenzy, power) with
/// <paramref name="Count"/> charges for <paramref name="Seconds"/> (0: off), or ask for the state
/// (<see cref="EssentialChargeProtocol.Sync"/>). <paramref name="Unlimited"/> renews it before it can run out.</summary>
public sealed record EssentialChargeReq(string Action, string Kind = "", int Count = 0, int Seconds = 0,
    bool Unlimited = false);

/// <summary>One charge type the server may grant: its word, the name the panel shows, and how long a granted
/// charge lasts by default (the game's own base charge duration is ten seconds).</summary>
public sealed record EssentialChargeInfo(string Kind, string Name, int DefaultSeconds);

/// <summary>What is running now for one charge type, with when it ends (0: renewed for ever).</summary>
public sealed record EssentialChargeRun(string Kind, string Name, int Count, long EndsAtMs);

/// <summary>Server-to-client: what may be run, and what is running now.</summary>
public sealed record EssentialChargeState(IReadOnlyList<EssentialChargeInfo> Available,
    IReadOnlyList<EssentialChargeRun> Running);

public static class EssentialChargeWire
{
    public static string Json(EssentialChargeReq req)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("{\"action\":\"").Append(req.Action).Append('"');
        if (req.Kind.Length > 0) sb.Append(",\"kind\":\"").Append(Escape(req.Kind)).Append('"');
        sb.Append(",\"count\":").Append(req.Count);
        sb.Append(",\"seconds\":").Append(req.Seconds);
        if (req.Unlimited) sb.Append(",\"unlimited\":true");
        sb.Append('}');
        return sb.ToString();
    }

    public static string Json(EssentialChargeState state)
    {
        var sb = new System.Text.StringBuilder("{\"available\":[");
        bool first = true;
        foreach (var s in state.Available)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"kind\":\"").Append(Escape(s.Kind)).Append('"');
            sb.Append(",\"name\":\"").Append(Escape(s.Name)).Append('"');
            sb.Append(",\"seconds\":").Append(s.DefaultSeconds).Append('}');
        }
        sb.Append("],\"running\":[");
        first = true;
        foreach (var r in state.Running)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"kind\":\"").Append(Escape(r.Kind)).Append('"');
            sb.Append(",\"name\":\"").Append(Escape(r.Name)).Append('"');
            sb.Append(",\"count\":").Append(r.Count);
            sb.Append(",\"endsAtMs\":").Append(r.EndsAtMs).Append('}');
        }
        sb.Append("]}");
        return sb.ToString();
    }

    public static EssentialChargeReq? Read(string json)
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
            int Num(string name) => root.TryGetProperty(name, out var s) && s.ValueKind == System.Text.Json.JsonValueKind.Number
                && s.TryGetInt32(out int v) ? v : 0;
            bool Unlimited() => root.TryGetProperty("unlimited", out var u)
                && u.ValueKind == System.Text.Json.JsonValueKind.True;
            return new EssentialChargeReq(action.GetString()!, Text("kind"), Num("count"), Num("seconds"), Unlimited());
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
}