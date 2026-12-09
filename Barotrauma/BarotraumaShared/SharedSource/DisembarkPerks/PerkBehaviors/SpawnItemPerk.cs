using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma.Extensions;

namespace Barotrauma.PerkBehaviors
{
    public class SpawnItemPerk : PerkBase
    {
        public SpawnItemPerk(ContentXElement element, DisembarkPerkPrefab prefab) : base(element, prefab) { }

        public override PerkSimulation Simulation
            => PerkSimulation.ServerOnly;

        /// <summary>
        /// Spawn the items where the crew spawns, so e.g. in outpost combat missions they're in the outpost instead of the (possibly far away) sub.
        /// </summary>
        public override bool AppliesToSpawnLocation => true;

        [Serialize("", IsPropertySaveable.Yes)]
        public Identifier Identifier { get; set; }

        [Serialize("", IsPropertySaveable.Yes)]
        public Identifier Tag { get; set; }

        [Serialize(0, IsPropertySaveable.Yes)]
        public int MinAmount { get; set; }

        [Serialize(0f, IsPropertySaveable.Yes)]
        public float PerPlayer { get; set; }

        /// <summary>
        /// When set to non-empty value, the perk will prioritize spawning items in containers
        /// with this tag or identifier over the item's primary and secondary preferred containers.
        /// </summary>
        [Serialize("", IsPropertySaveable.Yes)]
        public Identifier PriorityContainerTag { get; set; }

        public override void ApplyOnRoundStart(IReadOnlyCollection<Character> teamCharacters, Submarine teamSubmarine)
        {
            if (teamSubmarine is null) { return; }

            if (Entity.Spawner is null)
            {
                DebugConsole.ThrowError($"{nameof(SpawnItemPerk)} ({Prefab.Identifier}) failed to spawn items because EntitySpawner is null.");
                return;
            }

            int amount = Math.Max(MinAmount, (int)MathF.Ceiling(PerPlayer * teamCharacters.Count));

            if (Identifier.IsEmpty)
            {
                if (Tag.IsEmpty)
                {
                    DebugConsole.ThrowError($"{nameof(SpawnItemPerk)} ({Prefab.Identifier}) failed to spawn items: neither identifier or tag is set.",
                        contentPackage: Prefab.ContentPackage);
                    return;
                }
                var matchingItems = ItemPrefab.Prefabs.Where(ip => ip.Tags.Contains(Tag));
                if (matchingItems.None())
                {
                    DebugConsole.ThrowError($"{nameof(SpawnItemPerk)} ({Prefab.Identifier}) failed to spawn items: no items found with the tag \"{Tag}\".",
                        contentPackage: Prefab.ContentPackage);
                    return;
                }
                for (int i = 0; i < amount; i++)
                {
                    AutoItemPlacer.SpawnInSuitableContainers(matchingItems.GetRandomUnsynced(), amount: 1, teamSubmarine, PriorityContainerTag, fallbackContainerTag: Identifier.Empty, spawnInCrates: true, showCargoIcon: true);
                }
            }
            else
            {

                ItemPrefab prefab = ItemPrefab.Find(null, Identifier);
                if (prefab is null)
                {
                    DebugConsole.ThrowError($"{nameof(SpawnItemPerk)} ({Prefab.Identifier}) failed to spawn items because the ItemPrefab \"{Identifier}\" was not found.",
                        contentPackage: Prefab.ContentPackage);
                    return;
                }
                AutoItemPlacer.SpawnInSuitableContainers(prefab, amount, teamSubmarine, PriorityContainerTag, fallbackContainerTag: Identifier.Empty, spawnInCrates: true, showCargoIcon: true);
            }
        }
    }
}