using Barotrauma;
using System.Xml.Linq;

namespace HomeAndHarbor;

/// <summary>
/// Global tuning values for player-owned outposts, loaded from OutpostSettings.xml.
/// Modeled after vanilla's SkillSettings: a single active prefab, with defaults used when no settings file is loaded.
/// </summary>
public sealed class OutpostSettings : Prefab, ISerializableEntity
{
    public static readonly PrefabSelector<OutpostSettings> Prefabs = new();

    public static OutpostSettings? Current => Prefabs.ActivePrefab;

    private const float DefaultMultiplier = 1.0f;

    /// <summary>
    /// <see cref="HullDirtinessMultiplier"/> of the active settings, or the default if none are loaded.
    /// </summary>
    public static float CurrentHullDirtinessMultiplier => Current?.HullDirtinessMultiplier ?? DefaultMultiplier;

    /// <summary>
    /// <see cref="OilDecalChanceMultiplier"/> of the active settings, or the default if none are loaded.
    /// </summary>
    public static float CurrentOilDecalChanceMultiplier => Current?.OilDecalChanceMultiplier ?? DefaultMultiplier;

    private float hullDirtinessMultiplier = DefaultMultiplier;
    [Serialize(DefaultMultiplier, IsPropertySaveable.No, description: "Multiplier on how much dirt hulls in player-owned outposts accumulate per world step (from pets and flooding) between visits. 1 = default, 0 = hulls never get dirty.")]
    public float HullDirtinessMultiplier
    {
        get => hullDirtinessMultiplier;
        set => hullDirtinessMultiplier = MathF.Max(value, 0.0f);
    }

    private float oilDecalChanceMultiplier = DefaultMultiplier;
    [Serialize(DefaultMultiplier, IsPropertySaveable.No, description: "Multiplier on the chance of machines in player-owned outposts leaving oil decals in their hulls per world step between visits. 1 = default, 0 = no oil decals.")]
    public float OilDecalChanceMultiplier
    {
        get => oilDecalChanceMultiplier;
        set => oilDecalChanceMultiplier = MathF.Max(value, 0.0f);
    }

    public string Name => "OutpostSettings";

    public Dictionary<Identifier, SerializableProperty> SerializableProperties { get; set; }

    public OutpostSettings(XElement element, OutpostSettingsFile file) : base(file, "OutpostSettings".ToIdentifier())
    {
        SerializableProperties = SerializableProperty.DeserializeProperties(this, element);
    }

    public override void Dispose() { }
}
