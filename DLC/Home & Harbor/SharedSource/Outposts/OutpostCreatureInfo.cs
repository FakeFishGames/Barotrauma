#nullable enable

using Barotrauma;
using System.Xml.Linq;
using Microsoft.Xna.Framework;

namespace HomeAndHarbor;

public class OutpostCreatureInfo
{
    private const string CharacterElementName = "Character";

    public XElement CharacterElement { get; private set; }

    private Character? character;
    public Character? Character
    {
        get => character;
        set
        {
            character = value;
            useStoredStateWhenSaving = false;
        }
    }

    public int ModuleIndex { get; private set; } = -1;
    public Vector2 PositionRelativeToModule { get; private set; }
    public int WorldStepsInOutpost { get; set; } = 0;
    public int LastReproductionWorldStep { get; set; } = -1;

    /// <summary>
    /// Should the currently saved character state (inventory, health, etc) be used when saving instead of serializing it again?
    /// Used for preventing the inventory state of the character from being lost when it's serialized at round end, since
    /// at that stage all inventory items would have been deleted and we would save an empty inventory.
    /// </summary>
    private bool useStoredStateWhenSaving;

    public OutpostCreatureInfo(XElement element)
    {
        XElement? characterElement = element.Element(CharacterElementName);
        if (characterElement == null)
        {
            throw new Exception("Failed to load OutpostCreatureInfo: the Character element is missing");
        }
        ModuleIndex = element.GetAttributeInt(nameof(ModuleIndex), -1);
        PositionRelativeToModule = element.GetAttributeVector2(nameof(PositionRelativeToModule), Vector2.Zero);
        WorldStepsInOutpost = element.GetAttributeInt(nameof(WorldStepsInOutpost), WorldStepsInOutpost);
        LastReproductionWorldStep = element.GetAttributeInt(nameof(LastReproductionWorldStep), -1);
        CharacterElement = characterElement;
    }

    public OutpostCreatureInfo(Character character)
    {
        Character = character;
        CharacterElement = new XElement(CharacterElementName);
        StoreCharacterState();
    }

    /// <summary>
    /// Stores the current state of the character (inventory, health, position in the outpost etc).
    /// Should be called when leaving the outpost, before the inventories are cleared at the end of the round.
    /// </summary>
    public void StoreStateOnLeavingOutpost()
    {
        StoreCharacterState();
        useStoredStateWhenSaving = true;
    }

    private void StoreCharacterState()
    {
        if (Character == null || Character.Removed) { return; }

        CharacterElement = new XElement(CharacterElementName);
        Character.SaveToElement(CharacterElement);

        // Reset to prevent stale values in case the character is not in a hull
        ModuleIndex = -1;
        PositionRelativeToModule = Vector2.Zero;

        if (Level.Loaded?.StartOutpost is { } outpost && Character.CurrentHull != null)
        {
            var module = outpost.OutpostModules.FirstOrDefault(module => module.Entities.Contains(Character.CurrentHull));
            if (module != null)
            {
                ModuleIndex = module.Index;
                Vector2 moduleWorldPosition = outpost.WorldPosition + module.PositionRelativeToSub;
                PositionRelativeToModule = Character.WorldPosition - moduleWorldPosition;
            }
        }
    }

    public void Save(XElement element)
    {
        if (!useStoredStateWhenSaving)
        {
            StoreCharacterState();
        }

        // Serialization that doesn't require having an active character
        element.Add(new XAttribute(nameof(WorldStepsInOutpost), WorldStepsInOutpost));
        element.Add(new XAttribute(nameof(LastReproductionWorldStep), LastReproductionWorldStep));
        if (ModuleIndex > -1)
        {
            element.Add(new XAttribute(nameof(ModuleIndex), ModuleIndex));
            element.Add(new XAttribute(nameof(PositionRelativeToModule), XMLExtensions.Vector2ToString(PositionRelativeToModule)));
        }

        element.Add(CharacterElement);
    }
}
