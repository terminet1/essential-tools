using System.Globalization;
using System.Text.RegularExpressions;

namespace LocalExile.Mods.EssentialTools;

/// <summary>Words stats as the client does from its stat descriptions ("{0:+d} to maximum Life"): the variant whose
/// conditions the values meet, its handlers applied ("negate 1"), the placeholders filled.</summary>
public static partial class EssentialSpectreWording
{
    /// <summary>Value changes by handler name; the number is the decimals shown (-1: as many as needed, up to 2).</summary>
    static readonly Dictionary<string, (Func<double, double> Change, int Decimals)> Handlers = new(StringComparer.Ordinal)
    {
        ["negate"] = (v => -v, -1),
        ["negate_and_double"] = (v => -2 * v, -1),
        ["double"] = (v => 2 * v, -1),
        ["times_twenty"] = (v => 20 * v, -1),
        ["times_one_point_five"] = (v => 1.5 * v, -1),
        ["multiply_by_four"] = (v => 4 * v, -1),
        ["plus_two_hundred"] = (v => v + 200, -1),
        ["30%_of_value"] = (v => 0.3 * v, -1),
        ["60%_of_value"] = (v => 0.6 * v, -1),
        ["divide_by_two_0dp"] = (v => v / 2, 0),
        ["divide_by_three"] = (v => v / 3, -1),
        ["divide_by_four"] = (v => v / 4, -1),
        ["divide_by_five"] = (v => v / 5, -1),
        ["divide_by_six"] = (v => v / 6, -1),
        ["divide_by_ten_0dp"] = (v => v / 10, 0),
        ["divide_by_ten_1dp"] = (v => v / 10, 1),
        ["divide_by_ten_1dp_if_required"] = (v => v / 10, -1),
        ["divide_by_twelve"] = (v => v / 12, -1),
        ["divide_by_fifteen_0dp"] = (v => v / 15, 0),
        ["divide_by_twenty"] = (v => v / 20, -1),
        ["divide_by_twenty_then_double_0dp"] = (v => Math.Round(v / 20) * 2, 0),
        ["divide_by_fifty"] = (v => v / 50, -1),
        ["divide_by_one_hundred"] = (v => v / 100, -1),
        ["divide_by_one_hundred_and_negate"] = (v => -v / 100, -1),
        ["divide_by_one_hundred_2dp"] = (v => v / 100, 2),
        ["divide_by_one_hundred_2dp_if_required"] = (v => v / 100, -1),
        ["divide_by_one_thousand"] = (v => v / 1000, -1),
        ["per_minute_to_per_second"] = (v => v / 60, -1),
        ["per_minute_to_per_second_0dp"] = (v => v / 60, 0),
        ["per_minute_to_per_second_1dp"] = (v => v / 60, 1),
        ["per_minute_to_per_second_2dp"] = (v => v / 60, 2),
        ["per_minute_to_per_second_2dp_if_required"] = (v => v / 60, -1),
        ["milliseconds_to_seconds"] = (v => v / 1000, -1),
        ["milliseconds_to_seconds_0dp"] = (v => v / 1000, 0),
        ["milliseconds_to_seconds_1dp"] = (v => v / 1000, 1),
        ["milliseconds_to_seconds_2dp"] = (v => v / 1000, 2),
        ["milliseconds_to_seconds_2dp_if_required"] = (v => v / 1000, -1),
        ["deciseconds_to_seconds"] = (v => v / 10, -1),
        ["locations_to_metres"] = (v => v / 10, -1),
    };

    /// <summary>Whether a value meets a condition: "#" any, "5" exactly, "1|#" at least 1, "#|-1" at most -1, "!0" not 0.</summary>
    public static bool Meets(string condition, int value)
    {
        if (condition == "#") return true;
        if (condition.StartsWith('!')) return !int.TryParse(condition[1..], out int not) || value != not;
        int bar = condition.IndexOf('|');
        if (bar < 0) return int.TryParse(condition, out int exact) && value == exact;
        string low = condition[..bar], high = condition[(bar + 1)..];
        return (low == "#" || (int.TryParse(low, out int min) && value >= min))
            && (high == "#" || (int.TryParse(high, out int max) && value <= max));
    }

    /// <summary>The description worded for its stats' values (one per stat, in its order); null when every value is 0 or
    /// no variant applies (a variant without text means "not shown").</summary>
    public static string? Word(StatDescriptions.Description description, IReadOnlyList<int> values)
    {
        if (values.All(v => v == 0)) return null;
        var variant = description.Variants.FirstOrDefault(v => v.Conditions.Select((c, i) => Meets(c, i < values.Count ? values[i] : 0)).All(ok => ok));
        if (variant is null || variant.Text.Length == 0) return null;
        var shown = values.Select(v => (Value: (double)v, Decimals: -1)).ToArray();
        foreach (var (name, stat) in variant.Handlers)
            if (stat >= 1 && stat <= shown.Length && Handlers.TryGetValue(name, out var handler))
                shown[stat - 1] = (handler.Change(shown[stat - 1].Value), handler.Decimals);
        int next = 0;
        string text = Placeholder().Replace(variant.Text, m =>
        {
            int index = m.Groups[1].Value.Length > 0 ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : next++;
            if (index >= shown.Length) return m.Value;
            string number = Number(shown[index].Value, shown[index].Decimals);
            return m.Groups[2].Value.Contains('+') && shown[index].Value >= 0 ? "+" + number : number;
        });
        return text.Replace("\\n", " ").Replace("\n", " ");
    }

    /// <summary>Every non-zero stat worded, in id order; a stat no description words comes last, its id made readable.
    /// <paramref name="skip"/>: stats left out (shown elsewhere).</summary>
    public static List<string> WordAll(IEnumerable<(string Name, int Value)> stats, Func<string, StatDescriptions.Description?> describe,
        ISet<string>? skip = null)
    {
        var values = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var (name, value) in stats)
        {
            if (value == 0 || skip?.Contains(name) == true || !values.TryAdd(name, value)) continue;
            order.Add(name);
        }
        var done = new HashSet<string>(StringComparer.Ordinal);
        var lines = new List<string>();
        var unworded = new List<string>(); // after the worded ones
        foreach (string name in order)
        {
            if (done.Contains(name)) continue;
            if (describe(name) is not { } description)
            {
                unworded.Add(Unworded(name, values[name]));
                continue;
            }
            foreach (string covered in description.Stats) done.Add(covered);
            if (Word(description, [.. description.Stats.Select(s => values.GetValueOrDefault(s))]) is { } line) lines.Add(line);
            else unworded.Add(Unworded(name, values[name]));
        }
        return [.. lines, .. unworded];
    }

    /// <summary>A stat no description words: its id made readable ("Active skill minion movement velocity +% final: 55").</summary>
    static string Unworded(string name, int value)
    {
        string text = name.Replace('_', ' ');
        return $"{char.ToUpperInvariant(text[0])}{text[1..]}: {value}";
    }

    /// <summary>An id in CamelCase spaced into words: "BloodChieftainSummonMonkeys" is "Blood Chieftain Summon Monkeys".</summary>
    public static string Spaced(string id) => CamelBreak().Replace(id.Replace('_', ' '), " ").Trim();

    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex CamelBreak();

    /// <summary>A number as the game shows it: whole when it is, else at most two decimals (or exactly <paramref name="decimals"/>).</summary>
    public static string Number(double value, int decimals = -1) =>
        decimals >= 0 ? Math.Round(value, decimals, MidpointRounding.AwayFromZero).ToString("F" + decimals, CultureInfo.InvariantCulture)
            : Math.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\{(\d*)(?::([^}]*))?\}")]
    private static partial Regex Placeholder();
}
