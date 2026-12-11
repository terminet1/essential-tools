using System.Text.Json;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Mods.EssentialTools.Client;

/// <summary>
/// The charge half of the main panel: Endurance, Frenzy and Power charges, each in its own block.
///
/// Each block is the same four choices the panel's boxes give the server: a box that holds the charges, a count
/// (1 to 20, typed), how long they last, and a box that runs them for ever — renewed before they can run out.
/// The server answers with what is really held, which is what the state line under each block reads, so nothing
/// is drawn locally that the server has not confirmed.
///
/// The effect itself is the game's own: the count and the character's per-charge stats ride the same official
/// hooks the shrine half uses, so a Frenzy Charge's attack and cast speed and a Power Charge's critical strike
/// chance actually move, and the icon on the buff bar carries the number of charges as its stack count.
/// </summary>
public sealed partial class EssentialToolsClientMod
{
    // One charge type's choices, remembered between sessions: the count asked for, the seconds it runs, and
    // whether it runs for ever. Nothing here says it is running - that is the server's answer.
    sealed record ChargeChoice(int Count, int Seconds, bool Unlimited = false)
    {
        public static ChargeChoice Clamp(ChargeChoice value) => value with
        {
            Count = Math.Clamp(value.Count, 1, EssentialChargeProtocol.MaxCharges),
            Seconds = Math.Clamp(value.Seconds, 5, 600),
        };
    }

    readonly Dictionary<string, ChargeChoice> _charges = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, EssentialChargeRun> _chargesLive = new(StringComparer.OrdinalIgnoreCase);
    IReadOnlyList<EssentialChargeInfo> _chargeAvailable = [];
    long _chargeAskedAt;
    string? _chargeFile;

    void LoadCharges(IClientContext context)
    {
        _chargeFile = Path.Combine(context.ModDataDirectory, "charges.json");
        if (File.Exists(_chargeFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_chargeFile));
                foreach (var one in doc.RootElement.EnumerateObject())
                {
                    if (one.Value.ValueKind != JsonValueKind.Object) continue;
                    int count = one.Value.TryGetProperty("count", out var c) && c.TryGetInt32(out int k) ? k : 3;
                    int seconds = one.Value.TryGetProperty("seconds", out var s) && s.TryGetInt32(out int q) ? q : 10;
                    bool forever = one.Value.TryGetProperty("unlimited", out var u) && u.ValueKind == JsonValueKind.True;
                    _charges[one.Name] = ChargeChoice.Clamp(new(count, seconds, forever));
                }
            }
            catch (Exception) { /* a corrupt file keeps the defaults */ }
        }

        context.TrackDisposable(context.Net.On<EssentialChargeState>(
            state => OnGameThread(() =>
            {
                _chargeAvailable = state.Available;
                _chargesLive.Clear();
                foreach (var run in state.Running) _chargesLive[run.Kind] = run;
                SaveCharges();
            }), EssentialChargeProtocol.StateType));
    }

    void ChargeSync() => BridgeSend("charge sync", () =>
    {
        if (_context is not { } ctx) return;
        _chargeAskedAt = Environment.TickCount64;
        ctx.Net.Send(new EssentialChargeReq(EssentialChargeProtocol.Sync), EssentialChargeProtocol.ReqType);
    });

    void SaveCharges()
    {
        if (_chargeFile is null) return;
        try
        {
            var sb = new System.Text.StringBuilder("{");
            bool first = true;
            foreach (var (kind, choice) in _charges)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(kind).Append("\":{");
                sb.Append("\"count\":").Append(choice.Count);
                sb.Append(",\"seconds\":").Append(choice.Seconds);
                sb.Append(",\"unlimited\":").Append(choice.Unlimited ? "true" : "false");
                sb.Append('}');
            }
            sb.Append('}');
            Directory.CreateDirectory(Path.GetDirectoryName(_chargeFile)!);
            File.WriteAllText(_chargeFile, sb.ToString());
        }
        catch (Exception) { /* a failed remember is not worth raising over */ }
    }

    void ChargeSend(string kind, bool on)
    {
        if (_context is not { } ctx) return;
        ChargeChoice choice = _charges.TryGetValue(kind, out var set) ? set : new(3, 10);
        try
        {
            ctx.Net.Send(new EssentialChargeReq(on ? EssentialChargeProtocol.On : EssentialChargeProtocol.Off, kind,
                choice.Count, choice.Seconds, choice.Unlimited), EssentialChargeProtocol.ReqType);
        }
        catch (Exception e) { Crash($"charges {kind}", e); }
    }

    /// <summary>The charges section of the main panel: one block per charge type, each with its own box, count,
    /// duration and for-ever box. The panel asks the server for the state whenever it is drawn, so what is held
    /// is the server's own answer.</summary>
    void DrawCharges(IOverlayDraw ui)
    {
        if (_chargeAvailable.Count == 0 || Environment.TickCount64 - _chargeAskedAt > 1000) ChargeSync();
        if (_chargeAvailable.Count == 0)
        {
            ui.TextDisabled(BridgeReady() ? "Waiting for the server's charge types."
                : "Waiting for an instance - the bridge answers inside one.");
            return;
        }

        foreach (var info in _chargeAvailable)
        {
            ChargeChoice choice = _charges.TryGetValue(info.Kind, out var set)
                ? ChargeChoice.Clamp(set)
                : ChargeChoice.Clamp(new(3, Math.Clamp(info.DefaultSeconds, 5, 600)));
            if (!_charges.ContainsKey(info.Kind)) _charges[info.Kind] = choice;
            bool running = _chargesLive.ContainsKey(info.Kind);

            ui.SeparatorText(info.Name);

            // How many charges: typed, from 1 to the most the server takes.
            ui.SetNextItemWidth(150f * ui.Scale);
            int count = choice.Count;
            if (ui.InputInt($"Count##cc_{info.Kind}", ref count, 1))
                _charges[info.Kind] = choice with { Count = Math.Clamp(count, 1, EssentialChargeProtocol.MaxCharges) };
            ui.SameLine();

            // How long they last, and the box that makes it for ever.
            ui.SetNextItemWidth(220f * ui.Scale);
            ui.BeginDisabled(choice.Unlimited);
            int seconds = choice.Seconds;
            if (ui.SliderInt($"Duration##cs_{info.Kind}", ref seconds, 5, 600, "%d s"))
                _charges[info.Kind] = choice with { Seconds = seconds };
            ui.EndDisabled();
            ui.SameLine();
            bool forever = choice.Unlimited;
            if (ui.Checkbox($"For ever##cu_{info.Kind}", ref forever) && forever != choice.Unlimited)
                _charges[info.Kind] = choice with { Unlimited = forever };
            SaveCharges();

            // The box itself, and what the server says is held.
            bool on = running;
            if (ui.Checkbox($"Hold##con_{info.Kind}", ref on) && on != running) ChargeSend(info.Kind, on);
            ui.SameLine();
            ui.TextDisabled(_chargesLive.TryGetValue(info.Kind, out var held)
                ? $"{held.Count} held - " + (held.EndsAtMs > 0 ? $"{held.EndsAtMs / 1000}s left" : "renews for ever")
                : "none held");
        }
    }
}