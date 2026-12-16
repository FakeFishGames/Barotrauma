using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.Xna.Framework;

namespace Barotrauma
{
    public class AIObjectiveContainItem: AIObjective
    {
        public override Identifier Identifier { get; set; } = "contain item".ToIdentifier();
        protected override bool RequireOneHandAvailable => true;

        public Func<Item, float> GetItemFetchPriority;

        public ImmutableHashSet<Identifier> ignoredContainerIdentifiers;
        public bool checkInventory = true;

        //if the item can't be found, spawn it in the character's inventory (used by outpost NPCs and in some cases also enemy NPCs, like pirates)
        private readonly bool spawnItemIfNotFound;

        //can either be a tag or an identifier
        public readonly ImmutableHashSet<Identifier> itemIdentifiers;
        public readonly ItemContainer container;
        private readonly Item item;
        public Item ItemToContain { get; private set; }

        public event Action<Item> ItemToContainFound;

        public int? TargetSlot;

        private AIObjectiveGetItem getItemObjective;
        private AIObjectiveGoTo goToObjective;

        private readonly HashSet<Item> containedItems = new HashSet<Item>();

        public bool AllowToFindDivingGear { get; set; } = true;
        /// <summary>
        /// Is the goal of this objective to get diving gear (e.g. an oxygen tank for <see cref="AIObjectiveFindDivingGear"/>)?
        /// Passed on to the subobjectives, so the bot doesn't refuse to go get the item from a hull that requires diving gear.
        /// See <see cref="AIObjectiveGetItem.IsFindDivingGearSubObjective"/>.
        /// </summary>
        public bool IsFindDivingGearSubObjective { get; set; }
        public bool AllowDangerousPressure { get; set; }
        public float ConditionLevel { get; set; } = 1;
        public bool Equip { get; set; }
        public bool RemoveEmpty { get; set; } = true;
        public bool RemoveExisting { get; set; }
        /// <summary>
        /// Only remove existing items when the contain target can't be put in the inventory
        /// </summary>
        public bool RemoveExistingWhenNecessary { get; set; }
        public Func<Item, bool> RemoveExistingPredicate { get; set; }
        public int? RemoveMax { get; set; }
        /// <summary>
        /// Should the items removed from the container be put in a suitable container instead of leaving them on the floor?
        /// </summary>
        public bool StoreRemovedItems { get; set; }

        public bool MoveWholeStack { get; set; }
        
        public bool AllowStealing { get; set; }

        private int _itemCount = 1;
        public int ItemCount
        {
            get { return _itemCount; }
            set
            {
                _itemCount = Math.Max(value, 1);
            }
        }

        public AIObjectiveContainItem(Character character, Item item, ItemContainer container, AIObjectiveManager objectiveManager, float priorityModifier = 1)
            : base(character, objectiveManager, priorityModifier)
        {
            this.container = container;
            this.item = item;
        }

        public AIObjectiveContainItem(Character character, Identifier itemIdentifier, ItemContainer container, AIObjectiveManager objectiveManager, float priorityModifier = 1, bool spawnItemIfNotFound = false)
            : this(character, itemIdentifier.ToEnumerable().ToImmutableHashSet(), container, objectiveManager, priorityModifier, spawnItemIfNotFound) { }

        public AIObjectiveContainItem(Character character, ImmutableHashSet<Identifier> itemIdentifiers, ItemContainer container, AIObjectiveManager objectiveManager, float priorityModifier = 1, bool spawnItemIfNotFound = false) 
            : base(character, objectiveManager, priorityModifier)
        {
            this.itemIdentifiers = itemIdentifiers;
            this.spawnItemIfNotFound = spawnItemIfNotFound;
            this.container = container;
        }

        protected override bool CheckObjectiveState()
        {
            if (container?.Item == null || !container.Item.HasAccess(character))
            {
                Abandon = true;
                return false;
            }
            if (item != null)
            {
                return container.Inventory.Contains(item);
            }
            else
            {
                return CountItems();
            }
        }

        private bool CountItems()
        {
            int containedItemCount = 0;
            foreach (Item it in container.Inventory.AllItems)
            {
                // GetItemFetchPriority returns 0 for fuel inside reactors (to prevent bots from stealing from reactors to fill
                // other reactors), so checking it here would prevent a reactor from ever being considered sufficiently fueled
                if (CheckItem(it, checkGetItemFetchPriority: false) && IsInTargetSlot(it))
                {
                    containedItemCount++;
                }
            }
            return containedItemCount >= ItemCount;
        }

        private bool CheckItem(Item item, bool checkGetItemFetchPriority = true)
        {
            return
                item.HasIdentifierOrTags(itemIdentifiers) &&
                item.ConditionPercentage >= ConditionLevel &&
                item.HasAccess(character) &&
                container.ShouldBeContained(item, out _) &&
                (!checkGetItemFetchPriority || GetItemFetchPriority == null || GetItemFetchPriority(item) > 0);
        }

        protected override void Act(float deltaTime)
        {
            if (container?.Item == null)
            {
                Abandon = true;
                return;
            }

            //reset steering - if this objective is being acted on rather than one of the subobjectives,
            //it means the bot is trying to "think" what to do now, and should not keep moving wherever they were moving to
            HumanAIController.SteeringManager.Reset();

            ItemToContain = item ?? character.Inventory.FindItem(it => 
                CheckItem(it) && 
                //ignore items already in the container, unless we're trying to place to a specific slot, and the item's not in it
                (it.Container != container.Item || (TargetSlot.HasValue && it.Container.OwnInventory.FindIndex(it) != TargetSlot)), 
                recursive: true);
            if (ItemToContain != null)
            {
                if (!character.CanInteractWith(ItemToContain, checkLinked: false))
                {
                    Abandon = true;
                    return;
                }

                ItemToContainFound?.Invoke(ItemToContain);

                if (character.CanInteractWith(container.Item, checkLinked: false))
                {
                    static bool CanBePut(Inventory inventory, int? targetSlot, Item itemToContain)
                    {
                        if (targetSlot.HasValue)
                        {
                            return inventory.CanBePutInSlot(itemToContain, targetSlot.Value);
                        }
                        else
                        {
                            return inventory.CanBePut(itemToContain);
                        }
                    }

                    var itemsBeforeRemoval = StoreRemovedItems ? container.Inventory.AllItems.ToList() : null;
                    if (RemoveExisting || (RemoveExistingWhenNecessary && !CanBePut(container.Inventory, TargetSlot, ItemToContain)))
                    {
                        HumanAIController.UnequipContainedItems(container.Item, predicate: RemoveExistingPredicate, unequipMax: RemoveMax, allowDestroying: spawnItemIfNotFound);
                    }
                    else if (RemoveEmpty)
                    {
                        HumanAIController.UnequipEmptyItems(container.Item, allowDestroying: spawnItemIfNotFound);
                    }
                    if (itemsBeforeRemoval != null)
                    {
                        //no parent inventory = the item was dropped on the floor
                        foreach (Item removedItem in itemsBeforeRemoval.Where(it => it.ParentInventory == null))
                        {
                            HumanAIController.StoreItem(removedItem);
                        }
                    }
                    Inventory originalInventory = ItemToContain.ParentInventory;
                    var slots = originalInventory?.FindIndices(ItemToContain);
                    
                    bool TryPutItem(Inventory inventory, int? targetSlot, Item itemToContain)
                    {
                        if (targetSlot.HasValue)
                        {
                            return inventory.TryPutItem(itemToContain, targetSlot.Value, allowSwapping: false, allowCombine: false, user: character);
                        }
                        else
                        {
                            return inventory.TryPutItem(itemToContain, user: character);
                        }
                    }

                    if (TryPutItem(container.Inventory, TargetSlot, ItemToContain))
                    {
                        if (MoveWholeStack && slots != null)
                        {
                            foreach (int slot in slots)
                            {
                                foreach (Item item in originalInventory.GetItemsAt(slot).ToList())
                                {
                                    TryPutItem(container.Inventory, TargetSlot, item);
                                }
                            }
                        }
                        IsCompleted = item != null || CountItems();
                    }
                    else
                    {
                        if (ItemToContain.ParentInventory == character.Inventory && character.IsInSameTeamSub)
                        {
                            ItemToContain.Drop(character);
                        }
                        Abandon = true;
                    }
                }
                else
                {
                    TryAddSubObjective(ref goToObjective, () => new AIObjectiveGoTo(container.Item, character, objectiveManager, getDivingGearIfNeeded: AllowToFindDivingGear)
                    {
                        IsFindDivingGearSubObjective = IsFindDivingGearSubObjective,
                        DialogueIdentifier = AIObjectiveGoTo.DialogCannotReachTarget,
                        TargetName = container.Item.Name,
                        AbortCondition = obj =>
                            container?.Item == null || container.Item.Removed || !container.Item.HasAccess(character) || 
                            (container.Item.RootContainer?.OwnInventory?.Locked ?? false) ||
                            ItemToContain == null || ItemToContain.Removed ||
                            !ItemToContain.IsOwnedBy(character) || container.Item.GetRootInventoryOwner() is Character c && c != character,
                        SpeakIfFails = !objectiveManager.IsCurrentOrder<AIObjectiveCleanupItems>(),
                        endNodeFilter = n => Vector2.DistanceSquared(n.Waypoint.WorldPosition, container.Item.WorldPosition) <= MathUtils.Pow2(AIObjectiveGetItem.MaxReach)
                    },
                    onAbandon: () => Abandon = true,
                    onCompleted: () => RemoveSubObjective(ref goToObjective));
                }
            }
            else
            {
                if (character.Submarine == null)
                {
                    Abandon = true;
                }
                else
                {
                    // No matching items in the inventory, try to get an item
                    TryAddSubObjective(ref getItemObjective, () =>
                        new AIObjectiveGetItem(character, itemIdentifiers, objectiveManager, equip: Equip, checkInventory: checkInventory, spawnItemIfNotFound: spawnItemIfNotFound)
                        {
                            GetItemPriority = GetItemFetchPriority,
                            ignoredContainerIdentifiers = ignoredContainerIdentifiers,
                            ignoredItems = containedItems,
                            AllowToFindDivingGear = AllowToFindDivingGear,
                            IsFindDivingGearSubObjective = IsFindDivingGearSubObjective,
                            AllowDangerousPressure = AllowDangerousPressure,
                            TargetCondition = ConditionLevel,
                            ItemFilter = (Item potentialItem) =>
                            {
                                return (RemoveEmpty ? container.CanBeContained(potentialItem) : container.Inventory.CanBePut(potentialItem)) && container.ShouldBeContained(potentialItem, out _);
                            },
                            ItemCount = ItemCount,
                            TakeWholeStack = MoveWholeStack,
                            ContainTarget = container,
                            AllowStealing = AllowStealing
                        }, onAbandon: () =>
                        {
                            Abandon = true;
                        }, onCompleted: () =>
                        {
                            if (getItemObjective?.TargetItem != null)
                            {
                                containedItems.Add(getItemObjective.TargetItem);
                            }
                            RemoveSubObjective(ref getItemObjective);
                        });
                }
            }
        }

        public bool IsInTargetSlot(Item item)
        {
            if (TargetSlot == null) { return true; }
            if (container?.Inventory is ItemInventory inventory)
            {
                return inventory.IsInSlot(item, (int)TargetSlot);
            }
            return false;
        }

        public override void Reset()
        {
            base.Reset();
            getItemObjective = null;
            goToObjective = null;
            containedItems.Clear();
        }
    }
}
