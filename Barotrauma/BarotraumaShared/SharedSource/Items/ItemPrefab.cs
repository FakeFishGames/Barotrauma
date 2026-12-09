using Barotrauma.Extensions;
using Barotrauma.IO;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace Barotrauma
{
    public readonly struct SkillRequirementHint
    {
        public readonly Identifier Skill;
        public readonly float Level;
        public readonly LocalizedString SkillName;

        public LocalizedString GetFormattedText(int skillLevel, string levelColorTag) => 
            $"{SkillName} {Level} (‖color:{levelColorTag}‖{skillLevel}‖color:end‖)";

        public SkillRequirementHint(ContentXElement element)
        {
            Skill = element.GetAttributeIdentifier("identifier", Identifier.Empty);
            Level = element.GetAttributeFloat("level", 0);
            SkillName = TextManager.Get("skillname." + Skill);
        }
    }

    public readonly struct DeconstructItem
    {
        public readonly Identifier ItemIdentifier;
        //number of items to output
        public readonly int Amount;
        //minCondition does <= check, meaning that below or equal to min condition will be skipped.
        public readonly float MinCondition;
        //maxCondition does > check, meaning that above this max the deconstruct item will be skipped.
        public readonly float MaxCondition;
        //Condition of item on creation
        public readonly float OutConditionMin, OutConditionMax;
        //should the condition of the deconstructed item be copied to the output items
        public readonly bool CopyCondition;

        //tag/identifier of the deconstructor(s) that can be used to deconstruct the item into this
        public readonly Identifier[] RequiredDeconstructor;
        //tag/identifier of other item(s) that that need to be present in the deconstructor to deconstruct the item into this
        public readonly Identifier[] RequiredOtherItem;
        //text to display on the deconstructor's activate button when this output is available
        public readonly string ActivateButtonText;
        public readonly string InfoText;
        public readonly string InfoTextOnOtherItemMissing;

        public readonly float Commonness;

        public DeconstructItem(XElement element, Identifier parentDebugName)
        {
            ItemIdentifier = element.GetAttributeIdentifier("identifier", "");
            Amount = element.GetAttributeInt("amount", 1);
            MinCondition = element.GetAttributeFloat("mincondition", -0.1f);
            MaxCondition = element.GetAttributeFloat("maxcondition", 1.0f);
            OutConditionMin = element.GetAttributeFloat("outconditionmin", element.GetAttributeFloat("outcondition", 1.0f));
            OutConditionMax = element.GetAttributeFloat("outconditionmax", element.GetAttributeFloat("outcondition", 1.0f));
            CopyCondition = element.GetAttributeBool("copycondition", false);
            Commonness = element.GetAttributeFloat("commonness", 1.0f);

            Identifier[] defaultRequiredDeconstructor = new Identifier[] { "deconstructor".ToIdentifier() };
            RequiredDeconstructor = element.GetAttributeIdentifierArray("requireddeconstructor", 
                element.Parent?.GetAttributeIdentifierArray("requireddeconstructor", null) ?? defaultRequiredDeconstructor);
            RequiredOtherItem = element.GetAttributeIdentifierArray("requiredotheritem", Array.Empty<Identifier>());

            ActivateButtonText = element.GetAttributeString("activatebuttontext", string.Empty);
            InfoText = element.GetAttributeString("infotext", string.Empty);
            InfoTextOnOtherItemMissing = element.GetAttributeString("infotextonotheritemmissing", string.Empty);
        }

        public bool IsValidDeconstructor(Item deconstructor)
        {
            return RequiredDeconstructor.Length == 0 || RequiredDeconstructor.Any(r => deconstructor.HasTag(r) || deconstructor.Prefab.Identifier == r);
        }
    }

    public class FabricationRecipe
    {
        public abstract class RequiredItem
        {
            public abstract IEnumerable<ItemPrefab> ItemPrefabs { get; }
            public abstract UInt32 UintIdentifier { get; }

            public abstract bool MatchesItem(Item item);

            public abstract ItemPrefab FirstMatchingPrefab { get; }

            public LocalizedString OverrideHeader { get; }
            public LocalizedString OverrideDescription { get; }

            public RequiredItem(int amount, float minCondition, float maxCondition, bool useCondition, LocalizedString overrideDescription, LocalizedString overrideHeader, Identifier defaultItem)
            {
                Amount = amount;
                MinCondition = minCondition;
                MaxCondition = maxCondition;
                UseCondition = useCondition;
                OverrideHeader = overrideHeader;
                OverrideDescription = overrideDescription;
                DefaultItem = defaultItem;
            }
            public readonly int Amount;
            public readonly float MinCondition;
            public readonly float MaxCondition;
            public readonly bool UseCondition;
            /// <summary>
            /// Used only when there's multiple optional items.
            /// </summary>
            public readonly Identifier DefaultItem;

            public bool IsConditionSuitable(float conditionPercentage)
            {
                float normalizedCondition = conditionPercentage / 100.0f;
                if (MathUtils.NearlyEqual(normalizedCondition, MinCondition) || MathUtils.NearlyEqual(normalizedCondition, MaxCondition))
                {
                    return true;
                }
                else if (normalizedCondition >= MinCondition && normalizedCondition <= MaxCondition)
                {
                    return true;
                }
                return false;
            }
        }

        public class RequiredItemByIdentifier : RequiredItem
        {
            public readonly Identifier ItemPrefabIdentifier;

            [MaybeNull, AllowNull]
            public ItemPrefab cachedItemPrefab;

            [MaybeNull, AllowNull]
            private Md5Hash prevContentPackagesHash;

            [MaybeNull]
            public ItemPrefab ItemPrefab
            {
                get
                {
                    if (prevContentPackagesHash == null ||
                        !prevContentPackagesHash.Equals(ContentPackageManager.EnabledPackages.MergedHash))
                    {
                        cachedItemPrefab = ItemPrefab.Prefabs.TryGet(ItemPrefabIdentifier, out var prefab)
                                               ? prefab
                                               : MapEntityPrefab.FindByName(ItemPrefabIdentifier.Value) as ItemPrefab;
                        prevContentPackagesHash = ContentPackageManager.EnabledPackages.MergedHash;
                    }

                    return cachedItemPrefab;
                }
            }

            public override UInt32 UintIdentifier { get; }

            public override IEnumerable<ItemPrefab> ItemPrefabs => ItemPrefab == null ? Enumerable.Empty<ItemPrefab>() : ItemPrefab.ToEnumerable();

            public override ItemPrefab FirstMatchingPrefab => ItemPrefab;


            public override bool MatchesItem(Item item)
            {
                return item?.Prefab.Identifier == (ItemPrefab?.Identifier ?? ItemPrefabIdentifier);
            }

            public RequiredItemByIdentifier(Identifier itemPrefab, int amount, float minCondition, float maxCondition, bool useCondition, LocalizedString overrideDescription, LocalizedString overrideHeader) :
                base(amount, minCondition, maxCondition, useCondition, overrideDescription, overrideHeader, defaultItem: Identifier.Empty)
            {
                ItemPrefabIdentifier = itemPrefab;
                using MD5 md5 = MD5.Create();
                UintIdentifier = ToolBoxCore.IdentifierToUint32Hash(itemPrefab, md5);
            }

            public override string ToString()
            {
                return $"{base.ToString()} ({ItemPrefabIdentifier})";
            }
        }

        public class RequiredItemByTag : RequiredItem
        {
            public readonly Identifier Tag;

            public override UInt32 UintIdentifier { get; }

            private readonly List<ItemPrefab> cachedPrefabs = new List<ItemPrefab>();

            private Md5Hash prevContentPackagesHash;

            public override IEnumerable<ItemPrefab> ItemPrefabs
            {
                get
                {
                    if (prevContentPackagesHash == null ||
                        !prevContentPackagesHash.Equals(ContentPackageManager.EnabledPackages.MergedHash))
                    {
                        cachedPrefabs.Clear();
                        cachedPrefabs.AddRange(ItemPrefab.Prefabs.Where(p => p.Tags.Contains(Tag)));
                        prevContentPackagesHash = ContentPackageManager.EnabledPackages.MergedHash;
                    }
                    return cachedPrefabs;
                }
            }

            public override ItemPrefab FirstMatchingPrefab => ItemPrefabs.FirstOrDefault();

            public override bool MatchesItem(Item item)
            {
                if (item == null) { return false; }
                return item.HasTag(Tag);
            }

            public RequiredItemByTag(Identifier tag, int amount, float minCondition, float maxCondition, bool useCondition, LocalizedString overrideDescription, LocalizedString overrideHeader, Identifier defaultItem)
                : base(amount, minCondition, maxCondition, useCondition, overrideDescription, overrideHeader, defaultItem)
            {
                Tag = tag;
                using MD5 md5 = MD5.Create();
                //add "tag:" to the hash, so we don't get a hash collision between recipes configured as identifier="smth" and tag="smth"
                UintIdentifier = ToolBoxCore.IdentifierToUint32Hash(("tag:" + tag).ToIdentifier(), md5);
            }

            public override string ToString()
            {
                return $"{base.ToString()} ({Tag})";
            }
        }

        public readonly Identifier TargetItemPrefabIdentifier;
        public ItemPrefab TargetItem => ItemPrefab.Prefabs[TargetItemPrefabIdentifier];

        private readonly Lazy<LocalizedString> displayName;
        public LocalizedString DisplayName  
            => ItemPrefab.Prefabs.ContainsKey(TargetItemPrefabIdentifier) ? displayName.Value : "";
        public readonly ImmutableArray<RequiredItem> RequiredItems;
        public readonly ImmutableArray<Identifier> SuitableFabricatorIdentifiers;
        public readonly float RequiredTime;
        public readonly int RequiredMoney;
        public readonly bool RequiresRecipe; 
        public readonly bool HideIfNoRecipe;
        public readonly float OutCondition; //Percentage-based from 0 to 1
        public readonly ImmutableArray<Skill> RequiredSkills;
        public readonly uint RecipeHash;
        public readonly int Amount;
        public readonly int? Quality;
        public readonly bool HideForNonTraitors;
        public readonly InvSlotType MoveToSlot;

        /// <summary>
        /// How many of this item the fabricator can create (< 0 = unlimited)
        /// </summary>
        public readonly int FabricationLimitMin, FabricationLimitMax;

        public FabricationRecipe(ContentXElement element, Identifier itemPrefab)
        {
            TargetItemPrefabIdentifier = itemPrefab;
            var displayNameIdentifier = element.GetAttributeIdentifier("displayname", "");
            displayName = new Lazy<LocalizedString>(() => displayNameIdentifier.IsEmpty
                ? TargetItem.Name
                : TextManager.GetWithVariable($"DisplayName.{displayNameIdentifier}", "[itemname]", TargetItem.Name));

            SuitableFabricatorIdentifiers = element.GetAttributeIdentifierArray("suitablefabricators", Array.Empty<Identifier>()).ToImmutableArray();

            var requiredSkills = new List<Skill>();
            RequiredTime = element.GetAttributeFloat("requiredtime", 1.0f);
            RequiredMoney = element.GetAttributeInt("requiredmoney", 0);
            OutCondition = element.GetAttributeFloat("outcondition", 1.0f);
            if (OutCondition > 1.0f)
            {
                DebugConsole.AddWarning($"Error in \"{itemPrefab}\"'s fabrication recipe: out condition is above 100% ({OutCondition * 100}).",
                    element.ContentPackage);
            }
            var requiredItems = new List<RequiredItem>();
            RequiresRecipe = element.GetAttributeBool("requiresrecipe", false);
            HideIfNoRecipe = element.GetAttributeBool("hideifnorecipe", false);
            Amount = element.GetAttributeInt("amount", 1);

            int limitDefault = element.GetAttributeInt("fabricationlimit", -1);
            FabricationLimitMin = element.GetAttributeInt(nameof(FabricationLimitMin), limitDefault);
            FabricationLimitMax = element.GetAttributeInt(nameof(FabricationLimitMax), limitDefault);

            HideForNonTraitors = element.GetAttributeBool(nameof(HideForNonTraitors), false);
            MoveToSlot = element.GetAttributeEnum(nameof(MoveToSlot), InvSlotType.None);

            if (element.GetAttribute(nameof(Quality)) != null)
            {
                Quality = element.GetAttributeInt(nameof(Quality), 0);
            }

            foreach (var subElement in element.Elements())
            {
                switch (subElement.Name.ToString().ToLowerInvariant())
                {
                    case "requiredskill":
                        if (subElement.GetAttribute("name") != null)
                        {
                            DebugConsole.ThrowError("Error in fabricable item " + itemPrefab + "! Use skill identifiers instead of names.",
                                contentPackage: element.ContentPackage);
                            continue;
                        }

                        requiredSkills.Add(new Skill(
                            subElement.GetAttributeIdentifier("identifier", ""),
                            subElement.GetAttributeInt("level", 0)));
                        break;
                    case "item":
                    case "requireditem":
                        Identifier requiredItemIdentifier = subElement.GetAttributeIdentifier("identifier", Identifier.Empty);
                        Identifier requiredItemTag = subElement.GetAttributeIdentifier("tag", Identifier.Empty);
                        if (requiredItemIdentifier == Identifier.Empty && requiredItemTag == Identifier.Empty)
                        {
                            DebugConsole.ThrowError("Error in fabricable item " + itemPrefab + "! One of the required items has no identifier or tag.",
                                contentPackage: element.ContentPackage);
                            continue;
                        }

                        float minCondition = subElement.GetAttributeFloat("mincondition", 1.0f);
                        float maxCondition = subElement.GetAttributeFloat("maxcondition", 1.0f);
                        //Substract mincondition from required item's condition or delete it regardless?
                        bool useCondition = subElement.GetAttributeBool("usecondition", true);
                        int amount = subElement.GetAttributeInt("count", subElement.GetAttributeInt("amount", 1));

                        LocalizedString overrideDescription = string.Empty;
                        if (subElement.GetAttributeString("description", string.Empty) is string descriptionTag && !descriptionTag.IsNullOrEmpty())
                        {
                            overrideDescription = TextManager.Get(descriptionTag);
                        }
                        LocalizedString overrideHeader = string.Empty;
                        if (subElement.GetAttributeString("header", string.Empty) is string headerTag && !headerTag.IsNullOrEmpty())
                        {
                            overrideHeader = TextManager.Get(headerTag);
                        }

                        if (requiredItemIdentifier != Identifier.Empty)
                        {
                            var existing = requiredItems.FindIndex(r =>
                                r is RequiredItemByIdentifier ri &&
                                ri.ItemPrefabIdentifier == requiredItemIdentifier &&
                                MathUtils.NearlyEqual(r.MinCondition, minCondition) &&
                                MathUtils.NearlyEqual(r.MaxCondition, maxCondition));
                            if (existing >= 0)
                            {
                                amount += requiredItems[existing].Amount;
                                requiredItems.RemoveAt(existing);
                            }
                            requiredItems.Add(new RequiredItemByIdentifier(requiredItemIdentifier, amount, minCondition, maxCondition, useCondition, overrideDescription, overrideHeader));
                        }
                        else
                        {
                            var existing = requiredItems.FindIndex(r =>
                                r is RequiredItemByTag rt &&
                                rt.Tag == requiredItemTag &&
                                MathUtils.NearlyEqual(r.MinCondition, minCondition) &&
                                MathUtils.NearlyEqual(r.MaxCondition, maxCondition));
                            if (existing >= 0)
                            {
                                amount += requiredItems[existing].Amount;
                                requiredItems.RemoveAt(existing);
                            }
                            Identifier defaultItem = subElement.GetAttributeIdentifier("defaultitem", Identifier.Empty);
                            requiredItems.Add(new RequiredItemByTag(requiredItemTag, amount, minCondition, maxCondition, useCondition, overrideDescription, overrideHeader, defaultItem));
                        }
                        break;
                }
            }

            RequiredSkills = requiredSkills.ToImmutableArray();
            RequiredItems = requiredItems
                /*Put the items required by identifier first - since we must use specific items for those, we should check them before the ones that accept multiple items. 
                 Otherwise we might end up choosing the "specific item" as the multi-option ingredient, and not have enough left for the "specific item" requirement */
                .OrderBy(requiredItem => requiredItem is RequiredItemByIdentifier ? 0 : 1)
                .ToImmutableArray();

            RecipeHash = GenerateHash();
        }

        private uint GenerateHash()
        {
            using var md5 = MD5.Create();
            uint outputId = ToolBoxCore.IdentifierToUint32Hash(TargetItemPrefabIdentifier, md5);

            var requiredItems = string.Join(':', RequiredItems
                .Select(static i => $"{i.UintIdentifier}:{i.Amount}")
                .Select(static i => string.Join(',', i)));
            // above but include the item amount

            var requiredSkills = string.Join(':', RequiredSkills.Select(s => $"{s.Identifier}:{s.Level}"));

            uint retVal = ToolBoxCore.StringToUInt32Hash($"{Amount}|{outputId}|{RequiredTime}|{RequiresRecipe}|{requiredItems}|{requiredSkills}", md5);
            if (retVal == 0) { retVal = 1; }
            return retVal;
        }
    }

    public class PreferredContainer
    {
        public readonly ImmutableHashSet<Identifier> Primary;
        public readonly ImmutableHashSet<Identifier> Secondary;

        public readonly float SpawnProbability;
        public readonly float MaxCondition;
        public readonly float MinCondition;
        public readonly int MinAmount;
        public readonly int MaxAmount;
        // Overrides min and max, if defined.
        public readonly int Amount;
        public readonly bool CampaignOnly;
        public readonly bool NotCampaign;
        public readonly bool NotPvP;
        public readonly bool TransferOnlyOnePerContainer;
        public readonly bool AllowTransfersHere = true;

        public readonly float MinLevelDifficulty, MaxLevelDifficulty;

        public PreferredContainer(XElement element)
        {
            Primary = XMLExtensions.GetAttributeIdentifierArray(element, "primary", Array.Empty<Identifier>()).ToImmutableHashSet();
            Secondary = XMLExtensions.GetAttributeIdentifierArray(element, "secondary", Array.Empty<Identifier>()).ToImmutableHashSet();
            SpawnProbability = element.GetAttributeFloat("spawnprobability", 0.0f);
            MinAmount = element.GetAttributeInt("minamount", 0);
            MaxAmount = Math.Max(MinAmount, element.GetAttributeInt("maxamount", 0));
            Amount = element.GetAttributeInt("amount", 0);
            MaxCondition = element.GetAttributeFloat("maxcondition", 100f);
            MinCondition = element.GetAttributeFloat("mincondition", 0f);
            CampaignOnly = element.GetAttributeBool("campaignonly", CampaignOnly);
            NotCampaign = element.GetAttributeBool("notcampaign", NotCampaign);
            NotPvP = element.GetAttributeBool("notpvp", NotPvP);
            TransferOnlyOnePerContainer = element.GetAttributeBool("TransferOnlyOnePerContainer", TransferOnlyOnePerContainer);
            AllowTransfersHere = element.GetAttributeBool("AllowTransfersHere", AllowTransfersHere);

            MinLevelDifficulty = element.GetAttributeFloat(nameof(MinLevelDifficulty), float.MinValue);
            MaxLevelDifficulty = element.GetAttributeFloat(nameof(MaxLevelDifficulty), float.MaxValue);

            if (element.GetAttribute("spawnprobability") == null)
            {
                //if spawn probability is not defined but amount is, assume the probability is 1
                if (MaxAmount > 0 || Amount > 0)
                {
                    SpawnProbability = 1.0f;
                } 
            }
            else if (element.GetAttribute("minamount") == null && element.GetAttribute("maxamount") == null && element.GetAttribute("amount") == null)
            {
                //spawn probability defined but amount isn't, assume amount is 1
                MinAmount = MaxAmount = Amount = 1;
                SpawnProbability = element.GetAttributeFloat("spawnprobability", 0.0f);
            }
        }
    }

    public class SwappableItem
    {
        public int BasePrice { get; }

        public readonly bool CanBeBought;

        /// <summary>
        /// When multiple are factions are given, any of them will do. So e.g. requiredfactions="coalition,separatists" would make the item available on both.
        /// "None" can be used to make the item available in outposts belonging to no faction.
        /// </summary>
        public readonly ImmutableHashSet<Identifier> RequiredFactions;

        public readonly Identifier ReplacementOnUninstall;

        /// <summary>
        /// Types of submarines this item cannot be installed in through swapping (e.g. blockedsubmarinetypes="Player").
        /// Does not affect items that are already placed in the submarine.
        /// </summary>
        public readonly ImmutableHashSet<SubmarineType> BlockedSubmarineTypes;

        public string SpawnWithId;

        public Identifier SwapIdentifier;

        public readonly Vector2 SwapOrigin;

        public List<(Identifier requiredTag, Identifier swapTo)> ConnectedItemsToSwap = new List<(Identifier requiredTag, Identifier swapTo)>();

        public readonly Sprite SchematicSprite;

        /// <summary>
        /// Overrides the values of the properties of a component of the item, when another item is swapped to this one in a submarine of the given type.
        /// Not applied to items that are placed in the submarine normally (e.g. the items of the premade outposts), only when swapping.
        /// </summary>
        /// <param name="SubmarineType">The type of the submarine the item must be in for the override to apply.</param>
        /// <param name="TargetComponent">The name of the component type the override applies to, e.g. Fabricator.</param>
        /// <param name="Values">Serialized property name -> value as a string. Applied to the component when the item is swapped in.</param>
        public readonly record struct ParameterOverride(SubmarineType SubmarineType, Identifier TargetComponent, ImmutableDictionary<Identifier, string> Values);

        public ImmutableArray<ParameterOverride> ParameterOverrides { get; private set; } = ImmutableArray<ParameterOverride>.Empty;

        public int GetPrice(Location location = null)
        {
            int price = location?.GetAdjustedMechanicalCost(BasePrice) ?? BasePrice;
            if (GameMain.GameSession?.Campaign is CampaignMode campaign)
            {
                price = (int)(price * campaign.Settings.ShipyardPriceMultiplier);
            }
            return price;
        }

        /// <summary>
        /// Determines if the item is available for swap at the specified location and with the given (optional) parameters.
        /// </summary>
        /// <param name="requiredSwapIdentifier">An identifier for optionally filtering for specific category of items with matching SwapIdentifier.</param>
        /// <param name="itemReplacementOnUninstall">An identifier of the item that we can replace the item when uninstalling. When matched, the method returns true before evaluating the rest of the conditions.</param>
        /// <param name="location">The location to check for availability. Uses the current location if null (default).</param>
        /// <returns>True if the item can be replaced (optional), bought, SwapIdentifier matches (optional), and if the item is available for swap at the specified location. Note that if any required factions are defined and the location is null, the method returns false. If no factions are defined, the method returns true.</returns>
        public bool IsAvailableForSwapping(Identifier? requiredSwapIdentifier = null, Identifier? itemReplacementOnUninstall = null, Location location = null)
        {
            if (itemReplacementOnUninstall.HasValue && itemReplacementOnUninstall == ReplacementOnUninstall)
            {
                // Matches the replacement on uninstallation (item identifier)
                return true;
            }
            if (!CanBeBought) { return false; }
            if (requiredSwapIdentifier.HasValue && requiredSwapIdentifier != SwapIdentifier)
            {
                // Does not match the required SwapIdentifier (category)
                return false;
            }
            if (RequiredFactions == null || RequiredFactions.None()) { return true; }
            location ??= GameMain.GameSession?.Campaign?.CurrentLocation;
            if (location == null) { return false; }
            Identifier primaryFaction = location.Faction?.Prefab.Identifier ?? Identifier.Empty;
            Identifier secondaryFaction = location.SecondaryFaction?.Prefab.Identifier ?? Identifier.Empty;
            // Also accept the original owner to allow faction-specific items to be installed in outposts claimed by a player
            Identifier originalFaction = location.OriginalFaction?.Prefab.Identifier ?? Identifier.Empty;
            return RequiredFactions.Contains(primaryFaction) || RequiredFactions.Contains(secondaryFaction) || RequiredFactions.Contains(originalFaction) || 
                    (location.Faction == null && RequiredFactions.Contains("None".ToIdentifier()));
        }

        public SwappableItem(ContentXElement element)
        {
            BasePrice = Math.Max(element.GetAttributeInt("price", 0), 0);
            SwapIdentifier = element.GetAttributeIdentifier("swapidentifier", Identifier.Empty);
            CanBeBought = element.GetAttributeBool("canbebought", BasePrice != 0);
            List<Identifier> requiredFactions = element.GetAttributeIdentifierArray("requiredfactions", Array.Empty<Identifier>()).ToList();
            Identifier requiredFaction = element.GetAttributeIdentifier("requiredfaction", Identifier.Empty);
            if (!requiredFaction.IsEmpty)
            {
                requiredFactions.Add(requiredFaction);
            }
            RequiredFactions = requiredFactions.ToImmutableHashSet();
            ReplacementOnUninstall = element.GetAttributeIdentifier("replacementonuninstall", "");
            SwapOrigin = element.GetAttributeVector2("origin", Vector2.One);
            SpawnWithId = element.GetAttributeString("spawnwithid", string.Empty);

            var blockedSubmarineTypes = new HashSet<SubmarineType>();
            foreach (string typeName in element.GetAttributeStringArray("blockedsubmarinetypes", Array.Empty<string>()))
            {
                if (Enum.TryParse(typeName.Trim(), ignoreCase: true, out SubmarineType blockedType))
                {
                    blockedSubmarineTypes.Add(blockedType);
                }
                else
                {
                    DebugConsole.ThrowError($"Error in item prefab \"{element.Parent?.GetAttributeString("identifier", string.Empty)}\": invalid submarine type \"{typeName}\" in BlockedSubmarineTypes.",
                        contentPackage: element.ContentPackage);
                }
            }
            BlockedSubmarineTypes = blockedSubmarineTypes.ToImmutableHashSet();

            foreach (var subElement in element.Elements())
            {
                switch (subElement.Name.ToString().ToLowerInvariant())
                {
                    case "schematicsprite":
                        SchematicSprite = new Sprite(subElement);
                        break;
                    case "swapconnecteditem":
                        ConnectedItemsToSwap.Add(
                            (subElement.GetAttributeIdentifier("tag", ""), 
                            subElement.GetAttributeIdentifier("swapto", "")));
                        break;
                    case "parameteroverride":
                        if (TryParseParameterOverride(subElement, out var parameterOverride))
                        {
                            ParameterOverrides = ParameterOverrides.Add(parameterOverride);
                        }
                        break;
                }
            }
        }

        private static bool TryParseParameterOverride(ContentXElement element, out ParameterOverride parameterOverride)
        {
            parameterOverride = default;
            string itemIdentifier = element.Parent?.Parent?.GetAttributeString("identifier", string.Empty) ?? string.Empty;

            if (!Enum.TryParse(element.GetAttributeString("submarinetype", string.Empty), ignoreCase: true, out SubmarineType submarineType))
            {
                DebugConsole.ThrowError($"Error in item prefab \"{itemIdentifier}\": ParameterOverride has a missing or invalid submarine type. Ignoring the override.",
                    contentPackage: element.ContentPackage);
                return false;
            }
            Identifier targetComponent = element.GetAttributeIdentifier("targetcomponent", Identifier.Empty);
            if (targetComponent.IsEmpty)
            {
                DebugConsole.ThrowError($"Error in item prefab \"{itemIdentifier}\": ParameterOverride has no target component. Ignoring the override.",
                    contentPackage: element.ContentPackage);
                return false;
            }

            var values = ImmutableDictionary.CreateBuilder<Identifier, string>();
            foreach (XAttribute attribute in element.Attributes())
            {
                string attributeName = attribute.Name.LocalName;
                if (attributeName.Equals("submarinetype", StringComparison.OrdinalIgnoreCase) ||
                    attributeName.Equals("targetcomponent", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                values[attributeName.ToIdentifier()] = attribute.Value;
            }
            parameterOverride = new ParameterOverride(submarineType, targetComponent, values.ToImmutable());
            return true;
        }
    }

    public partial class ItemPrefab : MapEntityPrefab, IImplementsVariants<ItemPrefab>
    {
        public static readonly PrefabCollection<ItemPrefab> Prefabs = new PrefabCollection<ItemPrefab>();

        public const float DefaultInteractDistance = 120.0f;

        //default size
        public Vector2 Size { get; private set; }

        private PriceInfo defaultPrice;
        public PriceInfo DefaultPrice => defaultPrice;
        private ImmutableDictionary<Identifier, PriceInfo> StorePrices { get; set; }
        public bool CanBeBought => (DefaultPrice != null && DefaultPrice.CanBeBought) ||
            (StorePrices != null && StorePrices.Any(p => p.Value.CanBeBought));
        /// <summary>
        /// Any item with a Price element in the definition can be sold everywhere.
        /// </summary>
        public bool CanBeSold => DefaultPrice != null;

        /// <summary>
        /// Defines areas where the item can be interacted with. If RequireBodyInsideTrigger is set to true, the character
        /// has to be within the trigger to interact. If it's set to false, having the cursor within the trigger is enough.
        /// </summary>
        public ImmutableArray<Rectangle> Triggers { get; private set; }

        private ImmutableDictionary<Identifier, float> treatmentSuitability;

        /// <summary>
        /// Is this prefab overriding a prefab in another content package
        /// </summary>
        public bool IsOverride => Prefabs.IsOverride(this);

        private readonly ContentXElement originalElement;
        public ContentXElement ConfigElement { get; private set; }

        /// <summary>
        /// Returns item component elements added to this item by item extensions
        /// </summary>
        public IEnumerable<ContentXElement> GetPluginComponentElements()
        {
            foreach (ContentXElement element in ItemExtensionPrefab.GetComponentElements(Identifier, Tags
                        //order the tags to ensure they're in a deterministic order, and that everyone instantiates the components in the same order
                        .OrderBy(t => t.Value)))
            {
                yield return element;
            }

            foreach (PluginData data in PluginData.LoadedPluginData)
            {
                if (data.AdditionalItemComponents.TryGetValue(Identifier, out HashSet<ContentXElement> identifierElements))
                {
                    foreach (ContentXElement element in identifierElements) { yield return element; }
                }

                foreach (Identifier tag in Tags
                        //order the tags to ensure they're in a deterministic order, and that everyone instantiates the components in the same order
                        .OrderBy(t => t.Value))
                {
                    if (tag == Identifier)
                    {
                        // Prevent adding the additional component twice if the item identifier and the tag happen to be the same
                        continue;
                    }

                    if (data.AdditionalItemComponents.TryGetValue(tag, out HashSet<ContentXElement> tagElements))
                    {
                        foreach (ContentXElement element in tagElements) { yield return element; }
                    }
                }
            }
        }

        public ImmutableArray<DeconstructItem> DeconstructItems { get; private set; }

        public ImmutableDictionary<uint, FabricationRecipe> FabricationRecipes { get; private set; }

        public float DeconstructTime { get; private set; }

        public float DeconstructTimeInOutposts { get; private set; }

        public bool AllowDeconstruct { get; private set; }

        //Containers (by identifiers or tags) that this item should be placed in. These are preferences, which are not enforced.
        public ImmutableArray<PreferredContainer> PreferredContainers { get; private set; }

        public ImmutableArray<SkillRequirementHint> SkillRequirementHints { get; private set; }

        public SwappableItem SwappableItem
        {
            get;
            private set;
        }

        public readonly struct CommonnessInfo
        {
            public float Commonness
            {
                get
                {
                    return commonness;
                }
            }
            public float AbyssCommonness
            {
                get
                {
                    return abyssCommonness ?? 0.0f;
                }
            }
            public float CaveCommonness
            {
                get
                {
                    return caveCommonness ?? Commonness;
                }
            }
            public bool CanAppear
            {
                get
                {
                    if (Commonness > 0.0f) { return true; }
                    if (AbyssCommonness > 0.0f) { return true; }
                    if (CaveCommonness > 0.0f) { return true; }
                    return false;
                }
            }

            public readonly float commonness;
            public readonly float? abyssCommonness;
            public readonly float? caveCommonness;

            public CommonnessInfo(XElement element)
            {
                this.commonness = Math.Max(element?.GetAttributeFloat("commonness", 0.0f) ?? 0.0f, 0.0f);

                float? abyssCommonness = null;
                XAttribute abyssCommonnessAttribute = element?.GetAttribute("abysscommonness") ?? element?.GetAttribute("abyss");
                if (abyssCommonnessAttribute != null)
                {
                    abyssCommonness = Math.Max(abyssCommonnessAttribute.GetAttributeFloat(0.0f), 0.0f);
                }
                this.abyssCommonness = abyssCommonness;

                float? caveCommonness = null;
                XAttribute caveCommonnessAttribute = element?.GetAttribute("cavecommonness") ?? element?.GetAttribute("cave");
                if (caveCommonnessAttribute != null)
                {
                    caveCommonness =  Math.Max(caveCommonnessAttribute.GetAttributeFloat(0.0f), 0.0f);
                }
                this.caveCommonness = caveCommonness;
            }

            public CommonnessInfo(float commonness, float? abyssCommonness, float? caveCommonness)
            {
                this.commonness = commonness;
                this.abyssCommonness = abyssCommonness != null ? (float?)Math.Max(abyssCommonness.Value, 0.0f) : null;
                this.caveCommonness = caveCommonness != null ? (float?)Math.Max(caveCommonness.Value, 0.0f) : null;
            }

            public CommonnessInfo WithInheritedCommonness(CommonnessInfo? parentInfo)
            {
                return new CommonnessInfo(commonness,
                    abyssCommonness ?? parentInfo?.abyssCommonness,
                    caveCommonness ?? parentInfo?.caveCommonness);
            }

            public CommonnessInfo WithInheritedCommonness(params CommonnessInfo?[] parentInfos)
            {
                CommonnessInfo info = this;
                foreach (var parentInfo in parentInfos)
                {
                    info = info.WithInheritedCommonness(parentInfo);
                }
                return info;
            }

            public float GetCommonness(Level.TunnelType tunnelType)
            {
                if (tunnelType == Level.TunnelType.Cave)
                {
                    return CaveCommonness;
                }
                else
                {
                    return Commonness;
                }
            }
        }

        /// <summary>
        /// How likely it is for the item to spawn in a level of a given type.
        /// </summary>
        private ImmutableDictionary<Identifier, CommonnessInfo> LevelCommonness { get; set; }

        public readonly struct FixedQuantityResourceInfo(int clusterQuantity, int clusterSize, bool isIslandSpecific, bool allowAtStart, bool allowAtEnd)
        {
            public readonly int ClusterQuantity = clusterQuantity;
            public readonly int ClusterSize = clusterSize;
            public readonly bool IsIslandSpecific = isIslandSpecific;
            public readonly bool AllowAtStart = allowAtStart;
            public readonly bool AllowAtEnd = allowAtEnd;

            public FixedQuantityResourceInfo(ContentXElement element) :
                this(
                    clusterQuantity: element.GetAttributeInt(nameof(ClusterQuantity), 0),
                    clusterSize: element.GetAttributeInt(nameof(ClusterSize), 0),
                    isIslandSpecific: element.GetAttributeBool(nameof(IsIslandSpecific), false),
                    allowAtStart: element.GetAttributeBool(nameof(AllowAtStart), true),
                    allowAtEnd: element.GetAttributeBool(nameof(AllowAtEnd), true))
            {                
            }

        }

        public ImmutableDictionary<Identifier, FixedQuantityResourceInfo> LevelQuantity { get; private set; }

        private bool canSpriteFlipX;
        public override bool CanSpriteFlipX => canSpriteFlipX;

        private bool canSpriteFlipY;
        public override bool CanSpriteFlipY => canSpriteFlipY;

        /// <summary>
        /// Can the item be chosen as extra cargo in multiplayer. If not set, the item is available if it can be bought from outposts in the campaign.
        /// </summary>
        public bool? AllowAsExtraCargo { get; private set; }

        public bool RandomDeconstructionOutput { get; private set; }

        public int RandomDeconstructionOutputAmount { get; private set; }

        private Sprite sprite;
        public override Sprite Sprite => sprite;

        public override string OriginalName { get; }

        private LocalizedString name;
        public override LocalizedString Name => name;

        private ImmutableHashSet<Identifier> tags;
        public override ImmutableHashSet<Identifier> Tags => tags;

        private ImmutableHashSet<Identifier> allowedLinks;
        public override ImmutableHashSet<Identifier> AllowedLinks => allowedLinks;

        private MapEntityCategory category;
        public override MapEntityCategory Category => category;

        private ImmutableHashSet<string> aliases;
        public override ImmutableHashSet<string> Aliases => aliases;

        //how close the Character has to be to the item to pick it up
        [Serialize(DefaultInteractDistance, IsPropertySaveable.No)]
        public float InteractDistance { get; private set; }

        // this can be used to allow items which are behind other items tp
        [Serialize(0.0f, IsPropertySaveable.No)]
        public float InteractPriority { get; private set; }

        [Serialize(false, IsPropertySaveable.No)]
        public bool InteractThroughWalls { get; private set; }

        [Serialize(false, IsPropertySaveable.No, description: "Hides the condition bar displayed at the bottom of the inventory slot the item is in.")]
        public bool HideConditionBar { get; set; }

        [Serialize(false, IsPropertySaveable.No, description: "Hides the condition displayed in the item's tooltip.")]
        public bool HideConditionInTooltip { get; set; }

        [Serialize("", IsPropertySaveable.No, description: "If set, the item's tooltip displays if the given fabrication recipe has been unlocked or not. The actual unlocking of the recipe should be handled in a status effect.")]
        public Identifier[] UnlockedRecipeInToolTip { get; set; }

        //if true and the item has trigger areas defined, characters need to be within the trigger to interact with the item
        //if false, trigger areas define areas that can be used to highlight the item
        [Serialize(true, IsPropertySaveable.No)]
        public bool RequireBodyInsideTrigger { get; private set; }

        //if true and the item has trigger areas defined, players can only highlight the item when the cursor is on the trigger
        [Serialize(false, IsPropertySaveable.No)]
        public bool RequireCursorInsideTrigger { get; private set; }

        //if true then players can only highlight the item if its targeted for interaction by a campaign event
        [Serialize(false, IsPropertySaveable.No)]
        public bool RequireCampaignInteract
        {
            get;
            private set;
        }

        /// <summary>
        /// Should the camera focus on the item when selected.
        /// </summary>
        [Serialize(false, IsPropertySaveable.No)]
        public bool FocusOnSelected { get; private set; }

        /// <summary>
        /// The amount of camera offset when the item is selected, i.e. how far the camera can be moved from the item.
        /// </summary>
        [Serialize(0.0f, IsPropertySaveable.No)]
        public float OffsetOnSelected { get; private set; }

        [Serialize(false, IsPropertySaveable.No, description: "Should the character who's selected the item grab it (hold their hand on it, the same way as they do when repairing)? Defaults to true on items that have an ItemContainer component.")]
        public bool GrabWhenSelected { get; set; }

        [Serialize(true, IsPropertySaveable.No, description: "Are AI characters allowed to deselect the item when they're idling (and wander off?).")]
        public bool AllowDeselectWhenIdling { get; private set; }

        private float health;

        [Serialize(100.0f, IsPropertySaveable.No)]
        public float Health 
        {
            get { return health; }
            private set
            {
                //don't allow health values higher than this, because they lead to various issues:
                //e.g. integer overflows when we're casting to int to display a health value, value being set to float.Infinity if it's high enough
                health = Math.Min(value, 1000000.0f);
            }
        }

        [Serialize(false, IsPropertySaveable.No)]
        public bool AllowSellingWhenBroken { get; private set; }

        [Serialize(false, IsPropertySaveable.No)]
        public bool AllowStealingAlways { get; private set; }

        [Serialize(false, IsPropertySaveable.No)]
        public bool Indestructible { get; private set; }

        [Serialize(false, IsPropertySaveable.No)]
        public bool DamagedByExplosions { get; private set; }

        [Serialize(false, IsPropertySaveable.No)]
        public bool DamagedByContainedItemExplosions { get; private set; }

        [Serialize(1f, IsPropertySaveable.No)]
        public float ExplosionDamageMultiplier { get; private set; }

        [Serialize(1f, IsPropertySaveable.No)]
        public float ItemDamageMultiplier { get; private set; }

        [Serialize(false, IsPropertySaveable.No)]
        public bool DamagedByProjectiles { get; private set; }

        [Serialize(false, IsPropertySaveable.No)]
        public bool DamagedByMeleeWeapons { get; private set; }

        [Serialize(false, IsPropertySaveable.No)]
        public bool DamagedByRepairTools { get; private set; }

        [Serialize(false, IsPropertySaveable.No)]
        public bool DamagedByMonsters { get; private set; }

        [Serialize(false, IsPropertySaveable.No, "If true, submarine impacts will trigger OnImpact effects. Only applies to items with a null or non-dynamic physics body - items with dynamic bodies always react to impacts.")]
        public bool ReceiveSubmarineImpacts { get; set; }

        [Serialize(0.0f, IsPropertySaveable.No)]
        public float OnDamagedThreshold { get; set; }

        [Serialize(0.0f, IsPropertySaveable.No)]
        public float SonarSize
        {
            get;
            private set;
        }

        [Serialize(false, IsPropertySaveable.No)]
        public bool UseInHealthInterface { get; private set; }

        /// <summary>
        /// Minimum number of functional hands the user needs in order to use this item through the health interface.
        /// Defaults to 1. Only relevant when <see cref="UseInHealthInterface"/> is true.
        /// </summary>
        [Serialize(1, IsPropertySaveable.No)]
        public int UseInHealthInterfaceMinHandsRequired { get; private set; }

        /// <summary>
        /// If true, this item can only be applied through the health interface to a limb flagged as <see cref="Limb.IsAmputable"/>.
        /// Only relevant when <see cref="UseInHealthInterface"/> is true.
        /// </summary>
        [Serialize(false, IsPropertySaveable.No)]
        public bool RequireAmputableLimb { get; private set; }

        [Serialize(false, IsPropertySaveable.No)]
        public bool DisableItemUsageWhenSelected { get; private set; }

        [Serialize("metalcrate", IsPropertySaveable.No)]
        public string CargoContainerIdentifier { get; private set; }

        [Serialize(false, IsPropertySaveable.No)]
        public bool UseContainedSpriteColor { get; private set; }

        [Serialize(false, IsPropertySaveable.No)]
        public bool UseContainedInventoryIconColor { get; private set; }
        
        [Serialize(0.0f, IsPropertySaveable.No)]
        public float AddedRepairSpeedMultiplier
        {
            get;
            private set;
        }

        [Serialize(0.0f, IsPropertySaveable.No)]
        public float AddedPickingSpeedMultiplier
        {
            get;
            private set;
        }

        [Serialize(false, IsPropertySaveable.No)]
        public bool CannotRepairFail
        {
            get;
            private set;
        }

        [Serialize(null, IsPropertySaveable.No)]
        public string EquipConfirmationText { get; set; }

        [Serialize(true, IsPropertySaveable.No, description: "Can the item be rotated in the submarine editor?")]
        public bool AllowRotatingInEditor { get; set; }

        [Serialize(false, IsPropertySaveable.No)]
        public bool ShowContentsInTooltip { get; private set; }

        [Serialize(true, IsPropertySaveable.No)]
        public bool CanFlipX { get; private set; }
        
        [Serialize(true, IsPropertySaveable.No)]
        public bool CanFlipY { get; private set; }

        [Serialize(0.01f, IsPropertySaveable.No)]
        public float MinScale { get; private set; }

        [Serialize(10.0f, IsPropertySaveable.No)]
        public float MaxScale { get; private set; }

        [Serialize(false, IsPropertySaveable.No, description: "Bots avoid rooms with dangerous items in them.")]
        public bool IsDangerous { get; private set; }

        private int maxStackSize;
        [Serialize(1, IsPropertySaveable.No)]
        public int MaxStackSize
        {
            get { return maxStackSize; }
            private set { maxStackSize = MathHelper.Clamp(value, 1, Inventory.MaxPossibleStackSize); }
        }

        private int maxStackSizeCharacterInventory;
        [Serialize(-1, IsPropertySaveable.No, description: "Maximum stack size when the item is in a character inventory.")]
        public int MaxStackSizeCharacterInventory
        {
            get { return maxStackSizeCharacterInventory; }
            private set { maxStackSizeCharacterInventory = Math.Min(value, Inventory.MaxPossibleStackSize); }
        }

        private int maxStackSizeHoldableOrWearableInventory;
        [Serialize(-1, IsPropertySaveable.No, description: 
            "Maximum stack size when the item is inside a holdable or wearable item. "+
            "If not set, defaults to MaxStackSizeCharacterInventory.")]
        public int MaxStackSizeHoldableOrWearableInventory
        {
            get { return maxStackSizeHoldableOrWearableInventory; }
            private set { maxStackSizeHoldableOrWearableInventory = Math.Min(value, Inventory.MaxPossibleStackSize); }
        }

        public int GetMaxStackSize(Inventory inventory)
        {
            int extraStackSize = inventory switch
            {
                ItemInventory { Owner: Item it } i => (int)it.StatManager.GetAdjustedValueAdditive(ItemTalentStats.ExtraStackSize, i.ExtraStackSize),
                CharacterInventory { Owner: Character { Info: { } info } } i => 
                    i.ExtraStackSize + EnumExtensions.GetIndividualFlags(Category).Sum(c => (int)info.GetSavedStatValueWithAll(StatTypes.InventoryExtraStackSize, c.ToIdentifier())),
                not null => inventory.ExtraStackSize,
                null => 0
            };

            if (inventory is CharacterInventory && maxStackSizeCharacterInventory > 0)
            {
                return MaxStackWithExtra(maxStackSizeCharacterInventory, extraStackSize);
            }
            else if (inventory?.Owner is Item item && 
                (item.GetComponent<Holdable>() is { Attachable: false } || item.GetComponent<Wearable>() != null))
            {
                if (maxStackSizeHoldableOrWearableInventory > 0)
                {
                    return MaxStackWithExtra(maxStackSizeHoldableOrWearableInventory, extraStackSize);
                }
                else if (maxStackSizeCharacterInventory > 0)
                {
                    //if maxStackSizeHoldableOrWearableInventory is not set, it defaults to maxStackSizeCharacterInventory
                    return MaxStackWithExtra(maxStackSizeCharacterInventory, extraStackSize);
                }
            }

            return MaxStackWithExtra(maxStackSize, extraStackSize);

            static int MaxStackWithExtra(int maxStackSize, int extraStackSize)
            {
                extraStackSize = Math.Max(extraStackSize, 0);
                if (maxStackSize == 1)
                {
                    return Math.Min(maxStackSize, Inventory.MaxPossibleStackSize);
                }
                return Math.Min(maxStackSize + extraStackSize, Inventory.MaxPossibleStackSize);
            }
        }

        [Serialize(false, IsPropertySaveable.No)]
        public bool AllowDroppingOnSwap { get; private set; }

        public ImmutableHashSet<Identifier> AllowDroppingOnSwapWith { get; private set; }

        [Serialize(false, IsPropertySaveable.No, "If enabled, the item is not transferred when the player transfers items between subs.")]
        public bool DontTransferBetweenSubs { get; private set; }

        [Serialize(true, IsPropertySaveable.No)]
        public bool ShowHealthBar { get; private set; }

        [Serialize(1f, IsPropertySaveable.No, description: $"How much the bots prioritize this item when they seek for items. For example, bots prioritize less exosuit than the other diving suits. Defaults to 1. Note that there's also a specific {nameof(ItemComponent.CombatPriority)} for items that can be used as handheld weapons.")]
        public float BotPriority { get; private set; }

        [Serialize(true, IsPropertySaveable.No)]
        public bool ShowNameInHealthBar { get; private set; }

        [Serialize(false, IsPropertySaveable.No, description:"Should the bots shoot at this item with turret or not? Disabled by default.")]
        public bool IsAITurretTarget { get; private set; }

        [Serialize(1.0f, IsPropertySaveable.No, description: "How much the bots prioritize shooting this item with turrets? Defaults to 1. Distance to the target affects the decision making.")]
        public float AITurretPriority { get; private set; }

        [Serialize(1.0f, IsPropertySaveable.No, description: "How much the bots prioritize shooting this item with slow turrets, like railguns? Defaults to 1. Not used if AITurretPriority is 0. Distance to the target affects the decision making.")]
        public float AISlowTurretPriority { get; private set; }

        [Serialize(float.PositiveInfinity, IsPropertySaveable.No, description: "The max distance at which the bots are allowed to target the items. Defaults to infinity.")]
        public float AITurretTargetingMaxDistance { get; private set; }

        [Serialize(false, IsPropertySaveable.Yes, description: "If enabled, taking items from this container is never considered stealing.")]
        public bool AllowStealingContainedItems { get; private set; }

        [Serialize("255,255,255,255", IsPropertySaveable.No, description: "Used in circuit box to set the color of the nodes.")]
        public Color SignalComponentColor { get; private set; }

        [Serialize(false, IsPropertySaveable.No, description: "If enabled, the player is unable to open the middle click menu when this item is selected.")]
        public bool DisableCommandMenuWhenSelected { get; set; }

        protected override Identifier DetermineIdentifier(XElement element)
        {
            Identifier identifier = base.DetermineIdentifier(element);
            string originalName = element.GetAttributeString("name", "");
            if (identifier.IsEmpty && !string.IsNullOrEmpty(originalName))
            {
                string categoryStr = element.GetAttributeString("category", "Misc");
                if (Enum.TryParse(categoryStr, true, out MapEntityCategory category) && category.HasFlag(MapEntityCategory.Legacy))
                {
                    identifier = GenerateLegacyIdentifier(originalName);
                }
            }
            return identifier;
        }

        public static Identifier GenerateLegacyIdentifier(string name)
        {
            return ($"legacyitem_{name.Replace(" ", "")}").ToIdentifier();
        }

        public ItemPrefab(ContentXElement element, ItemFile file) : base(element, file)
        {
            originalElement = element;
            ConfigElement = element;

            OriginalName = element.GetAttributeString("name", "");
            name = OriginalName;

            VariantOf = element.VariantOf();
            
            if (!VariantOf.IsEmpty) { return; } //don't even attempt to read the XML until the PrefabCollection readies up the parent to inherit from

            ParseConfigElement(variantOf: null);
        }

        public string GetTexturePath(ContentXElement subElement, ItemPrefab variantOf)
            => subElement.DoesAttributeReferenceFileNameAlone("texture")
                ? Path.GetDirectoryName(variantOf?.ContentFile.Path ?? ContentFile.Path)
                : "";

        private void ParseConfigElement(ItemPrefab variantOf)
        {
            string categoryStr = ConfigElement.GetAttributeString("category", "Misc");
            this.category = Enum.TryParse(categoryStr, true, out MapEntityCategory category)
                ? category
                : MapEntityCategory.Misc;

            //nameidentifier can be used to make multiple items use the same names and descriptions
            Identifier nameIdentifier = ConfigElement.GetAttributeIdentifier("nameidentifier", "");

            //only used if the item doesn't have a name/description defined in the currently selected language
            string fallbackNameIdentifier = ConfigElement.GetAttributeString("fallbacknameidentifier", "");

            name = TextManager.Get(nameIdentifier.IsEmpty
                    ? $"EntityName.{Identifier}"
                    : $"EntityName.{nameIdentifier}",
                $"EntityName.{fallbackNameIdentifier}");
            if (!string.IsNullOrEmpty(OriginalName))
            {
                name = name.Fallback(OriginalName);
            }

            if (category == MapEntityCategory.Wrecked)
            {
                name = TextManager.GetWithVariable("wreckeditemformat", "[name]", name);
            }

            name = GeneticMaterial.TryCreateName(this, ConfigElement);

            this.aliases =
                (ConfigElement.GetAttributeStringArray("aliases", null, convertToLowerInvariant: true) ??
                 ConfigElement.GetAttributeStringArray("Aliases", Array.Empty<string>(), convertToLowerInvariant: true))
                    .ToImmutableHashSet()
                    .Add(OriginalName.ToLowerInvariant());

            var triggers = new List<Rectangle>();
            var deconstructItems = new List<DeconstructItem>();
            var fabricationRecipes = new Dictionary<uint, FabricationRecipe>();
            var treatmentSuitability = new Dictionary<Identifier, float>();
            var storePrices = new Dictionary<Identifier, PriceInfo>();
            var preferredContainers = new List<PreferredContainer>();
            DeconstructTime = 1.0f;
            DeconstructTimeInOutposts = DeconstructTime;

            if (ConfigElement.GetAttribute("allowasextracargo") != null)
            {
                AllowAsExtraCargo = ConfigElement.GetAttributeBool("allowasextracargo", false);
            }

            List<Identifier> tags = ConfigElement.GetAttributeIdentifierArray("tags", Array.Empty<Identifier>()).ToList();
            //this was previously handled in ItemComponent, moved here to make it part of the immutable tags of the item
            if (ConfigElement.Descendants().Any(e => e.NameAsIdentifier() == "lightcomponent")) 
            {
                tags.Add("light".ToIdentifier());
            }
            this.tags = tags.ToImmutableHashSet();

            if (ConfigElement.GetAttribute("cargocontainername") != null)
            {
                DebugConsole.ThrowError($"Error in item prefab \"{ToString()}\" - cargo container should be configured using the item's identifier, not the name.",
                    contentPackage: ConfigElement.ContentPackage);
            }

            SerializableProperty.DeserializeProperties(this, ConfigElement);

            LoadDescription(ConfigElement);
            var skillRequirementHints = new List<SkillRequirementHint>();
            foreach (var skillRequirementHintElement in ConfigElement.GetChildElements("SkillRequirementHint"))
            {
                skillRequirementHints.Add(new SkillRequirementHint(skillRequirementHintElement));
            }
            if (skillRequirementHints.Any())
            {
                SkillRequirementHints = skillRequirementHints.ToImmutableArray();
            }

            var allowDroppingOnSwapWith = ConfigElement.GetAttributeIdentifierArray("allowdroppingonswapwith", Array.Empty<Identifier>());
            AllowDroppingOnSwapWith = allowDroppingOnSwapWith.ToImmutableHashSet();
            AllowDroppingOnSwap = allowDroppingOnSwapWith.Any();

            var levelCommonness = new Dictionary<Identifier, CommonnessInfo>();
            var levelQuantity = new Dictionary<Identifier, FixedQuantityResourceInfo>();

            List<FabricationRecipe> loadedRecipes = new List<FabricationRecipe>();
            foreach (ContentXElement subElement in ConfigElement.Elements())
            {
                switch (subElement.Name.ToString().ToLowerInvariant())
                {
                    case "sprite":
                        string spriteFolder = GetTexturePath(subElement, variantOf);

                        canSpriteFlipX = subElement.GetAttributeBool("canflipx", true);
                        canSpriteFlipY = subElement.GetAttributeBool("canflipy", true);

                        sprite = new Sprite(subElement, spriteFolder, lazyLoad: true);
                        if (subElement.GetAttribute("sourcerect") == null &&
                            subElement.GetAttribute("sheetindex") == null)
                        {
                            DebugConsole.ThrowError($"Warning - sprite sourcerect not configured for item \"{ToString()}\"!",
                                contentPackage: ConfigElement.ContentPackage);
                        }
                        Size = Sprite.size;

                        if (subElement.GetAttribute("name") == null && !Name.IsNullOrWhiteSpace())
                        {
                            Sprite.Name = Name.Value;
                        }
                        Sprite.EntityIdentifier = Identifier;
                        break;
                    case "price":
                        if (subElement.GetAttribute("baseprice") != null)
                        {
                            foreach (var priceInfo in PriceInfo.CreatePriceInfos(subElement, out defaultPrice))
                            {
                                if (priceInfo.StoreIdentifier.IsEmpty) { continue; }
                                if (storePrices.ContainsKey(priceInfo.StoreIdentifier))
                                {
                                    DebugConsole.AddWarning($"Error in item prefab \"{this}\": price for the store \"{priceInfo.StoreIdentifier}\" defined more than once.",
                                        ContentPackage);
                                    storePrices[priceInfo.StoreIdentifier] = priceInfo;
                                }
                                else
                                {
                                    storePrices.Add(priceInfo.StoreIdentifier, priceInfo);
                                }
                            }
                        }
                        else if (subElement.GetAttribute("buyprice") != null && subElement.GetAttributeIdentifier("locationtype", "") is { IsEmpty: false } locationType) // Backwards compatibility
                        {
                            if (storePrices.ContainsKey(locationType))
                            {
                                DebugConsole.AddWarning($"Error in item prefab \"{this}\": price for the location type \"{locationType}\" defined more than once.",
                                    ContentPackage);
                                storePrices[locationType] = new PriceInfo(subElement);
                            }
                            else
                            {
                                storePrices.Add(locationType, new PriceInfo(subElement));
                            }
                        }
                        break;
                    case "deconstruct":
                        DeconstructTime = subElement.GetAttributeFloat("time", 1.0f);
                        DeconstructTimeInOutposts = subElement.GetAttributeFloat("timeinoutposts", DeconstructTime);
                        AllowDeconstruct = true;
                        RandomDeconstructionOutput = subElement.GetAttributeBool("chooserandom", false);
                        RandomDeconstructionOutputAmount = subElement.GetAttributeInt("amount", 1);
                        foreach (XElement itemElement in subElement.Elements())
                        {
                            if (itemElement.Attribute("name") != null)
                            {
                                DebugConsole.ThrowError($"Error in item config \"{ToString()}\" - use item identifiers instead of names to configure the deconstruct items.",
                                    contentPackage: ConfigElement.ContentPackage);
                                continue;
                            }
                            var deconstructItem = new DeconstructItem(itemElement, Identifier);
                            if (deconstructItem.ItemIdentifier.IsEmpty)
                            {
                                DebugConsole.ThrowError($"Error in item config \"{ToString()}\" - deconstruction output contains an item with no identifier.",
                                    contentPackage: ConfigElement.ContentPackage);
                                continue;
                            }
                            deconstructItems.Add(deconstructItem);
                        }
                        RandomDeconstructionOutputAmount = Math.Min(RandomDeconstructionOutputAmount, deconstructItems.Count);
                        break;
                    case "fabricate":
                    case "fabricable":
                    case "fabricableitem":
                        var newRecipe = new FabricationRecipe(subElement, Identifier);
                        if (fabricationRecipes.TryGetValue(newRecipe.RecipeHash, out var prevRecipe))
                        {
                            //the errors below may be caused by a mod overriding a base item instead of this one, log the package of the base item in that case
                            var packageToLog =
                                (variantOf.ContentPackage != null && variantOf.ContentPackage != ContentPackageManager.VanillaCorePackage) ?
                                variantOf.ContentPackage :
                                GetParentModPackageOrThisPackage();                            

                            int prevRecipeIndex = loadedRecipes.IndexOf(prevRecipe);
                            DebugConsole.AddWarning(
                                $"Error in item prefab \"{ToString()}\": " +
                                $"Fabrication recipe #{loadedRecipes.Count + 1} has the same hash as recipe #{prevRecipeIndex + 1}. This is most likely caused by identical, duplicate recipes. " +
                                $"This will cause issues with fabrication.",
                                contentPackage: packageToLog);
                        }
                        else
                        {
                            fabricationRecipes.Add(newRecipe.RecipeHash, newRecipe);
                        }
                        loadedRecipes.Add(newRecipe);
                        break;
                    case "preferredcontainer":
                        var preferredContainer = new PreferredContainer(subElement);
                        if (preferredContainer.Primary.Count == 0 && preferredContainer.Secondary.Count == 0)
                        {
                            //it's ok for variants to clear the primary and secondary containers to disable the PreferredContainer element
                            if (variantOf == null)
                            {
                                DebugConsole.ThrowError($"Error in item prefab \"{ToString()}\": preferred container has no preferences defined ({subElement}).",
                                    contentPackage: ConfigElement.ContentPackage);
                            }
                        }
                        else
                        {
                            preferredContainers.Add(preferredContainer);
                        }
                        break;
                    case "swappableitem":
                        SwappableItem = new SwappableItem(subElement);
                        break;
                    case "trigger":
                        Rectangle trigger = new Rectangle(0, 0, 10, 10)
                        {
                            X = subElement.GetAttributeInt("x", 0),
                            Y = subElement.GetAttributeInt("y", 0),
                            Width = subElement.GetAttributeInt("width", 0),
                            Height = subElement.GetAttributeInt("height", 0)
                        };

                        triggers.Add(trigger);

                        break;
                    case "levelresource":
                        foreach (ContentXElement levelCommonnessElement in subElement.GetChildElements("commonness"))
                        {
                            Identifier levelName = levelCommonnessElement.GetAttributeIdentifier("leveltype", "");
                            if (!levelCommonnessElement.GetAttributeBool("fixedquantity", false))
                            {
                                if (!levelCommonness.ContainsKey(levelName))
                                {
                                    levelCommonness.Add(levelName, new CommonnessInfo(levelCommonnessElement));
                                }
                            }
                            else
                            {
                                if (!levelQuantity.ContainsKey(levelName))
                                {
                                    levelQuantity.Add(levelName, new FixedQuantityResourceInfo(levelCommonnessElement));
                                }
                            }
                        }
                        break;
                    case "suitabletreatment":
                        if (subElement.GetAttribute("name") != null)
                        {
                            DebugConsole.ThrowError($"Error in item prefab \"{ToString()}\" - suitable treatments should be defined using item identifiers, not item names.",
                                contentPackage: ConfigElement.ContentPackage);
                        }
                        Identifier treatmentIdentifier = subElement.GetAttributeIdentifier("identifier", subElement.GetAttributeIdentifier("type", Identifier.Empty));
                        float suitability = subElement.GetAttributeFloat("suitability", 0.0f);
                        treatmentSuitability.Add(treatmentIdentifier, suitability);
                        break;
                }
            }
            
            Size = ConfigElement.GetAttributeVector2(nameof(Size), Size);

#if CLIENT
            ParseSubElementsClient(ConfigElement, variantOf);
#endif

            this.Triggers = triggers.ToImmutableArray();
            this.DeconstructItems = deconstructItems.ToImmutableArray();
            this.FabricationRecipes = fabricationRecipes.ToImmutableDictionary();
            this.treatmentSuitability = treatmentSuitability.ToImmutableDictionary();
            StorePrices = storePrices.ToImmutableDictionary();
            this.PreferredContainers = preferredContainers.ToImmutableArray();
            this.LevelCommonness = levelCommonness.ToImmutableDictionary();
            this.LevelQuantity = levelQuantity.ToImmutableDictionary();

            //flipping holdable items vertically is not properly supported (uses the orientation of the physics body, which depends on which direction the character holding the item is facing)
            //so let's by default make the item non-flippable, but if there's some use case where the item needs to flip vertically, it can be enabled by explicitly defining it in the XML.
            bool canFlipYByDefault = ConfigElement.GetChildElement(nameof(Holdable)) == null;
            CanFlipY = ConfigElement.GetAttributeBool(nameof(CanFlipY), def: canFlipYByDefault);

            // Backwards compatibility
            if (storePrices.Any())
            {
                defaultPrice ??= new PriceInfo(GetMinPrice() ?? 0, false);
            }

            HideConditionInTooltip = ConfigElement.GetAttributeBool("hideconditionintooltip", HideConditionBar);

            //backwards compatibility
            if (categoryStr.Equals("Thalamus", StringComparison.OrdinalIgnoreCase))
            {
                this.category = MapEntityCategory.Wrecked;
                Subcategory = "Thalamus";
            }

            if (Sprite == null)
            {
                DebugConsole.ThrowError($"Item \"{ToString()}\" has no sprite!", contentPackage: ConfigElement.ContentPackage);
#if SERVER
                this.sprite = new Sprite("", Vector2.Zero);
                this.sprite.SourceRect = new Rectangle(0, 0, 32, 32);
#else
                this.sprite = new Sprite(TextureLoader.PlaceHolderTexture, null, null)
                {
                    Origin = TextureLoader.PlaceHolderTexture.Bounds.Size.ToVector2() / 2
                };
#endif
                Size = Sprite.size;
                Sprite.EntityIdentifier = Identifier;
            }

            if (Identifier == Identifier.Empty)
            {
                DebugConsole.ThrowError(
                    $"Item prefab \"{ToString()}\" has no identifier. All item prefabs have a unique identifier string that's used to differentiate between items during saving and loading.", 
                    contentPackage: ConfigElement.ContentPackage);
            }

#if DEBUG
            if (!Category.HasFlag(MapEntityCategory.Legacy) && !HideInMenus)
            {
                if (!string.IsNullOrEmpty(OriginalName))
                {
                    DebugConsole.AddWarning($"Item \"{(Identifier == Identifier.Empty ? Name : Identifier.Value)}\" has a hard-coded name, and won't be localized to other languages.",
                        ContentPackage);
                }
            }
#endif

            this.allowedLinks = ConfigElement.GetAttributeIdentifierArray("allowedlinks", Array.Empty<Identifier>()).ToImmutableHashSet();

            GrabWhenSelected = ConfigElement.GetAttributeBool(
                nameof(GrabWhenSelected), 
                ConfigElement.GetChildElement(nameof(ItemContainer)) != null &&
                ConfigElement.GetChildElement("Body") == null);
        }

        public CommonnessInfo? GetCommonnessInfo(Level level)
        {
            CommonnessInfo? levelCommonnessInfo = GetValueOrNull(level.GenerationParams.Identifier);
            CommonnessInfo? biomeCommonnessInfo = GetValueOrNull(level.LevelData.Biome.Identifier);
            CommonnessInfo? defaultCommonnessInfo = GetValueOrNull(Identifier.Empty);

            if (levelCommonnessInfo.HasValue)
            {
                return levelCommonnessInfo?.WithInheritedCommonness(biomeCommonnessInfo, defaultCommonnessInfo);
            }
            else if (biomeCommonnessInfo.HasValue)
            {
                return biomeCommonnessInfo?.WithInheritedCommonness(defaultCommonnessInfo);
            }
            else if (defaultCommonnessInfo.HasValue)
            {
                return defaultCommonnessInfo;
            }

            return null;

            CommonnessInfo? GetValueOrNull(Identifier identifier)
            {
                if (LevelCommonness.TryGetValue(identifier, out CommonnessInfo info))
                {
                    return info;
                }
                else
                {
                    return null;
                }
            }
        }

        public float GetTreatmentSuitability(Identifier treatmentIdentifier)
        {
            return treatmentSuitability.TryGetValue(treatmentIdentifier, out float suitability) ? suitability : 0.0f;
        }

        #region Pricing

        public PriceInfo GetPriceInfo(Location.StoreInfo store)
        {
            if (store == null)
            {
                string message = $"Tried to get price info for \"{Identifier}\" with a null store parameter!\n{Environment.StackTrace.CleanupStackTrace()}";
#if DEBUG
                DebugConsole.LogError(message, contentPackage: ContentPackage);
#else
                DebugConsole.AddWarning(message, ContentPackage);
                GameAnalyticsManager.AddErrorEventOnce("ItemPrefab.GetPriceInfo:StoreParameterNull", GameAnalyticsManager.ErrorSeverity.Error, message);
#endif
                return null;
            }
            else if (store.TryOverridePriceInfo(this, out PriceInfo overridePriceInfo))
            {
                return overridePriceInfo;
            }
            else if (!store.Identifier.IsEmpty && StorePrices != null)
            {
                // Check store identifier pools in left-to-right order, the first match is used
                foreach (var sourceId in store.StoreIdentifiers)
                {
                    if (StorePrices.TryGetValue(sourceId, out var priceInfo))
                    {
                        return priceInfo;
                    }
                }
                return DefaultPrice;
            }
            else
            {
                return DefaultPrice;
            }
        }
        
        public bool CanBeBoughtFrom(Location.StoreInfo store, out PriceInfo priceInfo)
        {
            priceInfo = GetPriceInfo(store);
            return priceInfo is { CanBeBought: true } && store.MeetsPurchaseRequirements(priceInfo);
        }

        /// <summary>
        /// Get the PriceInfo defined for the store identifier, if there is one (doesn't fall back to <see cref="DefaultPrice"/>).
        /// </summary>
        public bool TryGetStorePriceInfo(Identifier storeIdentifier, out PriceInfo priceInfo)
        {
            priceInfo = null;
            return StorePrices != null && StorePrices.TryGetValue(storeIdentifier, out priceInfo);
        }

        public bool CanBeBoughtFrom(Location location)
        {
            if (location?.Stores == null) { return false; }
            return location.Stores.Values.Any(store => CanBeBoughtFrom(store, out _));
        }

        public int? GetMinPrice()
        {
            int? minPrice = null;
            if (StorePrices != null && StorePrices.Any())
            {
                minPrice = StorePrices.Values.Min(p => p.Price);
            }
            if (minPrice.HasValue)
            {
                if (DefaultPrice != null)
                {
                    return minPrice < DefaultPrice.Price ? minPrice : DefaultPrice.Price;
                }
                else
                {
                    return minPrice.Value;
                }
            }
            else
            {
                return DefaultPrice?.Price;
            }
        }

        public ImmutableDictionary<Identifier, PriceInfo> GetBuyPricesUnder(int maxCost = 0)
        {
            var prices = new Dictionary<Identifier, PriceInfo>();
            if (StorePrices != null)
            {
                foreach (var storePrice in StorePrices)
                {
                    var priceInfo = storePrice.Value;
                    if (priceInfo == null)
                    {
                        continue;
                    }
                    if (!priceInfo.CanBeBought)
                    {
                        continue;
                    }
                    if (priceInfo.Price < maxCost || maxCost == 0)
                    {
                        prices.Add(storePrice.Key, priceInfo);
                    }
                }
            }
            return prices.ToImmutableDictionary();
        }

        public ImmutableDictionary<Identifier, PriceInfo> GetSellPricesOver(int minCost = 0, bool sellingImportant = true)
        {
            var prices = new Dictionary<Identifier, PriceInfo>();
            if (!CanBeSold && sellingImportant)
            {
                return prices.ToImmutableDictionary();
            }
            foreach (var storePrice in StorePrices)
            {
                var priceInfo = storePrice.Value;
                if (priceInfo == null)
                {
                    continue;
                }
                if (priceInfo.Price > minCost)
                {
                    prices.Add(storePrice.Key, priceInfo);
                }
            }
            return prices.ToImmutableDictionary();
        }

        /// <summary>
        /// Returns the average availability of the item in all stores that sell it.
        /// </summary>
        public float GetAverageAvailability(float levelDifficulty)
        {
            if (StorePrices == null || StorePrices.IsEmpty)
            {
                return 0;
            }
            var storePricesAvailableForLevelDifficulty = StorePrices.Values.Where(s => levelDifficulty >= s.MinLevelDifficulty);
            float availabilitySum =
                storePricesAvailableForLevelDifficulty.Any() ?
                storePricesAvailableForLevelDifficulty.Sum(p => (p.MinAvailableAmount + p.MaxAvailableAmount) / 2.0f) :
                (DefaultPrice.MinAvailableAmount + DefaultPrice.MaxAvailableAmount) / 2.0f;
            //note that we intentionally divide by the Count of all 'StorePrices' rather than 'storePricesAvailableForLevelDifficulty' below,
            //since we're interested in the average availability in stores in general, not stores which sell the item in this difficulty
            return availabilitySum / Math.Max(StorePrices.Count, 1.0f);
        }

        #endregion

        public static ItemPrefab Find(string name, Identifier identifier)
        {
            if (string.IsNullOrEmpty(name) && identifier.IsEmpty)
            {
                throw new ArgumentException("Both name and identifier cannot be null.");
            }

            if (identifier.IsEmpty)
            {
                //legacy support
                identifier = GenerateLegacyIdentifier(name);
            }
            Prefabs.TryGet(identifier, out ItemPrefab prefab);

            //not found, see if we can find a prefab with a matching alias
            if (prefab == null && !string.IsNullOrEmpty(name))
            {
                string lowerCaseName = name.ToLowerInvariant();
                prefab = Prefabs.Find(me => me.Aliases != null && me.Aliases.Contains(lowerCaseName));
            }
            if (prefab == null)
            {
                prefab = Prefabs.Find(me => me.Aliases != null && me.Aliases.Contains(identifier.Value));
            }

            if (prefab == null)
            {
                DebugConsole.ThrowError($"Error loading item - item prefab \"{name}\" (identifier \"{identifier}\") not found.");
            }
            return prefab;
        }

        public bool IsContainerPreferred(Item item, ItemContainer targetContainer, out bool isPreferencesDefined, out bool isSecondary, bool requireConditionRequirement = false, bool checkTransferConditions = false)
        {
            isPreferencesDefined = PreferredContainers.Any();
            isSecondary = false;
            if (!isPreferencesDefined) { return true; }
            if (PreferredContainers.Any(pc => (!requireConditionRequirement || HasConditionRequirement(pc)) && IsItemConditionAcceptable(item, pc) && 
                IsContainerPreferred(pc.Primary, targetContainer) && (!checkTransferConditions || CanBeTransferred(item.Prefab.Identifier, pc, targetContainer))))
            {
                return true;
            }
            isSecondary = true;
            return PreferredContainers.Any(pc => (!requireConditionRequirement || HasConditionRequirement(pc)) && IsItemConditionAcceptable(item, pc) && IsContainerPreferred(pc.Secondary, targetContainer));
            static bool HasConditionRequirement(PreferredContainer pc) => pc.MinCondition > 0 || pc.MaxCondition < 100;
        }

        public bool IsContainerPreferred(Item item, Identifier[] identifiersOrTags, out bool isPreferencesDefined, out bool isSecondary)
        {
            isPreferencesDefined = PreferredContainers.Any();
            isSecondary = false;
            if (!isPreferencesDefined) { return true; }
            if (PreferredContainers.Any(pc => IsItemConditionAcceptable(item, pc) && IsContainerPreferred(pc.Primary, identifiersOrTags)))
            {
                return true;
            }
            isSecondary = true;
            return PreferredContainers.Any(pc => IsItemConditionAcceptable(item, pc) && IsContainerPreferred(pc.Secondary, identifiersOrTags));
        }

        private static bool IsItemConditionAcceptable(Item item, PreferredContainer pc) => item.ConditionPercentage >= pc.MinCondition && item.ConditionPercentage <= pc.MaxCondition;
        private static bool CanBeTransferred(Identifier item, PreferredContainer pc, ItemContainer targetContainer) => 
            pc.AllowTransfersHere && (!pc.TransferOnlyOnePerContainer || targetContainer.Inventory.AllItems.None(i => i.Prefab.Identifier == item));

        public static bool IsContainerPreferred(IEnumerable<Identifier> preferences, ItemContainer c) => preferences.Any(id => c.Item.Prefab.Identifier == id || c.Item.HasTag(id));
        public static bool IsContainerPreferred(IEnumerable<Identifier> preferences, IEnumerable<Identifier> ids) => ids.Any(id => preferences.Contains(id));

        protected override void CreateInstance(Rectangle rect)
        {
            throw new InvalidOperationException("Can't call ItemPrefab.CreateInstance");
        }

        public override void Dispose()
        {
            Item.RemoveByPrefab(this);
        }

        public Identifier VariantOf { get; }
        public ItemPrefab ParentPrefab { get; set; }

        public void InheritFrom(ItemPrefab parent)
        {
            ConfigElement = ResolveOwnTexturePaths(originalElement).CreateVariantXML(parent.ConfigElement, CheckXML);
            ParseConfigElement(parent);

            // Relative texture file names (e.g. texture="sprite.png") are resolved relative to the parent's folder, so that sprites inherited from the parent work.
            // That's wrong for textures the variant defines itself, since those are relative to the variant's own file, so convert them to full paths before merging.
            ContentXElement ResolveOwnTexturePaths(ContentXElement element)
            {
                XElement copy = new XElement(element.Element);
                string ownFolder = Path.GetDirectoryName(ContentFile.Path);
                foreach (XElement descendant in copy.DescendantsAndSelf())
                {
                    if (!descendant.DoesAttributeReferenceFileNameAlone("texture")) { continue; }
                    string fileName = descendant.GetAttributeString("texture", "");
                    string ownPath = $"{ownFolder}/{fileName}".CleanUpPath();
                    // Fallback to the old behavior if we can't find the texture file
                    if (!File.Exists(ownPath)) { continue; }
                    descendant.TrySetAttributeValue("texture", ownPath);
                }
                return new ContentXElement(element.ContentPackage, copy);
            }

            void CheckXML(XElement originalElement, XElement variantElement, XElement result)
            {
                //if either the parent or the variant are non-vanilla, assume the error is coming from that package
                var packageToLog = parent.ContentPackage != GameMain.VanillaContent ? parent.ContentPackage : ContentPackage;

                if (result == null) { return; }
                if (result.Name.ToIdentifier() == "RequiredItem" &&
                    result.Parent?.Name.ToIdentifier() == "Fabricate")
                {
                    int originalAmount = originalElement.GetAttributeInt("amount", 1);
                    Identifier originalIdentifier = originalElement.GetAttributeIdentifier("identifier", Identifier.Empty);
                    if (variantElement == null)
                    {
                        //if the variant defines some fabrication requirements, we probably don't want to inherit anything extra from the base item?
                        if (this.originalElement.GetChildElement("Fabricate")?.GetChildElement("RequiredItem") != null)
                        {
                            DebugConsole.AddWarning($"Potential error in item variant \"{Identifier}\": " +
                                $"the item inherits the fabrication requirement of x{originalAmount} \"{originalIdentifier}\"  from the base item \"{parent.Identifier}\". " +
                                $"If this is not intentional, you can use empty <RequiredItem /> elements in the item variant to remove any excess inherited fabrication requirements.",
                                packageToLog);
                        }
                        return;
                    }

                    Identifier resultIdentifier = result.GetAttributeIdentifier("identifier", Identifier.Empty);
                    if (originalAmount > 1 && variantElement.GetAttribute("amount") == null)
                    {
                        DebugConsole.AddWarning($"Potential error in item variant \"{Identifier}\": " +
                            $"the base item \"{parent.Identifier}\" requires x{originalAmount} \"{originalIdentifier}\" to fabricate. " +
                            $"The variant only overrides the required item, not the amount, resulting in a requirement of x{originalAmount} \"{resultIdentifier}\". "+
                            "Specify the amount in the variant to fix this.",
                            packageToLog);
                    }
                }
                if (originalElement?.Name.ToIdentifier() == "Deconstruct" && 
                    variantElement?.Name.ToIdentifier() == "Deconstruct")
                {
                    if (originalElement.Elements().Any(e => e.Name.ToIdentifier() == "Item") &&
                        variantElement.Elements().Any(e => e.Name.ToIdentifier() == "RequiredItem"))
                    {
                        DebugConsole.AddWarning($"Potential error in item variant \"{Identifier}\": " +
                            $"the item defines deconstruction recipes using 'RequiredItem' instead of 'Item'. Overriding the base recipe may not work correctly.",
                            packageToLog);
                    }
                    if (variantElement.Elements().Any(e => e.Name.ToIdentifier() == "Item") &&
                        originalElement.Elements().Any(e => e.Name.ToIdentifier() == "RequiredItem"))
                    {
                        DebugConsole.AddWarning($"Potential error in item \"{parent.Identifier}\": " +
                            $"the item defines deconstruction recipes using 'RequiredItem' instead of 'Item'. The item variant \"{Identifier}\" may not override the base recipe correctly.",
                            packageToLog);
                    }
                }
            }
        }

        /// <summary>
        /// If the base prefab this one is a variant of is defined in a non-vanilla package, returns that non-vanilla package.
        /// Otherwise returns the package of this prefab. Can be useful for logging errors that may have been caused by a mod overriding
        /// the base item.
        /// </summary>
        public ContentPackage GetParentModPackageOrThisPackage()
        {
            if (ParentPrefab != null &&
                ParentPrefab.ContentPackage != ContentPackageManager.VanillaCorePackage)
            {
                return ParentPrefab.ContentPackage;
            }
            return ContentPackage;
        }

        public override string ToString()
        {
            return $"{Name} (identifier: {Identifier})";
        }
    }
}
