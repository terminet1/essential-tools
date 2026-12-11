using System.Text.Json;
using GameServer.Modding;

namespace LocalExile.Mods.EssentialTools;

/// <summary>The library's saved text and its rules, apart from the game.</summary>
public static class EssentialSpectreBook
{
    // Saves from before the rename (the mod was Spectre Library, keys spectrelibrary.*) move to the new keys once.
    static readonly string[] OldKeys = ["spectres", "imported", "imported.account", "items", "favorites"];

    public static void CarryOver(ISavedData data)
    {
        foreach (string name in OldKeys)
        {
            string old = "spectrelibrary." + name;
            if (data.Get(old) is not { } value) continue;
            data.Change("spectremanager." + name, now => now ?? value);
            data.Remove(old);
        }
    }

    /// <summary>A saved list of monster types; empty when absent or not valid.</summary>
    public static List<string> Read(string? json)
    {
        if (json is null) return [];
        try { return [.. (JsonSerializer.Deserialize<List<string?>>(json) ?? []).OfType<string>()]; }
        catch (JsonException) { return []; }
    }

    /// <summary>The library with the types it does not know yet appended, in their order.</summary>
    public static string Merge(string? json, IEnumerable<string> known)
    {
        var library = Read(json);
        var seen = library.ToHashSet(StringComparer.Ordinal);
        foreach (string variety in known)
            if (seen.Add(variety)) library.Add(variety);
        return JsonSerializer.Serialize(library);
    }

    /// <summary>The library with <paramref name="variety"/> first; null when it already is (nothing to write).</summary>
    public static string? Remember(string? json, string variety)
    {
        var library = Read(json);
        if (library.Count > 0 && library[0] == variety) return null;
        library.Remove(variety);
        library.Insert(0, variety);
        return JsonSerializer.Serialize(library);
    }

    /// <summary>The list without <paramref name="variety"/>.</summary>
    public static string Without(string? json, string variety)
    {
        var list = Read(json);
        list.Remove(variety);
        return JsonSerializer.Serialize(list);
    }

    /// <summary>Favorites with <paramref name="variety"/> added, or removed when it is one.</summary>
    public static string ToggleFavorite(string? json, string variety)
    {
        var list = Read(json);
        if (!list.Remove(variety)) list.Add(variety);
        return JsonSerializer.Serialize(list);
    }

    /// <summary>Stored corpse items by type; null when never written (the caller counts the library's ones then).</summary>
    public static Dictionary<string, int>? ReadStored(string? json)
    {
        if (json is null) return null;
        try { return JsonSerializer.Deserialize<Dictionary<string, int>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>The stored items with <paramref name="delta"/> more of a type, never below 0; a type at 0 is dropped.</summary>
    public static string ChangeStored(Dictionary<string, int> stored, string variety, int delta)
    {
        int count = Math.Max(0, stored.GetValueOrDefault(variety) + delta);
        if (count == 0) stored.Remove(variety); else stored[variety] = count;
        return JsonSerializer.Serialize(stored);
    }

    // The shared library keeps each character's corpse items under its name (spectremanager.items.by.<name>), so a
    // character going back to its own library takes exactly its items back. Its stored items count is the sum.
    const string Library = "spectremanager.spectres", Items = "spectremanager.items", Favorites = "spectremanager.favorites";
    const string OwnedItems = "spectremanager.items.by.";

    /// <summary>Puts a character's own stored corpse items under its name in the account's shared library (none
    /// written yet: one per item spectre in its library), and merges its library and favorites in.</summary>
    public static void Join(ISavedData character, ISavedData account, string owner, Func<string, bool> isItem)
    {
        string? json = character.Get(Items);
        if (json == "{}") return;
        var ownLibrary = Read(character.Get(Library));
        var own = ReadStored(json) ?? ownLibrary.Where(isItem).ToDictionary(v => v, _ => 1, StringComparer.Ordinal);
        account.Change(Library, now => Merge(now, ownLibrary));
        account.Change(Favorites, now => Merge(now, Read(character.Get(Favorites))));
        string owned = Add(ReadStored(account.Get(OwnedItems + owner)) ?? [], own);
        account.Change(OwnedItems + owner, _ => owned);
        character.Change(Items, _ => "{}");
    }

    /// <summary>Gives a character back its own corpse items from the shared library (when it uses its own library again).</summary>
    public static void Leave(ISavedData character, ISavedData account, string owner)
    {
        if (ReadStored(account.Get(OwnedItems + owner)) is not { } owned) return;
        string back = Add(ReadStored(character.Get(Items)) ?? [], owned);
        character.Change(Items, _ => back);
        account.Remove(OwnedItems + owner);
    }

    /// <summary>All corpse items stored in the shared library, by type.</summary>
    public static Dictionary<string, int> SharedStored(ISavedData account)
    {
        var all = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string key in account.Keys(Items))
            if (key == Items || key.StartsWith(OwnedItems, StringComparison.Ordinal))
                Add(all, ReadStored(account.Get(key)) ?? []);
        return all;
    }

    /// <summary>More of a type in the shared library: credited to <paramref name="owner"/>. Fewer (forgetting): taken
    /// from the owner first, then from the other characters.</summary>
    public static void ChangeSharedStored(ISavedData account, string owner, string variety, int delta)
    {
        if (delta > 0)
        {
            string json = ChangeStored(ReadStored(account.Get(OwnedItems + owner)) ?? [], variety, delta);
            account.Change(OwnedItems + owner, _ => json);
            return;
        }
        int left = -delta;
        var keys = account.Keys(Items).Where(k => k == Items || k.StartsWith(OwnedItems, StringComparison.Ordinal))
            .OrderBy(k => k == OwnedItems + owner ? 0 : 1).ToList();
        foreach (string key in keys)
        {
            if (left <= 0) break;
            var stored = ReadStored(account.Get(key)) ?? [];
            int take = Math.Min(left, stored.GetValueOrDefault(variety));
            if (take == 0) continue;
            left -= take;
            string json = ChangeStored(stored, variety, -take);
            account.Change(key, _ => json);
        }
    }

    static string Add(Dictionary<string, int> to, IReadOnlyDictionary<string, int> more)
    {
        foreach (var (variety, count) in more)
            if (count > 0) to[variety] = to.GetValueOrDefault(variety) + count;
        return JsonSerializer.Serialize(to);
    }

    /// <summary>The library as listed: favorites first, each group newest first.</summary>
    public static List<string> Ordered(List<string> library, HashSet<string> favorites) =>
        [.. library.Where(favorites.Contains), .. library.Where(v => !favorites.Contains(v))];

    /// <summary>Display names: two types with one name (a Savage Crab of the Coast and another) show their type's last path part.</summary>
    public static List<string> Names(List<string> library, Func<string, string> plain)
    {
        var named = library.GroupBy(plain).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        return [.. library.Select(v => named.Contains(plain(v)) ? $"{plain(v)} ({v[(v.LastIndexOf('/') + 1)..]})" : plain(v))];
    }

    /// <summary>One /spectres list entry.</summary>
    public static string Describe(int number, string name, bool item, int stored, int available, bool favorite) =>
        (favorite ? "*" : "") + (item ? $"{number}. {name} (item, {available}/{stored} free)" : $"{number}. {name}");

    /// <summary>Most entries one chat reply lists: a long library would make a line chat cannot show.</summary>
    public const int ListedInChat = 30;

    /// <summary>The /spectres list: the first <see cref="ListedInChat"/> entries, and how many more there are.</summary>
    public static string ListReply(string head, IReadOnlyList<string> described) =>
        head + string.Join(", ", described.Take(ListedInChat))
        + (described.Count > ListedInChat ? $" ... and {described.Count - ListedInChat} more: narrow it with /spectres <words>, or use the window." : "");

    /// <summary>Why a corpse-item spectre cannot be laid now; null when one of its stored items is free.</summary>
    public static string? ItemRefusal(string name, int stored, int inUse) =>
        stored - inUse > 0 ? null
        : stored == 0 ? $"No {name} corpse item is stored: raise one from its item to store it."
        : $"All {stored} stored {name} corpse item(s) are in use (raised, or spawned and not raised yet).";

    /// <summary>Why a raise without a spectre to replace must wait for the player's choice; null when below the limit.</summary>
    public static string? LimitRefusal(int summoned, int limit, uint replace) =>
        replace == 0 && summoned >= limit
            ? $"You have {summoned} of {limit} spectres: choose one to replace in the Spectre Manager window." : null;

    public const string CharacterScope = "character";
    public const string AccountScope = "account";

    /// <summary>A scope typed or sent by the window ("character", "char", "account"); null when it is none.</summary>
    public static string? ParseScope(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "character" or "char" => CharacterScope,
        "account" => AccountScope,
        _ => null,
    };

    /// <summary>Whether the library is the account's: the character's own choice, else the mod setting.</summary>
    public static bool IsShared(string? choice, string? setting) => (ParseScope(choice) ?? ParseScope(setting)) == AccountScope;
}
