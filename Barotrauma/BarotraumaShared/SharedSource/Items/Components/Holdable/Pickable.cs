using Barotrauma.Abilities;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Barotrauma.Items.Components
{
    public class Pickable : ItemComponent, IServerSerializable
    {
        protected Character picker;

        protected List<InvSlotType> allowedSlots;

        private float pickTimer;

        private Character activePicker;

        private CoroutineHandle pickingCoroutine;

        public virtual bool IsAttached => false;

        /// <summary>
        /// Which type of slot the item is allowed to go to by default if not defined in the XML.
        /// </summary>
        protected virtual InvSlotType DefaultAllowedSlot => InvSlotType.Any;

        /// <summary>
        /// Which slots the item can be placed in when this component is used to pick it up.
        /// Each entry is one combination of slots, ie. several entries mean any one of them will do, while several flags
        /// within a single entry mean the item needs all of them at once (eg. "RightHand,LeftHand" = either hand, "bothhands" = both hands simultaneously).
        /// <br/><br/>
        /// Read-only, because <see cref="Item.AllowedSlots"/> caches these from all of that item's components.
        /// Use <see cref="SetAllowedSlots"/> to change them during runtime.
        /// </summary>
        public IReadOnlyList<InvSlotType> AllowedSlots => allowedSlots;

        /// <summary>
        /// Replaces the slots the item is allowed to be placed in, keeping the <see cref="Item.AllowedSlots"/> cache in sync.
        /// Meant for components that restrict the slots while the game is running (eg. <see cref="SwappableProsthetic"/>).
        /// </summary>
        public void SetAllowedSlots(IEnumerable<InvSlotType> slots)
        {
            // Make sure the new slots are enumerated first
            List<InvSlotType> newSlots = slots.ToList();
            allowedSlots.Clear();
            allowedSlots.AddRange(newSlots);
            item.RefreshAllowedSlotsCache();
        }

        /// <summary>
        /// True once the pick timer has reached the item's PickingTime, or PickingTime is 0.
        /// </summary>
        public bool PickingDone => pickTimer >= PickingTime;

        /// <summary>
        /// True while a timed pick by any of the item's Pickable components is underway (eg. a Planter's planting, or its Holdable's detaching).
        /// Only one may run at a time, since they all act on the same item, and could lead to weird overlaps especially in MP.
        /// Only possible when PickingTime > 0.
        /// </summary>
        protected bool IsAnyPickInProgressOnItem => item.GetComponents<Pickable>().Any(pickable =>
            pickable.pickingCoroutine != null && CoroutineManager.IsCoroutineRunning(pickable.pickingCoroutine));

        /// <summary>
        /// Seconds since the current timed pick started. 0 when no pick is in progress.
        /// </summary>
        public float PickingElapsedSeconds => pickTimer;

        /// <summary>
        /// Should a timed pick be cancelled if the picker selects the item? Normally yes, see WaitForPick.
        /// Components whose selection is part of the picking interaction itself (eg. doing stuff in a planter's inspection panel) can opt out.
        /// </summary>
        protected virtual bool CancelPickingWhenSelected => true;

        /// <summary>
        /// Should multiplayer clients leave ending a timed pick to the server (like repairs do)? If so, a client's timed pick neither cancels
        /// nor finishes on its own, so the client can't disagree with the server about whether it happened.
        /// The progress bar stays full until the component stops the pick based on a server event.
        /// </summary>
        protected virtual bool ServerEndsPickOnClients => false;

        public Character Picker
        {
            get 
            {
                if (picker != null && picker.Removed)
                {
                    picker = null;
                }
                return picker; 
            }
        }

        public Pickable(Item item, ContentXElement element)
            : base(item, element)
        {
            allowedSlots = new List<InvSlotType>();

            string slotString = element.GetAttributeString("slots", DefaultAllowedSlot.ToString());
            string[] slotCombinations = slotString.Split(',');
            foreach (string slotCombination in slotCombinations)
            {
                string[] slots = slotCombination.Split('+');
                InvSlotType allowedSlot = InvSlotType.None;
                foreach (string slot in slots)                
                {
                    switch (slot.ToLowerInvariant())
                    {
                        case "bothhands":
                            allowedSlot = InvSlotType.LeftHand | InvSlotType.RightHand;
                            break;
                        default:
                            allowedSlot = allowedSlot | (InvSlotType)Enum.Parse(typeof(InvSlotType), slot.Trim());
                            break;
                    }
                }
                allowedSlots.Add(allowedSlot);
            }

            canBePicked = true;
        }

        public override bool Pick(Character picker)
        {
            //return if someone is already trying to pick the item
            if (IsAnyPickInProgressOnItem) { return false; }
            if (PickingTime >= float.MaxValue) { return false; }
            if (picker == null || picker.Inventory == null) { return false; }
            if (!picker.Inventory.AccessibleWhenAlive && !picker.Inventory.AccessibleByOwner) { return false; }

            if (PickingTime > 0.0f)
            {
                var abilityPickingTime = new AbilityItemPickingTime(PickingTime, item.Prefab);
                picker.CheckTalents(AbilityEffectType.OnItemPicked, abilityPickingTime);

                if (RequiredItems.ContainsKey(RelatedItem.RelationType.Equipped))
                {
                    foreach (RelatedItem ri in RequiredItems[RelatedItem.RelationType.Equipped])
                    {
                        foreach (var heldItem in picker.HeldItems)
                        {
                            if (ri.MatchesItem(heldItem))
                            {
                                abilityPickingTime.Value /= 1 + heldItem.Prefab.AddedPickingSpeedMultiplier;
                            }
                        }
                    }
                }

                if ((picker.PickingItem == null || picker.PickingItem == item) && PickingTime <= float.MaxValue)
                {
#if SERVER
                    // Set active picker before creating the server event to make sure it's set correctly
                    activePicker = picker;
                    item.CreateServerEvent(this);
#endif
                    pickingCoroutine = CoroutineManager.StartCoroutine(WaitForPick(picker, abilityPickingTime.Value));
                }
                return false;
            }
            else
            {
                return OnPicked(picker);
            }
        }


        public virtual bool OnPicked(Character picker)
        {
            return OnPicked(picker, pickDroppedStack: true);
        }

        public bool OnPicked(Character picker, bool pickDroppedStack, bool playSound = true)
        {
            //if the item has multiple Pickable components (e.g. Holdable and Wearable, check that we don't equip it in hands when the item is worn or vice versa)
            if (item.GetComponents<Pickable>().Any())
            {
                bool alreadyEquipped = false;
                for (int i = 0; i < picker.Inventory.Capacity; i++)
                {
                    if (picker.Inventory.GetItemsAt(i).Contains(item))
                    {
                        if (picker.Inventory.SlotTypes[i] != InvSlotType.Any &&
                            !allowedSlots.Any(a => a.HasFlag(picker.Inventory.SlotTypes[i])))
                        {
                            alreadyEquipped = true;
                            break;
                        }
                    }
                }
                if (alreadyEquipped) { return false; }
            }
            var droppedStack = pickDroppedStack ? item.DroppedStack.ToList() : null;
            if (picker.Inventory.TryPutItemWithAutoEquipCheck(item, picker, allowedSlots))
            {
                if (!picker.HeldItems.Contains(item) && item.body != null) { item.body.Enabled = false; }
                this.picker = picker;


                for (int i = item.linkedTo.Count - 1; i >= 0; i--)
                {
                    item.linkedTo[i].RemoveLinked(item);
                }
                item.linkedTo.Clear();

                DropConnectedWires(picker);

                ApplyStatusEffects(ActionType.OnPicked, 1.0f, picker);
#if CLIENT
                if (!GameMain.Instance.LoadingScreenOpen && playSound && picker == Character.Controlled) { SoundPlayer.PlayUISound(GUISoundType.PickItem); }
                PlaySound(ActionType.OnPicked,  picker);
#endif
                if (pickDroppedStack)
                {
                    foreach (var droppedItem in droppedStack)
                    {
                        if (droppedItem == item) { continue; }
                        droppedItem.GetComponent<Pickable>().OnPicked(picker, pickDroppedStack: false, playSound: false);
                    }
                }
                return true;
            }

#if CLIENT
            if (!GameMain.Instance.LoadingScreenOpen && picker == Character.Controlled) { SoundPlayer.PlayUISound(GUISoundType.PickItemFail); }
#endif

            return false;
        }

        private IEnumerable<CoroutineStatus> WaitForPick(Character picker, float requiredTime)
        {
            activePicker = picker;
            picker.PickingComponent = this;
            pickTimer = 0.0f;
            bool serverEndsPick = GameMain.NetworkMember is { IsClient: true } && ServerEndsPickOnClients;
            while ((pickTimer < requiredTime || serverEndsPick) && Screen.Selected != GameMain.SubEditorScreen)
            {
                if (!CoroutineManager.Paused)
                {
                    //cancel if the item is currently selected
                    //attempting to pick does not select the item, so if it is selected at this point, another ItemComponent
                    //must have been selected and we should not keep deattaching (happens when for example interacting with
                    //an electrical component while holding both a screwdriver and a wrench).
                    // Unless the component opts out, see CancelPickingWhenSelected
                    bool cancelledByPicker =
                        (CancelPickingWhenSelected && picker.IsAnySelectedItem(item)) ||
                        picker.IsKeyDown(InputType.Aim) ||
                        !picker.CanInteractWith(item);
                    // When the server ends the pick, it does the picker's checks, see ServerEndsPickOnClients
                    if ((cancelledByPicker && !serverEndsPick) ||
                        item.Removed || item.ParentInventory != null)
                    {
                        StopPicking(picker);
                        yield return CoroutineStatus.Success;
                    }

#if CLIENT
                    if (requiredTime < float.MaxValue && picker == Character.Controlled)
                    {
                        string text = string.Empty;
                        if (!string.IsNullOrWhiteSpace(PickingMsg))
                        {
                            text = PickingMsg;
                        }
                        else if (this is Door door)
                        {
                            text = door.IsClosed ? "progressbar.opening" : "progressbar.closing";
                        }
                        else
                        {
                            text = "progressbar.deattaching";
                        }

                        Character.Controlled?.UpdateHUDProgressBar(
                            this,
                            item.WorldPosition,
                            Math.Min(pickTimer / requiredTime, 1.0f), // can run over when waiting for the server to end the pick
                            GUIStyle.Red, GUIStyle.Green,
                            text);
                    }
#endif
                    pickTimer += CoroutineManager.DeltaTime;
                }
                yield return CoroutineStatus.Running;
            }

            StopPicking(picker, completed: true);
            if (!item.Removed)
            {
                bool isNotRemote = true;
#if CLIENT
                isNotRemote = !picker.IsRemotePlayer;
#endif
                if (isNotRemote) { OnPicked(picker); }
            }

            yield return CoroutineStatus.Success;
        }

        /// <summary>
        /// Called when a timed pick stops, whether it was finished (completed, just before OnPicked) or cancelled.
        /// </summary>
        protected virtual void OnPickingStopped(bool completed) { }

        protected void StopPicking(Character targetPicker, bool completed = false)
        {
            // Also clear the character actually doing the timed pick, since callers (eg. Door) don't always pass it
            ClearPickingCharacter(targetPicker);
            ClearPickingCharacter(activePicker);
            bool wasPicking = pickingCoroutine != null;
            if (pickingCoroutine != null)
            {
                CoroutineManager.StopCoroutines(pickingCoroutine);
                pickingCoroutine = null;
            }
            activePicker = null;
            pickTimer = 0.0f;
            if (wasPicking) { OnPickingStopped(completed); }

            void ClearPickingCharacter(Character character)
            {
                // Only if it's this component's pick, so we don't interrupt a pick on some other item
                if (character?.PickingComponent != this) { return; }
                character.AnimController.StopUsingItem();
                character.PickingComponent = null;
            }
        }

        protected void DropConnectedWires(Character character)
        {
            Vector2 pos = character == null ? item.SimPosition : character.SimPosition;
            
            foreach (ConnectionPanel connectionPanel in item.GetComponents<ConnectionPanel>())
            {
                connectionPanel.DisconnectedWires.Clear();
                foreach (Connection c in connectionPanel.Connections)
                {
                    foreach (Wire w in c.Wires.ToArray())
                    {
                        if (w == null) continue;
                        w.Item.Drop(character);
                        w.Item.SetTransform(pos, 0.0f);
                    }
                }
            }
        }
        
        public override void Drop(Character dropper, bool setTransform = true)
        {            
            picker ??= dropper;

            Vector2 bodyDropPos = Vector2.Zero;

            if (picker == null || picker.Inventory == null)
            {
                if (item.ParentInventory != null && item.ParentInventory.Owner != null && !item.ParentInventory.Owner.Removed)
                {
                    bodyDropPos = item.ParentInventory.Owner.SimPosition;
                    item.body?.ResetDynamics();                    
                }
            }
            else if (!picker.Removed)
            {
                DropConnectedWires(picker);

                item.Submarine = picker.Submarine;
                bodyDropPos = picker.SimPosition;
                
                picker.Inventory.RemoveItem(item);
                picker = null;
            }

            if (item.body != null && !item.body.Enabled && setTransform)
            {
                if (item.body.Removed)
                {
                    DebugConsole.ThrowError(
                        "Failed to drop the Pickable component of the item \"" + item.Name + "\" (body has been removed"
                        + (item.Removed ? ", item has been removed)" : ")"));
                }
                else
                {
                    item.body.ResetDynamics();
                    item.SetTransform(bodyDropPos, 0.0f);
                    item.body.Enabled = true;
                }
            }
        }

        public virtual void ServerEventWrite(IWriteMessage msg, Client c, NetEntityEvent.IData extraData = null)
        {
            msg.WriteUInt16(activePicker?.ID ?? (ushort)0);
        }

        public virtual void ClientEventRead(IReadMessage msg, float sendingTime)
        {
            ushort pickerID = msg.ReadUInt16();
            if (pickerID == 0)
            {
                StopPicking(activePicker);
            }
            else
            {
                Pick(Entity.FindEntityByID(pickerID) as Character);
            }
        }
    }

    class AbilityItemPickingTime : AbilityObject, IAbilityValue, IAbilityItemPrefab
    {
        public AbilityItemPickingTime(float pickingTime, ItemPrefab itemPrefab)
        {
            Value = pickingTime;
            ItemPrefab = itemPrefab;
        }
        public float Value { get; set; }
        public ItemPrefab ItemPrefab { get; set; }
    }
}
