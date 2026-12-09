using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace Barotrauma
{
    public static class AutoItemPlacer
    {
        public static bool OutputDebugInfo = false;

        public static void SpawnItems(Identifier? startItemSet = null)
        {
            if (GameMain.NetworkMember != null && !GameMain.NetworkMember.IsServer) { return; }

            //player has more than one sub = we must have given the start items already
            bool startItemsGiven = GameMain.GameSession?.OwnedSubmarines != null && GameMain.GameSession.OwnedSubmarines.Count > 1;
            if (!startItemsGiven)
            {
                foreach (Submarine sub in Submarine.MainSubs)
                {
                    if (sub == null || sub.Info.InitialSuppliesSpawned || sub.Info.IsManuallyOutfitted || !sub.Info.IsPlayer) { continue; }
                    //1st pass: items defined in the start item set, only spawned in the main sub (not drones/shuttles or other linked subs)
                    SpawnStartItems(sub, startItemSet);
                    //2nd pass: items defined using preferred containers, spawned in the main sub and all the linked subs (drones, shuttles etc)
                    var subs = sub.GetConnectedSubs().Where(s => s.TeamID == sub.TeamID);
                    CreateAndPlace(subs);
                    subs.ForEach(s => s.Info.InitialSuppliesSpawned = true);
                    sub.CheckFuel();
                }
            }

            //spawn items in wrecks, beacon stations and pirate subs
            foreach (var sub in Submarine.Loaded)
            {
                if (sub.Info.Type is SubmarineType.Player or SubmarineType.Outpost or SubmarineType.OutpostModule) { continue; }
                if (sub.Info.InitialSuppliesSpawned) { continue; }
                CreateAndPlace(sub.ToEnumerable());
                sub.Info.InitialSuppliesSpawned = true;
            }

            if (Level.Loaded?.StartOutpost != null && Level.Loaded.Type == LevelData.LevelType.Outpost)
            {
                var sub = Level.Loaded.StartOutpost;
                if (!sub.Info.InitialSuppliesSpawned)
                {
                    Rand.SetSyncedSeed(ToolBox.StringToInt(sub.Info.Name));
                    CreateAndPlace(sub.ToEnumerable());
                    sub.Info.InitialSuppliesSpawned = true;
                }
            }
        }

        /// <summary>
        /// Spawns loot in the specified container. 
        /// </summary>
        /// <param name="skipItemProbability">Probability for an individual loot item to be skipped. I.e. a value of 1.0 means nothing spawns, 0.5 means there's about 50% of the normal amount of loot.</param>
        public static IEnumerable<Item> RegenerateLoot(Submarine sub, ItemContainer regeneratedContainer, float skipItemProbability = 0.0f)
        {
            return CreateAndPlace(sub.ToEnumerable(), regeneratedContainer: regeneratedContainer, skipItemProbability);
        }

        public static Identifier DefaultStartItemSet = new Identifier("normal");

        /// <summary>
        /// Spawns the items defined in the start item set in the specified sub.
        /// </summary>
        private static void SpawnStartItems(Submarine sub, Identifier? startItemSet)
        {
            Identifier setIdentifier = startItemSet ?? DefaultStartItemSet;
            if (!StartItemSet.Sets.TryGet(setIdentifier, out StartItemSet itemSet))
            {
                DebugConsole.AddWarning($"Couldn't find a start item set matching the identifier \"{setIdentifier}\"!");
                if (!StartItemSet.Sets.TryGet(DefaultStartItemSet, out StartItemSet defaultSet))
                {
                    DebugConsole.ThrowError($"Couldn't find the default start item set \"{DefaultStartItemSet}\"!");
                    return;
                }
                itemSet = defaultSet;
            }
            WayPoint wp = WayPoint.GetRandom(SpawnType.Cargo, null, sub);
            ISpatialEntity initialSpawnPos;
            if (wp?.CurrentHull == null)
            {
                var spawnHull = Hull.HullList.Where(h => h.Submarine == sub && !h.IsWetRoom).GetRandomUnsynced();
                if (spawnHull == null)
                {
                    DebugConsole.AddWarning($"Failed to spawn start items in the sub. No cargo waypoint or dry hulls found to spawn the items in.");
                    return;
                }
                initialSpawnPos = spawnHull;
            }
            else
            {
                initialSpawnPos = wp;
            }
            var newItems = new List<Item>();
            foreach (var startItem in itemSet.Items)
            {
                if (!ItemPrefab.Prefabs.TryGet(startItem.Item, out ItemPrefab itemPrefab))
                {
                    DebugConsole.AddWarning($"Cannot find a start item with with the identifier \"{startItem.Item}\"");
                    continue;
                }
                if (startItem.MultiPlayerOnly && GameMain.GameSession?.GameMode is { IsSinglePlayer: true }) { continue; }
                for (int i = 0; i < startItem.Amount; i++)
                {
                    var item = new Item(itemPrefab, initialSpawnPos.Position, sub, callOnItemLoaded: false);
                    // Is this necessary?
                    foreach (WifiComponent wifiComponent in item.GetComponents<WifiComponent>())
                    {
                        wifiComponent.TeamID = sub.TeamID;
                    }
                    newItems.Add(item);
                }
            }
            var cargoContainers = new List<ItemContainer>();
            foreach (var item in newItems)
            {
#if SERVER
                Entity.Spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(item));
#endif
                foreach (ItemComponent ic in item.Components)
                {
                    ic.OnItemLoaded();
                }
                var container = sub.FindContainerFor(item, onlyPrimary: true);
                if (container == null)
                {
                    var cargoContainer = CargoManager.GetOrCreateCargoContainerFor(item.Prefab, initialSpawnPos, ref cargoContainers, out _);
                    container = cargoContainer?.Item;
                }
                container?.OwnInventory.TryPutItem(item, user: null);
            }
        }

        private static IEnumerable<Item> CreateAndPlace(IEnumerable<Submarine> subs, ItemContainer regeneratedContainer = null, float skipItemProbability = 0.0f)
        {
            if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsClient)
            {
                DebugConsole.ThrowError("Clients are not allowed to use AutoItemPlacer.\n" + Environment.StackTrace.CleanupStackTrace());
                return Enumerable.Empty<Item>();
            }

            List<Item> itemsToSpawn = new List<Item>(100);

            int itemCountApprox = MapEntityPrefab.List.Count() / 3;
            var containers = new List<ItemContainer>(70 + 30 * subs.Count());
            var prefabsItemsCanSpawnIn = new List<ItemPrefab>(itemCountApprox / 3);
            var singlePrefabs = new List<ItemPrefab>(itemCountApprox);
            var removals = new List<ItemPrefab>();

            // generate loot only for a specific container if defined
            if (regeneratedContainer != null)
            {
                containers.Add(regeneratedContainer);
            }
            else
            {
                foreach (Item item in Item.ItemList)
                {
                    if (!subs.Contains(item.Submarine)) { continue; }
                    if (item.GetRootInventoryOwner() is Character) { continue; }
                    if (item.NonInteractable) { continue; }
                    containers.AddRange(item.GetComponents<ItemContainer>());
                }
                containers.Shuffle(Rand.RandSync.ServerAndClient);
            }

            var itemPrefabs = ItemPrefab.Prefabs.OrderBy(p => p.UintIdentifier);
            foreach (ItemPrefab ip in itemPrefabs)
            {
                if (ip.PreferredContainers.None()) { continue; }
                if (ip.ConfigElement.Elements().Any(e => string.Equals(e.Name.ToString(), typeof(ItemContainer).Name.ToString(), StringComparison.OrdinalIgnoreCase)) && itemPrefabs.Any(ip2 => CanSpawnIn(ip2, ip)))
                {
                    prefabsItemsCanSpawnIn.Add(ip);
                }
                else
                {
                    singlePrefabs.Add(ip);
                }
            }

            bool CanSpawnIn(ItemPrefab item, ItemPrefab container)
            {
                foreach (var preferredContainer in item.PreferredContainers)
                {
                    if (ItemPrefab.IsContainerPreferred(preferredContainer.Primary, container.Identifier.ToEnumerable().Union(container.Tags))) { return true; }
                }
                return false;
            }

            var validContainers = new Dictionary<ItemContainer, PreferredContainer>();
            prefabsItemsCanSpawnIn.Shuffle(Rand.RandSync.ServerAndClient);
            // Spawn items that other items can spawn in first so we can fill them up with items if needed (oxygen tanks inside the spawned diving masks, etc)
            for (int i = 0; i < prefabsItemsCanSpawnIn.Count; i++)
            {
                var itemPrefab = prefabsItemsCanSpawnIn[i];
                if (itemPrefab == null) { continue; }
                SpawnItems(itemPrefab, skipItemProbability);
            }

            // Spawn items that nothing can spawn in last
            singlePrefabs.Shuffle(Rand.RandSync.ServerAndClient);
            singlePrefabs.ForEach(i => SpawnItems(i, skipItemProbability));

            if (OutputDebugInfo)
            {
                var subNames = subs.Select(s => s.Info.Name).ToList();
                DebugConsole.NewMessage($"Automatically placed items in { string.Join(", ", subNames) }:");
                foreach (string itemName in itemsToSpawn.Select(it => it.Name).Distinct())
                {
                    DebugConsole.NewMessage(" - " + itemName + " x" + itemsToSpawn.Count(it => it.Name == itemName));
                }
            }

            if (GameMain.GameSession?.Level != null &&
                GameMain.GameSession.Level.Type == LevelData.LevelType.Outpost &&
                GameMain.GameSession.StartLocation?.TakenItems != null)
            {
                foreach (Location.TakenItem takenItem in GameMain.GameSession.StartLocation.TakenItems)
                {
                    var matchingItem = itemsToSpawn.Find(it => takenItem.Matches(it));
                    if (matchingItem == null) { continue; }
                    if (OutputDebugInfo)
                    {
                        DebugConsole.NewMessage($"Removing the stolen item: {matchingItem.Prefab.Identifier} ({matchingItem.ID})");
                    }
                    var containedItems = itemsToSpawn.FindAll(it => it.ParentInventory?.Owner == matchingItem);
                    matchingItem.Remove();
                    itemsToSpawn.Remove(matchingItem);
                    foreach (Item containedItem in containedItems)
                    {
                        containedItem.Remove();
                        itemsToSpawn.Remove(containedItem);
                    }
                }
            }
            foreach (Item item in itemsToSpawn)
            {
#if SERVER
                Entity.Spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(item));
#endif
                foreach (ItemComponent ic in item.Components)
                {
                    ic.OnItemLoaded();
                }
            }

            return itemsToSpawn;

            void SpawnItems(ItemPrefab itemPrefab, float skipItemProbability)
            {
                if (Rand.Range(0.0f, 1.0f, Rand.RandSync.ServerAndClient) < skipItemProbability) { return; }
                if (itemPrefab == null)
                {
                    string errorMsg = "Error in AutoItemPlacer.SpawnItems - itemPrefab was null.\n" + Environment.StackTrace.CleanupStackTrace();
                    DebugConsole.ThrowError(errorMsg);
                    GameAnalyticsManager.AddErrorEventOnce("AutoItemPlacer.SpawnItems:ItemNull", GameAnalyticsManager.ErrorSeverity.Error, errorMsg);
                    return;
                }
                bool isCampaign = GameMain.GameSession?.GameMode is CampaignMode;
                bool isPvP = GameMain.GameSession?.GameMode is PvPMode;
                float levelDifficulty = Level.Loaded?.Difficulty ?? 0.0f;
                foreach (PreferredContainer preferredContainer in itemPrefab.PreferredContainers)
                {
                    if (preferredContainer.CampaignOnly && !isCampaign) { continue; }
                    if (preferredContainer.NotCampaign && isCampaign) { continue; }
                    if (preferredContainer.NotPvP && isPvP) { continue; }
                    if (levelDifficulty < preferredContainer.MinLevelDifficulty || levelDifficulty > preferredContainer.MaxLevelDifficulty) { continue; }
                    if (preferredContainer.SpawnProbability <= 0.0f || preferredContainer.MaxAmount <= 0 && preferredContainer.Amount <= 0) { continue; }
                    validContainers = GetValidContainers(preferredContainer, containers, validContainers, primary: true);
                    if (validContainers.None())
                    {
                        validContainers = GetValidContainers(preferredContainer, containers, validContainers, primary: false);
                    }
                    foreach (var validContainer in validContainers)
                    {
                        var newItems = CreateItems(itemPrefab, containers, validContainer);
                        if (newItems.Any())
                        {
                            itemsToSpawn.AddRange(newItems);
                        }
                    }
                }
            }
        }

        private static Dictionary<ItemContainer, PreferredContainer> GetValidContainers(PreferredContainer preferredContainer, IEnumerable<ItemContainer> allContainers, Dictionary<ItemContainer, PreferredContainer> validContainers, bool primary)
        {
            validContainers.Clear();
            foreach (ItemContainer container in allContainers)
            {
                if (!container.AutoFill) { continue; }
                if (primary)
                {
                    if (!ItemPrefab.IsContainerPreferred(preferredContainer.Primary, container)) { continue; }
                }
                else
                {
                    if (!ItemPrefab.IsContainerPreferred(preferredContainer.Secondary, container)) { continue; }
                }
                if (!validContainers.ContainsKey(container))
                {
                    validContainers.Add(container, preferredContainer);
                }
            }
            return validContainers;
        }

        private static List<Item> CreateItems(ItemPrefab itemPrefab, List<ItemContainer> containers, KeyValuePair<ItemContainer, PreferredContainer> validContainer)
        {
            List<Item> newItems = new List<Item>();
            if (Rand.Value(Rand.RandSync.ServerAndClient) > validContainer.Value.SpawnProbability) { return newItems; }
            // Don't add dangerously reactive materials in thalamus wrecks 
            if (validContainer.Key.Item.Submarine.WreckAI != null && itemPrefab.Tags.Contains("explodesinwater"))
            {
                return newItems;
            }
            int amount = validContainer.Value.Amount;
            if (amount == 0)
            {
                amount = Rand.Range(validContainer.Value.MinAmount, validContainer.Value.MaxAmount + 1, Rand.RandSync.ServerAndClient);
            }
            for (int i = 0; i < amount; i++)
            {
                if (validContainer.Key.Inventory.IsFull(takeStacksIntoAccount: true))
                {
                    containers.Remove(validContainer.Key);
                    break;
                }
                var existingItem = validContainer.Key.Inventory.AllItems.FirstOrDefault(it => it.Prefab == itemPrefab);
                int quality = existingItem?.Quality ?? Quality.GetSpawnedItemQuality(validContainer.Key.Item.Submarine, Level.Loaded, Rand.RandSync.ServerAndClient);
                if (!validContainer.Key.Inventory.CanProbablyBePut(itemPrefab, quality: quality)) { break; }
                var item = new Item(itemPrefab, validContainer.Key.Item.Position, validContainer.Key.Item.Submarine, callOnItemLoaded: false)
                {
                    SpawnedInNonPlayerOutpostOrSubmarine = validContainer.Key.Item.SpawnedInNonPlayerOutpostOrSubmarine,
                    AllowStealing = validContainer.Key.Item.AllowStealing || validContainer.Key.Item.Prefab.AllowStealingContainedItems,
                    Quality = quality,
                    OriginalModuleIndex = validContainer.Key.Item.OriginalModuleIndex,
                    OriginalContainerIndex = 
                        Item.ItemList.Where(it => it.Submarine == validContainer.Key.Item.Submarine && it.OriginalModuleIndex == validContainer.Key.Item.OriginalModuleIndex).ToList().IndexOf(validContainer.Key.Item)
                };
                foreach (WifiComponent wifiComponent in item.GetComponents<WifiComponent>())
                {
                    wifiComponent.TeamID = validContainer.Key.Item.Submarine.TeamID;
                }
                newItems.Add(item);
                validContainer.Key.Inventory.TryPutItem(item, null, createNetworkEvent: false);
                containers.AddRange(item.GetComponents<ItemContainer>());
            }
            return newItems;
        }

        /// <summary>
        /// Spawns items in the submarine's containers.
        /// </summary>
        /// <param name="prefab">Item prefab to spawn.</param>
        /// <param name="amount">How many items to spawn.</param>
        /// <param name="submarine">Submarine to spawn the items in.</param>
        /// <param name="priorityContainerTag">
        /// When not empty, the spawned items will be prioritized to spawn in containers with this tag or identifier.
        /// </param>
        /// <param name="fallbackContainerTag">
        /// When not empty, the spawned items will be placed in containers with this tag or identifier if no other suitable containers are found. Otherwise, the items will be either ignored or spawned in a crate.
        /// </param>
        /// <param name="spawnInCrates">
        /// When true, the items will be spawned in crates if no suitable containers are found or they're full. Otherwise, the items will be ignored.
        /// </param>
        /// <returns>List of spawned items.</returns>
        public static ImmutableArray<Item> SpawnInSuitableContainers(ItemPrefab prefab, int amount, Submarine submarine, Identifier priorityContainerTag, Identifier fallbackContainerTag, bool spawnInCrates, bool showCargoIcon)
        {
            var builder = ImmutableArray.CreateBuilder<Item>();
            SuitableContainers suitableContainers = FindSuitableContainers(prefab, submarine, priorityContainerTag, fallbackContainerTag);

            if (!suitableContainers.Any())
            {
                if (spawnInCrates)
                {
                    foreach (Item item in SpawnItemInCrate(prefab, submarine, amount, showCargoIcon: showCargoIcon))
                    {
                        builder.Add(item);
                    }
                }

                return builder.ToImmutable();
            }

            foreach (Item item in SpawnInContainer(prefab, amount, suitableContainers, submarine, spawnInCrates: spawnInCrates, showCargoIcon: showCargoIcon))
            {
                builder.Add(item);
            }

            return builder.ToImmutable();
        }

        private readonly record struct SuitableContainers(
            ICollection<ItemContainer> PriorityContainers,
            ICollection<ItemContainer> PreferredContainers,
            ICollection<ItemContainer> SecondaryContainers,
            ICollection<ItemContainer> FallbackContainers)
        {
            public bool Any()
                => PriorityContainers.Count > 0
                   || PreferredContainers.Count > 0
                   || SecondaryContainers.Count > 0
                   || FallbackContainers.Count > 0;
        }

        private static SuitableContainers FindSuitableContainers(ItemPrefab prefab, Submarine submarine, Identifier priorityContainerTag, Identifier fallbackContainerTag)
        {
            List<ItemContainer> priorityContainers = [],
                                   primaryContainers = [],
                                   secondaryContainers = [],
                                   fallbackContainers = [];

            foreach (Item containerItem in submarine.GetItems(alsoFromConnectedSubs: true))
            {
                if (containerItem.GetComponent<Fabricator>() != null || containerItem.GetComponent<Deconstructor>() != null) { continue; }
                if (containerItem.NonInteractable || containerItem.NonPlayerTeamInteractable || containerItem.IsHidden) { continue; }
                //don't put items in containers that are about to be removed (e.g. spawned items that didn't fit anywhere), the contents would get dropped on the floor
                if (containerItem.IsInRemoveQueue || containerItem.Removed) { continue; }
                if (containerItem.GetRootInventoryOwner() is Character) { continue; }
                if (containerItem.GetComponent<Planter>() != null) { continue; }

                //do not put in containers that are allowed to be stolen from (e.g. thrash cans)
                //this method is also used by the DLC-only ItemResource, which shouldn't be putting any resources in thrash cans
                if (containerItem.Prefab.AllowStealingContainedItems) { continue; }

                if (containerItem.GetComponent<ItemContainer>() is { } container)
                {
                    if (!container.CanBeContained(prefab)) { continue; }

                    var containerTags = containerItem.GetTags();

                    if (!priorityContainerTag.IsEmpty && (containerTags.Contains(priorityContainerTag) || containerItem.Prefab.Identifier == priorityContainerTag))
                    {
                        priorityContainers.Add(container);
                        continue;
                    }

                    if (prefab.PreferredContainers.Any(pc => ItemPrefab.IsContainerPreferred(pc.Primary, container)))
                    {
                        primaryContainers.Add(container);
                        continue;
                    }

                    if (prefab.PreferredContainers.Any(pc => ItemPrefab.IsContainerPreferred(pc.Secondary, container)))
                    {
                        secondaryContainers.Add(container);
                        continue;
                    }

                    if (!fallbackContainerTag.IsEmpty && (containerTags.Contains(fallbackContainerTag) || containerItem.Prefab.Identifier == fallbackContainerTag))
                    {
                        fallbackContainers.Add(container);
                    }
                }
            }

            //sort the selected primary and secondary containers according to the order of the preferred containers in the item prefab
            //(i.e. preferring ammo boxes to be placed in loaders rather than ammo shelves)
            primaryContainers.Sort((selectedContainer1, selectedContainer2) =>
                GetPreferredPrimaryContainerIndex(prefab, selectedContainer1)
                .CompareTo(GetPreferredPrimaryContainerIndex(prefab, selectedContainer2)));
            secondaryContainers.Sort((selectedContainer1, selectedContainer2) =>
                GetPreferredSecondaryContainerIndex(prefab, selectedContainer1)
                .CompareTo(GetPreferredSecondaryContainerIndex(prefab, selectedContainer2)));

            static int GetPreferredPrimaryContainerIndex(ItemPrefab itemToPlace, ItemContainer selectedContainer)
            {
                return itemToPlace.PreferredContainers
                    .IndexOf(pc => 
                        ItemPrefab.IsContainerPreferred(pc.Primary, selectedContainer));
            }
            static int GetPreferredSecondaryContainerIndex(ItemPrefab itemToPlace, ItemContainer selectedContainer)
            {
                return itemToPlace.PreferredContainers
                    .IndexOf(pc => 
                        ItemPrefab.IsContainerPreferred(pc.Secondary, selectedContainer));
            }

            return new SuitableContainers(priorityContainers, primaryContainers, secondaryContainers, fallbackContainers);
        }

        private static IEnumerable<Item> SpawnItemInCrate(ItemPrefab prefab, Submarine submarine, int amount, bool showCargoIcon)
        {
            var purchasedItem = new PurchasedItem(prefab, amount, buyer: null);
            foreach (Item item in CargoManager.DeliverItemsToSub([purchasedItem], submarine, cargoManager: null, showNotification: false, showCargoIcon: showCargoIcon))
            {
                yield return item;
            }
        }

        private static IEnumerable<Item> SpawnInContainer(ItemPrefab prefab, int amount, SuitableContainers containers, Submarine submarine, bool spawnInCrates, bool showCargoIcon)
        {
            Dictionary<ItemContainer, int> containerAllocation = new();

            int remaining = amount;

            TryAllocate(containers.PriorityContainers);
            if (remaining > 0)
            {
                TryAllocate(containers.PreferredContainers);
                if (remaining > 0)
                {
                    TryAllocate(containers.SecondaryContainers);
                    if (remaining > 0)
                    {
#if DEBUG
                        var allocationBeforeFallback = new Dictionary<ItemContainer, int>(containerAllocation);
#endif
                        TryAllocate(containers.FallbackContainers);
#if DEBUG
                        //only the DLC-only ItemResource uses a fallback tag, so this means the resource's items weren't placed in any container meant for them
                        int spawnedInFallback = 0;
                        List<string> fallbackContainerNames = [];
                        foreach (ItemContainer ic in containers.FallbackContainers)
                        {
                            if (!containerAllocation.TryGetValue(ic, out int allocatedNow)) { continue; }

                            allocationBeforeFallback.TryGetValue(ic, out int allocatedBefore);
                            int allocatedToFallback = allocatedNow - allocatedBefore;
                            if (allocatedToFallback <= 0) { continue; }

                            spawnedInFallback += allocatedToFallback;
                            fallbackContainerNames.Add($"{ic.Item.Prefab.Identifier} [{string.Join(",", ic.Item.GetTags())}]");
                        }
                        if (spawnedInFallback > 0)
                        {
                            int preferredContainerCount = containers.PriorityContainers.Count + containers.PreferredContainers.Count + containers.SecondaryContainers.Count;
                            string reason = preferredContainerCount > 0 ?
                                $"all {preferredContainerCount} suitable primary/secondary container(s) for {prefab.Identifier} were full" :
                                $"no suitable primary or secondary container found for {prefab.Identifier}";
                            DebugConsole.AddWarning(
                                $"Using fallback containers in \"{submarine?.Info?.Name}\": {reason}, " +
                                $"{spawnedInFallback} spawned in fallback containers instead: {string.Join(", ", fallbackContainerNames)}. " +
                                "Consider adding an outpost-valid PreferredContainer to the item, or more space in its containers.");
                        }
#endif
                    }
                }
            }

            void TryAllocate(ICollection<ItemContainer> targetContainers)
                => AllocateContainers(prefab, targetContainers, ref remaining, ref containerAllocation);

            foreach (var (container, howManyToPut) in containerAllocation)
            {
                for (int i = 0; i < howManyToPut; i++)
                {
                    if (SpawnItemInContainer(prefab, container) is { } item)
                    {
                        yield return item;
                    }
                }
            }

            if (remaining > 0 && spawnInCrates)
            {
                var items = SpawnItemInCrate(prefab, submarine, remaining, showCargoIcon: showCargoIcon);
                foreach (Item item in items)
                {
                    yield return item;
                }
            }
            yield break;

            static void AllocateContainers(ItemPrefab prefab, ICollection<ItemContainer> containers, ref int remaining, ref Dictionary<ItemContainer, int> containerAllocation)
            {
                foreach (ItemContainer ic in containers)
                {
                    int fit = ic.Inventory.HowManyCanBePut(prefab);
                    if (fit <= 0) { continue; }

                    fit = Math.Min(fit, remaining);

                    if (containerAllocation.ContainsKey(ic))
                    {
                        containerAllocation[ic] += fit;
                    }
                    else
                    {
                        containerAllocation.Add(ic, fit);
                    }
                    remaining -= fit;

                    if (remaining <= 0) { break; }
                }
            }

            [return: MaybeNull]
            static Item SpawnItemInContainer(ItemPrefab itemPrefab, ItemContainer container)
            {
                if (container?.Item is null) { return null; }

                Item item = new Item(itemPrefab, container.Item.Position, container.Item.Submarine);
                container.Inventory.TryPutItem(item, user: null);
                CargoManager.ItemSpawned(item);
#if SERVER
                Entity.Spawner?.CreateNetworkEvent(new EntitySpawner.SpawnEntity(item));
#endif
                return item;
            }
        }
    }
}
