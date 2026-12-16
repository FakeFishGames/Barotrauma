using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Xml.Linq;

namespace Barotrauma
{
    [Flags]
    public enum InvSlotType
    {
        None = 0, Any = 1, RightHand = 2, LeftHand = 4, Head = 8, InnerClothes = 16, OuterClothes = 32, Headset = 64, Card = 128, Bag = 256, HealthInterface = 512,
        RightHandProsthetic = 1024, LeftHandProsthetic = 2048,
        RightLegProsthetic = 4096, LeftLegProsthetic = 8192

        //NOTE: do not add any combined slot types like "HandSlots = RightHand | LeftHand"
        //that can cause issues with the flag checks in TryPutItem and IsInLimbSlot, where we do checks for each individual flag in InvSlotType
        //to check if an item is in an appropriate slot.
    };

    public partial class CharacterInventory : Inventory
    {
        public const InvSlotType ProstheticSlots = InvSlotType.RightHandProsthetic | InvSlotType.LeftHandProsthetic | InvSlotType.RightLegProsthetic | InvSlotType.LeftLegProsthetic;
        public const InvSlotType HealthInterfaceSlots = InvSlotType.HealthInterface | ProstheticSlots;
        public const InvSlotType HandSlots = InvSlotType.RightHand | InvSlotType.LeftHand;

        /// <summary>
        /// How much access other characters have to the inventory?
        /// </summary>
        public enum AccessLevel
        {
            /// <summary>
            /// Only accessible when character is knocked down or handcuffed.
            /// </summary>
            OnlyIfIncapacitated,
            /// <summary>
            /// Can also access inventories of bots on the same team and friendly pets.
            /// </summary>
            AllowBotsAndPets,
            /// <summary>
            /// Can also access other players in the same team (used for drag and drop give).
            /// </summary>
            AllowFriendly
        }
        
        private readonly Character character;

        /// <summary>
        /// Slot type for each inventory slot. Vanilla package has one type for each slot,
        /// although it is technically possible to have multiple types for a single slot.
        /// </summary>
        public InvSlotType[] SlotTypes
        {
            get;
        }

        /// <summary>
        /// Optimization for fast access of <see cref="slots"/> by <see cref="SlotTypes"/>.
        /// </summary>
        private readonly Dictionary<InvSlotType, List<ItemSlot>> slotsByType = [];
        
        public static readonly List<InvSlotType> AnySlot = new List<InvSlotType> { InvSlotType.Any };
        public static readonly List<InvSlotType> BagSlot = new List<InvSlotType> { InvSlotType.Bag };

        public static bool IsHandSlotType(InvSlotType s) => s.HasFlag(InvSlotType.LeftHand) || s.HasFlag(InvSlotType.RightHand);
        public bool IsHandSlot(int slotIndex) => IsIndexInRange(slotIndex) && IsHandSlotType(SlotTypes[slotIndex]);

        protected bool[] IsEquipped;

        /// <summary>
        /// Can the inventory be accessed when the character is still alive
        /// </summary>
        public bool AccessibleWhenAlive
        {
            get;
            private set;
        }

        /// <summary>
        /// Can the inventory be accessed by the character itself when the character is still alive (only has an effect if AccessibleWhenAlive false)
        /// </summary>
        public bool AccessibleByOwner
        {
            get;
            private set;
        }

        private static string[] ParseSlotTypes(ContentXElement element)
        {
            string slotString = element.GetAttributeString("slots", null);
            return slotString == null ? Array.Empty<string>() : slotString.Split(',');
        }

        public CharacterInventory(ContentXElement element, Character character, bool spawnInitialItems)
            : base(character, ParseSlotTypes(element).Length)
        {
            this.character = character;
            IsEquipped = new bool[capacity];
            SlotTypes = new InvSlotType[capacity];

            AccessibleWhenAlive = element.GetAttributeBool("accessiblewhenalive", character.Info != null);
            AccessibleByOwner = element.GetAttributeBool("accessiblebyowner", AccessibleWhenAlive);

            string[] slotTypeNames = ParseSlotTypes(element);
            System.Diagnostics.Debug.Assert(slotTypeNames.Length == capacity);

            for (int i = 0; i < capacity; i++)
            {
                InvSlotType parsedSlotType = InvSlotType.Any;
                slotTypeNames[i] = slotTypeNames[i].Trim();
                if (!Enum.TryParse(slotTypeNames[i], out parsedSlotType))
                {
                    DebugConsole.ThrowError("Error in the inventory config of \"" + character.SpeciesName + "\" - " + slotTypeNames[i] + " is not a valid inventory slot type.", 
                        contentPackage: element.ContentPackage);
                }
                SlotTypes[i] = parsedSlotType;
                switch (SlotTypes[i])
                {
                    case InvSlotType.LeftHand:
                    case InvSlotType.RightHand:
                        slots[i].HideIfEmpty = true;
                        break;
                }
            }

            for (int i = 0; i < capacity; i++)
            {
                InvSlotType slotType = SlotTypes[i];
                if (!slotsByType.TryGetValue(slotType, out List<ItemSlot> slotList))
                {
                    slotList = [];
                    slotsByType[SlotTypes[i]] = slotList;
                }
                slotList.Add(slots[i]);
            }

            InitProjSpecific(element);

            var itemElements = element.Elements().Where(e => e.Name.ToString().Equals("item", StringComparison.OrdinalIgnoreCase));
            int itemCount = itemElements.Count();
            if (itemCount > capacity)
            {
                DebugConsole.ThrowError($"Character \"{character.SpeciesName}\" is configured to spawn with more items than it has inventory capacity for.");
            }
#if DEBUG
            else if (itemCount > capacity - 2 && !character.IsPet && capacity > 0)
            {
                DebugConsole.ThrowError(
                    $"Character \"{character.SpeciesName}\" is configured to spawn with so many items it will have less than 2 free inventory slots. " +
                    "This can cause issues with talents that spawn extra loot in monsters' inventories."
                    + " Consider increasing the inventory size.",
                    contentPackage: element.ContentPackage);
            }
#endif

            if (!spawnInitialItems) { return; }

#if CLIENT
            //clients don't create items until the server says so
            if (GameMain.Client != null) { return; }
#endif

            foreach (var subElement in itemElements)
            {                
                string itemIdentifier = subElement.GetAttributeString("identifier", "");
                if (!ItemPrefab.Prefabs.TryGet(itemIdentifier, out var itemPrefab))
                {
                    DebugConsole.ThrowError("Error in character inventory \"" + character.SpeciesName + "\" - item \"" + itemIdentifier + "\" not found.",
                        contentPackage: element.ContentPackage);
                    continue;
                }

                string slotString = subElement.GetAttributeString("slot", "None");
                InvSlotType slot = Enum.TryParse(slotString, ignoreCase: true, out InvSlotType s) ? s : InvSlotType.None;

                bool forceToSlot = subElement.GetAttributeBool("forcetoslot", false);
                int amount = subElement.GetAttributeInt("amount", 1);
                for (int i = 0; i < amount; i++)
                {
                    if (Screen.Selected is { IsEditor: true })
                    {
                        CoroutineManager.Invoke(() =>
                        {
                            Item newItem = new Item(itemPrefab, Vector2.Zero, submarine: null);
                            if (slot == InvSlotType.None)
                            {
                                TryPutItem(newItem, user: null);
                            }
                            else
                            {
                                int slotIndex = FindLimbSlot(slot);
                                TryPutItem(newItem, slotIndex, allowSwapping: true, allowCombine: true, user: null);
                                if (forceToSlot)
                                {
                                    ForceToSlot(newItem, slotIndex);
                                }
                            }
                        });
                    }
                    else
                    {
                        Entity.Spawner?.AddItemToSpawnQueue(itemPrefab, this, ignoreLimbSlots: forceToSlot, slot: slot, onSpawned: (Item item) =>
                        {
                            InitializeSpawnedItem(item);
                        });
                    }
                }
                void InitializeSpawnedItem(Item item)
                {
                    if (item != null && item.ParentInventory != this)
                    {
                        string errorMsg = $"Failed to spawn the initial item \"{item.Prefab.Identifier}\" in the inventory of \"{character.SpeciesName}\".";
                        DebugConsole.ThrowError(errorMsg, contentPackage: element.ContentPackage);
                        GameAnalyticsManager.AddErrorEventOnce("CharacterInventory:FailedToSpawnInitialItem", GameAnalyticsManager.ErrorSeverity.Error, errorMsg);
                    }
                    else if (!character.Enabled)
                    {
                        foreach (var heldItem in character.HeldItems)
                        {
                            if (item.body != null) { item.body.Enabled = false; }
                        }
                    }
                }
            }
        }

        partial void InitProjSpecific(XElement element);

        public Item FindEquippedItemByTag(Identifier tag)
        {
            if (tag.IsEmpty) { return null; }
            for (int i = 0; i < slots.Length; i++)
            {
                if (SlotTypes[i] == InvSlotType.Any) { continue; }

                var item = slots[i].FirstOrDefault();
                if (item != null && item.HasTag(tag)) { return item; }
            }
            return null;
        }

        public int FindLimbSlot(InvSlotType limbSlot)
        {
            for (int i = 0; i < slots.Length; i++)
            {
                if (SlotTypes[i] == limbSlot) { return i; }
            }
            return -1;
        }

        public Item GetItemInLimbSlot(InvSlotType limbSlot)
        {
            if (slotsByType.TryGetValue(limbSlot, out List<ItemSlot> slotList))
            {
                return slotList.First().FirstOrDefault();
            }
            return null;
        }

        public IEnumerable<Item> GetItemsInLimbSlot(InvSlotType limbSlot)
        {
            if (slotsByType.TryGetValue(limbSlot, out List<ItemSlot> slotList))
            {
                foreach (var slot in slotList)
                {
                    foreach (Item item in slot.Items)
                    {
                        yield return item;
                    }
                }
            }
        }

        public bool IsInLimbSlot(Item item, InvSlotType limbSlot)
        {
            if (limbSlot == HandSlots)
            {
                if (GetItemsInLimbSlot(InvSlotType.RightHand).Contains(item) &&
                    GetItemsInLimbSlot(InvSlotType.LeftHand).Contains(item))
                {
                    return true;
                }
            }
            else if (slotsByType.TryGetValue(limbSlot, out List<ItemSlot> slotList))
            {
                foreach (ItemSlot slot in slotList)
                {
                    if (slot.Contains(item)) { return true; }
                }
            }
            return false;
        }

        /// <summary>
        /// The slots to try when an item should spawn equipped (equip="true"). Prefers wearing over holding, and excludes the Any slot.
        /// </summary>
        public static List<InvSlotType> GetSlotsToEquipIn(Item item)
        {
            List<InvSlotType> allowedSlots;

            // Item.AllowedSlots merges the slots of all the item's Pickable components.
            // If the item has Wearable components, filter in only the slots from those, so the characters wear instead of hold it.
            IEnumerable<Wearable> wearableComponents = item.GetComponents<Wearable>();
            if (wearableComponents.Any())
            {
                // There can be several Wearables with different slots
                allowedSlots = wearableComponents.SelectMany(static wearable => wearable.AllowedSlots).Distinct().ToList();
            }
            else
            {
                allowedSlots = item.AllowedSlots.Distinct().ToList();
            }

            // TryPutItem tries Any before the limb slots, filter those out too or the item would end up in an inventory slot instead of being equipped
            allowedSlots.RemoveAll(static slot => slot == InvSlotType.Any);

            return allowedSlots;
        }

        public bool IsInHealthInterfaceSlot(Item item)
        {
            foreach (var healthInterfaceSlot in EnumExtensions.GetIndividualFlags(HealthInterfaceSlots))
            {
                if (IsInLimbSlot(item, healthInterfaceSlot))
                {
                    return true;
                }
            }
            return false;
        }

        public bool IsSlotEmpty(InvSlotType limbSlot)
        {
            if (slotsByType.TryGetValue(limbSlot, out List<ItemSlot> slotList))
            {
                foreach (ItemSlot slot in slotList)
                {
                    if (slot.Empty()) { return true; }
                }
            }
            return false;
        }

        /// <summary>
        /// Gives the items in the inventory a chance to release the items they're "forcibly" keeping in the hand slots
        /// (see <see cref="ItemComponent.AttemptToFreeHands"/>), to make room for the item being equipped.
        /// A swappable prosthetic for example only ever agrees to stow its equipped tool to make room for handcuffs and nothing else.
        /// </summary>
        /// <param name="force">
        /// When set, the items give up the hand slots for any item, instead of only yielding to the specific ones they normally
        /// accept. This still won't drop or remove anything by itself, but each component gets to release the slot in its own way.
        /// Meant only for callers that have already attempted to equip the item and failed, and thus already know that
        /// a forcibly kept item is what's in the way. Forcing pre-emptively would make the whole contract meaningless,
        /// the items would then be released by any equipping attempt at all, including ones that would fail anyway.
        /// </param>
        public void AttemptToFreeHandsFor(Item itemToEquip, bool force = false)
        {
            // Loop by index instead of enumerating because freeing the hands modifies the inventory
            for (int i = 0; i < capacity; i++)
            {
                if (slots[i].FirstOrDefault() is Item itemInSlot)
                {
                    itemInSlot.Components.ForEach(c => c.AttemptToFreeHands(itemToEquip, force));
                }
            }
        }

        /// <summary>
        /// Can the item be put in the inventory in a slot of the specified type (i.e. is there a suitable free slot or a stack the item can be put in).
        /// </summary>
        public bool CanBePut(Item item, InvSlotType slotType)
        {
            for (int i = 0; i < capacity; i++)
            {
                if (slotType.HasFlag(SlotTypes[i]))
                {
                    if (CanBePutInSlot(item, i)) { return true; }
                }
            }
            return false;
        }

        public override bool CanBePutInSlot(Item item, int i, bool ignoreCondition = false, bool allowReplacingIntactLimb = false)
        {
            if (!base.CanBePutInSlot(item, i, ignoreCondition, allowReplacingIntactLimb)) { return false; }
            if (!item.AllowedSlots.Any(s => s.HasFlag(SlotTypes[i]))) { return false; }
            if (SlotTypes[i] != InvSlotType.Any && slots[i].Items.Count >= 1) { return false; }
            if (!allowReplacingIntactLimb)
            {
                // Don't allow placing a prosthetic for a limb the character still has intact
                if (ProstheticSlots.HasFlag(SlotTypes[i]) && Owner is Character character)
                {
                    foreach (var wearable in item.GetComponents<Wearable>())
                    {
                        if (!wearable.AllowedSlots.Any(s => s.HasFlag(SlotTypes[i]))) { continue; }
                        if (wearable.ProstheticsLimbTypes.Any(character.AnimController.HasIntactLimb)) { return false; }
                    }
                }
            }
            return true;
        }

        public override bool CanBePutInSlot(ItemPrefab itemPrefab, int i, float? condition, int? quality = null)
        {
            return 
                base.CanBePutInSlot(itemPrefab, i, condition, quality) &&
                (SlotTypes[i] == InvSlotType.Any || slots[i].Items.Count < 1);
        }

        public override void RemoveItem(Item item)
        {
            RemoveItem(item, tryEquipFromSameStack: false);
        }

        public void RemoveItem(Item item, bool tryEquipFromSameStack)
        {
            if (!Contains(item)) { return; }

            bool wasEquipped = character.HasEquippedItem(item);
            var indices = FindIndices(item);

            base.RemoveItem(item);
#if CLIENT
            CreateSlots();
            if (character == Character.Controlled)
            {
                character.SelectedItem?.GetComponent<CircuitBox>()?.OnViewUpdateProjSpecific();
            }
#endif
            CharacterHUD.RecreateHudTextsIfControlling(character);
            //if the item was equipped and there are more items in the same stack, equip one of those items
            if (tryEquipFromSameStack && wasEquipped)
            {
                int limbSlot = indices.Find(j => SlotTypes[j] != InvSlotType.Any);
                foreach (int i in indices)
                {
                    var itemInSameSlot = GetItemAt(i);
                    if (itemInSameSlot != null)
                    {
                        if (TryPutItem(itemInSameSlot, limbSlot, allowSwapping: false, allowCombine: false, character))
                        {
#if CLIENT
                            visualSlots[i].ShowBorderHighlight(GUIStyle.Green, 0.1f, 0.412f);
#endif
                        }
                        break;
                    }
                }
            }
        }


        /// <summary>
        /// If there is no room in the generic inventory (InvSlotType.Any), check if the item can be auto-equipped into its respective limbslot
        /// </summary>
        public bool TryPutItemWithAutoEquipCheck(Item item, Character user, IEnumerable<InvSlotType> allowedSlots = null, bool createNetworkEvent = true)
        {
            //don't allow auto-equipping in health interface slots!
            //(e.g. installing prosthetics if there's no free space in the inventory)
            allowedSlots = allowedSlots.Where(slot => !HealthInterfaceSlots.HasFlag(slot));

            // Does not auto-equip the item if specified and no suitable any slot found (for example handcuffs are not auto-equipped)
            if (item.AllowedSlots.Contains(InvSlotType.Any))
            {
                var wearable = item.GetComponent<Wearable>();
                if (wearable != null && !wearable.AutoEquipWhenFull && !IsAnySlotAvailable(item))
                {
                    return false;
                }
            }

            if (allowedSlots != null && allowedSlots.Any() && !allowedSlots.Contains(InvSlotType.Any))
            {
                bool allSlotsTaken = true;
                foreach (var allowedSlot in allowedSlots)
                {
                    if (allowedSlot == HandSlots)
                    {
                        int rightHandSlot = FindLimbSlot(InvSlotType.RightHand);
                        int leftHandSlot = FindLimbSlot(InvSlotType.LeftHand);
                        if (rightHandSlot > -1 && slots[rightHandSlot].CanBePut(item) &&
                            leftHandSlot > -1 && slots[leftHandSlot].CanBePut(item))
                        {
                            allSlotsTaken = false;
                            break;
                        }
                    }
                    else
                    {
                        int slot = FindLimbSlot(allowedSlot);
                        if (slot > -1 && slots[slot].CanBePut(item))
                        {
                            allSlotsTaken = false;
                            break;
                        }
                    }

                }
                if (allSlotsTaken)
                {
                    int slot = FindLimbSlot(allowedSlots.First());
                    if (slot > -1 && slots[slot].Items.Any(it => it != item) && slots[slot].First().AllowDroppingOnSwapWith(item))
                    {
                        foreach (Item existingItem in slots[slot].Items.ToList())
                        {
                            if (!existingItem.IsInteractable(character)) { continue; }
                            existingItem.Drop(user);
                            existingItem.ParentInventory?.RemoveItem(existingItem);
                        }
                    }
                }
            }

            return TryPutItem(item, user, allowedSlots, createNetworkEvent);
        }

        /// <summary>
        /// If there is room, puts the item in the inventory and returns true, otherwise returns false. Also returns true if the item is already in the desired slots.
        /// </summary>
        public override bool TryPutItem(Item item, Character user, IEnumerable<InvSlotType> allowedSlots = null, bool createNetworkEvent = true, bool ignoreCondition = false, bool triggerOnInsertedEffects = true, 
            bool ignoreStuckInHand = false, bool allowReplacingIntactLimb = false)
        {
            if (allowedSlots == null || !allowedSlots.Any()) { return false; }
            if (item == null)
            {
#if DEBUG
                throw new Exception("item null");
#else
                return false;
#endif
            }
            if (item.Removed)
            {
#if DEBUG
                throw new Exception("Tried to put a removed item (" + item.Name + ") in an inventory");
#else
                DebugConsole.ThrowError("Tried to put a removed item (" + item.Name + ") in an inventory.\n" + Environment.StackTrace.CleanupStackTrace());
                return false;
#endif
            }

            if (item.GetComponent<Pickable>() == null || item.AllowedSlots.None()) { return false; }
            
            int currentSlot = -1;
            bool inWrongSlot = false;
            bool inSuitableSlot = false;

            // verify item's current placement
            for (int slotIndex = 0; slotIndex < capacity; slotIndex++)
            {
                if (!slots[slotIndex].Contains(item)) { continue; }
                
                // item is at least in this slot, can be in many
                currentSlot = slotIndex;
                
                var firstMatchingSlotType = allowedSlots.FirstOrDefault(slot => slot.HasFlag(SlotTypes[slotIndex]));
                
                if (firstMatchingSlotType == default) // if (firstMatchingSlotType == InvSlotType.None)
                {
                    inWrongSlot = true;
                    break;
                }
                
                inSuitableSlot = true;
                
                // can have more than one flag, such as InvSlotType.InnerClothes | InvSlotType.OuterClothes
                var individualFlags = EnumExtensions.GetIndividualFlags(firstMatchingSlotType);
                
                // if item is not in ALL required slot types
                foreach (var flag in individualFlags)
                {
                    if (flag == InvSlotType.None)
                    { 
                        continue; 
                    }
                    if (!IsInLimbSlot(item, flag))
                    {
                        inSuitableSlot = false;
                        break;
                    }
                }
            }

            //all good
            if (inSuitableSlot && !inWrongSlot) { return true; }

            if (!ignoreStuckInHand && item.IsStuckInHandSlot) { return false; }

            //try to place the item in a LimbSlot.Any slot if that's allowed
            if (allowedSlots.Contains(InvSlotType.Any) && item.AllowedSlots.Contains(InvSlotType.Any))
            {
                int freeIndex = GetFreeAnySlot(item, inWrongSlot);
                if (freeIndex > -1)
                {
                    PutItem(item, freeIndex, user, true, createNetworkEvent);
                    item.Unequip(character);
                    return true;
                }
            }

            int placedInSlot = -1;
            //order by whether the slot is empty, i.e. try putting in free slots first before trying to unequip items from occupied slots
            foreach (InvSlotType allowedSlot in allowedSlots.OrderBy(slotType => IsSlotEmpty(slotType) ? 0 : 1))
            {
                if (allowedSlot.HasFlag(InvSlotType.RightHand) && character.AnimController.GetLimb(LimbType.RightHand) == null && 
                    //allow putting in a severed hand slot if this is a hand prosthetic
                    !allowedSlot.HasFlag(InvSlotType.RightHandProsthetic))
                { 
                    continue; 
                }
                if (allowedSlot.HasFlag(InvSlotType.LeftHand) && character.AnimController.GetLimb(LimbType.LeftHand) == null &&
                    //allow putting in a severed hand slot if this is a hand prosthetic
                    !allowedSlot.HasFlag(InvSlotType.LeftHandProsthetic)) 
                { 
                    continue; 
                }

                //check if all the required slots are free
                bool free = true;
                for (int i = 0; i < capacity; i++)
                {
                    if (allowedSlot.HasFlag(SlotTypes[i]) && item.AllowedSlots.Any(s => s.HasFlag(SlotTypes[i])) && 
                        slots[i].Items.Any(it => it != item))
                    {
                        //something in the slot, try taking it out (except if it's in a health interface slot, those must be removed through the health interface)
                        var itemInSlot = slots[i].First();
                        if (IsInHealthInterfaceSlot(itemInSlot) ||
                            !itemInSlot.AllowedSlots.Contains(InvSlotType.Any) || 
                            !TryPutItem(itemInSlot, character, AnySlot, true, ignoreCondition))
                        {
                            free = false;
#if CLIENT
                            for (int j = 0; j < capacity; j++)
                            {
                                if (visualSlots != null && slots[j].FirstOrDefault() == itemInSlot) { visualSlots[j].ShowBorderHighlight(GUIStyle.Red, 0.1f, 0.9f); }
                            }
#endif
                        }
                    }
                }

                if (!free) { continue; }

                for (int i = 0; i < capacity; i++)
                {
                    if (allowedSlot.HasFlag(SlotTypes[i]) && item.GetComponents<Pickable>().Any(p => p.AllowedSlots.Any(s => s.HasFlag(SlotTypes[i]))) && slots[i].Empty() && CanBePutInSlot(item, i, ignoreCondition, allowReplacingIntactLimb: allowReplacingIntactLimb))
                    {
                        bool removeFromOtherSlots = item.ParentInventory != this;
                        if (placedInSlot == -1 && inWrongSlot)
                        {
                            if (!slots[i].HideIfEmpty || SlotTypes[currentSlot] != InvSlotType.Any) { removeFromOtherSlots = true; }
                        }

                        PutItem(item, i, user, removeFromOtherSlots, createNetworkEvent);
                        // No user means we're just reconstructing existing state (e.g. loading, syncing), so we should not repeat any equip effects
                        item.Equip(character, disableEquipEffects: user == null);
                        placedInSlot = i;
                    }
                }
                if (placedInSlot > -1) { break; }
            }

            return placedInSlot > -1;
        }
        
        public bool IsAnySlotAvailable(Item item) => GetFreeAnySlot(item, inWrongSlot: false) > -1;

        private int GetFreeAnySlot(Item item, bool inWrongSlot)
        {
            //attempt to stack first
            for (int i = 0; i < capacity; i++)
            {
                if (SlotTypes[i] != InvSlotType.Any) { continue; }
                if (!slots[i].Empty() && CanBePutInSlot(item, i))
                {
                    return i;
                }
            }
            for (int i = 0; i < capacity; i++)
            {
                if (SlotTypes[i] != InvSlotType.Any) { continue; }
                if (slots[i].Contains(item))
                {
                    return i;
                }
            }
            for (int i = 0; i < capacity; i++)
            {
                if (SlotTypes[i] != InvSlotType.Any) { continue; }
                if (CanBePutInSlot(item, i))
                {
                    return i;
                }
            }
            for (int i = 0; i < capacity; i++)
            {
                if (SlotTypes[i] != InvSlotType.Any) { continue; }
                if (inWrongSlot)
                {
                    //another item already in the slot
                    if (slots[i].Any() && slots[i].Items.Any(it => it != item)) { continue; }
                }
                else
                {
                    if (!CanBePutInSlot(item, i)) { continue; }
                }
                return i;
            }
            return -1;
        }

        public override bool TryPutItem(Item item, int index, bool allowSwapping, bool allowCombine, Character user, bool createNetworkEvent = true, bool ignoreCondition = false, bool triggerOnInsertedEffects = true, 
            bool ignoreStuckInHand = false, bool allowReplacingIntactLimb = false)
        {
            if (index < 0 || index >= slots.Length)
            {
                string errorMsg = "CharacterInventory.TryPutItem failed: index was out of range(" + index + ").\n" + Environment.StackTrace.CleanupStackTrace();
                GameAnalyticsManager.AddErrorEventOnce("CharacterInventory.TryPutItem:IndexOutOfRange", GameAnalyticsManager.ErrorSeverity.Error, errorMsg);
                return false;
            }

            if (!ignoreStuckInHand && item.IsStuckInHandSlot) { return false; }

            //there's already an item in the slot
            if (slots[index].Any())
            {
                if (slots[index].Contains(item)) { return false; }
                return base.TryPutItem(item, index, allowSwapping, allowCombine, user, createNetworkEvent, ignoreCondition);
            }

            if (SlotTypes[index] == InvSlotType.Any)
            {
                if (!item.GetComponents<Pickable>().Any(p => p.AllowedSlots.Contains(InvSlotType.Any))) { return false; }
                if (slots[index].Any()) { return slots[index].Contains(item); }
                PutItem(item, index, user, true, createNetworkEvent);
                return true;
            }

            InvSlotType placeToSlots = InvSlotType.None;

            bool slotsFree = true;
            foreach (Pickable pickable in item.GetComponents<Pickable>())
            {
                foreach (InvSlotType allowedSlot in pickable.AllowedSlots)
                {
                    if (!allowedSlot.HasFlag(SlotTypes[index])) { continue; }
                    for (int i = 0; i < capacity; i++)
                    {
                        if (allowedSlot.HasFlag(SlotTypes[i]) && slots[i].Any() && !slots[i].Contains(item))
                        {
                            slotsFree = false;
                            break;
                        }
                        placeToSlots = allowedSlot;
                    }
                }
            }

            if (!slotsFree) { return false; }

            return TryPutItem(item, user, new List<InvSlotType>() { placeToSlots }, createNetworkEvent, ignoreCondition, allowReplacingIntactLimb: allowReplacingIntactLimb);
        }

        protected override void PutItem(Item item, int i, Character user, bool removeItem = true, bool createNetworkEvent = true, bool triggerOnInsertedEffects = true)
        {
            base.PutItem(item, i, user, removeItem, createNetworkEvent, triggerOnInsertedEffects);
#if CLIENT
            CreateSlots();
            if (character == Character.Controlled)
            {
                HintManager.OnObtainedItem(character, item);
                character.SelectedItem?.GetComponent<CircuitBox>()?.OnViewUpdateProjSpecific();
            }
#endif
            CharacterHUD.RecreateHudTextsIfControlling(character);
            if (item.CampaignInteractionType == CampaignMode.InteractionType.Cargo)
            {
                item.AssignCampaignInteractionType(CampaignMode.InteractionType.None);
            }
            item.Equipper = user;            
        }

        protected override void CreateNetworkEvent(Range slotRange)
        {
            GameMain.NetworkMember?.CreateEntityEvent(character, new Character.InventoryStateEventData(slotRange));
        }
    }
}
