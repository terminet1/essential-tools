namespace LocalExile.Mods.EssentialTools;

/// <summary>One modelled aura: its GrantedEffects effect id, as the data spells it, and the name the panel shows.
/// Shared by both halves: the server grants the aura by its effect id, the client lists it by name.</summary>
public sealed record AuraDef(string EffectId, string Name);

/// <summary>The auras the server models (the Gateway's own AuraCatalog families), as the panel lists them.
/// A stance is deliberately not here: it is one skill with two sides, and the heralds, Heralds and
/// Mana-Infused Staff have their own paths the aura toggle does not take over.</summary>
public static class EssentialAuraList
{
    public static readonly IReadOnlyList<AuraDef> All =
    [
        new("Determination", "Determination"),
        new("Grace", "Grace"),
        new("Discipline", "Discipline"),
        new("Precision", "Precision"),
        new("Haste", "Haste"),
        new("Anger", "Anger"),
        new("Hatred", "Hatred"),
        new("Wrath", "Wrath"),
        new("Zealotry", "Zealotry"),
        new("Malevolence", "Malevolence"),
        new("Envy", "Envy"),
        new("Clarity", "Clarity"),
        new("Vitality", "Vitality"),
        new("PurityOfElements", "Purity of Elements"),
        new("PurityOfFire", "Purity of Fire"),
        new("PurityOfIce", "Purity of Ice"),
        new("PurityOfLightning", "Purity of Lightning"),
        new("Pride", "Pride"),
        new("ArcticArmour", "Arctic Armour"),
        new("TempestShield", "Tempest Shield"),
        new("SummonSkitterbots", "Summon Skitterbots"),
        new("AspectOfTheAvian", "Aspect of the Avian"),
        new("AspectOfTheSpider", "Aspect of the Spider"),
        new("AspectOfTheCrab", "Aspect of the Crab"),
        new("CatAspect", "Cat Aspect"),
        new("TemporalRift", "Temporal Rift"),
    ];

    public static AuraDef? Find(string name) => All.FirstOrDefault(a =>
        a.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || a.EffectId.Equals(name, StringComparison.OrdinalIgnoreCase));

    public static string Name(string effectId) => All.FirstOrDefault(a => a.EffectId == effectId)?.Name ?? effectId;
}