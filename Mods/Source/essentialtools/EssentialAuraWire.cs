namespace LocalExile.Mods.EssentialTools;

/// <summary>The aura half's messages over the mod's own channel, compiled into both halves. The panel sends
/// what it wants run; the server answers with what is running, so the panel always shows the truth and a
/// client that just started asks for it once.</summary>
public static class EssentialAuraProtocol
{
    public const string ReqType = nameof(EssentialAuraReq);
    public const string StateType = nameof(EssentialAuraState);

    public const string Sync = "sync";
    public const string On = "on";
    public const string Off = "off";
}

/// <summary>Client-to-server: run the aura <see cref="Name"/> at <see cref="Level"/> (or turn it off with the
/// level 0), or ask for the state (<see cref="EssentialAuraProtocol.Sync"/>).</summary>
public sealed record EssentialAuraReq(string Action, string Name = "", int Level = 0);

/// <summary>One aura running now, at the level the panel chose.</summary>
public sealed record EssentialAuraRun(string EffectId, string Name, int Level);

/// <summary>Server-to-client: every aura this player has on, so the panel draws the server's own answer.</summary>
public sealed record EssentialAuraState(IReadOnlyList<EssentialAuraRun> Auras);

public static class EssentialAuraWire
{
    public static string Json(EssentialAuraReq req)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("{\"action\":\"").Append(req.Action).Append('"');
        if (req.Name.Length > 0) sb.Append(",\"name\":\"").Append(Escape(req.Name)).Append('"');
        sb.Append(",\"level\":").Append(req.Level).Append('}');
        return sb.ToString();
    }

    public static string Json(EssentialAuraState state)
    {
        var sb = new System.Text.StringBuilder("{\"auras\":[");
        bool first = true;
        foreach (var run in state.Auras)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"effect\":\"").Append(Escape(run.EffectId)).Append('"');
            sb.Append(",\"name\":\"").Append(Escape(run.Name)).Append('"');
            sb.Append(",\"level\":").Append(run.Level).Append('}');
        }
        sb.Append("]}");
        return sb.ToString();
    }

    /// <summary>Reads a request the client sent, the way the bridge's other messages are read.</summary>
    public static EssentialAuraReq? Read(string json)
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
            int Level() => root.TryGetProperty("level", out var l) && l.ValueKind == System.Text.Json.JsonValueKind.Number
                && l.TryGetInt32(out int v) ? v : 0;
            return new EssentialAuraReq(action.GetString()!, Text("name"), Level());
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
}