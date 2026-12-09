#nullable enable
using Barotrauma.Networking;

namespace Barotrauma.Items.Components
{
    public partial class Planter
    {
        private const float ServerUpdateDelay = 1.0f;
        private float serverUpdateTimer;

        private float lastSentWater, lastSentFertilizer, lastSentSalinity, lastSentTargetWaterLevel;

        /// <summary>
        /// Did the most recently stopped timed pick run its full time, rather than get cancelled? Only meaningful to clients when no pick is running.
        /// </summary>
        private bool lastPickCompleted;

        private bool NeedsUpdate =>
            !MathUtils.NearlyEqual(lastSentWater, CurrentWater) ||
            !MathUtils.NearlyEqual(lastSentFertilizer, Fertilizer) ||
            !MathUtils.NearlyEqual(lastSentSalinity, Salinity) ||
            !MathUtils.NearlyEqual(lastSentTargetWaterLevel, TargetWaterLevel);

        public override void ServerEventWrite(IWriteMessage msg, Client c, NetEntityEvent.IData? extraData = default)
        {
            base.ServerEventWrite(msg, c, extraData); // see client's Planter.ApplyServerPicker
            msg.WriteBoolean(lastPickCompleted);
            msg.WriteRangedSingle(CurrentWater, 0f, MaxWater, 16);
            msg.WriteRangedSingle(Fertilizer, 0f, FertilizerCapacity, 16);
            msg.WriteRangedSingle(Salinity, 0f, SeawaterSalinity, 16);
            msg.WriteRangedSingle(TargetWaterLevel, 0f, 100f, 16);
        }

        public void ServerEventRead(IReadMessage msg, Client c)
        {
            PlanterSyncEvent syncEvent = (PlanterSyncEvent)msg.ReadByte();

            float incomingTargetWaterLevel = 0f;
            ushort plantedSeedId = Entity.NullEntityID;
            if (syncEvent == PlanterSyncEvent.Settings)
            {
                incomingTargetWaterLevel = msg.ReadRangedSingle(0f, 100f, 16);
            }
            else if (syncEvent == PlanterSyncEvent.Plant)
            {
                plantedSeedId = msg.ReadUInt16();
            }

            if (!item.CanClientAccess(c)) { return; }

            switch (syncEvent)
            {
                case PlanterSyncEvent.Uproot:
                    StartUprootingOrPlanting(c.Character);
                    break;
                case PlanterSyncEvent.Plant:
                    // Check the client can actually access the seed they appear to be planting
                    if (Entity.FindEntityByID(plantedSeedId) is Item { ParentInventory: Inventory seedInventory } seedItem &&
                        c.Character.CanAccessInventory(seedInventory))
                    {
                        TryPlantItem(seedItem, c.Character);
                    }
                    break;
                case PlanterSyncEvent.Empty:
                    StartEmptying(c.Character);
                    break;
                case PlanterSyncEvent.Settings:
                    TargetWaterLevel = incomingTargetWaterLevel;
                    ServerUpdateNow();
                    break;
            }
        }


        protected override void OnPickingStopped(bool completed)
        {
            lastPickCompleted = completed;
            if (item.Removed) { return; }
            // Let the clients know the pick is over
            item.CreateServerEvent(this);
        }

        private void ServerUpdateNow()
        {
            item.CreateServerEvent(this);
            serverUpdateTimer = 0;

            lastSentWater = CurrentWater;
            lastSentFertilizer = Fertilizer;
            lastSentSalinity = Salinity;
            lastSentTargetWaterLevel = TargetWaterLevel;
        }
    }
}