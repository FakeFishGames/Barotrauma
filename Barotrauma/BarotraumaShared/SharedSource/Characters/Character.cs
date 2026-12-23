using Barotrauma.Abilities;
using Barotrauma.Extensions;
using Barotrauma.IO;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
#if SERVER
using System.Text;
#endif

namespace Barotrauma
{
    public enum CharacterTeamType
    {
        None = 0,
        Team1 = 1,
        Team2 = 2,
        FriendlyNPC = 3
    }

    public readonly record struct TalentResistanceIdentifier(Identifier ResistanceIdentifier, Identifier TalentIdentifier);

    public partial class Character : Entity, ISpeakable, IDamageable, ISerializableEntity, IClientSerializable, IServerPositionSync
    {
        public static readonly List<Character> CharacterList = new List<Character>();

        public const float MaxCharacterInteractionDistance = 200f;
        public const float MaxHighlightDistance = 150.0f;
        public const float MaxDragDistance = 200.0f;

        public override ContentPackage ContentPackage => Prefab?.ContentPackage;

        private bool initialized;
        private bool enabled;
        //characters start disabled in the multiplayer mode, and are enabled if/when
        //  - controlled by the player
        //  - client receives a position update from the server
        //  - server receives an input message from the client controlling the character
        //  - if an AICharacter, the server enables it when close enough to any of the players
        public bool Enabled
        {
            get
            {
                return enabled && !Removed;
            }
            set
            {
                if (initialized && value == enabled)
                {
                    // Ensure that we'll set the value and run the code below at least once, because otherwise the states might be out of sync.
                    return;
                }
                initialized = true;

                if (Removed)
                {
                    enabled = false;
                    return;
                }

                enabled = value;

                foreach (Limb limb in AnimController.Limbs)
                {
                    if (limb.IsSevered) { continue; }
                    if (limb.body != null)
                    {
                        limb.body.Enabled = enabled;
                    }
#if CLIENT
                    limb.UpdateLights();
#endif
                }
                foreach (var item in HeldItems)
                {
                    if (item.body == null) { continue; }
                    if (!enabled)
                    {
                        item.body.Enabled = false;
                    }
                    else if (item.GetComponent<Holdable>() is { IsActive: true })
                    {
                        //held items includes all items in hand slots
                        //we only want to enable the physics body if it's an actual holdable item, not e.g. a wearable item like handcuffs
                        item.body.Enabled = true;
                    }
                }
                AnimController.Collider.Enabled = value;
            }
        }


        private bool disabledByEvent;
        /// <summary>
        /// MonsterEvents disable monsters (which includes removing them from the character list, so they essentially "don't exist") until they're ready to spawn
        /// </summary>
        public bool DisabledByEvent
        {
            get { return disabledByEvent; }
            set 
            {
                if (value == disabledByEvent) { return; }
                disabledByEvent = value;
                if (disabledByEvent)
                {
                    Enabled = false;
                    CharacterList.Remove(this);
                    if (AiTarget != null) { AITarget.List.Remove(AiTarget); }
                }
                else
                {
                    if (!CharacterList.Contains(this)) { CharacterList.Add(this); }
                    if (AiTarget != null && !AITarget.List.Contains(AiTarget)) { AITarget.List.Add(AiTarget); }
                }
                if (Inventory != null)
                {
                    foreach (var item in Inventory.FindAllItems(recursive: true))
                    {
                        item.IsActive = !disabledByEvent;
                    }
                }
            }
        }

        public bool WasSpawnedByMission;

        /// <summary>
        /// If enabled, the character will not be disabled even if it's far away from all players.
        /// </summary>
        public bool KeepEnabledRegardlessOfDistanceFromPlayers;

        public Hull PreviousHull = null;
        public Hull CurrentHull = null;

        /// <summary>
        /// Is the character controlled remotely (either by another player, or a server-side AIController)
        /// </summary>
        public bool IsRemotelyControlled
        {
            get
            {
                if (GameMain.NetworkMember == null)
                {
                    return false;
                }
                else if (GameMain.NetworkMember.IsClient)
                {
                    //all characters except the client's own character are controlled by the server
                    return this != Controlled;
                }
                else
                {
                    return IsRemotePlayer;
                }
            }
        }

        /// <summary>
        /// Is the character controlled by another human player (should always be false in single player)
        /// </summary>
        public bool IsRemotePlayer { get; set; }

        public bool IsLocalPlayer => Controlled == this;
        
        public bool IsPlayer => IsLocalPlayer || IsRemotePlayer;

        /// <summary>
        /// Is the character player or does it have an active ship command manager (an AI controlled sub)? Bots in the player team are not treated as commanders.
        /// </summary>
        public bool IsCommanding => IsPlayer || 
            ((AIController as HumanAIController)?.ShipCommandManager is { } shipCommandManager && shipCommandManager.Enabled && shipCommandManager.Commander == this);
        
        /// <summary>
        /// Is the character actively controlled by a human AI?
        /// </summary>
        public bool IsBot => !IsPlayer && AIController is HumanAIController { Enabled: true };
        
        /// <summary>
        /// Is the character actively controlled by an AI?
        /// </summary>
        public bool IsAIControlled => !IsPlayer && AIController is { Enabled: true };
        public bool IsEscorted { get; set; }
        public Identifier JobIdentifier => Info?.Job?.Prefab.Identifier ?? Identifier.Empty;

        public bool DoesBleed
        {
            get => Params.Health.DoesBleed;
            set => Params.Health.DoesBleed = value;
        }

        /// <summary>
        /// Can this character be contained inside a controller?
        /// </summary>
        public bool IsContainable { get; set; }

        public readonly Dictionary<Identifier, SerializableProperty> Properties;
        public Dictionary<Identifier, SerializableProperty> SerializableProperties
        {
            get { return Properties; }
        }

        public Key[] Keys
        {
            get { return keys; }
        }

        protected Key[] keys;

        private HumanPrefab humanPrefab;
        public HumanPrefab HumanPrefab
        {
            get { return humanPrefab; }
            set
            {
                if (humanPrefab == value) { return; }
                humanPrefab = value;

                if (humanPrefab != null)
                {
                    HumanPrefabHealthMultiplier = humanPrefab.HealthMultiplier;
                    if (GameMain.NetworkMember != null)
                    {
                        HumanPrefabHealthMultiplier *= humanPrefab.HealthMultiplierInMultiplayer;
                    }
                }
                else
                {
                    HumanPrefabHealthMultiplier = 1.0f;
                }
            }
        }

        private Identifier? faction;
        public Identifier Faction
        {
            get { return faction ?? HumanPrefab?.Faction ?? Identifier.Empty; }
            set { faction = value; }
        }

        private CharacterTeamType teamID;
        public CharacterTeamType TeamID
        {
            get { return teamID; }
            set
            {
                teamID = value;
                if (info != null) { info.TeamID = value; }
            }
        }

        private CharacterTeamType? originalTeamID;
        public CharacterTeamType OriginalTeamID
        {
            get { return originalTeamID ?? teamID; }
        }

        private Wallet wallet;

        public Wallet Wallet
        {
            get
            {
                ThrowIfAccessingWalletsInSingleplayer();
                return wallet;
            }
            set
            {
                ThrowIfAccessingWalletsInSingleplayer();
                wallet = value;
            }
        }

        public readonly HashSet<LatchOntoAI> Latchers = new HashSet<LatchOntoAI>();
        public readonly HashSet<Projectile> AttachedProjectiles = new HashSet<Projectile>();

        protected readonly Dictionary<string, ActiveTeamChange> activeTeamChanges = new Dictionary<string, ActiveTeamChange>();
        protected ActiveTeamChange currentTeamChange;
        private const string OriginalChangeTeamIdentifier = "original";
        
        public bool AllowPlayDead { get; set; }
        
        public void EvaluatePlayDeadProbability(float? probability = null)
        {
            if (Params.AI is CharacterParams.AIParams aiParams)
            {
                if (probability.HasValue)
                {
                    // Override so that can't revert back to the old value.
                    aiParams.PlayDeadProbability = probability.Value;   
                }
                AllowPlayDead = Rand.Value() <= aiParams.PlayDeadProbability;
            }
            else if (probability.HasValue)
            {
                AllowPlayDead = Rand.Value() <= probability.Value;
            }
            // Do nothing, if no value is defined and no AI Params were found.
        }

        private void ThrowIfAccessingWalletsInSingleplayer()
        {
#if CLIENT && DEBUG
            if (Screen.Selected is TestScreen) { return; }
#endif
            if ((GameMain.NetworkMember is null || GameMain.IsSingleplayer) && IsPlayer)
            {
                throw new InvalidOperationException($"Tried to access crew wallets in singleplayer. Use {nameof(CampaignMode)}.{nameof(CampaignMode.Bank)} or {nameof(CampaignMode)}.{nameof(CampaignMode.GetWallet)} instead.");
            }
        }

        /// <summary>
        /// Saves the character's original team (which affects e.g. whether the character considers the sub/outpost they're in to be their own or a "foreign" one),
        /// and adds a new team change to be processed on the next update.
        /// </summary>
        /// <param name="processImmediately">Should the team change be processed right now, or along with any other pending team changes in the next Update?</param>
        public void SetOriginalTeamAndChangeTeam(CharacterTeamType newTeam, bool processImmediately = false)
        {
            TryRemoveTeamChange(OriginalChangeTeamIdentifier);
            currentTeamChange = new ActiveTeamChange(newTeam, ActiveTeamChange.TeamChangePriorities.Base);
            TryAddNewTeamChange(OriginalChangeTeamIdentifier, currentTeamChange);
            if (processImmediately)
            {
                UpdateTeam();
            }
        }

        private void ChangeTeam(CharacterTeamType newTeam)
        {
            if (newTeam == teamID) { return; }
            originalTeamID ??= teamID;
            TeamID = newTeam;
            if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsClient)
            {
                return;
            }
            if (AIController is HumanAIController) 
            { 
                // clear up any duties the character might have had from its old team (autonomous objectives are automatically recreated)
                var order = OrderPrefab.Dismissal.CreateInstance(OrderPrefab.OrderTargetType.Entity, orderGiver: this).WithManualPriority(CharacterInfo.HighestManualOrderPriority);
                SetOrder(order, isNewOrder: true, speak: false);
            }
#if SERVER
            GameMain.NetworkMember.CreateEntityEvent(this, new TeamChangeEventData());
#endif
        }

        public bool HasTeamChange(string identifier)
        {
            return activeTeamChanges.ContainsKey(identifier);
        }

        public bool TryAddNewTeamChange(string identifier, ActiveTeamChange newTeamChange)
        {
            bool success = activeTeamChanges.TryAdd(identifier, newTeamChange);
            if (success)
            {
                if (currentTeamChange == null)
                {
                    // set team logic to use active team changes as soon as the first team change is added
                    SetOriginalTeamAndChangeTeam(TeamID);
                }
            }
            else
            {
#if DEBUG
                DebugConsole.ThrowError("Tried to add an existing team change! Make sure to check if the team change exists first.");
#endif
            }
            return success;
        }
        public bool TryRemoveTeamChange(string identifier)
        {
            if (activeTeamChanges.TryGetValue(identifier, out ActiveTeamChange removedTeamChange))
            {
                if (currentTeamChange == removedTeamChange)
                {
                    currentTeamChange = activeTeamChanges[OriginalChangeTeamIdentifier];
                }
            }
            return activeTeamChanges.Remove(identifier);
        }

        public void UpdateTeam()
        {
            if (currentTeamChange == null)
            {
                return;
            }

            ActiveTeamChange bestTeamChange = currentTeamChange;
            foreach (var desiredTeamChange in activeTeamChanges) // order of iteration matters because newest is preferred when multiple same-priority team changes exist
            {
                if (bestTeamChange.TeamChangePriority < desiredTeamChange.Value.TeamChangePriority)
                {
                    bestTeamChange = desiredTeamChange.Value;
                }
            }
            if (TeamID != bestTeamChange.DesiredTeamId)
            {
                ChangeTeam(bestTeamChange.DesiredTeamId);
                currentTeamChange = bestTeamChange;

                // this seemed like the least disruptive way to induce aggressive behavior on human characters
                if (bestTeamChange.AggressiveBehavior && AIController is HumanAIController)
                {
                    var order = OrderPrefab.Prefabs["fightintruders"].CreateInstance(OrderPrefab.OrderTargetType.Entity, orderGiver: this).WithManualPriority(CharacterInfo.HighestManualOrderPriority);
                    SetOrder(order, isNewOrder: true, speak: false);
                }
            }
        }

        public bool IsOnPlayerTeam => 
            teamID == CharacterTeamType.Team1 || 
            (teamID == CharacterTeamType.Team2 && !IsFriendlyNPCTurnedHostile); // Some events use Team2 as a hostile team for NPCs, so we shouldn't treat those to be in any player team. Normally Team2 means a player team in PvP.

        public bool IsOnPlayerTeamOrPlayerOutpostDweller =>
            IsOnPlayerTeam ||
            // NPCs of all outposts are registered in OutpostNPCs, so the outpost must be checked to be the player's
            teamID == CharacterTeamType.FriendlyNPC && Level.IsLoadedTeam1Outpost && (Level.Loaded?.StartOutpost?.Info.GetOutpostNPCs().Contains(this) ?? false);

        public bool IsOriginallyOnPlayerTeam => originalTeamID is CharacterTeamType.Team1 or CharacterTeamType.Team2;

        public bool IsFriendlyNPCTurnedHostile => originalTeamID == CharacterTeamType.FriendlyNPC && teamID is CharacterTeamType.Team2 or CharacterTeamType.None;

        public bool IsInstigator => CombatAction is { IsInstigator: true };
        
        /// <summary>
        /// Do the outpost security officers treat the character as a criminal?
        /// Triggers when the character has either committed a major crime or resisted being arrested (or fled).
        /// Only affects the reactions of friendly NPCs in the outposts.
        /// The NPCs still don't react immediately to "criminals", but take this into account when the character next time does something wrong.
        /// The consequences are that the guards will not hold fire and will not give more warnings before attacking.
        /// </summary>
        public bool IsCriminal { get; set; }
        
        /// <summary>
        /// A flag for the guards to remember that the character has used weapons or tools offensively, so that they know to confiscate those.
        /// Intentionally not set from stealing or fleeing.
        /// </summary>
        public bool IsActingOffensively;
        
        /// <summary>
        /// Set true only, if the character is turned hostile from an escort mission (See <see cref="EscortMission"/>).
        /// </summary>
        public bool IsHostileEscortee;

        /// <summary>
        /// Can be used by events to check whether a character is hostile (for whatever reason, e.g. low rep or the player attacking their sub)
        /// </summary>
        public bool IsHostileToPlayerTeam => 
            !IsOnFriendlyTeam(CharacterTeamType.Team1) || (AIController is HumanAIController humanAI && humanAI.IsTeamHostile(CharacterTeamType.Team1));

        /// <summary>
        /// Can be used to check whether a character is currently attacking a player.
        /// </summary>
        public bool IsCurrentlyAttackingPlayer => AIController != null && AIController.TryGetAttackTarget(out Character character) && character.IsPlayer;

        /// <summary>
        /// Can be used to check whether the character is in an aggressive state (i.e. attacking something). Only works on EnemyAIs.
        /// </summary>
        public bool IsInAggressiveState => AIController is EnemyAIController { IsInAggressiveState: true };

        /// <summary>
        /// Was this NPC spawned by the outpost generator, i.e. is it one of the "generic" outpost NPCs as opposed to something spawned by an event or a mission?
        /// </summary>
        public bool SpawnedByOutpostGenerator;

        /// <summary>
        /// If true, characters on a friendly team are treated like members of this character's own team when determining
        /// whether they can access this character's inventory or drag them around or heal them, in addition to the
        /// defaultsame-team/pet rules, and without changing team membership.
        /// </summary>
        public bool GrantsFriendlyAccess { get; set; }

        /// <summary>
        /// Should creature saving in the campaign file be disabled for this character?
        /// </summary>
        public bool DisableCreatureSaving { get; set; }

        /// <summary>
        /// Was this character restored from a save instead of being spawned fresh? True for creatures saved in a submarine or an outpost (see <see cref="LoadFromElement"/>),
        /// and for crew members, player characters and outpost dwellers that are spawn with their saved state (= they have already been given their initial items).
        /// </summary>
        public bool IsLoadedFromSave { get; }

        public bool ForceSaveInOutpost
        {
            get
            {
                PetBehavior petBehavior = (AIController as EnemyAIController)?.PetBehavior;

                // Force this character to save in the outpost if their owner is a friendly NPC
                if (petBehavior != null && petBehavior.Owner is { TeamID: CharacterTeamType.FriendlyNPC, IsDead: false, Removed: false })
                {
                    return true;
                }

                return false;
            }
        }

        public CombatAction CombatAction;

        public readonly AnimController AnimController;

        private Vector2 cursorPosition;

        protected float oxygenAvailable;

        //seed used to generate this character
        public readonly string Seed;
        protected Item focusedItem;
        private Character selectedCharacter, selectedBy;

        private const int maxLastAttackerCount = 4;

        public class Attacker
        {
            public Character Character;
            public float Damage;
        }

        private readonly List<Attacker> lastAttackers = new List<Attacker>();
        public IEnumerable<Attacker> LastAttackers => lastAttackers;
        public Character LastAttacker => lastAttackers.LastOrDefault()?.Character;
        public Character LastOrderedCharacter { get; private set; }
        public Character SecondLastOrderedCharacter { get; private set; }

        public Entity LastDamageSource;

        public AttackResult LastDamage;
        public double LastDamageTime;

        public Dictionary<ItemPrefab, double> ItemSelectedDurations
        {
            get { return itemSelectedDurations; }
        }
        private readonly Dictionary<ItemPrefab, double> itemSelectedDurations = new Dictionary<ItemPrefab, double>();
        private double itemSelectedTime;

        private float invisibleTimer;
        public float InvisibleTimer 
        { 
            get { return invisibleTimer; }
            set
            {
#if CLIENT
                if (invisibleTimer <= 0 && value > 0.0f)
                {
                    foreach (var limb in AnimController.Limbs)
                    {
                        if (limb.IsSevered) { continue; }
                        limb.DisableLights();
                    }
                }
                else if (invisibleTimer > 0.0f && value <= 0.0f)
                {
                    foreach (var limb in AnimController.Limbs)
                    {
                        if (limb.IsSevered) { continue; }
                        limb.EnableLights();
                    }
                }
#endif
                invisibleTimer = value;
            }
        }

        public readonly CharacterPrefab Prefab;

        public readonly CharacterParams Params;
        
        public Identifier SpeciesName => Params?.SpeciesName ?? "null".ToIdentifier();
        
        public Identifier GetBaseCharacterSpeciesName() => Prefab.GetBaseCharacterSpeciesName(SpeciesName);

        public Identifier Group => HumanPrefab is { Group.IsEmpty: false } prefab ? prefab.Group : Params.Group;

        /// <summary>
        /// Can be used by status effects and events to forcefully set a species group that this character should be friendly with.
        /// </summary>
        /// <remarks>
        /// Team-friendliness logic still applies (e.g. Team1 will still be hostile to Team2 even though they have the same group)
        /// </remarks>
        public Identifier ForceFriendlyWithGroup { get; set; } = Identifier.Empty;

        public bool IsHumanoid => Params.Humanoid;

        public bool IsMachine => Params.IsMachine;

        public bool IsHusk => Params.Husk;
        public bool IsDisguisedAsHusk => CharacterHealth.GetAfflictionStrengthByType(AfflictionPrefab.DisguisedAsHuskType) > 0;
        public bool IsHuskInfected => CharacterHealth.GetActiveAfflictionTags().Contains(Tags.HuskInfected);

        public bool IsMale => info?.IsMale ?? false;

        public bool IsFemale => info?.IsFemale ?? false;

        public Identifier BloodDecalName => Params.BloodDecal;

        public bool CanSpeak
        {
            get => Params.CanSpeak;
            set => Params.CanSpeak = value;
        }

        public bool NeedsAir
        {
            get => Params.NeedsAir;
            set => Params.NeedsAir = value;
        }

        public bool NeedsWater
        {
            get => Params.NeedsWater;
            set => Params.NeedsWater = value;
        }

        public bool NeedsOxygen => NeedsAir || NeedsWater && !AnimController.InWater;

        public float Noise
        {
            get => Params.Noise;
            set => Params.Noise = value;
        }

        public float Visibility
        {
            get => Params.Visibility;
            set => Params.Visibility = value;
        }

        public float MaxPerceptionDistance
        {
            get => Params.AI?.MaxPerceptionDistance ?? 0;
            set
            {
                if (Params.AI != null)
                {
                    Params.AI.MaxPerceptionDistance = value;
                }
            }
        }
        public bool IsTraitor
        {
            get;
            set;
        }

        public LocalizedString TraitorCurrentObjective = "";
        public bool IsHuman => SpeciesName == CharacterPrefab.HumanSpeciesName;

        private float attackCoolDown;

        public List<Order> CurrentOrders => Info?.CurrentOrders;
        public bool IsDismissed => GetCurrentOrderWithTopPriority() == null;

        private readonly Dictionary<ActionType, List<StatusEffect>> statusEffects = new Dictionary<ActionType, List<StatusEffect>>();

        public Entity ViewTarget
        {
            get;
            set;
        }

        public Vector2 AimRefPosition
        {
            get
            {
                if (ViewTarget == null) { return AnimController.AimSourcePos; }

                Vector2 viewTargetWorldPos = ViewTarget.WorldPosition;
                if (ViewTarget is Item targetItem)
                {
                    Turret turret = targetItem.GetComponent<Turret>();
                    if (turret != null)
                    {
                        viewTargetWorldPos = new Vector2(
                            targetItem.WorldRect.X + turret.TransformedBarrelPos.X,
                            targetItem.WorldRect.Y - turret.TransformedBarrelPos.Y);
                    }
                }
                return Position + (viewTargetWorldPos - WorldPosition);
            }
        }

        private CharacterInfo info;
        public CharacterInfo Info
        {
            get
            {
                return info;
            }
            set
            {
                if (info != null && info != value)
                {
                    info.Remove();
                }
                info = value;
                if (info != null)
                {
                    info.Character = this;
                }
            }
        }

        public Identifier VariantOf => Prefab.VariantOf;

        /// <summary>
        /// Non-localized name of the character (for characters with info, their name, for monsters, their species). E.g. "Mudraptor_veteran", "John Smith".
        /// </summary>
        public string Name
        {
            get
            {
                return info != null && !string.IsNullOrWhiteSpace(info.Name) ? info.Name : SpeciesName.Value;
            }
        }

        /// <summary>
        /// Localized display name of the character (e.g. "Mudraptor Veteran", "John Smith") - this should generally be used in any the player sees.
        /// </summary>
        public string DisplayName
        {
            get
            {
                if (IsPet && AIController is EnemyAIController { PetBehavior: { } petBehavior })
                {
                    string petName = petBehavior.GetTagName();
                    if (!string.IsNullOrEmpty(petName)) { return petName; }
                }

                if (info != null && !string.IsNullOrWhiteSpace(info.Name)) { return info.Name; }
                LocalizedString displayName = Params.DisplayName;
                if (displayName.IsNullOrWhiteSpace())
                {
                    if (Params.SpeciesTranslationOverride.IsEmpty)
                    {
                        displayName = TextManager.Get($"Character.{SpeciesName}");
                    }
                    else
                    {
                        displayName = TextManager.Get($"Character.{Params.SpeciesTranslationOverride}");
                    }
                }
                return displayName.IsNullOrWhiteSpace() ? Name : displayName.Value;
            }
        }

        //Only used by server logs to determine "true identity" of the player for cases when they're disguised
        public string LogName
        {
            get
            {
                if (GameMain.NetworkMember != null && !GameMain.NetworkMember.ServerSettings.AllowDisguises) return Name;
                return info != null && !string.IsNullOrWhiteSpace(info.Name) ? info.Name + (info.DisplayName != info.Name ? " (as " + info.DisplayName + ")" : "") : SpeciesName.Value;
            }
        }

        private float hideFaceTimer;
        public bool HideFace
        {
            get
            {
                return hideFaceTimer > 0.0f;
            }
            set
            {
                bool wasHidden = HideFace;
                hideFaceTimer = MathHelper.Clamp(hideFaceTimer + (value ? 1.0f : -0.5f), 0.0f, 10.0f);
                bool isHidden = HideFace;
                if (isHidden != wasHidden && info != null && info.IsDisguisedAsAnother != isHidden)
                {
                    info.CheckDisguiseStatus(true);
                }
            }
        }

        public string ConfigPath => Params.File.Path.Value;

        public float Mass
        {
            get { return AnimController.Mass; }
        }

        /// <summary>
        /// The position the character was at when we previously set the transforms of the items in the character's inventory.
        /// </summary>
        private Vector2 lastInventoryItemSetTransformPosition;

        public CharacterInventory Inventory { get; private set; }

        /// <summary>
        /// Prevents the character from interacting with items or characters
        /// </summary>
        public bool DisableInteract { get; set; }

        /// <summary>
        /// Prevents the character from highlighting items or characters with the cursor, 
        /// meaning it can't interact with anything but the things it has currently selected/equipped
        /// </summary>
        public bool DisableFocusingOnEntities { get; set; }

        //text displayed when the character is highlighted if custom interact is set
        public LocalizedString CustomInteractHUDText { get; private set; }
        private Action<Character, Character> onCustomInteract;
        public ConversationAction ActiveConversation;

        public bool RequireConsciousnessForCustomInteract = true;
        public bool AllowCustomInteract
        {
            get 
            {
                if (CampaignMode.HostileFactionDisablesInteraction(CampaignInteractionType) &&
                    AIController is HumanAIController humanAi && humanAi.IsInHostileFaction())
                {
                    return false;
                }

                return (!RequireConsciousnessForCustomInteract || (!IsIncapacitated && Stun <= 0.0f)) && !Removed;
            }
        }

        public bool ShouldShowCustomInteractText =>
            !CustomInteractHUDText.IsNullOrEmpty() &&
            AllowCustomInteract &&
            (AIController is not HumanAIController humanAi || humanAi.AllowCampaignInteraction());

        private float lockHandsTimer;
        public bool LockHands
        {
            get
            {
                return lockHandsTimer > 0.0f;
            }
            set
            {
                lockHandsTimer = MathHelper.Clamp(lockHandsTimer + (value ? 1.0f : -0.5f), 0.0f, 10.0f);
                if (value)
                {
                    SelectedCharacter = null;
                }
#if CLIENT
                HintManager.OnHandcuffed(this);
#endif
            }
        }

        public bool IsWeak => Params.AI != null && Params.AI.CombatStrength < 20f;

        public bool BothHandsDisabled => LockHands || HasLostAllHands;

        /// <summary>
        /// Does the character currently have both a left hand and a right hand?
        /// </summary>
        public bool HasBothHands => AnimController.GetLimb(LimbType.LeftHand) != null && AnimController.GetLimb(LimbType.RightHand) != null;

        /// <summary>
        /// Does the character normally have both a left and a right hand? 
        /// They may currently be severed - if you want to check whether the character currently has functional hands, use <see cref="HasBothHands"/>.
        /// </summary>
        public bool HasHandsOriginally => 
            AnimController.GetLimb(LimbType.LeftHand, excludeSevered: false) != null && 
            AnimController.GetLimb(LimbType.RightHand, excludeSevered: false) != null;

        /// <summary>
        /// Has the character lost both/all of the hands they originally had? Returns false if the character didn't have hands in the first place.
        /// </summary>
        public bool HasLostAllHands
        {
            get
            {
                bool hasAnyHands = false;
                foreach (Limb limb in AnimController.Limbs)
                {
                    if (limb.type is not (LimbType.LeftHand or LimbType.RightHand))
                    {
                        continue;
                    }
                    hasAnyHands = true;
                    if (!limb.IsSevered)
                    {
                        return false;
                    }
                }
                return hasAnyHands;
            }
        }

        public bool AllowInput => !Removed && !IsIncapacitated && Stun <= 0.0f;

        public bool CanMove
        {
            get
            {
                if (!AnimController.InWater && !AnimController.CanWalk) { return false; }
                if (!AllowInput) { return false; }
                return true;
            }
        }
        public bool CanInteract => AllowInput && Params.CanInteract && !BothHandsDisabled;

        // Eating is not implemented for humanoids. If we implement that at some point, we could remove this restriction.
        public bool CanEat => !IsHumanoid && Params.CanEat && AllowInput && AnimController.GetLimb(LimbType.Head) != null;

        private bool? overrideCanClimb;

        public bool CanClimb
        {
            get => (overrideCanClimb ?? Params.CanClimb) && CanInteract;
            set
            {
                overrideCanClimb = value;
            }
        }

        public Vector2 CursorPosition
        {
            get { return cursorPosition; }
            set
            {
                if (!MathUtils.IsValid(value)) { return; }
                cursorPosition = value;
            }
        }

        public Vector2 SmoothedCursorPosition
        {
            get;
            private set;
        }

        public Vector2 CursorWorldPosition
        {
            get { return Submarine == null ? cursorPosition : cursorPosition + Submarine.Position; }
        }

        public Character FocusedCharacter { get; set; }

        public Character SelectedCharacter
        {
            get { return selectedCharacter; }
            set
            {
                if (value == selectedCharacter) { return; }
                //deselect the currently selected character
                if (selectedCharacter != null) 
                { 
                    selectedCharacter.selectedBy = null;
                    //check if some other character has selected the currently selected character too,
                    //and set selectedBy to that other character (otherwise the currently selected character would be unaware they're still being dragged by someone)
                    foreach (var otherCharacter in CharacterList)
                    {
                        if (otherCharacter != this && otherCharacter.selectedCharacter == selectedCharacter)
                        {
                            selectedCharacter.selectedBy = otherCharacter;
                            break;
                        }
                    }
                }

                CharacterHUD.RecreateHudTextsIfControlling(this);

                selectedCharacter = value;
                if (selectedCharacter != null) { selectedCharacter.selectedBy = this; }
#if CLIENT
                CharacterHealth.SetHealthBarVisibility(value == null);

                if (IsLocalPlayer && !GUI.IsUltrawide && GUI.IsHUDScaled)
                {
                    if (value != null)
                    {
                        // Scaled HUD on non-ultra-wide -> hide the chatbox, so that it doesn't overlap with the inventory.
                        ChatBox.AutoHideChatBox();
                    }
                    else
                    {
                        ChatBox.ResetChatBoxOpenState();
                    }
                }
#endif
                bool isServerOrSingleplayer = GameMain.IsSingleplayer || GameMain.NetworkMember is { IsServer: true };
                CheckTalents(AbilityEffectType.OnLootCharacter, new AbilityCharacterLoot(value));

                if (IsPlayer && isServerOrSingleplayer && value is { IsDead: true, Wallet: { Balance: var balance and > 0 } grabbedWallet })
                {
#if SERVER
                    var mpCampaign = GameMain.GameSession.Campaign as MultiPlayerCampaign;
                    if (mpCampaign != null && GameMain.Server is { ServerSettings: { } settings })
                    {
                        switch (settings.LootedMoneyDestination)
                        {
                            case LootedMoneyDestination.Wallet when IsPlayer:
                                Wallet.Give(balance);
                                break;
                             default:
                                mpCampaign.Bank.Give(balance);
                                break;

                        }
                    }
                    
                    GameServer.Log($"{GameServer.CharacterLogName(this)} grabbed {value.Name}'s body and received {grabbedWallet.Balance} mk.", ServerLog.MessageType.Money);

                    grabbedWallet.Deduct(balance);
                    //we need to save the grabbed character's wallet this at this point to ensure 
                    //the client doesn't get to keep the money if they respawn
                    if (mpCampaign != null && selectedCharacter.Info != null)
                    {
                        var characterCampaignData = mpCampaign?.GetCharacterData(selectedCharacter.Info);
                        if (characterCampaignData!= null)
                        {
                            characterCampaignData.WalletData = grabbedWallet.Save();
                            characterCampaignData?.ApplyWalletData(selectedCharacter);
                        }
                    }
#elif CLIENT
                    if (GameMain.GameSession.Campaign is SinglePlayerCampaign spCampaign)
                    {
                        spCampaign.Bank.Give(balance);
                    }
                    grabbedWallet.Deduct(balance);
#endif
                }
            }
        }

        public Character SelectedBy
        {
            get { return selectedBy; }
            set
            {
                if (selectedBy != null)
                    selectedBy.selectedCharacter = null;
                selectedBy = value;
                if (selectedBy != null)
                    selectedBy.selectedCharacter = this;
            }
        }

        /// <summary>
        /// Items the character has in their hand slots. Doesn't return nulls and only returns items held in both hands once.
        /// </summary>
        public IEnumerable<Item> HeldItems
        {
            get
            {
                var item1 = Inventory?.GetItemInLimbSlot(InvSlotType.RightHand);
                var item2 = Inventory?.GetItemInLimbSlot(InvSlotType.LeftHand);
                if (item1 != null) { yield return item1; }
                if (item2 != null && item2 != item1) { yield return item2; }
            }
        }
        
        public bool IsDualWieldingRangedWeapons()
        {
            int rangedItemCount = 0;
            foreach (var item in HeldItems)
            {
                if (item.GetComponent<RangedWeapon>() != null)
                {
                    rangedItemCount++;
                }
                
                if (rangedItemCount > 1)
                {
                    return true;
                }
            }
            
            return false;
        }

        private float lowPassMultiplier;
        public float LowPassMultiplier
        {
            get { return lowPassMultiplier; }
            set { lowPassMultiplier = MathHelper.Clamp(value, 0.0f, 1.0f); }
        }

        private float obstructVisionAmount;
        public float ObstructVisionAmount
        {
            get { return obstructVisionAmount; }
            set
            {
                obstructVisionAmount = MathHelper.Clamp(value, 0.0f, 1.0f);
            }
        }

        /// <summary>
        /// Provided for backwards compatibility: use <see cref="ObstructVisionAmount"/> instead.
        /// </summary>
        public bool ObstructVision
        {
            get
            {
                return obstructVisionAmount > 0.01f;
            }
            set
            {
                obstructVisionAmount = value ? 0.5f : 0.0f;
            }
        }

        private double pressureProtectionLastSet;
        private float pressureProtection;
        public float PressureProtection
        {
            get { return pressureProtection; }
            set
            {
                pressureProtection = Math.Max(value, pressureProtection);
                pressureProtectionLastSet = Timing.TotalTime;
            }
        }

        /// <summary>
        /// Can be used by status effects to check whether the characters is in a high-pressure environment
        /// </summary>
        public bool InPressure
        {
            get { return CurrentHull == null || CurrentHull.LethalPressure > 0.0f; }
        }

        /// <summary>
        /// Can be used by status effects
        /// </summary>
        public AnimController.Animation Anim
        {
            get { return AnimController?.Anim ?? AnimController.Animation.None; }
        }

        public const float KnockbackCooldown = 5.0f;
        public float KnockbackCooldownTimer;

        private float ragdollingLockTimer;
        public bool IsRagdolled;
        public bool IsForceRagdolled;
        public bool FollowCursor = true;

        /// <summary>
        /// Is the character currently dead, unconscious or paralyzed?
        /// </summary>
        public bool IsIncapacitated
        {
            get
            {
                if (IsUnconscious) { return true; }
                return CharacterHealth.IsParalyzed;
            }
        }

        /// <summary>
        /// Is the character currently using an item that should make them fly? Can be set by status effects to allow flying with e.g. propulsion components.
        /// Disables the parts of the character's normal movement animations that aim keep its torso at a fixed height from the floor.
        /// </summary>
        public bool IsFlyingWithItem
        {
            get { return AnimController.IsFlyingWithItem; }
            set { AnimController.IsFlyingWithItem = value; }
        }

        /// <summary>
        /// Is the character dead or below 0 vitality and not able to stay conscious?
        /// </summary>
        public bool IsUnconscious
        {
            get { return CharacterHealth.IsUnconscious; }
        }

        public bool IsHandcuffed
        {
            get { return IsHuman && HasEquippedItem(Tags.HandLockerItem); }
        }

        public bool IsPet => Params.IsPet;

        public float Oxygen
        {
            get { return CharacterHealth.OxygenAmount; }
            set
            {
                if (!MathUtils.IsValid(value)) return;
                CharacterHealth.OxygenAmount = MathHelper.Clamp(value, -100.0f, 100.0f);
            }
        }

        public float OxygenAvailable
        {
            get { return oxygenAvailable; }
            set { oxygenAvailable = MathHelper.Clamp(value, 0.0f, 100.0f); }
        }

        public float HullOxygenPercentage
        {
            get { return CurrentHull?.OxygenPercentage ?? 0.0f; }
        }

        public bool UseHullOxygen { get; set; } = true;

        public float Stun
        {
            get { return IsRagdolled && !AnimController.IsHangingWithRope ? 1.0f : CharacterHealth.Stun; }
            set
            {
                if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsClient) { return; }
                SetStun(value, true);
            }
        }

        public CharacterHealth CharacterHealth { get; private set; }

        public bool DisableHealthWindow;

        // These properties needs to be exposed for status effects
        public float Vitality => CharacterHealth.Vitality;
        public float Health => Vitality;
        public float HealthPercentage => CharacterHealth.HealthPercentage;
        public float MaxVitality => CharacterHealth.MaxVitality;
        public float MaxHealth => MaxVitality;

        /// <summary>
        /// Was the character in full health at the beginning of the frame?
        /// </summary>
        public bool WasFullHealth => CharacterHealth.WasInFullHealth;
        public AIState AIState => AIController is EnemyAIController enemyAI ? enemyAI.State : AIState.Idle;
        public bool IsLatched => AIController is EnemyAIController enemyAI && enemyAI.LatchOntoAI != null && enemyAI.LatchOntoAI.IsAttached;
        public float EmpVulnerability => Params.Health.EmpVulnerability;
        public float PoisonVulnerability => Params.Health.PoisonVulnerability;
        public bool IsFlipped => AnimController.IsFlipped;

        public float Bloodloss
        {
            get { return CharacterHealth.BloodlossAmount; }
            set
            {
                if (!MathUtils.IsValid(value)) { return; }
                CharacterHealth.BloodlossAmount = value;
            }
        }

        public float Bleeding
        {
            get { return CharacterHealth.GetAfflictionStrengthByType(AfflictionPrefab.BleedingType, true); }
        }

        private bool speechImpedimentSet;

        //value between 0-100 (50 = speech range is reduced by 50%)
        private float speechImpediment;
        public float SpeechImpediment
        {
            get
            {
                if (!CanSpeak || IsUnconscious || IsKnockedDown) { return 100.0f; }
                return speechImpediment;
            }
            set
            {
                if (value < speechImpediment) { return; }
                speechImpedimentSet = true;
                speechImpediment = MathHelper.Clamp(value, 0.0f, 100.0f);
            }
        }

        private float textChatVolume;

        /// <summary>
        /// How "loud" the player is when they use text chat.
        /// When the user speaks in text chat this gets set to 1 and then slowly decreases back to 0 over 5 seconds.
        /// </summary>
        public float TextChatVolume
        {
            get => textChatVolume;
            set => textChatVolume = MathHelper.Clamp(value, 0.0f, 1.0f);
        }

        public float PressureTimer
        {
            get;
            private set;
        }

        public float DisableImpactDamageTimer
        {
            get;
            set;
        }

        public bool IgnoreMeleeWeapons
        {
            get;
            set;
        }

        /// <summary>
        /// Temporarily stops the character AI from automatically doing targeting, useful if you want to manually control what the character should target. 
        /// Only works for characters with an EnemyAIController.
        /// </summary>
        public float ForceDisableTargetingTimer
        {
            get;
            set;
        }

        /// <summary>
        /// Current speed of the character's collider. Can be used by status effects to check if the character is moving. Note that this doesn't take into account WHY the character is moving,
        /// e.g. a character pushed by water flow would be considered moving. If you want to check if the player is actively moving, use <see cref="CurrentMovementSpeed"/> instead.
        /// </summary>
        public float CurrentSpeed
        {
            get { return AnimController?.Collider?.LinearVelocity.Length() ?? 0.0f; }
        }

        /// <summary>
        /// Current movement speed of the character. Can be used by status effects to check if the character is moving.
        /// </summary>
        public float CurrentMovementSpeed
        {
            get { return AnimController?.TargetMovement.Length() ?? 0; }
        }

        /// <summary>
        /// Is the character currently running or swimming fast?
        /// </summary>
        public bool IsMovingFast
        {
            get { return AnimController.IsMovingFast; }
        }

        /// <summary>
        /// Is the character currently running or swimming fast?
        /// Unlike IsMovingFast, this excludes speed multipliers: i.e. a player who's not holding shift would not be considered "moving fast" even if they have some buff that makes them move fast regardless of whether they're holding shift or not.
        /// </summary>
        public bool IsMovingFastWithoutSpeedMultiplier
        {
            get { return AnimController.IsMovingFastWithoutSpeedMultiplier; }
        }

        private Item _selectedItem;
        /// <summary>
        /// The primary selected item. It can be any device that character interacts with. This excludes items like ladders and chairs which are assigned to <see cref="SelectedSecondaryItem"/>.
        /// </summary>
        public Item SelectedItem
        {
            get => _selectedItem;
            set
            {
                var prevSelectedItem = _selectedItem;
                _selectedItem = value;
                if (value is not null) 
                {
                    CheckTalents(AbilityEffectType.OnItemSelected, new AbilityItemSelected(value));
                }
#if CLIENT
                HintManager.OnSetSelectedItem(this, prevSelectedItem, _selectedItem);
                if (IsLocalPlayer)
                {
                    _selectedItem?.GetComponent<Fabricator>()?.RefreshSelectedItem();

                    if (_selectedItem != null)
                    {
                        GameMain.GameSession?.CrewManager?.AutoHideCrewList();
                    }
                    else
                    {
                        GameMain.GameSession?.CrewManager?.ResetCrewListOpenState();
                    }

                    _selectedItem?.GetComponent<CircuitBox>()?.OnViewUpdateProjSpecific();
                }
#endif
                if (prevSelectedItem != null && (_selectedItem == null || _selectedItem != prevSelectedItem) && itemSelectedTime > 0)
                {
                    double selectedDuration = Timing.TotalTime - itemSelectedTime;
                    if (itemSelectedDurations.ContainsKey(prevSelectedItem.Prefab))
                    {
                        itemSelectedDurations[prevSelectedItem.Prefab] += selectedDuration;
                    }
                    else
                    {
                        itemSelectedDurations.Add(prevSelectedItem.Prefab, selectedDuration);
                    }
                    itemSelectedTime = 0;
                }
                if (_selectedItem != null && (prevSelectedItem == null || prevSelectedItem != _selectedItem))
                {
                    itemSelectedTime = Timing.TotalTime;
                }
                if (prevSelectedItem != _selectedItem && prevSelectedItem?.OnDeselect != null)
                {
                    prevSelectedItem.OnDeselect(this);
                }
            }
        }
        /// <summary>
        /// The secondary selected item. It's an item other than a device (see <see cref="SelectedItem"/>), e.g. a ladder or a chair.
        /// </summary>
        public Item SelectedSecondaryItem { get; set; }
        public void ReleaseSecondaryItem() => SelectedSecondaryItem = null;
        /// <summary>
        /// Has the characters selected a primary or a secondary item?
        /// </summary>
        public bool HasSelectedAnyItem => SelectedItem != null || SelectedSecondaryItem != null;
        /// <summary>
        /// Is the item either the primary or the secondary selected item?
        /// </summary>
        /// <param name="item"></param>
        /// <returns></returns>
        public bool IsAnySelectedItem(Item item) => item == SelectedItem || item == SelectedSecondaryItem;
        public bool HasSelectedAnotherSecondaryItem(Item item) => SelectedSecondaryItem != null && SelectedSecondaryItem != item;

        public Item FocusedItem
        {
            get { return focusedItem; }
            set { focusedItem = value; }
        }

        /// <summary>
        /// The Pickable component the character is in the middle of a timed pick for. Only set while there is one.
        /// </summary>
        public Pickable PickingComponent { get; set; }

        public Item PickingItem => PickingComponent?.Item;

        public virtual AIController AIController
        {
            get { return null; }
        }

        private bool isDead;
        public bool IsDead
        {
            get { return isDead; }
            set
            {
                if (isDead == value) { return; }
                if (value)
                {
                    Kill(CauseOfDeathType.Unknown, causeOfDeathAffliction: null);
                }
                else
                {
                    Revive();
                }
            }
        }

        // If set to false, the character won't trigger death status effects, death sounds or have death notifications show up in their chat when they die.
        public bool TriggerDeathEffects { get; set; } = true;

        public bool EnableDespawn { get; set; } = true;

        public CauseOfDeath CauseOfDeath
        {
            get;
            private set;
        }

        /// <summary>
        /// Can be used by mods to check the cause of death of the character using conditionals (e.g. if some <see cref="OnDeath"/> effects should or should not be triggered by certain causes of death).
        /// </summary>
        public CauseOfDeathType CauseOfDeathType => CauseOfDeath?.Type ?? CauseOfDeathType.None;

        //can other characters select (= grab) this character
        public bool CanBeSelected
        {
            get
            {
                return !Removed;
            }
        }
        
        public bool IsDraggable => !Removed || AnimController.Draggable;

        public bool CanAim
        {
            get
            {
                return (SelectedItem == null || SelectedItem.GetComponent<Controller>() is { AllowAiming: true }) && !IsKnockedDownOrRagdolled && (!IsRagdolled || AnimController.IsHoldingToRope);
            }
        }

        public bool InWater => AnimController is AnimController { InWater: true };

        /// <summary>
        /// Alias for InWater
        /// </summary>
        public bool IsSwimming => InWater;

        public bool IsLowInOxygen => CharacterHealth.OxygenAmount < 100;

        /// <summary>
        /// Godmoded characters cannot receive any afflictions whatsoever
        /// </summary>
        public bool GodMode { get; set; }

        public bool Unkillable
        {
            get { return CharacterHealth.Unkillable; }
            set { CharacterHealth.Unkillable = value; }
        }

        /// <summary>
        /// Is the health interface available on this character? Can be used by status effects
        /// </summary>
        public bool UseHealthWindow
        {
            get { return CharacterHealth.UseHealthWindow; }
            set { CharacterHealth.UseHealthWindow = value; }
        }

        public CampaignMode.InteractionType CampaignInteractionType;

        public Identifier MerchantIdentifier;

        private bool accessRemovedCharacterErrorShown;
        public override Vector2 SimPosition
        {
            get
            {
                if (AnimController?.Collider == null)
                {
                    if (!accessRemovedCharacterErrorShown)
                    {
                        string errorMsg = "Attempted to access a potentially removed character. Character: [name], id: " + ID + ", removed: " + Removed + ".";
                        if (AnimController == null)
                        {
                            errorMsg += " AnimController == null";
                        }
                        else if (AnimController.Collider == null)
                        {
                            errorMsg += " AnimController.Collider == null";
                        }
                        errorMsg += '\n' + Environment.StackTrace.CleanupStackTrace();
                        DebugConsole.NewMessage(errorMsg.Replace("[name]", Name), Color.Red);
                        GameAnalyticsManager.AddErrorEventOnce(
                            "Character.SimPosition:AccessRemoved",
                            GameAnalyticsManager.ErrorSeverity.Error,
                            errorMsg.Replace("[name]", SpeciesName.Value) + "\n" + Environment.StackTrace.CleanupStackTrace());
                        accessRemovedCharacterErrorShown = true;
                    }
                    return Vector2.Zero;
                }

                return AnimController.Collider.SimPosition;
            }
        }

        public override Vector2 Position
        {
            get { return ConvertUnits.ToDisplayUnits(SimPosition); }
        }

        public override Vector2 DrawPosition
        {
            get
            {
                if (AnimController.MainLimb == null) { return Vector2.Zero; }
                return AnimController.MainLimb.body.DrawPosition;
            }
        }

        public HashSet<Identifier> MarkedAsLooted = new();

        public bool IsInSameTeamSub => Submarine != null && Submarine.TeamID == TeamID;
        public bool IsInPlayerSub => Submarine != null && Submarine.Info.IsPlayer;
        /// <summary>
        /// Alias for <see cref="IsInPlayerSub"/>, so the same property name works on both items and characters.
        /// </summary>
        public bool InPlayerSubmarine => IsInPlayerSub;

        public float AITurretPriority
        {
            get => Params.AITurretPriority;
            private set => Params.AITurretPriority = value;
        }

        public delegate void OnDeathHandler(Character character, CauseOfDeath causeOfDeath);
        public OnDeathHandler OnDeath;

        public delegate void OnAttackedHandler(Character attacker, AttackResult attackResult);
        public OnAttackedHandler OnAttacked;

        /// <summary>
        /// Create a new character
        /// </summary>
        /// <param name="characterInfo">The name, gender, config file, etc of the character.</param>
        /// <param name="position">Position in display units.</param>
        /// <param name="seed">RNG seed to use if the character config has randomizable parameters.</param>
        /// <param name="isRemotePlayer">Is the character controlled by a remote player.</param>
        /// <param name="hasAi">Is the character controlled by AI.</param>
        /// <param name="ragdoll">Ragdoll configuration file. If null, will select the default.</param>
        public static Character Create(CharacterInfo characterInfo, Vector2 position, string seed, ushort id = Entity.NullEntityID, bool isRemotePlayer = false, bool hasAi = true, RagdollParams ragdoll = null, bool spawnInitialItems = true, bool isLoadedFromSave = false)
        {
            return Create(characterInfo.SpeciesName, position, seed, characterInfo, id, isRemotePlayer, hasAi, createNetworkEvent: true, ragdoll, spawnInitialItems: spawnInitialItems, isLoadedFromSave: isLoadedFromSave);
        }

        /// <summary>
        /// Create a new character
        /// </summary>
        /// <param name="speciesName">Name of the species (or the path to the config file)</param>
        /// <param name="position">Position in display units.</param>
        /// <param name="seed">RNG seed to use if the character config has randomizable parameters.</param>
        /// <param name="characterInfo">The name, gender, etc of the character. Only used for humans, and if the parameter is not given, a random CharacterInfo is generated.</param>
        /// <param name="id">ID to assign to the character. If set to 0, automatically find an available ID.</param>
        /// <param name="isRemotePlayer">Is the character controlled by a remote player.</param>
        /// <param name="hasAi">Is the character controlled by AI.</param>
        /// <param name="createNetworkEvent">Should clients receive a network event about the creation of this character?</param>
        /// <param name="ragdoll">Ragdoll configuration file. If null, will select the default.</param>
        public static Character Create(string speciesName, Vector2 position, string seed, CharacterInfo characterInfo = null, ushort id = Entity.NullEntityID, bool isRemotePlayer = false, bool hasAi = true, bool createNetworkEvent = true, RagdollParams ragdoll = null, bool throwErrorIfNotFound = true, bool spawnInitialItems = true, bool isLoadedFromSave = false)
        {
            if (speciesName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            {
                speciesName = Path.GetFileNameWithoutExtension(speciesName);
            }
            return Create(speciesName.ToIdentifier(), position, seed, characterInfo, id, isRemotePlayer, hasAi, createNetworkEvent, ragdoll, throwErrorIfNotFound, spawnInitialItems, isLoadedFromSave);
        }

        public static Character Create(Identifier speciesName, Vector2 position, string seed, CharacterInfo characterInfo = null, ushort id = Entity.NullEntityID, bool isRemotePlayer = false, bool hasAi = true, bool createNetworkEvent = true, RagdollParams ragdoll = null, bool throwErrorIfNotFound = true, bool spawnInitialItems = true, bool isLoadedFromSave = false)
        {
            var prefab = CharacterPrefab.FindBySpeciesName(speciesName);
            if (prefab == null)
            {
                string errorMsg = $"Failed to create character \"{speciesName}\". Matching prefab not found.\n" + Environment.StackTrace;
                if (throwErrorIfNotFound)
                {
                    DebugConsole.ThrowError(errorMsg);
                }
                else
                {
                    DebugConsole.AddWarning(errorMsg);
                }

                return null;
            }
            return Create(prefab, position, seed, characterInfo, id, isRemotePlayer, hasAi, createNetworkEvent, ragdoll, spawnInitialItems, isLoadedFromSave);
        }

        public static Character Create(CharacterPrefab prefab, Vector2 position, string seed, CharacterInfo characterInfo = null, ushort id = Entity.NullEntityID, bool isRemotePlayer = false, bool hasAi = true, bool createNetworkEvent = true, RagdollParams ragdoll = null, bool spawnInitialItems = true, bool isLoadedFromSave = false)
        {
            Character newCharacter = null;
            if (prefab.Identifier != CharacterPrefab.HumanSpeciesName || hasAi)
            {
                var aiCharacter = new AICharacter(prefab, position, seed, characterInfo, id, isRemotePlayer, ragdoll, spawnInitialItems, isLoadedFromSave);

                var ai = (prefab.Identifier == CharacterPrefab.HumanSpeciesName || aiCharacter.Params.UseHumanAI) ?
                    new HumanAIController(aiCharacter) as AIController :
                    new EnemyAIController(aiCharacter, seed);
                aiCharacter.SetAI(ai);
                newCharacter = aiCharacter;            
            }
            else
            {
                newCharacter = new Character(prefab, position, seed, characterInfo, id, isRemotePlayer, ragdoll, spawnInitialItems, isLoadedFromSave);
            }

#if SERVER
            if (GameMain.Server != null && Spawner != null && createNetworkEvent)
            {
                Spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(newCharacter));
            }
#endif

            foreach (var action in PluginData.GetHooks<PluginOnCharacterCreated>())
            {
                action(newCharacter);
            }

            return newCharacter;
        }

        protected Character(CharacterPrefab prefab, Vector2 position, string seed, CharacterInfo characterInfo = null, ushort id = Entity.NullEntityID, bool isRemotePlayer = false, RagdollParams ragdollParams = null, bool spawnInitialItems = true, bool isLoadedFromSave = false)
            : base(null, id)
        {
            IsLoadedFromSave = isLoadedFromSave;
            wallet = new Wallet(Option<Character>.Some(this));
            if (GameMain.GameSession?.Campaign?.Bank is { } bank)
            {
                wallet.SetRewardDistribution(bank.RewardDistribution);
            }

            this.Seed = seed;
            this.Prefab = prefab;
            MTRandom random = new MTRandom(ToolBox.StringToInt(seed));

            IsRemotePlayer = isRemotePlayer;

            oxygenAvailable = 100.0f;
            aiTarget = new AITarget(this);

            lowPassMultiplier = 1.0f;

            Properties = SerializableProperty.GetProperties(this);

            Params = new CharacterParams(prefab.ContentFile as CharacterFile);

            Info = characterInfo;

            Identifier speciesName = prefab.Identifier;

            if (VariantOf == CharacterPrefab.HumanSpeciesName || speciesName == CharacterPrefab.HumanSpeciesName)
            {
                if (!VariantOf.IsEmpty)
                {
                    DebugConsole.ThrowError("The variant system does not yet support humans, sorry. It does support other humanoids though!",
                        contentPackage: Prefab.ContentPackage);
                }
                if (characterInfo == null)
                {
                    Info = new CharacterInfo(CharacterPrefab.HumanSpeciesName);
                }
            }
            if (Info != null)
            {
                teamID = Info.TeamID;
                //no longer a new hire after spawning (only displayed as a new hire at the end of the outpost round, when the character hasn't spawned yet)
                Info.IsNewHire = false;
            }
            if (characterInfo?.HumanPrefabIds is { NpcSetIdentifier.IsEmpty: false, NpcIdentifier.IsEmpty: false })
            {
                HumanPrefab = characterInfo.HumanPrefab;
            }

            keys = new Key[Enum.GetNames(typeof(InputType)).Length];
            for (int i = 0; i < Enum.GetNames(typeof(InputType)).Length; i++)
            {
                keys[i] = new Key((InputType)i);
            }

            var mainElement = prefab.ConfigElement;
            InitProjSpecific(mainElement);

            List<ContentXElement> inventoryElements = new List<ContentXElement>();
            List<float> inventoryCommonness = new List<float>();
            List<ContentXElement> healthElements = new List<ContentXElement>();
            List<float> healthCommonness = new List<float>();
            foreach (var subElement in mainElement.Elements())
            {
                switch (subElement.Name.ToString().ToLowerInvariant())
                {
                    case "inventory":
                        inventoryElements.Add(subElement);
                        inventoryCommonness.Add(subElement.GetAttributeFloat("commonness", 1.0f));
                        break;
                    case "health":
                        healthElements.Add(subElement);
                        healthCommonness.Add(subElement.GetAttributeFloat("commonness", 1.0f));
                        break;
                    case "statuseffect":
                        var statusEffect = StatusEffect.Load(subElement, Name);
                        if (statusEffect != null)
                        {
                            if (!statusEffects.TryGetValue(statusEffect.Type, out List<StatusEffect> value))
                            {
                                value = new List<StatusEffect>();
                                statusEffects.Add(statusEffect.Type, value);
                            }
                            value.Add(statusEffect);
                        }
                        break;
                }
            }
            if (Params.VariantFile != null && Params.MainElement is ContentXElement paramsMainElement)
            {
                var overrideElement = Params.VariantFile.GetRootExcludingOverride().FromPackage(paramsMainElement.ContentPackage);
                // Only override if the override file contains matching elements
                if (overrideElement.GetChildElement("inventory") != null)
                {
                    inventoryElements.Clear();
                    inventoryCommonness.Clear();
                    foreach (var subElement in overrideElement.GetChildElements("inventory"))
                    {
                        switch (subElement.Name.ToString().ToLowerInvariant())
                        {
                            case "inventory":
                                inventoryElements.Add(subElement);
                                inventoryCommonness.Add(subElement.GetAttributeFloat("commonness", 1.0f));
                                break;
                        }
                    }
                }
                if (overrideElement.GetChildElement("health") != null)
                {
                    healthElements.Clear();
                    healthCommonness.Clear();
                    foreach (var subElement in overrideElement.GetChildElements("health"))
                    {
                        healthElements.Add(subElement);
                        healthCommonness.Add(subElement.GetAttributeFloat("commonness", 1.0f));
                    }
                }
            }

            if (inventoryElements.Count > 0)
            {
                Inventory = new CharacterInventory(
                    inventoryElements.Count == 1 ? inventoryElements[0] : ToolBox.SelectWeightedRandom(inventoryElements, inventoryCommonness, random),
                    this,
                    spawnInitialItems);
            }
            if (healthElements.Count == 0)
            {
                CharacterHealth = new CharacterHealth(this);
            }
            else
            {
                var selectedHealthElement = healthElements.Count == 1 ? healthElements[0] : ToolBox.SelectWeightedRandom(healthElements, healthCommonness, random);
                // If there's no limb elements defined in the override variant, let's use the limb health definitions of the original file.
                var limbHealthElement = selectedHealthElement;
                if (Params.VariantFile != null && limbHealthElement.GetChildElement("limb") == null)
                {
                    limbHealthElement = Params.OriginalElement.GetChildElement("health");
                }
                CharacterHealth = new CharacterHealth(selectedHealthElement, this, limbHealthElement);
            }

            if (Params.Husk)
            {
                Identifier nonHuskedSpeciesName = Params.NonHuskedSpecies;
                if (!nonHuskedSpeciesName.IsEmpty || Params.UseHuskAppendage)
                {
                    // Check that there's a matching species and affliction for the non-husked species definition.
                    AfflictionPrefab matchingAffliction = null;
                    foreach (var huskPrefab in AfflictionPrefab.Prefabs.OfType<AfflictionPrefabHusk>())
                    {
                        if (huskPrefab.HuskedSpeciesName.IsEmpty) { continue; }
                        Identifier nonHuskedSpecies = nonHuskedSpeciesName;
                        if (nonHuskedSpeciesName.IsEmpty)
                        {
                            nonHuskedSpecies = AfflictionHusk.GetNonHuskedSpeciesName(Params, huskPrefab);
                        }
                        if (huskPrefab.TargetSpecies.Contains(nonHuskedSpecies))
                        {
                            nonHuskedSpeciesName = nonHuskedSpecies;
                            matchingAffliction = huskPrefab;
                            break;
                        }
                    }
                    if (matchingAffliction == null)
                    {
                        DebugConsole.ThrowError($"Cannot find a husk infection that matches {speciesName}! Please make sure that the speciesname is added as 'targets' in the husk affliction prefab definition! " +
                                                $"If the name of the character doesn't match the default pattern ('Crawlerhusk', 'Humanhusk', etc), you'll also need to define the non-husked species with {nameof(Params.NonHuskedSpecies)} attribute in the character config file.", 
                            contentPackage: Prefab.ContentPackage);
                        
                        // Crashes if we fail to create a ragdoll -> Let's just use some ragdoll so that the user sees the error msg.
                        nonHuskedSpeciesName = IsHumanoid ? CharacterPrefab.HumanSpeciesName : "crawler".ToIdentifier();
                        speciesName = nonHuskedSpeciesName;
                    }
                }
                if (ragdollParams == null && prefab.VariantOf == null)
                {
                    Identifier name = Params.UseHuskAppendage ? nonHuskedSpeciesName : speciesName;
                    ragdollParams = IsHumanoid ? RagdollParams.GetDefaultRagdollParams<HumanRagdollParams>(name, Params, Prefab.ContentPackage) : RagdollParams.GetDefaultRagdollParams<FishRagdollParams>(name, Params, Prefab.ContentPackage);
                }
                if (Params.HasInfo && info == null)
                {
                    info = new CharacterInfo(nonHuskedSpeciesName);
                }
            }
            else if (Params.HasInfo && info == null)
            {
                info = new CharacterInfo(speciesName);
            }

            if (IsHumanoid)
            {
                AnimController = new HumanoidAnimController(this, seed, ragdollParams as HumanRagdollParams)
                {
                    TargetDir = Direction.Right
                };
            }
            else
            {
                AnimController = new FishAnimController(this, seed, ragdollParams as FishRagdollParams);
                PressureProtection = int.MaxValue;
            }

            CharacterHealth.CheckForErrors();

            AnimController.SetPosition(ConvertUnits.ToSimUnits(position));
            AnimController.FindHull(setInWater: true);
            if (AnimController.CurrentHull != null) { Submarine = AnimController.CurrentHull.Submarine; }

            //mass < 35 = husk chimera is the largest vanilla monster that can be contained by default
            IsContainable = prefab.ConfigElement.GetAttributeBool(nameof(IsContainable), def: Mass <= 35.0f);
            DisableCreatureSaving = prefab.ConfigElement.GetAttributeBool(nameof(DisableCreatureSaving), false);

            CharacterList.Add(this);

            Enabled = GameMain.NetworkMember == null;

            if (info != null)
            {
                LoadHeadAttachments();
            }
            ApplyStatusEffects(ActionType.OnSpawn, 1.0f);

            GCHelper.RegisterForWatch(this, $"{info?.DisplayName ?? speciesName.Value} ({ID})", WatchPriority.Low);
        }
        partial void InitProjSpecific(ContentXElement mainElement);

        public void ReloadHead(int? headId = null, int hairIndex = -1, int beardIndex = -1, int moustacheIndex = -1, int faceAttachmentIndex = -1)
        {
            if (Info == null) { return; }
            var head = AnimController.GetLimb(LimbType.Head);
            if (head == null) { return; }
            HashSet<Identifier> tags = Info.Head.Preset.TagSet.ToHashSet();
            if (headId.HasValue)
            {
                tags.RemoveWhere(t => t.StartsWith("variant"));
                tags.Add($"variant{headId.Value}".ToIdentifier());
            }
            var oldHeadInfo = Info.Head;
            Info.RecreateHead(tags.ToImmutableHashSet(), hairIndex, beardIndex, moustacheIndex, faceAttachmentIndex);
            if (hairIndex == -1)
            {
                Info.Head.HairIndex = oldHeadInfo.HairIndex;
            }
            if (beardIndex == -1)
            {
                Info.Head.BeardIndex = oldHeadInfo.BeardIndex;
            }
            if (moustacheIndex == -1)
            {
                Info.Head.MoustacheIndex = oldHeadInfo.MoustacheIndex;
            }
            if (faceAttachmentIndex == -1)
            {
                Info.Head.FaceAttachmentIndex = oldHeadInfo.FaceAttachmentIndex;
            }
            Info.Head.SkinColor = oldHeadInfo.SkinColor;
            Info.Head.HairColor = oldHeadInfo.HairColor;
            Info.Head.FacialHairColor = oldHeadInfo.FacialHairColor;
            Info.CheckColors();
#if CLIENT
            head.RecreateSprites();
#endif
            LoadHeadAttachments();
        }

        public void LoadHeadAttachments()
        {
            if (Info == null) { return; }
            if (AnimController == null) { return; }
            var head = AnimController.GetLimb(LimbType.Head);
            if (head == null) { return; }
            // Note that if there are any other wearables on the head, they are removed here.
            head.OtherWearables.ForEach(w => w.Sprite?.Remove());
            head.OtherWearables.Clear();

            //if the element has not been set at this point, the character has no hair and the index should be zero (= no hair)
            if (info.Head.FaceAttachment == null) { info.Head.FaceAttachmentIndex = 0; }
            Info.Head.FaceAttachment?.GetChildElements("sprite").ForEach(s => head.OtherWearables.Add(new WearableSprite(s, WearableType.FaceAttachment)));
            if (info.Head.BeardElement == null) { info.Head.BeardIndex = 0; }
            Info.Head.BeardElement?.GetChildElements("sprite").ForEach(s => head.OtherWearables.Add(new WearableSprite(s, WearableType.Beard)));
            if (info.Head.MoustacheElement == null) { info.Head.MoustacheIndex = 0; }
            Info.Head.MoustacheElement?.GetChildElements("sprite").ForEach(s => head.OtherWearables.Add(new WearableSprite(s, WearableType.Moustache)));
            if (info.Head.HairElement == null) { info.Head.HairIndex = 0; }
            Info.Head.HairElement?.GetChildElements("sprite").ForEach(s => head.OtherWearables.Add(new WearableSprite(s, WearableType.Hair)));

#if CLIENT
            if (info.Head?.HairWithHatElement?.GetChildElement("sprite") != null)
            {
                head.HairWithHatSprite = new WearableSprite(info.Head.HairWithHatElement.GetChildElement("sprite"), WearableType.Hair);
            }
            head.EnableHuskSprite = Params.Husk;
            head.LoadHerpesSprite();
            head.UpdateWearableTypesToHide();
#endif
        }

        public bool IsKeyHit(InputType inputType)
        {
#if SERVER
            if (GameMain.Server != null && IsRemotePlayer)
            {
                switch (inputType)
                {
                    case InputType.Left:
                        return dequeuedInput.HasFlag(InputNetFlags.Left) && !prevDequeuedInput.HasFlag(InputNetFlags.Left);
                    case InputType.Right:
                        return dequeuedInput.HasFlag(InputNetFlags.Right) && !prevDequeuedInput.HasFlag(InputNetFlags.Right);
                    case InputType.Up:
                        return dequeuedInput.HasFlag(InputNetFlags.Up) && !prevDequeuedInput.HasFlag(InputNetFlags.Up);
                    case InputType.Down:
                        return dequeuedInput.HasFlag(InputNetFlags.Down) && !prevDequeuedInput.HasFlag(InputNetFlags.Down);
                    case InputType.Run:
                        return dequeuedInput.HasFlag(InputNetFlags.Run) && prevDequeuedInput.HasFlag(InputNetFlags.Run);
                    case InputType.Crouch:
                        return dequeuedInput.HasFlag(InputNetFlags.Crouch) && !prevDequeuedInput.HasFlag(InputNetFlags.Crouch);
                    case InputType.Select:
                        return dequeuedInput.HasFlag(InputNetFlags.Select); //TODO: clean up the way this input is registered
                    case InputType.Deselect:
                        return dequeuedInput.HasFlag(InputNetFlags.Deselect);
                    case InputType.Health:
                        return dequeuedInput.HasFlag(InputNetFlags.Health);
                    case InputType.Grab:
                        return dequeuedInput.HasFlag(InputNetFlags.Grab);
                    case InputType.Use:
                        return dequeuedInput.HasFlag(InputNetFlags.Use) && !prevDequeuedInput.HasFlag(InputNetFlags.Use);
                    case InputType.Shoot:
                        return dequeuedInput.HasFlag(InputNetFlags.Shoot) && !prevDequeuedInput.HasFlag(InputNetFlags.Shoot);
                    case InputType.Ragdoll:
                        return dequeuedInput.HasFlag(InputNetFlags.Ragdoll) && !prevDequeuedInput.HasFlag(InputNetFlags.Ragdoll);
                    default:
                        return false;
                }
            }
#endif

            return keys[(int)inputType].Hit;
        }

        public bool IsKeyDown(InputType inputType)
        {
#if SERVER
            if (GameMain.Server != null && IsRemotePlayer)
            {
                switch (inputType)
                {
                    case InputType.Left:
                        return dequeuedInput.HasFlag(InputNetFlags.Left);
                    case InputType.Right:
                        return dequeuedInput.HasFlag(InputNetFlags.Right);
                    case InputType.Up:
                        return dequeuedInput.HasFlag(InputNetFlags.Up);                        
                    case InputType.Down:
                        return dequeuedInput.HasFlag(InputNetFlags.Down);
                    case InputType.Run:
                        return dequeuedInput.HasFlag(InputNetFlags.Run);
                    case InputType.Crouch:
                        return dequeuedInput.HasFlag(InputNetFlags.Crouch);
                    case InputType.Select:
                        return false; //TODO: clean up the way this input is registered
                    case InputType.Deselect:
                        return false;
                    case InputType.Aim:
                        return dequeuedInput.HasFlag(InputNetFlags.Aim);
                    case InputType.Use:
                        return dequeuedInput.HasFlag(InputNetFlags.Use);
                    case InputType.Shoot:
                        return dequeuedInput.HasFlag(InputNetFlags.Shoot);
                    case InputType.Attack:
                        return dequeuedInput.HasFlag(InputNetFlags.Attack);
                    case InputType.Ragdoll:
                        return dequeuedInput.HasFlag(InputNetFlags.Ragdoll);
                }
                return false;
            }
#endif
            if (inputType == InputType.Up || inputType == InputType.Down ||
                inputType == InputType.Left || inputType == InputType.Right)
            {
                var invertControls = CharacterHealth.GetAfflictionOfType("invertcontrols".ToIdentifier());
                if (invertControls != null)
                {
                    switch (inputType)
                    {
                        case InputType.Left:
                            inputType = InputType.Right;
                            break;
                        case InputType.Right:
                            inputType = InputType.Left;
                            break;
                        case InputType.Up:
                            inputType = InputType.Down;
                            break;
                        case InputType.Down:
                            inputType = InputType.Up;
                            break;
                    }
                }
            }

            if (this == Controlled && inputType == InputType.Run && ToggleRun)
            {
                return true;
            }

            return keys[(int)inputType].Held;
        }

        public void SetInput(InputType inputType, bool hit, bool held)
        {
            keys[(int)inputType].Hit = hit;
            keys[(int)inputType].Held = held;
            keys[(int)inputType].SetState(hit, held);
        }

        public void ClearInput(InputType inputType)
        {
            keys[(int)inputType].Hit = false;
            keys[(int)inputType].Held = false;
        }

        public void ClearInputs()
        {
            if (keys == null) return;
            foreach (Key key in keys)
            {
                key.Hit = false;
                key.Held = false;
            }
        }

        public override string ToString()
        {
#if DEBUG
            return (info != null && !string.IsNullOrWhiteSpace(info.Name)) ? info.Name : SpeciesName.Value;
#else
            return SpeciesName.Value;
#endif
        }

        public void GiveJobItems(bool isPvPMode, WayPoint spawnPoint = null, Rand.RandSync randSync = Rand.RandSync.Unsynced, bool createNetworkEvent = true)
        {
            if (info == null) { return; }
            if (info.HumanPrefabIds != default)
            {
                var prefab = info.HumanPrefab;
                if (prefab == null)
                {
                    DebugConsole.ThrowError($"Failed to give job items for the character \"{Name}\" - could not find human prefab with the id \"{info.HumanPrefabIds.NpcIdentifier}\" from \"{info.HumanPrefabIds.NpcSetIdentifier}\".");
                }
                else if (prefab.GiveItems(this, spawnPoint?.Submarine ?? Submarine, spawnPoint, randSync, createNetworkEvents: createNetworkEvent))
                {
                    return;
                }
            }
            info.Job?.GiveJobItems(this, isPvPMode, spawnPoint);
        }

        public void GiveIdCardTags(WayPoint spawnPoint, bool createNetworkEvent = false)
        {
            if (info?.Job == null || spawnPoint == null) { return; }

            foreach (Item item in Inventory.AllItems)
            {
                var idCard = item?.GetComponent<IdCard>();
                if (idCard == null) { continue; }
                //if the card belongs to someone else, don't add any tags.
                //otherwise you can gain access to places you shouldn't by temporarily giving the card to someone (e.g. a captain bot) at the end of the round
                if (idCard.OwnerName != info.Name) { continue; }
                foreach (string s in spawnPoint.IdCardTags)
                {
                    item.AddTag(s);
                }
                if (GameMain.GameSession is { } gameSession)
                {
                    if (gameSession.GameMode is PvPMode)
                    {
                        item.AddTag($"id_{TeamID}".ToIdentifier());
                    }
                    if (gameSession.GameMode is MissionMode)
                    {
                        foreach (var mission in gameSession.Missions)
                        {
                            foreach (var idCardTag in mission.Prefab.GiveIdCardTagsToEveryoneInMissionMode)
                            {
                                item.AddTag(idCardTag);
                            }
                        }
                    }
                }
                if (createNetworkEvent && GameMain.NetworkMember is { IsServer: true })
                {
                    GameMain.NetworkMember.CreateEntityEvent(item, new Item.ChangePropertyEventData(item.SerializableProperties[nameof(item.Tags).ToIdentifier()], item));
                }
            }
        }

        private static readonly ImmutableDictionary<Identifier, StatTypes> overrideStatTypes = new Dictionary<Identifier, StatTypes>
        {
            { new("helm"), StatTypes.HelmSkillOverride },
            { new("medical"), StatTypes.MedicalSkillOverride },
            { new("weapons"), StatTypes.WeaponsSkillOverride },
            { new("electrical"), StatTypes.ElectricalSkillOverride },
            { new("mechanical"), StatTypes.MechanicalSkillOverride }
        }.ToImmutableDictionary();

        /// <summary>
        /// Get the character's current skill level, taking into account any temporary boosts from wearables and afflictions
        /// </summary>
        public float GetSkillLevel(Identifier skillIdentifier)
        {
            if (Info?.Job == null) { return 0.0f; }
            float skillLevel = Info.Job.GetSkillLevel(skillIdentifier);

            if (overrideStatTypes.TryGetValue(skillIdentifier, out StatTypes statType))
            {
                float skillOverride = GetStatValue(statType);
                if (skillOverride > skillLevel)
                {
                    skillLevel = skillOverride;
                }
            }

            // apply multipliers first so that multipliers only affect base skill value
            foreach (Affliction affliction in CharacterHealth.GetAllAfflictions())
            {
                skillLevel *= affliction.GetSkillMultiplier();
            }

            if (skillIdentifier != null)
            {
                if (wearableSkillModifiers.TryGetValue(skillIdentifier, out float skillValue))
                {
                    skillLevel += skillValue;
                }
            }

            var skillStatType = GetSkillStatType(skillIdentifier);
            if (skillStatType != StatTypes.None)
            {
                skillLevel += GetStatValue(skillStatType);
            }
            return Math.Max(skillLevel, 0);
        }

        // TODO: reposition? there's also the overrideTargetMovement variable, but it's not in the same manner
        public Vector2? OverrideMovement { get; set; }
        public bool ForceRun { get; set; }

        public bool IsClimbing => AnimController.IsClimbing;

        public Vector2 GetTargetMovement()
        {
            Vector2 targetMovement = Vector2.Zero;
            if (OverrideMovement.HasValue)
            {
                targetMovement = OverrideMovement.Value;
            }
            else
            {
                if (IsKeyDown(InputType.Left)) { targetMovement.X -= 1.0f; }
                if (IsKeyDown(InputType.Right)) { targetMovement.X += 1.0f; }
                if (IsKeyDown(InputType.Up)) { targetMovement.Y += 1.0f; }
                if (IsKeyDown(InputType.Down)) { targetMovement.Y -= 1.0f; }
            }
            bool run = false;
            if ((IsKeyDown(InputType.Run) && AnimController.ForceSelectAnimationType == AnimationType.NotDefined) || ForceRun)
            {
                run = CanRun;
            }
            return ApplyMovementLimits(targetMovement, AnimController.GetCurrentSpeed(run));
        }

        //can't run if
        //  - dragging someone
        //  - crouching
        //  - moving backwards
        public bool CanRun =>
                    (!DisableRunning || AllowRunningWhileEncumbered) &&
                    CanRunWhileDragging() &&
                    AnimController is not HumanoidAnimController { Crouching: true } &&
                    !AnimController.IsMovingBackwards && !HasAbilityFlag(AbilityFlags.MustWalk) &&
                    !AnimController.IsHoldingToRope;

        private double disableRunningLastSet;

        /// <summary>
        /// Can be used to temporarily disable running using StatusEffects. Resets in 0.1 seconds if not set.
        /// </summary>
        public bool DisableRunning 
        {
            get => disableRunningLastSet > Timing.TotalTime - 0.1;
            set
            { 
                if (value)
                {
                    disableRunningLastSet = Timing.TotalTime;
                }
            }
        }

        private double allowRunningWhileEncumberedLastSet;

        /// <summary>
        /// Can be used to temporarily allow running while dragging an incapacitated character or while <see cref="DisableRunning"/> is set (e.g. when carrying a heavy item) using StatusEffects.
        /// Used by e.g. propulsion prosthetics. Doesn't override other restrictions such as crouching. Resets in 0.1 seconds if not set.
        /// </summary>
        public bool AllowRunningWhileEncumbered
        {
            get => allowRunningWhileEncumberedLastSet > Timing.TotalTime - 0.1;
            set
            {
                if (value)
                {
                    allowRunningWhileEncumberedLastSet = Timing.TotalTime;
                }
            }
        }

        public bool ToggleRun;

        public bool CanRunWhileDragging()
        {
            if (selectedCharacter is not { IsDraggable: true }) { return true; }
            //if the dragged character is conscious, don't allow running (the dragged character won't keep up, and the dragging gets interrupted)
            if (!selectedCharacter.IsIncapacitated && selectedCharacter.Stun <= 0.0f) { return false; }
            return HasAbilityFlag(AbilityFlags.MoveNormallyWhileDragging) || AllowRunningWhileEncumbered;
        }

        public Vector2 ApplyMovementLimits(Vector2 targetMovement, float currentSpeed)
        {
            //the vertical component is only used for falling through platforms and climbing ladders when not in water,
            //so the movement can't be normalized or the Character would walk slower when pressing down/up
            if (AnimController.InWater)
            {
                float length = targetMovement.Length();
                if (length > 0.0f)
                {
                    targetMovement /= length;
                }
            }
            targetMovement *= currentSpeed;
            float maxSpeed = ApplyTemporarySpeedLimits(currentSpeed);
            targetMovement = targetMovement.ClampLength(maxSpeed);
            CalculateSpeedMultiplier();
            targetMovement *= SpeedMultiplier;
            // Reset, status effects will set the value before the next update
            ResetSpeedMultiplier();
            return targetMovement;
        }

        public void CalculateSpeedMultiplier()
        {
            SpeedMultiplier = Math.Max(0.0f, greatestPositiveSpeedMultiplier - (1f - greatestNegativeSpeedMultiplier));
        }

        private float greatestNegativeSpeedMultiplier = 1f;
        private float greatestPositiveSpeedMultiplier = 1f;

        /// <summary>
        /// Can be used to modify the character's speed via StatusEffects
        /// </summary>
        public float SpeedMultiplier { get; private set; } = 1;
        
        private double propulsionSpeedMultiplierLastSet;
        private float propulsionSpeedMultiplier;
        /// <summary>
        /// Can be used to modify the speed at which Propulsion ItemComponents move the character via StatusEffects (e.g. heavy suit can slow down underwater scooters)
        /// </summary>
        public float PropulsionSpeedMultiplier 
        {
            get { return propulsionSpeedMultiplier; }
            set
            {
                propulsionSpeedMultiplier = value;
                propulsionSpeedMultiplierLastSet = Timing.TotalTime;
            }
        }

        public void StackSpeedMultiplier(float val)
        {
            greatestNegativeSpeedMultiplier = Math.Min(val, greatestNegativeSpeedMultiplier);
            greatestPositiveSpeedMultiplier = Math.Max(val, greatestPositiveSpeedMultiplier);
        }

        public void ResetSpeedMultiplier()
        {
            greatestPositiveSpeedMultiplier = 1f;
            greatestNegativeSpeedMultiplier = 1f;
            if (Timing.TotalTime > propulsionSpeedMultiplierLastSet + 0.1)
            {
                propulsionSpeedMultiplier = 1.0f;
            }
        }

        private float greatestNegativeHealthMultiplier = 1f;
        private float greatestPositiveHealthMultiplier = 1f;

        /// <summary>
        /// Can be used to modify the character's health via StatusEffects
        /// </summary>
        public float HealthMultiplier { get; private set; } = 1;

        public void StackHealthMultiplier(float val)
        {
            greatestNegativeHealthMultiplier = Math.Min(val, greatestNegativeHealthMultiplier);
            greatestPositiveHealthMultiplier = Math.Max(val, greatestPositiveHealthMultiplier);
        }

        private void CalculateHealthMultiplier()
        {
            HealthMultiplier = greatestPositiveHealthMultiplier - (1f - greatestNegativeHealthMultiplier);
            // Reset, status effects should set the values again, if the conditions match
            greatestPositiveHealthMultiplier = 1f;
            greatestNegativeHealthMultiplier = 1f;
        }

        /// <summary>
        /// Health multiplier of the human prefab this character is an instance of (if any)
        /// </summary>
        public float HumanPrefabHealthMultiplier { get; private set; } = 1;

        /// <summary>
        /// Speed reduction from the current limb specific damage. Min 0, max 1.
        /// </summary>
        public float GetTemporarySpeedReduction()
        {
            if (!Params.Health.ApplyMovementPenalties) { return 0; }
            float reduction = 0;
            reduction = CalculateMovementPenalty(AnimController.GetLimb(LimbType.RightFoot, excludeSevered: false), reduction);
            reduction = CalculateMovementPenalty(AnimController.GetLimb(LimbType.LeftFoot, excludeSevered: false), reduction);
            if (AnimController is HumanoidAnimController)
            {
                if (AnimController.InWater)
                {
                    // Currently only humans use hands for swimming.
                    reduction = CalculateMovementPenalty(AnimController.GetLimb(LimbType.RightHand, excludeSevered: false), reduction);
                    reduction = CalculateMovementPenalty(AnimController.GetLimb(LimbType.LeftHand, excludeSevered: false), reduction);
                }
            }
            else
            {
                int totalTailLimbs = 0;
                int destroyedTailLimbs = 0;
                foreach (var limb in AnimController.Limbs)
                {
                    if (limb.type == LimbType.Tail)
                    {
                        totalTailLimbs++;
                        if (limb.IsSevered)
                        {
                            destroyedTailLimbs++;
                        }
                    }
                }
                if (destroyedTailLimbs > 0)
                {
                    reduction += MathHelper.Lerp(0, AnimController.InWater ? 1f : 0.5f, (float)destroyedTailLimbs / totalTailLimbs);
                }
            }
            return Math.Clamp(reduction, 0, 1f);
        }

        private float CalculateMovementPenalty(Limb limb, float sum, float max = 0.8f)
        {
            if (!Params.Health.ApplyMovementPenalties) { return 0; }
            if (limb != null)
            {
                sum += MathHelper.Lerp(0, max, CharacterHealth.GetLimbDamage(limb, afflictionType: AfflictionPrefab.DamageType));
            }
            return Math.Clamp(sum, 0, 1f);
        }

        public float GetRightHandPenalty() => CalculateMovementPenalty(AnimController.GetLimb(LimbType.RightHand, excludeSevered: false), 0, max: 1);
        public float GetLeftHandPenalty() => CalculateMovementPenalty(AnimController.GetLimb(LimbType.LeftHand, excludeSevered: false), 0, max: 1);

        public float GetLegPenalty(float startSum = 0)
        {
            float sum = startSum;
            foreach (var limb in AnimController.Limbs)
            {
                switch (limb.type)
                {
                    case LimbType.RightFoot:
                    case LimbType.LeftFoot:
                        sum += CalculateMovementPenalty(limb, sum, max: 0.5f);
                        break;
                }
            }
            return Math.Clamp(sum, 0, 1f);
        }

        public float ApplyTemporarySpeedLimits(float speed)
        {
            float max;
            if (AnimController is HumanoidAnimController)
            {
                max = AnimController.InWater ? 0.5f : 0.8f;
            }
            else
            {
                max = AnimController.InWater ? 0.9f : 0.5f;
            }
            speed *= 1f - MathHelper.Lerp(0, max, GetTemporarySpeedReduction());
            return speed;
        }

        /// <summary>
        /// Values lower than this seem to cause constantious flipping when the mouse is near the player and the player is running, because the root collider moves after flipping.
        /// </summary>
        private const float cursorFollowMargin = 40;

        public void Control(float deltaTime, Camera cam)
        {
            ViewTarget = null;
            if (!AllowInput) { return; }

            if (Controlled == this || (GameMain.NetworkMember != null && GameMain.NetworkMember.IsServer))
            {
                SmoothedCursorPosition = cursorPosition;
            }
            else
            {
                //apply some smoothing to the cursor positions of remote players when playing as a client
                //to make aiming look a little less choppy
                Vector2 smoothedCursorDiff = cursorPosition - SmoothedCursorPosition;
                smoothedCursorDiff = NetConfig.InterpolateCursorPositionError(smoothedCursorDiff);
                SmoothedCursorPosition = cursorPosition - smoothedCursorDiff;
            }

            bool aiControlled = this is AICharacter && Controlled != this && !IsRemotePlayer;
            bool controlledByServer = GameMain.NetworkMember is { IsClient: true } && IsRemotelyControlled;
            if (!aiControlled && !controlledByServer)
            {
                Vector2 targetMovement = GetTargetMovement();
                AnimController.TargetMovement = targetMovement;
                if (SelectedItem?.GetComponent<Controller>() is not { ControlCharacterPose: true })
                {
                    AnimController.IgnorePlatforms = AnimController.TargetMovement.Y < -0.1f || IsClimbing;
                }
            }
            else
            {
                CalculateSpeedMultiplier();
            }

            if (AnimController is HumanoidAnimController humanAnimController)
            {
                humanAnimController.Crouching =
                    humanAnimController.ForceSelectAnimationType == AnimationType.Crouch ||
                    IsKeyDown(InputType.Crouch);
                if (Screen.Selected is not { IsEditor: true })
                {
                    humanAnimController.ForceSelectAnimationType = AnimationType.NotDefined;
                }
            }

            if (!aiControlled &&
                !AnimController.IsUsingItem && 
                AnimController.Anim != AnimController.Animation.CPR &&
                (GameMain.NetworkMember == null || !GameMain.NetworkMember.IsClient || Controlled == this) &&
                ((!IsClimbing && AnimController.OnGround) || (IsClimbing && IsKeyDown(InputType.Aim))) && 
                !AnimController.InWater)
            {
                if (!FollowCursor)
                {
                    AnimController.TargetDir = Direction.Right;
                }
                //only humanoids' flipping is controlled by the cursor, monster flipping is driven by their movement in FishAnimController
                else if (AnimController is HumanoidAnimController)
                {
                    if (CursorPosition.X < AnimController.Collider.Position.X - cursorFollowMargin)
                    {
                        AnimController.TargetDir = Direction.Left;
                    }
                    else if (CursorPosition.X > AnimController.Collider.Position.X + cursorFollowMargin)
                    {
                        AnimController.TargetDir = Direction.Right;
                    }
                }
            }

            // Try to detach from the controller if we are currently attached to something that is dangerous for our character
            if (aiControlled && Stun <= 0f && !IsKnockedDownOrRagdolled && !BothHandsDisabled && ShouldAvoidStayingAttachedToController())
            {
                SelectedItem = null;
            }

            if (GameMain.NetworkMember != null)
            {
                if (GameMain.NetworkMember.IsServer)
                {
                    if (!aiControlled)
                    {
                        if (dequeuedInput.HasFlag(InputNetFlags.FacingLeft))
                        {
                            AnimController.TargetDir = Direction.Left;
                        }
                        else
                        {
                            AnimController.TargetDir = Direction.Right;
                        }
                    }
                }
                else if (GameMain.NetworkMember.IsClient && Controlled != this)
                {
                    if (memState.Count > 0)
                    {
                        AnimController.TargetDir = memState[0].Direction;
                    }
                }
            }

#if DEBUG && CLIENT
            if (PlayerInput.KeyHit(Microsoft.Xna.Framework.Input.Keys.F))
            {
                AnimController.ReleaseStuckLimbs();
                if (AIController != null && AIController is EnemyAIController enemyAI)
                {
                    enemyAI.LatchOntoAI?.DeattachFromBody(reset: true);
                }
            }
#endif

            if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsClient && Controlled != this && IsKeyDown(InputType.Aim))
            {
                if (currentAttackTarget.AttackLimb?.attack is Attack { Ranged: true } attack && AIController is EnemyAIController enemyAi)
                {
                    enemyAi.AimRangedAttack(attack, currentAttackTarget.DamageTarget as Entity);
                }
            }

            if (attackCoolDown > 0.0f)
            {
                attackCoolDown -= deltaTime;
            }
            else if (IsKeyDown(InputType.Attack) && !IsAttachedToController())
            {
                //normally the attack target, where to aim the attack and such is handled by EnemyAIController,
                //but in the case of player-controlled monsters, we handle it here
                if (IsPlayer)
                {
                    float dist = -1;
                    Vector2 attackPos = SimPosition + ConvertUnits.ToSimUnits(cursorPosition - Position);
                    List<Body> ignoredBodies = AnimController.GetAllPhysicsBodies(includeSeveredLimbs: true).ToList();

                    var body = Submarine.PickBody(
                        SimPosition,
                        attackPos,
                        ignoredBodies,
                        Physics.CollisionCharacter | Physics.CollisionWall);

                    IDamageable attackTarget = null;
                    if (body != null)
                    {
                        attackPos = Submarine.LastPickedPosition;

                        if (body.UserData is Submarine sub)
                        {
                            body = Submarine.PickBody(
                                SimPosition - ((Submarine)body.UserData).SimPosition,
                                attackPos - ((Submarine)body.UserData).SimPosition,
                                ignoredBodies,
                                Physics.CollisionWall);

                            if (body != null)
                            {
                                attackPos = Submarine.LastPickedPosition + sub.SimPosition;
                                attackTarget = body.UserData as IDamageable;
                            }
                        }
                        else
                        {
                            if (body.UserData is IDamageable damageable)
                            {
                                attackTarget = damageable;
                            }
                            else if (body.UserData is Limb limb)
                            {
                                attackTarget = limb.character;
                            }
                        }
                    }
                    var currentContexts = GetAttackContexts();
                    var attackLimbs = AnimController.Limbs.Where(static l => l.attack != null);
                    bool hasAttacksWithoutRootForce = attackLimbs.Any(static l=> !l.attack.HasRootForce);
                    var validLimbs = attackLimbs.Where(l =>
                    {
                        if (l.IsSevered || l.IsStuck) { return false; }
                        if (l.Disabled) { return false; }
                        var attack = l.attack;
                        if (attack.CoolDownTimer > 0) { return false; }
                        //disallow attacks with root force if there's any other attacks available
                        if (hasAttacksWithoutRootForce && attack.HasRootForce) { return false; }
                        if (!attack.IsValidContext(currentContexts)) { return false; }
                        if (attackTarget != null)
                        {
                            if (!attack.IsValidTarget(attackTarget as Entity)) { return false; }
                            if (attackTarget is ISerializableEntity se and Character)
                            {
                                if (attack.Conditionals.Any(c => !c.TargetSelf && !c.Matches(se))) { return false; }
                            }
                        }
                        if (attack.Conditionals.Any(c => c.TargetSelf && !c.Matches(this))) { return false; }
                        return true;
                    });
                    var sortedLimbs = validLimbs.OrderBy(l => Vector2.DistanceSquared(ConvertUnits.ToDisplayUnits(l.SimPosition), cursorPosition));
                    // Select closest
                    var attackLimb = sortedLimbs.FirstOrDefault();
                    if (attackLimb != null)
                    {
                        if (attackTarget is Character targetCharacter)
                        {
                            dist = ConvertUnits.ToDisplayUnits(Vector2.Distance(Submarine.LastPickedPosition, attackLimb.SimPosition));
                            foreach (Limb limb in targetCharacter.AnimController.Limbs)
                            {
                                if (limb.IsSevered || limb.Removed) { continue; }
                                float tempDist = ConvertUnits.ToDisplayUnits(Vector2.Distance(limb.SimPosition, attackLimb.SimPosition));
                                if (tempDist < dist)
                                {
                                    dist = tempDist;
                                }
                            }
                        }
                        attackLimb.UpdateAttack(deltaTime, attackPos, attackTarget, out AttackResult attackResult, dist);
                        if (!attackLimb.attack.IsRunning)
                        {
                            attackCoolDown = 1.0f;
                        }
                    }
                }
                else if (GameMain.NetworkMember is { IsClient: true } && Controlled != this)
                {
                    if (currentAttackTarget.DamageTarget is Entity { Removed: true })
                    {
                        currentAttackTarget = default;
                    }
                    currentAttackTarget.AttackLimb?.UpdateAttack(deltaTime, currentAttackTarget.AttackPos, currentAttackTarget.DamageTarget, out _);
                }
            }

            if (Inventory != null)
            {
                //this doesn't need to be run by the server, clients sync the contents of their inventory with the server instead of the inputs used to manipulate the inventory
#if CLIENT
                if (IsKeyHit(InputType.DropItem) && Screen.Selected is { IsEditor: false } && CharacterHUD.ShouldDrawInventory(this))
                {
                    foreach (Item item in HeldItems)
                    {
                        if (!CanInteractWith(item)) { continue; }

                        if (SelectedItem?.OwnInventory != null && !SelectedItem.OwnInventory.Locked && SelectedItem.OwnInventory.CanBePut(item))
                        {
                            SelectedItem.OwnInventory.TryPutItem(item, this);
                        }
                        else
                        {
                            item.Drop(this);
                        }
                        //only drop one held item per key hit
                        break;
                    }
                }
#endif

                bool CanUseItemsWhenSelected(Item item) => item == null || !item.Prefab.DisableItemUsageWhenSelected;
                if (CanUseItemsWhenSelected(SelectedItem) && CanUseItemsWhenSelected(SelectedSecondaryItem))
                {
                    foreach (Item item in HeldItems)
                    {
                        tryUseItem(item, deltaTime);
                    }
                    foreach (Item item in Inventory.AllItems)
                    {
                        if (item.GetComponent<Wearable>() is { AllowUseWhenWorn: true } && HasEquippedItem(item))
                        {
                            tryUseItem(item, deltaTime);
                        }
                    }
                }
            }

            void tryUseItem(Item item, float deltaTime)
            {
                if (IsKeyDown(InputType.Aim) || !item.RequireAimToSecondaryUse)
                {
                    item.SecondaryUse(deltaTime, this);
                }
                if (IsKeyDown(InputType.Use) && !item.IsShootable)
                {
                    if (!item.RequireAimToUse || IsKeyDown(InputType.Aim))
                    {
                        item.Use(deltaTime, user: this);
                    }
                }
                if (IsKeyDown(InputType.Shoot) && item.IsShootable)
                {
                    if (!item.RequireAimToUse || IsKeyDown(InputType.Aim))
                    {
                        item.Use(deltaTime, user: this);
                    }
#if CLIENT
                    else if (item.RequireAimToUse && !IsKeyDown(InputType.Aim))
                    {
                        HintManager.OnShootWithoutAiming(this, item);
                    }
#endif
                }
            }

            if (SelectedItem != null)
            {
                tryUseItem(SelectedItem, deltaTime);
            }

            if (SelectedCharacter != null)
            {
                if (!SelectedCharacter.CanBeSelected ||
                    (Vector2.DistanceSquared(SelectedCharacter.WorldPosition, WorldPosition) > MaxDragDistance * MaxDragDistance &&
                    SelectedCharacter.GetDistanceToClosestLimb(GetRelativeSimPosition(selectedCharacter, WorldPosition)) > ConvertUnits.ToSimUnits(MaxDragDistance)))
                {
                    DeselectCharacter();
                }
            }

            if (IsRemotelyControlled && keys != null)
            {
                foreach (Key key in keys)
                {
                    key.ResetHit();
                }
            }
        }

        private struct AttackTargetData
        {
            public Limb AttackLimb { get; set; }
            public IDamageable DamageTarget { get; set; }
            public Vector2 AttackPos { get; set; }
        }

        private AttackTargetData currentAttackTarget;
        public void SetAttackTarget(Limb attackLimb, IDamageable damageTarget, Vector2 attackPos)
        {
            currentAttackTarget = new AttackTargetData()
            {
                AttackLimb = attackLimb,
                DamageTarget = damageTarget,
                AttackPos = attackPos
            };
        }

        private Limb GetSeeingLimb()
        {
            return AnimController.GetLimb(LimbType.Head) ?? AnimController.GetLimb(LimbType.Torso) ?? AnimController.MainLimb;
        }


        public readonly record struct CachedVisibility(double LastVisibilityCheckTime, bool WasVisible, ISpatialEntity SeeingEntity);
        private Dictionary<ISpatialEntity, CachedVisibility> visibilityCache = [];
        const float VisibilityCacheDuration = 1.0f;

        public bool CanSeeTarget(ISpatialEntity target, ISpatialEntity seeingEntity = null, bool seeThroughWindows = false, bool checkFacing = false)
        {
            seeingEntity ??= AnimController.SimplePhysicsEnabled ? this : GetSeeingLimb();

            if (visibilityCache.TryGetValue(target, out CachedVisibility cachedVisibility))
            {
                if (Timing.TotalTime < cachedVisibility.LastVisibilityCheckTime + VisibilityCacheDuration &&
                    cachedVisibility.SeeingEntity == seeingEntity)
                {
                    return cachedVisibility.WasVisible;
                }
                else
                {
                    visibilityCache.Remove(target);
                }
            }

            bool isVisible;
            if (target is Character targetCharacter)
            {
                isVisible = ISpatialEntity.IsCharacterVisible(targetCharacter, seeingEntity, seeThroughWindows, checkFacing);
            }
            else
            {
                isVisible = ISpatialEntity.CheckVisibility(target, seeingEntity, seeThroughWindows, checkFacing);
            }
            visibilityCache[target] = new CachedVisibility(Timing.TotalTime, isVisible, seeingEntity);
            return isVisible;
        }

        /// <summary>
        /// A simple check if the character Dir is towards the target or not. Uses the world coordinates.
        /// </summary>
        public bool IsFacing(Vector2 targetWorldPos) => AnimController.Dir > 0 && targetWorldPos.X > WorldPosition.X || AnimController.Dir < 0 && targetWorldPos.X < WorldPosition.X;

        public bool HasItem(Item item, bool requireEquipped = false, InvSlotType? slotType = null) => requireEquipped ? HasEquippedItem(item, slotType) : item.IsOwnedBy(this);

        public bool HasEquippedItem(Item item, InvSlotType? slotType = null, Func<InvSlotType, bool> predicate = null)
        {
            if (Inventory == null) { return false; }
            for (int i = 0; i < Inventory.Capacity; i++)
            {
                InvSlotType slot = Inventory.SlotTypes[i];
                if (predicate != null)
                {
                    if (!predicate(slot)) { continue; }
                }
                if (slotType.HasValue)
                {
                    if (!slotType.Value.HasFlag(slot)) { continue; }
                }
                else if (slot == InvSlotType.Any)
                {
                    continue;
                }
                if (Inventory.GetItemAt(i) == item) { return true; }
            }
            return false;
        }

        public bool HasEquippedItem(Identifier tagOrIdentifier, bool allowBroken = true, InvSlotType? slotType = null)
        {
            if (Inventory == null) { return false; }
            for (int i = 0; i < Inventory.Capacity; i++)
            {
                if (slotType.HasValue)
                {
                    if (!slotType.Value.HasFlag(Inventory.SlotTypes[i])) { continue; }
                }
                else if (Inventory.SlotTypes[i] == InvSlotType.Any) 
                { 
                    continue; 
                }
                var item = Inventory.GetItemAt(i);
                if (item == null) { continue; }
                if (!allowBroken && item.Condition <= 0.0f) { continue; }
                if (item.Prefab.Identifier == tagOrIdentifier || item.HasTag(tagOrIdentifier)) { return true; }
            }
            return false;
        }

        public Item GetEquippedItem(Identifier tagOrIdentifier = default, InvSlotType? slotType = null)
        {
            if (Inventory == null) { return null; }
            for (int i = 0; i < Inventory.Capacity; i++)
            {
                if (slotType.HasValue)
                {
                    if (!slotType.Value.HasFlag(Inventory.SlotTypes[i])) { continue; }
                }
                else if (Inventory.SlotTypes[i] == InvSlotType.Any)
                {
                    continue;
                }
                var item = Inventory.GetItemAt(i);
                if (item == null) { continue; }
                if (tagOrIdentifier.IsEmpty || item.Prefab.Identifier == tagOrIdentifier || item.HasTag(tagOrIdentifier)) 
                {
                    return item;
                }
            }
            return null;
        }
        
        public bool HasHandsFull(out (Item leftHandItem, Item rightHandItem) items)
        {
            var leftHandItem = GetEquippedItem(slotType: InvSlotType.LeftHand);
            var rightHandItem = GetEquippedItem(slotType: InvSlotType.RightHand);
            items = (leftHandItem, rightHandItem);
            bool handsFull = leftHandItem != null && rightHandItem != null;
            return handsFull;
        }
        
        public bool TryPutItem(Item item, IEnumerable<InvSlotType> allowedSlots) => Inventory.TryPutItem(item, user: this, allowedSlots);
        public bool TryPutItemInBag(Item item) => item != null && item.AllowedSlots.Contains(InvSlotType.Bag) && TryPutItem(item, CharacterInventory.BagSlot);
        public bool TryPutItemInAnySlot(Item item) => item != null && item.AllowedSlots.Contains(InvSlotType.Any) && TryPutItem(item, CharacterInventory.AnySlot);
        
        /// <summary>
        /// Attempts to unequip an item.
        /// First tries to put the item in any slot.
        /// If that fails, tries to put in the bag slot.
        /// If that too fails, drops the item.
        /// </summary>
        /// <returns>false only if the item is not equipped.</returns>
        public bool Unequip(Item item)
        {
            if (!HasEquippedItem(item)) { return false; }
            if (!item.IsInteractable(this)) { return false; }
            if (item.IsStuckInHandSlot) { return false; }
            if (!TryPutItemInAnySlot(item))
            {
                if (!TryPutItemInBag(item))
                {
                    item.Drop(this);
                }
            }
            return true;
        }

        public bool CanAccessInventory(Inventory inventory, CharacterInventory.AccessLevel accessLevel = CharacterInventory.AccessLevel.AllowBotsAndPets)
        {
            if (!CanInteract || inventory.Locked) { return false; }
            
            if (inventory.Owner is Character inventoryOwner)
            {
                return inventoryOwner.IsInventoryAccessibleTo(this, accessLevel) && (inventoryOwner == this || CanInteractWith(inventoryOwner));
            }
            
            if (inventory.Owner is Item item)
            {
                if (!CanInteractWith(item)) 
                {
                    //could be simplified with LINQ, but that'd require capturing variables which we shouldn't do in a method that's called as frequently as this
                    foreach (var linkedEntity in item.linkedTo)
                    {
                        if (linkedEntity is Item linkedItem && linkedItem.DisplaySideBySideWhenLinked && CanInteractWith(linkedItem)) { return true; }
                    }
                    return false; 
                }
                ItemContainer container = (inventory as ItemInventory)?.Container;
                if (container != null)
                {
                    if (!container.HasRequiredItems(this, addMessage: false)) { return false; }
                }
            }
            return true;
        }
        
        public bool CanBeHealedBy(Character character, bool checkFriendlyTeam = true) => 
            !character.IsClimbing && character.CanInteract && !character.HasLostAllHands &&
            UseHealthWindow && !DisableHealthWindow && 
            (!checkFriendlyTeam || IsFriendly(character) || CanBeDraggedBy(character)) && 
            character.CanInteractWith(this, 160f, false);
        
        /// <summary>
        /// Can the character be dragged, as in forcibly pulled around by another character? Note that this is not the same as grabbing them to heal or inspect them for stolen items.
        /// </summary>
        public bool CanBeDraggedBy(Character character)
        {
            if (!IsDraggable) { return false; }
            if (character == null || character.HasLostAllHands)
            {
                return false;
            }
            if (IsPet && character.IsOnFriendlyTeam(this))
            {
                //allow dragging friendly pets, except if they're in an aggressive state
                return AIController is not EnemyAIController { IsInAggressiveState: true };
            }
            return IsKnockedDownOrRagdolled || LockHands || (IsBot && (character.TeamID == TeamID || IsOptedInForFriendlyAccess(character)));
        }

        /// <summary>
        /// Has this character opted in to being treated like a member of the team by the given character, despite not being on the same team?
        /// Only applies to characters on a friendly team, never to e.g. hostile characters.
        /// </summary>
        public bool IsOptedInForFriendlyAccess(Character character) => GrantsFriendlyAccess && IsOnFriendlyTeam(character.TeamID);

        /// <summary>
        /// Is the inventory accessible to the character? Doesn't check if the character can actually interact with it (distance checks etc).
        /// </summary>
        public bool IsInventoryAccessibleTo(Character character, CharacterInventory.AccessLevel accessLevel = CharacterInventory.AccessLevel.AllowBotsAndPets)
        {
            if (Removed || Inventory == null) { return false; }
            if (!Inventory.AccessibleWhenAlive && !IsDead)
            {
                if (character == this)
                {
                    return Inventory.AccessibleByOwner;
                }
                return false;
            }
            if (character == this) { return true; }
            if (IsKnockedDownOrRagdolled || BothHandsDisabled) { return true; }
            return accessLevel switch
            {
                CharacterInventory.AccessLevel.OnlyIfIncapacitated => false,
                CharacterInventory.AccessLevel.AllowBotsAndPets => (IsBot && IsOnSameTeam()) || IsFriendlyPet() || IsOptedInForFriendlyAccess(character),
                CharacterInventory.AccessLevel.AllowFriendly => IsOnSameTeam() || IsFriendlyPet() || IsOptedInForFriendlyAccess(character),
                _ => throw new NotImplementedException()
            };

            bool IsOnSameTeam() => character.TeamID == teamID;
            bool IsFriendlyPet() => IsPet && character.IsFriendly(this);
        }
        
        private Stopwatch sw;
        private Stopwatch StopWatch => sw ??= new Stopwatch();
        private float _selectedItemPriority;
        private Item _foundItem;
        /// <summary>
        /// Finds the closest item seeking by identifiers or tags from the world.
        /// Ignores items that are outside or in another team's submarine or in a submarine that is not connected to this submarine.
        /// Also ignores non-interactable items and items that are taken by someone else.
        /// The method is run in steps for performance reasons. So you'll have to provide the reference to the itemIndex.
        /// Returns false while running and true when done.
        /// </summary>
        /// <param name="itemsToSearch">The list to go through, defaults to <see cref="Item.ItemList"/>. Use a narrower cached list (e.g. <see cref="Item.ContainerItems"/>) when possible, as the search only goes through a limited number of items per frame.</param>
        /// <param name="searchSubmarine">The sub to search items in (including its connected subs related to it). Defaults to the sub the character is on.</param>
        public bool FindItem(ref int itemIndex, out Item targetItem, IEnumerable<Identifier> identifiers = null, bool ignoreBroken = true, 
            IEnumerable<Item> ignoredItems = null, IEnumerable<Identifier> ignoredContainerIdentifiers = null, 
            Func<Item, bool> customPredicate = null, Func<Item, float> customPriorityFunction = null, float maxItemDistance = 10000, ISpatialEntity positionalReference = null,
            IReadOnlyList<Item> itemsToSearch = null, Submarine searchSubmarine = null)
        {
            itemsToSearch ??= Item.ItemList;
            searchSubmarine ??= Submarine;
            if (HumanAIController.DebugAI)
            {
                StopWatch.Restart();
            }
            if (itemIndex == 0)
            {
                _foundItem = null;
                _selectedItemPriority = 0;
            }
            int itemsPerFrame = IsOnPlayerTeam ? 100 : 10;
            int checkedItemCount = 0;
            for (int i = 0; i < itemsPerFrame && itemIndex < itemsToSearch.Count; i++, itemIndex++)
            {
                checkedItemCount++;
                var item = itemsToSearch[itemIndex];
                if (!item.IsInteractable(this)) { continue; }
                if (ignoredItems != null && ignoredItems.Contains(item)) { continue; }
                if (item.Submarine == null) { continue; }
                if (!IsAllowedToInteractWithItemsOnSub(item.Submarine)) { continue; }
                if (item.CurrentHull == null) { continue; }
                if (ignoreBroken && item.Condition <= 0) { continue; }
                if (searchSubmarine != null)
                {
                    if (!searchSubmarine.IsEntityFoundOnThisSub(item, true)) { continue; }
                }
                if (customPredicate != null && !customPredicate(item)) { continue; }
                if (identifiers != null && identifiers.None(id => item.Prefab.Identifier == id || item.HasTag(id))) { continue; }
                if (ignoredContainerIdentifiers != null && item.Container != null)
                {
                    if (ignoredContainerIdentifiers.Contains(item.ContainerIdentifier)) { continue; }
                }
                if (IsItemTakenBySomeoneElse(item)) { continue; }
                Entity rootInventoryOwner = item.GetRootInventoryOwner();
                if (rootInventoryOwner is Item ownerItem)
                {
                    if (!ownerItem.IsInteractable(this)) { continue; }
                }
                float itemPriority = customPriorityFunction != null ? customPriorityFunction(item) : 1;
                if (itemPriority <= 0) { continue; }
                Vector2 itemPos = (rootInventoryOwner ?? item).WorldPosition;
                Vector2 refPos = positionalReference != null ? positionalReference.WorldPosition : WorldPosition;
                float distanceFactor = AIObjective.GetDistanceFactor(refPos, itemPos, verticalDistanceMultiplier: 5, maxDistance: maxItemDistance, factorAtMaxDistance: 0);
                itemPriority *= distanceFactor;
                if (itemPriority > _selectedItemPriority)
                {
                    _selectedItemPriority = itemPriority;
                    _foundItem = item;
                }
            }
            targetItem = _foundItem;
            bool completed = itemIndex >= itemsToSearch.Count - 1;
            if (HumanAIController.DebugAI && checkedItemCount > 0 && targetItem != null && StopWatch.ElapsedMilliseconds > 1)
            {
                var msg = $"Went through {checkedItemCount} of total {itemsToSearch.Count} items. Found item {targetItem.Name} in {StopWatch.ElapsedMilliseconds} ms. Completed: {completed}";
                if (StopWatch.ElapsedMilliseconds > 5)
                {
                    DebugConsole.ThrowError(msg);
                }
                else
                {
                    // An occasional warning now and then can be ignored, but multiple at the same time might indicate a performance issue.
                    DebugConsole.AddWarning(msg);
                }
            }
            return completed;
        }

        public bool IsItemTakenBySomeoneElse(Item item) => item.FindParentInventory(i => i.Owner != this && i.Owner is Character owner && !owner.IsDead && !owner.Removed) != null;

        public bool CanInteractWith(Character c, float maxDist = MaxCharacterInteractionDistance, bool checkVisibility = true, bool skipDistanceCheck = false)
        {
            if (c == this || Removed || !c.Enabled || !c.CanBeSelected || c.InvisibleTimer > 0.0f) { return false; }
            if (!c.CharacterHealth.UseHealthWindow && !c.IsDraggable && (c.onCustomInteract == null || !c.AllowCustomInteract)) { return false; }

            if (!skipDistanceCheck)
            {
                maxDist = Math.Max(ConvertUnits.ToSimUnits(maxDist), c.AnimController.Collider.GetMaxExtent());
                if (Vector2.DistanceSquared(SimPosition, c.SimPosition) > maxDist * maxDist &&
                    Vector2.DistanceSquared(SimPosition, c.AnimController.MainLimb.SimPosition) > maxDist * maxDist) 
                { 
                    return false; 
                }
            }

            return !checkVisibility || CanSeeTarget(c);
        }

        public bool CanInteractWith(Item item, bool checkLinked = true)
        {
            return CanInteractWith(item, out _, checkLinked);
        }

        public bool CanInteractWith(Item item, out float distanceToItem, bool checkLinked, bool allowHiddenItems = false)
        {
            distanceToItem = -1.0f;

            bool hidden = item.IsHidden;
#if CLIENT
            if (Screen.Selected == GameMain.SubEditorScreen) { hidden = false; }
#endif
            Controller controller = item.GetComponent<Controller>();
            if (controller != null && IsAnySelectedItem(item) && controller.IsAttachedUser(this))
            {
                return true;
            }

            if (!allowHiddenItems && hidden) { return false; }
            if (!CanInteract || !item.IsInteractable(this, allowHiddenItems)) { return false; }

            if (item.ParentInventory != null)
            {
                return CanAccessInventory(item.ParentInventory);
            }

            Wire wire = item.GetComponent<Wire>();
            if (wire != null && item.GetComponent<ConnectionPanel>() == null)
            {
                //locked wires are never interactable
                if (wire.Locked) { return false; }
                if (wire.HiddenInGame && Screen.Selected == GameMain.GameScreen) { return false; }

                //wires are interactable if the character has selected an item the wire is connected to,
                //and it's disconnected from the other end
                if (wire.Connections[0]?.Item != null && SelectedItem == wire.Connections[0].Item)
                {
                    return wire.Connections[1] == null;
                }
                if (wire.Connections[1]?.Item != null && SelectedItem == wire.Connections[1].Item)
                {
                    return wire.Connections[0] == null;
                }
                if (SelectedItem?.GetComponent<ConnectionPanel>()?.DisconnectedWires.Contains(wire) ?? false)
                {
                    return wire.Connections[0] == null && wire.Connections[1] == null;
                }
            }

            if (checkLinked && item.DisplaySideBySideWhenLinked)
            {
                foreach (MapEntity linked in item.linkedTo)
                {
                    if (linked is Item linkedItem && 
                        //if the linked item is inside this container (a modder or sub builder doing smth really weird?)
                        //don't check it here because it'd lead to an infinite loop
                        linkedItem.ParentInventory?.Owner != item)
                    {
                        if (CanInteractWith(linkedItem, out float distToLinked, checkLinked: false))
                        {
                            distanceToItem = distToLinked;
                            return true;
                        }
                    }
                }
            }

            if (item.InteractDistance == 0.0f && !item.Prefab.Triggers.Any()) { return false; }

            Pickable pickableComponent = item.GetComponent<Pickable>();
            if (pickableComponent != null && pickableComponent.Picker != this && pickableComponent.Picker != null && !pickableComponent.Picker.IsDead) { return false; }

            if (SelectedItem?.GetComponent<RemoteController>()?.TargetItem == item) { return true; }
            //optimization: don't use HeldItems because it allocates memory and this method is executed very frequently
            var heldItem1 = Inventory?.GetItemInLimbSlot(InvSlotType.RightHand);
            if (heldItem1?.GetComponent<RemoteController>()?.TargetItem == item) { return true; }
            var heldItem2 = Inventory?.GetItemInLimbSlot(InvSlotType.LeftHand);
            if (heldItem2?.GetComponent<RemoteController>()?.TargetItem == item) { return true; }

            Vector2 characterDirection = Vector2.Transform(
                AnimController.RagdollParams.IsSpritesheetOrientationHorizontal ? -Vector2.UnitX : Vector2.UnitY, Matrix.CreateRotationZ(AnimController.Collider.Rotation));
           
            Vector2 upperBodyPosition = Position + (characterDirection * 20.0f);
            Vector2 lowerBodyPosition = Position - (characterDirection * 60.0f);

            if (Submarine != null)
            {
                upperBodyPosition += Submarine.Position;
                lowerBodyPosition += Submarine.Position;
            }

            bool insideTrigger = item.IsInsideTrigger(upperBodyPosition) || item.IsInsideTrigger(lowerBodyPosition);
            if (item.Prefab.Triggers.Length > 0 && !insideTrigger && item.Prefab.RequireBodyInsideTrigger) { return false; }

            Rectangle itemDisplayRect = new Rectangle(item.InteractionRect.X, item.InteractionRect.Y - item.InteractionRect.Height, item.InteractionRect.Width, item.InteractionRect.Height);

            // Get the point along the line between lowerBodyPosition and upperBodyPosition which is closest to the center of itemDisplayRect
            Vector2 playerDistanceCheckPosition =
                lowerBodyPosition.Y < upperBodyPosition.Y ?
                Vector2.Clamp(itemDisplayRect.Center.ToVector2(), lowerBodyPosition, upperBodyPosition) :
                Vector2.Clamp(itemDisplayRect.Center.ToVector2(), upperBodyPosition, lowerBodyPosition);

            // If playerDistanceCheckPosition is inside the itemDisplayRect then we consider the character to within 0 distance of the item
            if (itemDisplayRect.Contains(playerDistanceCheckPosition))
            {
                distanceToItem = 0.0f;
            }
            else
            {
                // Here we get the point on the itemDisplayRect which is closest to playerDistanceCheckPosition
                Vector2 rectIntersectionPoint = new Vector2(
                    MathHelper.Clamp(playerDistanceCheckPosition.X, itemDisplayRect.X, itemDisplayRect.Right),
                    MathHelper.Clamp(playerDistanceCheckPosition.Y, itemDisplayRect.Y, itemDisplayRect.Bottom));
                distanceToItem = Vector2.Distance(rectIntersectionPoint, playerDistanceCheckPosition);
            }

            float interactDistance = item.InteractDistance;
            if ((SelectedSecondaryItem != null || item.IsSecondaryItem) && AnimController is HumanoidAnimController c)
            {
                // Use a distance slightly shorter than the arms length to keep the character in a comfortable pose
                float armLength = 0.75f * ConvertUnits.ToDisplayUnits(c.ArmLength);
                interactDistance = Math.Min(interactDistance, armLength);
            }
            if (distanceToItem > interactDistance && item.InteractDistance > 0.0f) { return false; }

            Vector2 itemPosition = GetPosition(Submarine, item, item.SimPosition);

            if (SelectedSecondaryItem != null && !item.IsSecondaryItem)
            {
                //don't allow selecting another Controller if it'd try to turn the character in the opposite direction
                //(e.g. periscope that's facing the wrong way while sitting in a chair)
                if (controller != null && controller.Direction != 0 && controller.Direction != AnimController.Direction) { return false; }

                //if a Controller that controls the character's pose is selected, 
                //don't allow selecting items that are behind the character's back
                if (SelectedSecondaryItem.GetComponent<Controller>() is { ControlCharacterPose: true } selectedController)
                {
                    float threshold = ConvertUnits.ToSimUnits(cursorFollowMargin);
                    if (AnimController.Direction == Direction.Left && SimPosition.X + threshold < itemPosition.X) { return false; }
                    if (AnimController.Direction == Direction.Right && SimPosition.X - threshold > itemPosition.X) { return false; }
                }
            }

            //note that the distance to item should be set to 0 above if the character is within the item's bounding box
            bool closeEnoughToIgnoreVisibilityCheck = distanceToItem <= 0.1f;
            if (!item.Prefab.InteractThroughWalls && Screen.Selected != GameMain.SubEditorScreen && !insideTrigger && !closeEnoughToIgnoreVisibilityCheck)
            {
                var body = Submarine.CheckVisibility(SimPosition, itemPosition, ignoreLevel: true);
                bool itemCenterVisible = CanInteractWithItemThroughBody(body, item);

                if (!itemCenterVisible && item.Prefab.RequireCursorInsideTrigger)
                {
                    foreach (Rectangle trigger in item.Prefab.Triggers)
                    {
                        Rectangle transformTrigger = item.TransformTrigger(trigger, world: false);
                        
                        RectangleF simRect = new RectangleF(
                            x: ConvertUnits.ToSimUnits(transformTrigger.X),
                            y: ConvertUnits.ToSimUnits(transformTrigger.Y - transformTrigger.Height),
                            width: ConvertUnits.ToSimUnits(transformTrigger.Width),
                            height: ConvertUnits.ToSimUnits(transformTrigger.Height));

                        simRect.Location = GetPosition(Submarine, item, simRect.Location);
                        
                        Vector2 closest = ToolBox.GetClosestPointOnRectangle(simRect, SimPosition);
                        var triggerBody = Submarine.CheckVisibility(SimPosition, closest, ignoreLevel: true);

                        if (CanInteractWithItemThroughBody(triggerBody, item)) { return true; }
                    }
                }
                else
                {
                    return itemCenterVisible;
                }
            }

            return true;

            bool CanInteractWithItemThroughBody(Body body, Item item)
            {
                if (body is null) { return true; }

                var otherItem = body.UserData as Item ?? (body.UserData as ItemComponent)?.Item;

                if (otherItem == item || 
                    (body.UserData as ItemComponent)?.Item == item ||
                    Submarine.LastPickedFixture?.UserData as Item == item)
                {
                    // The body belongs to the item that we are interacting with, allow
                    return true;
                }

                if (otherItem?.GetComponent<Door>() is { IsOpen: true })
                {
                    // Allow interacting through open doors (e.g. duct blocks' colliders stay active despite being open)
                    return true;
                }

                if (otherItem?.GetComponent<SelectiveColliderComponent>() is SelectiveColliderComponent selectiveCollider &&
                    !selectiveCollider.ShouldBlockCharacter(this))
                {
                    // Allow interacting through selective colliders that allow this character to pass through
                    return true;
                }

                return false;
            }

            static Vector2 GetPosition(Submarine submarine, Item item, Vector2 simPosition)
            {
                Vector2 position = simPosition;

                Vector2 itemSubPos = item.Submarine?.SimPosition ?? Vector2.Zero;
                Vector2 subPos = submarine?.SimPosition ?? Vector2.Zero;

                if (submarine == null && item.Submarine != null)
                {
                    //character is outside, item inside
                    position += itemSubPos;
                }
                else if (submarine != null && item.Submarine == null)
                {
                    //character is inside, item outside
                    position -= subPos;
                }
                else if (submarine != item.Submarine && submarine != null)
                {
                    //character and the item are inside different subs
                    position += itemSubPos;
                    position -= subPos;
                }

                return position;
            }
        }

        /// <summary>
        /// Set an action that's invoked when another character interacts with this one.
        /// </summary>
        /// <param name="onCustomInteract">Action invoked when another character interacts with this one. T1 = this character, T2 = the interacting character</param>
        /// <param name="hudText">Displayed on the character when highlighted.</param>
        public void SetCustomInteract(Action<Character, Character> onCustomInteract, LocalizedString hudText)
        {
            this.onCustomInteract = onCustomInteract;
            CustomInteractHUDText = hudText;
        }
        
        public void SelectCharacter(Character character)
        {
            if (character == null || character == this) { return; }
            SelectedCharacter = character;
        }

        public void DeselectCharacter()
        {
            if (SelectedCharacter == null) { return; }
            if (!SelectedCharacter.AllowInput)
            {
                //we cannot reset the pull joints if the target is conscious (moving on its own),
                //that'd interfere with its animations
                SelectedCharacter.AnimController?.ResetPullJoints();
            }
            SelectedCharacter = null;
        }

        public void DoInteractionUpdate(float deltaTime, Vector2 mouseSimPos)
        {
            if (IsAIControlled) { return; }

            if (DisableInteract)
            {
                DisableInteract = false;
                return;
            }

            if (!CanInteract)
            {
                if (!IsAttachedToController())
                {
                    SelectedItem = null;
                }
                SelectedSecondaryItem = null;
                focusedItem = null;
                if (!AllowInput)
                {
                    FocusedCharacter = null;
                    if (SelectedCharacter != null) { DeselectCharacter(); }
                    return;
                }
            }

#if CLIENT
            if (IsLocalPlayer)
            {
                if (!IsMouseOnUI && (ViewTarget == null || ViewTarget == this) && !DisableFocusingOnEntities)
                {
                    if (findFocusedTimer <= 0.0f || Screen.Selected == GameMain.SubEditorScreen)
                    {
                        if (!PlayerInput.PrimaryMouseButtonHeld() || Barotrauma.Inventory.DraggingItemToWorld)
                        {
                            //don't allow focusing on anyone when the health window is open (avoids accidentally selecting someone when closing the window)
                            if (CharacterHealth.OpenHealthWindow != null)
                            {
                                FocusedCharacter = null;
                            }
                            else
                            {
                                FocusedCharacter = CanInteract || CanEat ? FindCharacterAtPosition(mouseSimPos) : null;
                                if (FocusedCharacter != null && !CanSeeTarget(FocusedCharacter)) { FocusedCharacter = null; }
                            }
                            float aimAssist = GameSettings.CurrentConfig.AimAssistAmount * (AnimController.InWater ? 1.5f : 1.0f);
                            if (HeldItems.Any(it => it?.GetComponent<Wire>()?.IsActive ?? false))
                            {
                                //disable aim assist when rewiring to make it harder to accidentally select items when adding wire nodes
                                aimAssist = 0.0f;
                            }
                            
                            UpdateInteractablesInRange();
                            
                            if (!ShowInteractionLabels) // show labels handles setting the focused item in CharacterHUD, so we can click on them boxes
                            {
                                focusedItem = CanInteract ? FindClosestItem(interactablesInRange, mouseSimPos, aimAssist) : null;
                            }
                            
                            if (focusedItem != null)
                            {
                                //pets' "play" interaction can interfere with interacting with items, so let's remove focus from the pet if the cursor is closer to a highlighted item
                                bool characterHasSpecialInteraction =
                                    FocusedCharacter != null &&
                                    (FocusedCharacter.IsPet || FocusedCharacter.CampaignInteractionType != CampaignMode.InteractionType.None);

                                if (focusedItem.CampaignInteractionType != CampaignMode.InteractionType.None ||
                                    characterHasSpecialInteraction && Vector2.DistanceSquared(focusedItem.SimPosition, mouseSimPos) < Vector2.DistanceSquared(FocusedCharacter.SimPosition, mouseSimPos))
                                {
                                    FocusedCharacter = null;
                                }
                            }
                            findFocusedTimer = 0.05f;
                        }
                        else
                        {
                            if (focusedItem != null && !CanInteractWith(focusedItem)) { focusedItem = null; }
                            if (FocusedCharacter != null && !CanInteractWith(FocusedCharacter)) { FocusedCharacter = null; }
                        }
                    }
                }
                else
                {
                    FocusedCharacter = null;
                    focusedItem = null;
                }
                findFocusedTimer -= deltaTime;
                DisableFocusingOnEntities = false;
            }
#endif
            var head = AnimController.GetLimb(LimbType.Head);
            bool headInWater = head == null ? 
                AnimController.InWater : 
                head.InWater;
            //climb ladders automatically when pressing up/down inside their trigger area
            Ladder currentLadder = SelectedSecondaryItem?.GetComponent<Ladder>();
            if ((SelectedSecondaryItem == null || currentLadder != null) &&
                !headInWater && Screen.Selected != GameMain.SubEditorScreen)
            {
                bool climbInput = IsKeyDown(InputType.Up) || IsKeyDown(InputType.Down);
                bool isControlled = Controlled == this;

                Ladder nearbyLadder = null;
                if (isControlled || climbInput)
                {
                    float minDist = float.PositiveInfinity;
                    foreach (Ladder ladder in Ladder.List)
                    {
                        if (ladder == currentLadder)
                        {
                            continue;
                        }
                        else if (currentLadder != null)
                        {
                            //only switch from ladder to another if the ladders are above the current ladders and pressing up, or vice versa
                            if (ladder.Item.WorldPosition.Y > currentLadder.Item.WorldPosition.Y != IsKeyDown(InputType.Up))
                            {
                                continue;
                            }
                        }

                        if (CanInteractWith(ladder.Item, out float dist, checkLinked: false) && dist < minDist)
                        {
                            minDist = dist;
                            nearbyLadder = ladder;
                            if (isControlled)
                            {
                                ladder.Item.IsHighlighted = true;
                            }
                            break;
                        }
                    }
                }

                if (nearbyLadder != null && climbInput)
                {
                    if (nearbyLadder.Select(this))
                    {
                        SelectedSecondaryItem = nearbyLadder.Item;
                    }
                }
            }

            bool selectInputSameAsDeselect = false;
#if CLIENT
            selectInputSameAsDeselect = GameSettings.CurrentConfig.KeyMap.Bindings[InputType.Select] == GameSettings.CurrentConfig.KeyMap.Bindings[InputType.Deselect];
#endif

            if (SelectedCharacter != null && (IsKeyHit(InputType.Grab) || IsKeyHit(InputType.Health))) //Let people use ladders and buttons and stuff when dragging chars
            {
                DeselectCharacter();
            }
            else if (FocusedCharacter != null && IsKeyHit(InputType.Grab) && FocusedCharacter.CanBeDraggedBy(this) && (CanInteract || FocusedCharacter.IsDead && CanEat))
            {
                SelectCharacter(FocusedCharacter);
            }
            else if (FocusedCharacter is { IsIncapacitated: false } && IsKeyHit(InputType.Use) && FocusedCharacter.IsPet && CanInteract)
            {
                (FocusedCharacter.AIController as EnemyAIController).PetBehavior.Play(this);
            }
            else if (FocusedCharacter != null && IsKeyHit(InputType.Health) && FocusedCharacter.CanBeHealedBy(this))
            {
                if (FocusedCharacter == SelectedCharacter)
                {
                    DeselectCharacter();
#if CLIENT
                    if (Controlled == this)
                    {
                        CharacterHealth.OpenHealthWindow = null;
                    }
#endif
                }
                else
                {
                    SelectCharacter(FocusedCharacter);
#if CLIENT
                    if (Controlled == this)
                    {
                        HealingCooldown.PutOnCooldown();
                        CharacterHealth.OpenHealthWindow = FocusedCharacter.CharacterHealth;
                    }
#elif SERVER
                    if (GameMain.Server?.ConnectedClients is { } clients)
                    {
                        foreach (Client c in clients)
                        {
                            if (c.Character != this) { continue; }

                            HealingCooldown.SetCooldown(c);
                            break;
                        }
                    }
#endif
                }
            }
            else if (FocusedCharacter != null && IsKeyHit(InputType.Use) && FocusedCharacter.onCustomInteract != null && FocusedCharacter.AllowCustomInteract)
            {
                FocusedCharacter.onCustomInteract(FocusedCharacter, this);
            }
            else if (IsKeyHit(InputType.Deselect) && SelectedItem != null && 
                (focusedItem == null || focusedItem == SelectedItem || !selectInputSameAsDeselect))
            {
                SelectedItem = null;
#if CLIENT
                CharacterHealth.OpenHealthWindow = null;
#endif
            }
            else if (IsKeyHit(InputType.Deselect) && SelectedSecondaryItem != null && SelectedSecondaryItem.GetComponent<Ladder>() == null &&
                (focusedItem == null || focusedItem == SelectedSecondaryItem || !selectInputSameAsDeselect))
            {
                ReleaseSecondaryItem();
#if CLIENT
                CharacterHealth.OpenHealthWindow = null;
#endif
            }
            else if (IsKeyHit(InputType.Health) && SelectedItem != null)
            {
                SelectedItem = null;
            }
            else if (focusedItem != null)
            {
#if CLIENT
                if (CharacterInventory.DraggingItemToWorld) { return; }
                if (selectInputSameAsDeselect)
                {
                    keys[(int)InputType.Deselect].Reset();
                }
#endif
                bool canInteract = focusedItem.TryInteract(this);
#if CLIENT
                if (Controlled == this)
                {
                    focusedItem.IsHighlighted = true;
                    if (canInteract)
                    {
                        CharacterHealth.OpenHealthWindow = null;
                    }
                }
#endif
            }            
        }

        /// <summary>
        /// <see cref="AnimController.UpdateAnimations(float)">Updates animations</see> on all enabled, non-frozen characters.
        /// </summary>
        public static void UpdateAnimAll(float deltaTime)
        {
            foreach (Character c in CharacterList)
            {
                if (!c.Enabled || c.AnimController.Frozen) { continue; }
                c.AnimController.UpdateAnimations(deltaTime);
            }
        }

        /// <summary>
        /// <see cref="AnimController.UpdateAnimationsAfterPhysicsStep(float)">Updates the animation logic that needs to run after the physics have ran</see> on all enabled, non-frozen characters.
        /// </summary>
        public static void UpdateAnimAllAfterPhysicsStep()
        {
            foreach (Character c in CharacterList)
            {
                if (!c.Enabled || c.AnimController.Frozen) { continue; }
                c.AnimController.UpdateAnimationsAfterPhysicsStep();
            }
        }

        public static void UpdateAll(float deltaTime, Camera cam)
        {
            if (GameMain.NetworkMember == null || !GameMain.NetworkMember.IsClient) // single player or server
            {
                foreach (Character c in CharacterList)
                {
                    // TODO: The logic below seems to be overly complicated and quite confusing
                    if (c is not AICharacter && !c.IsRemotePlayer) { continue; } // confusing -> what this line is intended for? local player? But that's handled below...
                    if (c.IsRemotePlayer)
                    {
                        // Let the client tell when to enable the character. If we force it enabled here, it may e.g. get killed while still loading a round.
                        continue;
                    }
                    if (c.IsLocalPlayer || (c.IsBot && !c.IsDead))
                    {
                        c.Enabled = true;
                    }
                    else if (c.KeepEnabledRegardlessOfDistanceFromPlayers)
                    {
                        c.Enabled = true;
                    }
                    else if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsServer) // mp server
                    {
                        //disable AI characters that are far away from all clients and the host's character and not controlled by anyone
                        float closestPlayerDist = c.GetDistanceToClosestPlayer();
                        if (closestPlayerDist > c.Params.DisableDistance)
                        {
                            c.Enabled = false;
                            if (c.IsDead && c.AIController is EnemyAIController)
                            {
                                Spawner?.AddEntityToRemoveQueue(c);
                            }
                        }
                        else if (closestPlayerDist < c.Params.DisableDistance * 0.9f)
                        {
                            c.Enabled = true;
                        }
                    }
                    else if (Submarine.MainSub != null) //single player
                    {
                        //disable AI characters that are far away from the sub and the controlled character
                        float distSqr = Vector2.DistanceSquared(Submarine.MainSub.WorldPosition, c.WorldPosition);
                        if (Controlled != null)
                        {
                            distSqr = Math.Min(distSqr, Vector2.DistanceSquared(Controlled.WorldPosition, c.WorldPosition));
                        }
                        else
                        {
                            distSqr = Math.Min(distSqr, Vector2.DistanceSquared(GameMain.GameScreen.Cam.GetPosition(), c.WorldPosition));
                        }

                        if (distSqr > MathUtils.Pow2(c.Params.DisableDistance))
                        {
                            c.Enabled = false;
                            if (c.IsDead && c.AIController is EnemyAIController)
                            {
                                Entity.Spawner?.AddEntityToRemoveQueue(c);
                            }
                        }
                        else if (distSqr < MathUtils.Pow2(c.Params.DisableDistance * 0.9f))
                        {
                            c.Enabled = true;
                        }
                    }
                }
            }

            foreach (Character character in CharacterList)
            {
                Debug.Assert(character is { Removed: false });
                character.Update(deltaTime, cam);
            }
        }

        public virtual void Update(float deltaTime, Camera cam)
        {
            UpdateProjSpecific(deltaTime, cam);

            if (TextChatVolume > 0)
            {
                TextChatVolume -= 0.2f * deltaTime;
            }

            if (InvisibleTimer > 0.0f)
            {
                if (Controlled == null || Controlled == this || (Controlled.CharacterHealth.GetAffliction("psychosis")?.Strength ?? 0.0f) <= 0.0f)
                {
                    InvisibleTimer = Math.Min(InvisibleTimer, 1.0f);
                }
                InvisibleTimer -= deltaTime;
            }

            if (ForceDisableTargetingTimer > 0.0f)
            {
                ForceDisableTargetingTimer -= deltaTime;
            }

            KnockbackCooldownTimer -= deltaTime;

            if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsClient && this == Controlled && !isSynced) { return; }

            UpdateDespawn(deltaTime);

            if (!Enabled) { return; }

            if (Level.Loaded != null)
            {
                if (WorldPosition.Y < Level.MaxEntityDepth ||
                    (Submarine != null && Submarine.WorldPosition.Y < Level.MaxEntityDepth))
                {
                    Enabled = false;
                    Kill(CauseOfDeathType.Pressure, null);
                    return;
                }
            }

            ApplyStatusEffects(ActionType.Always, deltaTime);

            PreviousHull = CurrentHull;
            CurrentHull = Hull.FindHull(WorldPosition, CurrentHull, useWorldCoordinates: true);

            obstructVisionAmount = Math.Max(obstructVisionAmount - deltaTime, 0.0f);

            if (Inventory != null && Vector2.DistanceSquared(lastInventoryItemSetTransformPosition, Position) > 0.1f)
            {
                //do not check for duplicates: this is code is called very frequently, and duplicates don't matter here,
                //so it's better just to avoid the relatively expensive duplicate check
                foreach (Item item in Inventory.GetAllItems(checkForDuplicates: false))
                {
                    if (item.body == null || item.body.Enabled) { continue; }
                    item.SetTransform(SimPosition, 0.0f, forceSubmarine: Submarine);
                }
                lastInventoryItemSetTransformPosition = Position;
            }

            HideFace = false;
            IgnoreMeleeWeapons = false;

            UpdateSightRange(deltaTime);
            UpdateSoundRange(deltaTime);

            UpdateAttackers(deltaTime);

            //use a for loop instead of foreach because talents can unlock other talents via StatusEffectAction (see #17328)
            //this way we'll just add them to the end of the list without causing a collection was modified exception
            for (int i = 0; i < characterTalents.Count; i++)
            {
                characterTalents[i].UpdateTalent(deltaTime);
            }

            if (IsDead) { return; }

            if (GameMain.NetworkMember != null)
            {
                UpdateNetInput();
            }
            else
            {
                AnimController.Frozen = false;
            }

            DisableImpactDamageTimer -= deltaTime;

            if (!speechImpedimentSet)
            {
                //if no statuseffect or anything else has set a speech impediment, allow speaking normally
                speechImpediment = 0.0f;
            }
            speechImpedimentSet = false;

            if (NeedsAir)
            {
                //implode if not protected from pressure, and either outside or in a high-pressure hull
                if (!IsProtectedFromPressure && (AnimController.CurrentHull == null || AnimController.CurrentHull.LethalPressure >= 80.0f))
                {
                    if (PressureTimer > CharacterHealth.PressureKillDelay * 0.1f)
                    {
                        //after a brief delay, start doing increasing amounts of organ damage
                        CharacterHealth.ApplyAffliction(
                            targetLimb: AnimController.MainLimb, 
                            new Affliction(AfflictionPrefab.OrganDamage, PressureTimer / 10.0f * deltaTime));
                    }

                    if (CharacterHealth.PressureKillDelay <= 0.0f)
                    {
                        PressureTimer = 100.0f;
                    }
                    else
                    {
                        PressureTimer += ((AnimController.CurrentHull == null) ?
                            100.0f : AnimController.CurrentHull.LethalPressure) / CharacterHealth.PressureKillDelay * deltaTime;
                    }

                    if (PressureTimer >= 100.0f)
                    {
                        if (Controlled == this) { cam.Zoom = 5.0f; }
                        if (GameMain.NetworkMember == null || !GameMain.NetworkMember.IsClient)
                        {
                            Implode();
                            if (IsDead) { return; }
                        }
                    }
                }
                else
                {
                    PressureTimer = 0.0f;
                }
            }
            else if ((GameMain.NetworkMember == null || !GameMain.NetworkMember.IsClient) && !IsProtectedFromPressure)
            {
                float realWorldDepth = Level.Loaded?.GetRealWorldDepth(WorldPosition.Y) ?? 0.0f;
                if (PressureProtection < realWorldDepth && realWorldDepth > CharacterHealth.CrushDepth)
                {
                    //implode if below crush depth, and either outside or in a high-pressure hull                
                    if (AnimController.CurrentHull == null || AnimController.CurrentHull.LethalPressure >= 80.0f)
                    {
                        Implode();
                        if (IsDead) { return; }
                    }
                }
            }

            ApplyStatusEffects(AnimController.InWater ? ActionType.InWater : ActionType.NotInWater, deltaTime);
            ApplyStatusEffects(ActionType.OnActive, deltaTime);

            //wait 0.1 seconds so status effects that continuously set InDetectable to true can keep the character InDetectable
            if (aiTarget != null && Timing.TotalTime > aiTarget.InDetectableSetTime + 0.1f)
            {
                aiTarget.InDetectable = false;
            }

            UpdateControlled(deltaTime, cam);

            //Health effects
            if (NeedsOxygen)
            {
                UpdateOxygen(deltaTime);
            }

            CalculateHealthMultiplier();
            CharacterHealth.Update(deltaTime);

            if (IsIncapacitated)
            {
                Stun = Math.Max(5.0f, Stun);
                AnimController.ResetPullJoints();
                SelectedItem = SelectedSecondaryItem = null;
                return;
            }

            UpdateAIChatMessages(deltaTime);

            bool wasRagdolled = IsRagdolled;
            if (IsForceRagdolled)
            {
                IsRagdolled = IsForceRagdolled;
            }
            else if (this != Controlled)
            {
                wasRagdolled = IsRagdolled;
                IsRagdolled = IsKeyDown(InputType.Ragdoll);
                if (IsRagdolled && !IsPlayer && GameMain.NetworkMember is not { IsClient: true })
                {
                    ClearInput(InputType.Ragdoll);
                }
            }
            else
            {
                bool tooFastToUnragdoll = bodyMovingTooFast(AnimController.Collider) || bodyMovingTooFast(AnimController.MainLimb.body);
                bool bodyMovingTooFast(PhysicsBody body)
                {
                    return
                        body.LinearVelocity.LengthSquared() > 8.0f * 8.0f ||
                        //falling down counts as going too fast
                        (!InWater && body.LinearVelocity.Y < -5.0f);
                }
                if (ragdollingLockTimer > 0.0f)
                {
                    ragdollingLockTimer -= deltaTime;
                }
                else if (!tooFastToUnragdoll)
                {
                    IsRagdolled = IsKeyDown(InputType.Ragdoll); //Handle this here instead of Control because we can stop being ragdolled ourselves
                    if (wasRagdolled != IsRagdolled && !AnimController.IsHangingWithRope)
                    {
                        ragdollingLockTimer = 0.2f;
                    }
                }
                SetInput(InputType.Ragdoll, false, IsRagdolled);
            }
            if (!wasRagdolled && IsRagdolled && !AnimController.IsHangingWithRope)
            {
                CheckTalents(AbilityEffectType.OnRagdoll);
            }            

            lowPassMultiplier = MathHelper.Lerp(lowPassMultiplier, 1.0f, 0.1f);

            if (IsRagdolled || !CanMove)
            {
                if (AnimController is HumanoidAnimController humanAnimController) 
                { 
                    humanAnimController.Crouching = false; 
                }
                //ragdolling manually makes the character go through platforms
                //EXCEPT if the character is controlled by the server (i.e. remote player or bot),
                //in that case the server decides whether platforms should be ignored or not
                bool isControlledByRemotelyByServer = GameMain.NetworkMember is { IsClient: true } && IsRemotelyControlled;
                if (IsRagdolled && 
                    !isControlledByRemotelyByServer)
                { 
                    AnimController.IgnorePlatforms = true; 
                }
                AnimController.ResetPullJoints();

                // Prevent us from detaching from the controller if we are attached to it OR detach if we
                // manually ragdoll, in this case it should be similar to us deselecting the controller
                if (!IsAttachedToController() || 
                    (IsKeyDown(InputType.Ragdoll)
                    // Let only the server do this check since the Ragdoll input for other clients is set to be held
                    // for stunned characters even if a character isn't manually ragdolling
                    && (GameMain.NetworkMember == null || GameMain.NetworkMember is { IsServer: true } )))
                {
                    SelectedItem = null;
                }

                SelectedSecondaryItem = null;
                SelectedCharacter = null;
                return;
            }

            //AI and control stuff

            Control(deltaTime, cam);
            
            if (IsRemotePlayer)
            {
                Vector2 mouseSimPos = ConvertUnits.ToSimUnits(cursorPosition);
                DoInteractionUpdate(deltaTime, mouseSimPos);
            }

            if (MustDeselect(SelectedItem))
            {
                SelectedItem = null;
            }
            if (MustDeselect(SelectedSecondaryItem))
            {
                ReleaseSecondaryItem();
            }

            if (!IsDead) { LockHands = false; }

            bool MustDeselect(Item item)
            {
                if (item == null) { return false; }

                // Prevent creatures from deselecting the controller if they are attached to it
                if (IsAIControlled && !CanInteract && IsAttachedToController())
                {
                    return false;
                }

                if (!CanInteractWith(item)) { return true; }
                bool hasSelectableComponent = false;
                foreach (var component in item.Components)
                {
                    //the "selectability" of an item can change e.g. if the player unequips another item that's required to access it
                    if (component.CanBeSelected && component.HasRequiredItems(this, addMessage: false))
                    {
                        hasSelectableComponent = true;
                        break;
                    }
                }
                return !hasSelectableComponent;
            }
        }

        partial void UpdateControlled(float deltaTime, Camera cam);

        partial void UpdateProjSpecific(float deltaTime, Camera cam);

        partial void SetOrderProjSpecific(Order order);


        public void AddAttacker(Character character, float damage)
        {
            Attacker attacker = lastAttackers.FirstOrDefault(a => a.Character == character);
            if (attacker != null)
            {
                lastAttackers.Remove(attacker);
            }
            else
            {
                attacker = new Attacker { Character = character };
            }

            if (lastAttackers.Count > maxLastAttackerCount)
            {
                lastAttackers.RemoveRange(0, lastAttackers.Count - maxLastAttackerCount);
            }

            attacker.Damage += damage;
            lastAttackers.Add(attacker);
        }

        public void ForgiveAttacker(Character character)
        {
            int index;
            if ((index = lastAttackers.FindIndex(a => a.Character == character)) >= 0)
            {
                lastAttackers.RemoveAt(index);
            }
        }

        public float GetDamageDoneByAttacker(Character otherCharacter)
        {
            if (otherCharacter == null) { return 0; }
            float dmg = 0;
            Attacker attacker = LastAttackers.LastOrDefault(a => a.Character == otherCharacter);
            if (attacker != null)
            {
                dmg = attacker.Damage;
            }
            return dmg;
        }

        private void UpdateAttackers(float deltaTime)
        {
            //slowly forget about damage done by attackers
            foreach (Attacker enemy in LastAttackers)
            {
                float cumulativeDamage = enemy.Damage;
                if (cumulativeDamage > 0)
                {
                    float reduction = deltaTime;
                    if (cumulativeDamage < 2)
                    {
                        // If the damage is very low, let's not forget so quickly, or we can't cumulate the damage from repair tools (high frequency, low damage)
                        reduction *= 0.5f;
                    }
                    enemy.Damage = Math.Max(0.0f, enemy.Damage - reduction);
                }
            }
        }

        private void UpdateOxygen(float deltaTime)
        {
            if (NeedsAir)
            {
                if (Timing.TotalTime > pressureProtectionLastSet + 0.1)
                {
                    pressureProtection = 0.0f;
                }
            }
            if (NeedsWater)
            {
                float waterAvailable = 100;
                if (!AnimController.InWater && CurrentHull != null)
                {
                    waterAvailable = CurrentHull.WaterPercentage;
                }
                OxygenAvailable += MathHelper.Clamp(waterAvailable - oxygenAvailable, -deltaTime * 50.0f, deltaTime * 50.0f);
            }
            else
            {
                float hullAvailableOxygen = 0.0f;
                if (!AnimController.HeadInWater && AnimController.CurrentHull != null)
                {
                    //don't decrease the amount of oxygen in the hull if the character has more oxygen available than the hull
                    //(i.e. if the character has some external source of oxygen)
                    if (OxygenAvailable * 0.98f < AnimController.CurrentHull.OxygenPercentage && UseHullOxygen)
                    {
                        AnimController.CurrentHull.Oxygen -= Hull.OxygenConsumptionSpeed * deltaTime;
                    }
                    hullAvailableOxygen = AnimController.CurrentHull.OxygenPercentage;

                }
                OxygenAvailable += MathHelper.Clamp(hullAvailableOxygen - oxygenAvailable, -deltaTime * 50.0f, deltaTime * 50.0f);
            }
            UseHullOxygen = true;
        }

        /// <summary>
        /// How far the character is from the closest human player (including spectators)
        /// </summary>
        protected float GetDistanceToClosestPlayer()
        {
            return (float)Math.Sqrt(GetDistanceSqrToClosestPlayer());
        }

        /// <summary>
        /// How far the character is from the closest human player (including spectators)
        /// </summary>
        protected float GetDistanceSqrToClosestPlayer()
        {
            float distSqr = float.MaxValue;
            foreach (Character otherCharacter in CharacterList)
            {
                if (otherCharacter == this || !otherCharacter.IsRemotePlayer) { continue; }
                distSqr = Math.Min(distSqr, Vector2.DistanceSquared(otherCharacter.WorldPosition, WorldPosition));
                if (otherCharacter.ViewTarget != null)
                {
                    distSqr = Math.Min(distSqr, Vector2.DistanceSquared(otherCharacter.ViewTarget.WorldPosition, WorldPosition));
                }
            }
#if SERVER
            for (int i = 0; i < GameMain.Server.ConnectedClients.Count; i++)
            {
                var spectatePos = GameMain.Server.ConnectedClients[i].SpectatePos;
                if (spectatePos != null)
                {
                    distSqr = Math.Min(distSqr, Vector2.DistanceSquared(spectatePos.Value, WorldPosition));
                }
            }
#else
            if (this == Controlled) { return 0.0f; }
            if (controlled != null)
            {
                distSqr = Math.Min(distSqr, Vector2.DistanceSquared(Controlled.WorldPosition, WorldPosition));
            }
            distSqr = Math.Min(distSqr, Vector2.DistanceSquared(GameMain.GameScreen.Cam.Position, WorldPosition));
#endif
            return distSqr;
        }

        public float GetDistanceToClosestLimb(Vector2 simPos)
        {
            float closestDist = float.MaxValue;
            foreach (Limb limb in AnimController.Limbs)
            {
                if (limb.IsSevered) { continue; }
                float dist = Vector2.Distance(simPos, limb.SimPosition);
                dist -= limb.body.GetMaxExtent();
                closestDist = Math.Min(closestDist, dist);
                if (closestDist <= 0.0f) { return 0.0f; }
            }
            return closestDist;
        }

        private float despawnTimer;
        private void UpdateDespawn(float deltaTime, bool createNetworkEvents = true)
        {
            if (!EnableDespawn) { return; }

            //clients don't despawn characters unless the server says so
            if (GameMain.NetworkMember != null && !GameMain.NetworkMember.IsServer) { return; }

            if (!IsDead || (CauseOfDeath?.Type == CauseOfDeathType.Disconnected && GameMain.GameSession?.Campaign != null)) { return; }

            if (SelectedBy != null)
            {
                despawnTimer = 0.0f;
                return;
            }

            float despawnDelay = GameSettings.CurrentConfig.CorpseDespawnDelay;
            float despawnPriority = 1.0f;
            if (GameMain.GameSession?.GameMode is PvPMode &&
                GameMain.NetworkMember?.RespawnManager != null)
            {
                //simpler despawning logic in PvP modes with respawning: just a short timer
                despawnDelay = GameSettings.CurrentConfig.CorpseDespawnDelayPvP;
            }
            else
            {
                int subCorpseCount = 0;
                if (Submarine != null)
                {
                    subCorpseCount = CharacterList.Count(c => c.IsDead && c.Submarine == Submarine);
                    if (subCorpseCount < GameSettings.CurrentConfig.CorpsesPerSubDespawnThreshold) { return; }
                }

                if (subCorpseCount > GameSettings.CurrentConfig.CorpsesPerSubDespawnThreshold)
                {
                    //despawn faster if there are lots of corpses in the sub (twice as many as the threshold -> despawn twice as fast)
                    despawnPriority += (subCorpseCount - GameSettings.CurrentConfig.CorpsesPerSubDespawnThreshold) / (float)GameSettings.CurrentConfig.CorpsesPerSubDespawnThreshold;
                }

                float distToClosestPlayer = GetDistanceToClosestPlayer();
                if (distToClosestPlayer > Params.DisableDistance)
                {
                    //despawn in 1 minute if very far from all human players
                    despawnTimer = Math.Max(despawnTimer, despawnDelay - 60.0f);
                }

                if (AIController is EnemyAIController)
                {
                    //enemies despawn faster
                    despawnPriority *= 2.0f;
                }
            }
            
            despawnTimer += deltaTime * despawnPriority;
            if (despawnTimer < despawnDelay) { return; }

            Despawn();
        }

        /// <param name="force">Should the character be forced to despawn even if <see cref="EnableDespawn"/> is false?</param>
        private void Despawn(bool createNetworkEvents = true, bool force = false)
        {
            if (!force)
            {
                if (!EnableDespawn) { return; }
            }

            Identifier despawnContainerId =
                IsHuman ?
                Tags.DespawnContainer :
                Params.DespawnContainer;

            //don't spawn duffel bags in PvP modes that include respawning, because it can lead to a ton of accumulated items in the sub/outpost
            bool pvpWithRespawning = GameMain.GameSession?.GameMode is PvPMode && GameMain.NetworkMember?.RespawnManager != null;
            if (!despawnContainerId.IsEmpty && !pvpWithRespawning && 
                //don't duffelbag disconnected character's items (the items should disappear with the character, and reappear if they rejoin later)
                CauseOfDeath?.Type != CauseOfDeathType.Disconnected)
            {
                var containerPrefab =
                    MapEntityPrefab.FindByIdentifier(despawnContainerId) as ItemPrefab ??
                    ItemPrefab.Prefabs.Find(me => me?.Tags != null && me.Tags.Contains(despawnContainerId)) ??
                    (MapEntityPrefab.FindByIdentifier("metalcrate".ToIdentifier()) as ItemPrefab);
                if (containerPrefab == null)
                {
                    DebugConsole.NewMessage($"Could not spawn a container for a despawned character's items. No item with the tag \"{despawnContainerId}\" or the identifier \"metalcrate\" found.", Color.Red);
                }
                else
                {
                    Spawner?.AddItemToSpawnQueue(containerPrefab, WorldPosition, onSpawned: onItemContainerSpawned);
                }

                void onItemContainerSpawned(Item item)
                {
                    if (Inventory == null) { return; }

                    item.UpdateTransform();                
                    item.AddTag("name:" + Name);
                    if (info?.Job != null) { item.AddTag($"job:{info.Job.Name}"); }

                    var itemContainer = item?.GetComponent<ItemContainer>();
                    if (itemContainer == null) { return; }

                    //unequipping genetic materials normally destroys it in GeneticMaterial.Update, let's do that manually here
                    var geneticMaterials = Inventory.FindAllItems(it => it.GetComponent<GeneticMaterial>() != null, recursive: true);
                    foreach (var geneticMaterial in geneticMaterials)
                    {
                        geneticMaterial.ApplyStatusEffects(ActionType.OnSevered, 1.0f, this);
                    }

                    foreach (Item inventoryItem in Inventory.AllItemsMod)
                    {
                        if (!itemContainer.Inventory.TryPutItem(inventoryItem, user: null, createNetworkEvent: createNetworkEvents))
                        {
                            //if the item couldn't be put inside the despawn container, just drop it
                            inventoryItem.Drop(dropper: this, createNetworkEvent: createNetworkEvents);
                        }
                    }
                    //this needs to happen after the items have been dropped (we can no longer sync dropping the items if the character has been removed)
                    Spawner.AddEntityToRemoveQueue(this);
                }
            }
            else
            {
#if SERVER
                if (CauseOfDeath?.Type == CauseOfDeathType.Disconnected)
                {
                    if (GameMain.GameSession?.GameMode is MultiPlayerCampaign mpCampaign)
                    {
                        //refresh campaign data so the disconnected player gets to keep the items that were in their inventory
                        mpCampaign.RefreshCharacterCampaignData(this, refreshHealthData: false);
                    }
                }
#endif
                Spawner.AddEntityToRemoveQueue(this);
            }
        }

        /// <param name="force">Should the character be forced to despawn even if <see cref="EnableDespawn"/> is false?</param>
        public void DespawnNow(bool createNetworkEvents = true, bool force = false)
        {
            Despawn(createNetworkEvents, force);
            //update twice: first to spawn the duffel bag and move the items into it, then to remove the character
            for (int i = 0; i < 2; i++)
            {
                Spawner.Update(createNetworkEvents);
            }
        }

        public static void RemoveByPrefab(CharacterPrefab prefab)
        {
            if (CharacterList == null) { return; }
            List<Character> list = new List<Character>(CharacterList);
            foreach (Character character in list)
            {
                if (character.Prefab == prefab)
                {
                    character.Remove();
                }
            }
        }

        private readonly float maxAIRange = 20000;
        private readonly float aiTargetChangeSpeed = 5;

        private void UpdateSightRange(float deltaTime)
        {
            if (aiTarget == null) { return; }
            float minRange = Math.Clamp((float)Math.Sqrt(Mass) * Visibility, 250, 1000);
            float massFactor = (float)Math.Sqrt(Mass / 20);
            float targetRange = Math.Min(minRange + massFactor * AnimController.Collider.LinearVelocity.Length() * 2 * Visibility, maxAIRange);
            targetRange *= 1.0f + GetStatValue(StatTypes.SightRangeMultiplier);
            float newRange = MathHelper.SmoothStep(aiTarget.SightRange, targetRange, deltaTime * aiTargetChangeSpeed);
            if (!float.IsNaN(newRange))
            {
                aiTarget.SightRange = newRange;
            }            
        }

        private void UpdateSoundRange(float deltaTime)
        {
            const float textChatVolumeMultiplier = 0.5f;
            const float voiceChatVolumeMultiplier = 1.5f;

            if (aiTarget == null) { return; }
            if (IsDead)
            {
                aiTarget.SoundRange = 0;
            }
            else
            {
                float massFactor = (float)Math.Sqrt(Mass / 10);
                float targetRange = Math.Min(massFactor * AnimController.Collider.LinearVelocity.Length() * 2 * Noise, maxAIRange);
                float speechImpedimentMultiplier = 1.0f - SpeechImpediment / 100.0f;
                if (TextChatVolume > 0)
                {
                    targetRange = Math.Max(targetRange, TextChatVolume * textChatVolumeMultiplier * ChatMessage.SpeakRange * speechImpedimentMultiplier);
                }
                
                if (IsPlayer)
                {
                    float voipAmplitude = 0.0f;
#if SERVER
                    foreach (var c in GameMain.Server.ConnectedClients)
                    {
                        if (c.Character != this) { continue; }
                        voipAmplitude = c.VoipServerDecoder.Amplitude;
                        break;
                    }
#elif CLIENT && DEBUG
                    if (Controlled == this && GameMain.Client != null)
                    {
                        voipAmplitude = GameMain.Client.DebugServerVoipAmplitude;
                    }
#endif
                    targetRange = Math.Max(targetRange, voipAmplitude * voiceChatVolumeMultiplier * ChatMessage.SpeakRange * speechImpedimentMultiplier);
                }
                
                targetRange *= 1.0f + GetStatValue(StatTypes.SoundRangeMultiplier);
                targetRange = Math.Min(targetRange, maxAIRange);
                
                float newRange = MathHelper.SmoothStep(aiTarget.SoundRange, targetRange, deltaTime * aiTargetChangeSpeed);
                if (!float.IsNaN(newRange))
                {
                    aiTarget.SoundRange = newRange;
                }
            }
        }

        public bool CanHearCharacter(Character speaker)
        {
            if (speaker == null || speaker.SpeechImpediment > 100.0f) { return false; }
            if (speaker == this) { return true; }
            ChatMessageType messageType = ChatMessage.CanUseRadio(speaker) && ChatMessage.CanUseRadio(this) ?
                ChatMessageType.Radio : 
                ChatMessageType.Default;
            return !string.IsNullOrEmpty(ChatMessage.ApplyDistanceEffect("message", messageType, speaker, this));
        }

        /// <param name="force">Force an order to be set for the character, bypassing hearing checks</param>
        public void SetOrder(Order order, bool isNewOrder, bool speak = true, bool force = false)
        {
            var orderGiver = order?.OrderGiver;
            //set the character order only if the character is close enough to hear the message
            if (!force && orderGiver != null && !CanHearCharacter(orderGiver)) { return; }

            if (!order.IsOptionValid(order.Option)) { return; }

            if (order != null)
            {
                if (order.AutoDismiss)
                {
                    switch (order.Category)
                    {
                        case OrderCategory.Operate when order.TargetEntity != null:
                            // If there's another character operating the same device, make them dismiss themself
                            foreach (var character in CharacterList)
                            {
                                if (character == this) { continue; }
                                if (character.TeamID != TeamID) { continue; }
                                if (character.AIController is not HumanAIController) { continue; }
                                if (!HumanAIController.IsActive(character)) { continue; }
                                if (character.Info == null) { continue; }
                                foreach (var currentOrder in character.CurrentOrders)
                                {
                                    if (currentOrder == null) { continue; }
                                    if (currentOrder.Category != OrderCategory.Operate) { continue; }
                                    if (currentOrder.Identifier != order.Identifier) { continue; }
                                    if (currentOrder.TargetEntity != order.TargetEntity) { continue; }
                                    if (!currentOrder.AutoDismiss) { continue; }
                                    character.SetOrder(currentOrder.GetDismissal(), isNewOrder, speak: speak, force: force);
                                    break;
                                }
                            }
                            break;
                        case OrderCategory.Movement:
                            // If there character has another movement order, dismiss that order
                            Order orderToReplace = null;
                            if (CurrentOrders != null)
                            {
                                foreach (var currentOrder in CurrentOrders)
                                {
                                    if (currentOrder == null) { continue; }
                                    if (currentOrder.Category != OrderCategory.Movement) { continue; }
                                    orderToReplace = currentOrder;
                                    break;
                                }
                            }
                            if (orderToReplace is { AutoDismiss: true })
                            {
                                SetOrder(orderToReplace.GetDismissal(), isNewOrder, speak: speak, force: force);
                            }
                            break;
                    }
                }
            }

            // Prevent adding duplicate orders
            RemoveDuplicateOrders(order);
            AddCurrentOrder(order);

            if (orderGiver != null && order.Identifier != "dismissed" && isNewOrder)
            {
                var abilityOrderedCharacter = new AbilityOrderedCharacter(this);
                orderGiver.CheckTalents(AbilityEffectType.OnGiveOrder, abilityOrderedCharacter);

                if (order.OrderGiver.LastOrderedCharacter != this)
                {
                    order.OrderGiver.SecondLastOrderedCharacter = order.OrderGiver.LastOrderedCharacter;
                    order.OrderGiver.LastOrderedCharacter = this;
                }
            }

            if (AIController is HumanAIController humanAI)
            {
                humanAI.SetOrder(order, speak);
            }
            SetOrderProjSpecific(order);
        }

        private void AddCurrentOrder(Order newOrder)
        {
            if (CurrentOrders == null) { return; }
            if (newOrder == null || newOrder.Identifier == "dismissed")
            {
                if (newOrder.Option != Identifier.Empty)
                {
                    if (CurrentOrders.Any(o => o.MatchesDismissedOrder(newOrder.Option)))
                    {
                        var dismissedOrderInfo = CurrentOrders.First(o => o.MatchesDismissedOrder(newOrder.Option));
                        int dismissedOrderPriority = dismissedOrderInfo.ManualPriority;
                        CurrentOrders.Remove(dismissedOrderInfo);
                        for (int i = 0; i < CurrentOrders.Count; i++)
                        {
                            var orderInfo = CurrentOrders[i];
                            if (orderInfo.ManualPriority < dismissedOrderPriority)
                            {
                                CurrentOrders[i] = orderInfo.WithManualPriority(orderInfo.ManualPriority + 1);
                            }
                        }
                    }
                }
                else
                {
                    CurrentOrders.Clear();
                }
            }
            else
            {
                for (int i = 0; i < CurrentOrders.Count; i++)
                {
                    var orderInfo = CurrentOrders[i];
                    if (orderInfo.ManualPriority <= newOrder.ManualPriority)
                    {
                        CurrentOrders[i] = orderInfo.WithManualPriority(orderInfo.ManualPriority - 1);
                    }
                }
                CurrentOrders.RemoveAll(order => order.ManualPriority <= 0);
                CurrentOrders.Add(newOrder);
                // Sort the current orders so the one with the highest priority comes first
                CurrentOrders.Sort((x, y) => y.ManualPriority.CompareTo(x.ManualPriority));
            }
        }

        private void RemoveDuplicateOrders(Order order)
        {
            if (CurrentOrders == null) { return; }
            int? priorityOfRemoved = null;
            for (int i = CurrentOrders.Count - 1; i >= 0; i--)
            {
                var orderInfo = CurrentOrders[i];
                if (order.Identifier == orderInfo.Identifier)
                {
                    priorityOfRemoved = orderInfo.ManualPriority;
                    CurrentOrders.RemoveAt(i);
                    break;
                }
            }

            if (!priorityOfRemoved.HasValue) { return; }

            for (int i = 0; i < CurrentOrders.Count; i++)
            {
                var orderInfo = CurrentOrders[i];
                if (orderInfo.ManualPriority < priorityOfRemoved.Value)
                {
                    CurrentOrders[i] = orderInfo.WithManualPriority(orderInfo.ManualPriority + 1);
                }
            }

            CurrentOrders.RemoveAll(o => o.ManualPriority <= 0);
            // Sort the current orders so the one with the highest priority comes first
            CurrentOrders.Sort((x, y) => y.ManualPriority.CompareTo(x.ManualPriority));
        }

        public Order GetCurrentOrderWithTopPriority()
        {
            return GetCurrentOrder(orderInfo =>
            {
                if (orderInfo == null) { return false; }
                if (orderInfo.Identifier == "dismissed") { return false; }
                if (orderInfo.ManualPriority < 1) { return false; }
                return true;
            });
        }

        public Order GetCurrentOrder(Order order)
        {
            return GetCurrentOrder(orderInfo =>
            {
                return orderInfo.MatchesOrder(order);
            });
        }

        private Order GetCurrentOrder(Func<Order, bool> predicate)
        {
            if (CurrentOrders != null && CurrentOrders.Any(predicate))
            {
                return CurrentOrders.First(predicate);
            }
            else
            {
                return null;
            }
        }

        private readonly List<AIChatMessage> aiChatMessageQueue = new List<AIChatMessage>();

        //key = identifier, value = time the message was sent
        private readonly Dictionary<Identifier, float> prevAiChatMessages = new Dictionary<Identifier, float>();

        public void DisableLine(Identifier identifier)
        {
            if (identifier != Identifier.Empty)
            {
                prevAiChatMessages[identifier] = (float)Timing.TotalTime;
            }
        }

        public void DisableLine(string identifier)
        {
            DisableLine(identifier.ToIdentifier());
        }

        public void Speak(string message, ChatMessageType? messageType = null, float delay = 0.0f, Identifier identifier = default, float minDurationBetweenSimilar = 0.0f)
        {
            if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsClient) { return; }
            if (string.IsNullOrEmpty(message)) { return; }

            if (SpeechImpediment >= 100.0f) { return; }

            if (prevAiChatMessages.ContainsKey(identifier) && 
                prevAiChatMessages[identifier] < Timing.TotalTime - minDurationBetweenSimilar) 
            { 
                prevAiChatMessages.Remove(identifier);                 
            }
            
            if (minDurationBetweenSimilar > 0)
            {
                if (identifier == Identifier.Empty)
                {
#if DEBUG
                    // TODO: This is stupid. We shouldn't allow passing minDurationBetweenSimilar without an identifier in the first place, but need to think how to refactor this.
                    DebugConsole.AddWarning($"Called Character.Speak() with minDurationBetweenSimilar but didn't define the identifier! Cannot compare with the old messages. The message will be sent each time the function is called.");
                    Debugger.Break();
#endif
                }
                else if (aiChatMessageQueue.Any(m => m.Identifier == identifier) || prevAiChatMessages.ContainsKey(identifier))
                {
                    //already sent a similar message a moment ago
                    return;
                }   
            }
            
            aiChatMessageQueue.Add(new AIChatMessage(message, messageType, identifier, delay));
        }

#if CLIENT
        public void SendSinglePlayerMessage(AIChatMessage message, bool canUseRadio, WifiComponent radio)
        {
            if (message.MessageType == null)
            {
                message.MessageType = canUseRadio ? ChatMessageType.Radio : ChatMessageType.Default;
            }
            if (GameMain.GameSession?.CrewManager is { IsSinglePlayer: true } crewManager)
            {
                string modifiedMessage = ChatMessage.ApplyDistanceEffect(message.Message, message.MessageType.Value, this, Controlled);
                if (!string.IsNullOrEmpty(modifiedMessage))
                {
                    crewManager.AddSinglePlayerChatMessage(Name, modifiedMessage, message.MessageType.Value, this);
                }
                if (canUseRadio)
                {
                    Signal s = new Signal(modifiedMessage, sender: this, source: radio.Item);
                    radio.TransmitSignal(s, sentFromChat: true);
                }
            }
            ShowSpeechBubble(ChatMessage.MessageColor[(int)message.MessageType.Value], message.Message);
        }
#endif

        private void UpdateAIChatMessages(float deltaTime)
        {
            if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsClient) { return; }

            List<AIChatMessage> sentMessages = new List<AIChatMessage>();
            foreach (AIChatMessage message in aiChatMessageQueue)
            {
                message.SendDelay -= deltaTime;
                if (message.SendDelay > 0.0f) { continue; }

                bool canUseRadio = ChatMessage.CanUseRadio(this, out WifiComponent radio);
                if (message.MessageType == null)
                {
                    message.MessageType = canUseRadio ? ChatMessageType.Radio : ChatMessageType.Default;
                }
#if CLIENT
                SendSinglePlayerMessage(message, canUseRadio, radio);
#endif
#if SERVER
                if (GameMain.Server != null && message.MessageType != ChatMessageType.Order)
                {
                    GameMain.Server.SendChatMessage(message.Message, message.MessageType.Value, null, this);
                }
#endif
                sentMessages.Add(message);
            }

            foreach (AIChatMessage sent in sentMessages)
            {
                sent.SendTime = Timing.TotalTime;
                aiChatMessageQueue.Remove(sent);
                if (sent.Identifier != Identifier.Empty)
                {
                    prevAiChatMessages[sent.Identifier] = (float)sent.SendTime;
                }
            }

            if (prevAiChatMessages.Count > 100)
            {
                HashSet<Identifier> toRemove = new HashSet<Identifier>();
                foreach (KeyValuePair<Identifier,float> prevMessage in prevAiChatMessages)
                {
                    if (prevMessage.Value < Timing.TotalTime - 60.0f)
                    {
                        toRemove.Add(prevMessage.Key);
                    }
                }
                foreach (Identifier identifier in toRemove)
                {
                    prevAiChatMessages.Remove(identifier);
                }
            }
        }

        public void ForceSay(LocalizedString messageToSay, bool sayInRadio, ForceSayOptions options = ForceSayOptions.None, bool ignoreSpeechImpediments = false, float delay = 0.0f, Client ignoredClient = null)
        {
            if (messageToSay.IsNullOrEmpty() || IsDead)
            {
                return;
            }

            if (!ignoreSpeechImpediments && SpeechImpediment >= 100.0f)
            {
                return;
            }

            messageToSay = ISpeakable.ParseMessage(messageToSay, options);

            ChatMessageType messageType = ChatMessageType.Default;
            bool canUseRadio = ChatMessage.CanUseRadio(this, out WifiComponent radio);
            if (canUseRadio && sayInRadio)
            {
                messageType = ChatMessageType.Radio;
            }

            CoroutineManager.Invoke(() =>
            {
#if SERVER
                GameMain.Server?.SendChatMessage(messageToSay.Value, messageType, senderClient: null, this, ignoreClient: ignoredClient);
#elif CLIENT
                // no need to create the message when playing as a client, the server will send it to us
                if (GameMain.Client == null)
                {
                    AIChatMessage message = new AIChatMessage(messageToSay.Value, messageType);
                    SendSinglePlayerMessage(message, canUseRadio, radio);
                }
#endif
            }, delay);
        }

        public void SetAllDamage(float damageAmount, float bleedingDamageAmount, float burnDamageAmount)
        {
            CharacterHealth.SetAllDamage(damageAmount, bleedingDamageAmount, burnDamageAmount);
        }

        public AttackResult AddDamage(Character attacker, Vector2 worldPosition, Attack attack, Vector2 impulseDirection, float deltaTime, bool playSound = true)
        {
            return ApplyAttack(attacker, worldPosition, attack, deltaTime, impulseDirection, playSound);
        }

        /// <summary>
        /// Apply the specified attack to this character. If the targetLimb is not specified, the limb closest to worldPosition will receive the damage.
        /// </summary>
        public AttackResult ApplyAttack(Character attacker, Vector2 worldPosition, Attack attack, float deltaTime, Vector2 impulseDirection, bool playSound = false, Limb targetLimb = null, float penetration = 0f)
        {
            if (Removed)
            {
                string errorMsg = "Tried to apply an attack to a removed character ([name]).\n" + Environment.StackTrace.CleanupStackTrace();
                DebugConsole.ThrowError(errorMsg.Replace("[name]", Name));
                GameAnalyticsManager.AddErrorEventOnce("Character.ApplyAttack:RemovedCharacter", GameAnalyticsManager.ErrorSeverity.Error, errorMsg.Replace("[name]", SpeciesName.Value));
                return new AttackResult();
            }

            Limb limbHit = targetLimb;

            // TODO: should we apply deltatime only on TargetForce, not TargetImpulse? Changing this would have implications on many existing monster attacks, so all the monsters would have to be tested and possibly readjusted.
            // Should be (attack.TargetImpulse + attack.TargetForce * deltaTime) * attack.ImpactMultiplier?
            float impulseMagnitude = (attack.TargetImpulse + attack.TargetForce) * attack.ImpactMultiplier * deltaTime;

            Vector2 attackImpulse = Vector2.Zero;
            if (Math.Abs(impulseMagnitude) > 0.0f)
            {
                impulseDirection = impulseDirection.LengthSquared() > 0.0001f ?
                    Vector2.Normalize(impulseDirection) :
                    Vector2.UnitX;
                attackImpulse = impulseDirection * impulseMagnitude;
            }

            AbilityAttackData attackData = new AbilityAttackData(attack, this, attacker);
            IEnumerable<Affliction> attackAfflictions;
            if (attackData.Afflictions != null)
            {
                attackAfflictions = attackData.Afflictions.Union(attack.Afflictions.Keys);
            }
            else
            {
                attackAfflictions = attack.Afflictions.Keys;
            }
            
            float damageMultiplier = attack.DamageMultiplier * attackData.DamageMultiplier;
            
            var attackResult = targetLimb == null ?
                AddDamage(worldPosition, attackAfflictions, attack.Stun, playSound, attackImpulse, out limbHit, attacker, damageMultiplier) :
                DamageLimb(worldPosition, targetLimb, attackAfflictions, attack.Stun, playSound, attackImpulse, attacker, damageMultiplier, penetration: penetration + attackData.AddedPenetration, shouldImplode: attackData.ShouldImplode);

            if (attacker != null)
            {
                var abilityAttackResult = new AbilityAttackResult(attackResult);
                attacker.CheckTalents(AbilityEffectType.OnAttackResult, abilityAttackResult);
                CheckTalents(AbilityEffectType.OnAttackedResult, abilityAttackResult);
            }

            if (limbHit == null) { return new AttackResult(); }
            Vector2 forceWorld = (attack.TargetImpulseWorld + attack.TargetForceWorld) * attack.ImpactMultiplier;
            if (attacker != null)
            {
                forceWorld.X *= attacker.AnimController.Dir;
            }
            limbHit.body?.ApplyLinearImpulse(forceWorld * deltaTime, maxVelocity: NetConfig.MaxPhysicsBodyVelocity);
            var mainLimb = limbHit.character.AnimController.MainLimb;
            if (limbHit != mainLimb)
            {
                // Always add force to mainlimb
                mainLimb.body?.ApplyLinearImpulse(forceWorld * deltaTime, maxVelocity: NetConfig.MaxPhysicsBodyVelocity);
            }
#if SERVER
            if (attacker is Character attackingCharacter && attackingCharacter.AIController == null)
            {
                StringBuilder sb = new StringBuilder();
                sb.Append(GameServer.CharacterLogName(this) + " attacked by " + GameServer.CharacterLogName(attackingCharacter) + ".");
                if (attackResult.Afflictions != null)
                {
                    foreach (Affliction affliction in attackResult.Afflictions)
                    {
                        if (Math.Abs(affliction.Strength) <= 0.1f) { continue;}
                        sb.Append($" {affliction.Prefab.Name}: {affliction.Strength.ToString("0.0")}");
                    }
                }
                GameServer.Log(sb.ToString(), ServerLog.MessageType.Attack);            
            }
#endif
            // Don't allow beheading for monster attacks, because it happens too frequently (crawlers/tigerthreshers etc attacking each other -> they will most often target to the head)
            TrySeverLimbJointsByDamage(limbHit, attack.SeverLimbsProbability, attackResult, allowBeheading: attacker == null || attacker.IsHuman || attacker.IsPlayer, attacker: attacker);

            return attackResult;
        }

        /// <summary>
        /// Attempts to sever the limb as a side effect of the damage dealt by an attack.
        /// The damage compared against the min severance damage takes into account the resistances provided by afflictions and talents,
        /// which aren't included in <see cref="AttackResult.Damage"/>.
        /// </summary>
        /// <param name="damageMultiplier">Multiplier applied to the damage after resistances (e.g. to convert damage per frame to damage per second).</param>
        public bool TrySeverLimbJointsByDamage(Limb targetLimb, float severLimbsProbability, AttackResult attackResult, bool allowBeheading, Character attacker = null, float damageMultiplier = 1.0f)
        {
            float damage = attackResult.Damage;
            if (damage > 0.0f)
            {
                damage = CharacterHealth.GetDamageAfterResistances(attackResult, targetLimb.type);
                //the attack did damage, but all of it was resisted -> no severance
                //(0 damage would otherwise bypass the min severance damage check in TrySeverLimbJoints)
                if (damage > 0.0f) 
                { 
                    return TrySeverLimbJoints(targetLimb, severLimbsProbability, damage * damageMultiplier, allowBeheading, causedByDamage: true, attacker: attacker);
                }
            }
            return false;
        }

        /// <param name="causedByDamage">
        /// Is the severance caused by damage (attacks, explosions, status effects that sever as a side effect of the damage they deal),
        /// as opposed to a deliberate severing requested by a SeverLimb/BreakLimb status effect element (amputations, afflictions, scripted events etc)?
        /// <br /><br />
        /// Note that only damage is scaled by the joint's <see cref="RagdollParams.JointParams.SeveranceProbabilityModifier"/>,
        /// but severing while alive still always requires the joint's <see cref="RagdollParams.JointParams.CanBeSeveredAlive"/> to be true.
        /// </param>
        /// <returns>True if the limb was severed successfully. False if it was already severed or the severing failed for whatever reason.</returns>
        public bool TrySeverLimbJoints(Limb targetLimb, float severLimbsProbability, float damage, bool allowBeheading, bool causedByDamage = true, Character attacker = null)
        {
            if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsClient) { return false; }
#if DEBUG
            if (targetLimb.character != this)
            {
                DebugConsole.ThrowError($"{Name} is attempting to sever joints of {targetLimb.character.Name}!");
                return false;
            }
#endif
            //Can't sever limbs from godmoded characters
            //And exception to this are things such as console commands, replacing a limb with a prosthesis, and reading severance data from the server - those call AnimController.SeverLimbJoint directly and bypass this check
            if (GodMode) { return false; }

            float minSeveranceDamage = Vitality < 0 && targetLimb.Params.MinSeveranceDamageBelowZeroVitality >= 0 ?
                targetLimb.Params.MinSeveranceDamageBelowZeroVitality : targetLimb.Params.MinSeveranceDamage;

            if (damage > 0 && damage < minSeveranceDamage) { return false; }
            if (!IsDead)
            {
                if (!allowBeheading && targetLimb.type == LimbType.Head) { return false; }
                if (!targetLimb.CanBeSeveredAlive && !targetLimb.IsAmputable) { return false; }
            }
            bool wasSevered = false;
            float random = Rand.Value();
            List<Limb> connectedLimbsFurtherFromTargetLimb = null;
            foreach (LimbJoint joint in targetLimb.GetConnectedJoints(ignoreSeverance: true))
            {
                if (!joint.CanBeSevered || joint.IsSevered) { continue; }
                if (!IsDead && !joint.Params.CanBeSeveredAlive) { continue; }
                // Limb A is where we start creating the joint and LimbB is where the joint ends.
                // Normally the joints have been created starting from the body, in which case we'd want to use LimbB e.g. to severe a hand when it's hit.
                // But heads are a different case, because many characters have been created so that the head is first and then comes the rest of the body.
                // If this is the case, we'll have to use LimbA to decapitate the creature when it's hit on the head. Otherwise decapitation could happen only when we hit the body, not the head.
                var referenceLimb = targetLimb.type == LimbType.Head && targetLimb.Params.ID == 0 ? joint.LimbA : joint.LimbB;
                if (referenceLimb != targetLimb) { continue; }
                float probability = severLimbsProbability;
                if (!IsDead)
                {
                    //only search for the connected limbs if they haven't been searched yet
                    connectedLimbsFurtherFromTargetLimb ??= AnimController.GetConnectedLimbsFurtherFromMainLimb(targetLimb);
                    //don't allow severing if any of the further limbs can't be severed
                    //(e.g. can't sever some waist-like limb the legs are connected to if severing the legs while alive is disallowed)
                    foreach (Limb furtherLimb in connectedLimbsFurtherFromTargetLimb)
                    {
                        // The list includes the target limb itself, whose severability was already checked above
                        if (furtherLimb == targetLimb) { continue; }
                        if (!furtherLimb.CanBeSeveredAlive) { return false; }
                        if (!allowBeheading && furtherLimb.type == LimbType.Head) { return false; }
                    }
                    if (causedByDamage)
                    {
                        probability *= joint.Params.SeveranceProbabilityModifier;
                    }
                }
                if (probability <= 0) { continue; }
                if (random > probability) { continue; }
                if (attacker != null)
                {
                    if (statusEffects.TryGetValue(ActionType.OnSevered, out var statusEffectList))
                    {
                        foreach (var statusEffect in statusEffectList)
                        {
                            statusEffect.SetUser(attacker);
                        }
                    }
                    if (targetLimb.StatusEffects.TryGetValue(ActionType.OnSevered, out var limbStatusEffectList))
                    {
                        foreach (var statusEffect in limbStatusEffectList)
                        {
                            statusEffect.SetUser(attacker);
                        }
                    }
                }
                bool severed = AnimController.SeverLimbJoint(joint, showHints: true);
                if (!wasSevered)
                {
                    wasSevered = severed;
                }
                if (severed)
                {
                    Limb otherLimb = joint.LimbA == targetLimb ? joint.LimbB : joint.LimbA;
                    otherLimb.body.ApplyLinearImpulse(targetLimb.LinearVelocity * targetLimb.Mass, maxVelocity: NetConfig.MaxPhysicsBodyVelocity * 0.5f);
                }
            }
            if (wasSevered && targetLimb.character.AIController is EnemyAIController enemyAI)
            {
                enemyAI.ReevaluateAttacks();
            }
            return wasSevered;
        }

        public AttackResult AddDamage(Vector2 worldPosition, IEnumerable<Affliction> afflictions, float stun, bool playSound, Vector2? attackImpulse = null, Character attacker = null, float damageMultiplier = 1f, bool ignoreFriendlyFireRestrictions = false)
        {
            return AddDamage(worldPosition, afflictions, stun, playSound, attackImpulse ?? Vector2.Zero, out _, attacker, damageMultiplier: damageMultiplier, ignoreFriendlyFireRestrictions: ignoreFriendlyFireRestrictions);
        }

        public AttackResult AddDamage(Vector2 worldPosition, IEnumerable<Affliction> afflictions, float stun, bool playSound, Vector2 attackImpulse, out Limb hitLimb, Character attacker = null, float damageMultiplier = 1, bool ignoreFriendlyFireRestrictions = false)
        {
            hitLimb = null;

            if (Removed) { return new AttackResult(); }

            float closestDistance = 0.0f;
            foreach (Limb limb in AnimController.Limbs)
            {
                float distance = Vector2.DistanceSquared(worldPosition, limb.WorldPosition);
                if (hitLimb == null || distance < closestDistance)
                {
                    hitLimb = limb;
                    closestDistance = distance;
                }
            }

            return DamageLimb(worldPosition, hitLimb, afflictions, stun, playSound, attackImpulse, attacker, damageMultiplier, ignoreFriendlyFireRestrictions: ignoreFriendlyFireRestrictions);
        }

        public void RecordKill(Character target)
        {
            var abilityCharacterKill = new AbilityCharacterKill(target, this);
            foreach (Character attackerCrewmember in GetFriendlyCrew(this))
            {
                attackerCrewmember.CheckTalents(AbilityEffectType.OnCrewKillCharacter, abilityCharacterKill);
            }
            CheckTalents(AbilityEffectType.OnKillCharacter, abilityCharacterKill);

            if (!IsOnPlayerTeam) { return; }
            CreatureMetrics.RecordKill(target.SpeciesName);
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="recalculateVitality">Set false as an optimization only when you manually call <see cref="CharacterHealth.RecalculateVitality"/>. Only applies to limb specific afflictions.</param>
        /// <param name="ignoreFriendlyFireRestrictions">Apply the afflictions even if the attacker is on the same team and friendly fire is disabled (e.g. amputations).</param>
        public AttackResult DamageLimb(Vector2 worldPosition, Limb hitLimb, IEnumerable<Affliction> afflictions, float stun, bool playSound, Vector2 attackImpulse, Character attacker = null, float damageMultiplier = 1, bool allowStacking = true, float penetration = 0f, bool shouldImplode = false, bool ignoreDamageOverlay = false, bool recalculateVitality = true, bool ignoreFriendlyFireRestrictions = false)
        {
            if (Removed) { return new AttackResult(); }

            SetStun(stun);

            if (!ignoreFriendlyFireRestrictions &&
                attacker != null && attacker != this &&
                attacker.IsOnPlayerTeam &&
                GameMain.NetworkMember != null && 
                !GameMain.NetworkMember.ServerSettings.AllowFriendlyFire)
            {
                if (attacker.TeamID == TeamID) 
                {
                    if (afflictions.None(a => a.Prefab.IsBuff)) { return new AttackResult(); }
                }
            }

            Vector2 dir = hitLimb.WorldPosition - worldPosition;
            if (attackImpulse.LengthSquared() > 0.0f)
            {
                Vector2 diff = dir;
                if (diff == Vector2.Zero) { diff = Rand.Vector(1.0f); }
                Vector2 hitPos = hitLimb.SimPosition + ConvertUnits.ToSimUnits(diff);
                hitLimb.body?.ApplyLinearImpulse(attackImpulse, hitPos, maxVelocity: NetConfig.MaxPhysicsBodyVelocity * 0.5f);
                var mainLimb = hitLimb.character.AnimController.MainLimb;
                if (hitLimb != mainLimb)
                {
                    // Always add force to mainlimb
                    mainLimb.body?.ApplyLinearImpulse(attackImpulse, hitPos, maxVelocity: NetConfig.MaxPhysicsBodyVelocity);
                }
            }
            bool wasDead = IsDead;
            Vector2 simPos = hitLimb.SimPosition + ConvertUnits.ToSimUnits(dir);
            AttackResult attackResult = hitLimb.AddDamage(simPos, afflictions, playSound, damageMultiplier: damageMultiplier, penetration: penetration, attacker: attacker);
            CharacterHealth.ApplyDamage(hitLimb, attackResult, allowStacking, recalculateVitality);
            if (shouldImplode)
            {
                // Only used by assistant's True Potential talent. Has to run here in order to properly give kill credit when it activates.
                Implode();
            }

            if (attacker != this)
            {
                if (GameMain.GameSession is { } gameSession)
                {
                    foreach (var mission in gameSession.Missions)
                    {
                        mission.CharacterAttacked(this, attacker, attackResult);
                    }
                }
                bool wasDamageOverlayVisible = CharacterHealth.ShowDamageOverlay;
                if (ignoreDamageOverlay)
                {
                    // Temporarily ignore damage overlay (husk transition damage)
                    CharacterHealth.ShowDamageOverlay = false;
                }
                OnAttacked?.Invoke(attacker, attackResult);
                OnAttackedProjSpecific(attacker, attackResult, stun);
                // Reset damage overlay
                CharacterHealth.ShowDamageOverlay = wasDamageOverlayVisible;
                if (!wasDead)
                {
                    TryAdjustAttackerSkill(attacker, attackResult);
                }
            }
            if (attackResult.Damage > 0)
            {
                LastDamage = attackResult;
                LastDamageTime = Timing.TotalTime;
                if (attacker != null && attacker != this && !attacker.Removed)
                {
                    AddAttacker(attacker, attackResult.Damage);
                    if (IsOnPlayerTeam)
                    {
                        CreatureMetrics.AddEncounter(attacker.SpeciesName);
                    }
                    if (attacker.IsOnPlayerTeam)
                    {
                        CreatureMetrics.AddEncounter(SpeciesName);
                    }
                }
                ApplyStatusEffects(ActionType.OnDamaged, 1.0f);
                hitLimb.ApplyStatusEffects(ActionType.OnDamaged, 1.0f);
            }
#if CLIENT
            if (Params.UseBossHealthBar && Controlled != null && Controlled.teamID == attacker?.teamID)
            {
                CharacterHUD.ShowBossHealthBar(this, attackResult.Damage);
            }
#endif
            return attackResult;
        }

        partial void OnAttackedProjSpecific(Character attacker, AttackResult attackResult, float stun);

        /// <summary>
        /// Changes the karma of <paramref name="source"/> as if they had affected this character, without doing any actual damage or healing.
        /// If the change is negative (= a penalty), the character is treated as having been attacked by the source: AI characters react to it based on the "virtual" damage.
        /// Used for afflictions that become harmful (or beneficial) only after they've been applied (see <see cref="AfflictionPrefab.FlatKarmaChangeThreshold"/>).
        /// </summary>
        /// <param name="karmaChange">Negative = penalty, positive = reward (same sign convention as <see cref="AfflictionPrefab.KarmaChangeOnApplied"/>)</param>
        public void ApplyKarmaChangeFromSource(Character source, float karmaChange)
        {
            if (source == null || source == this || source.Removed) { return; }
            if (MathUtils.NearlyEqual(karmaChange, 0.0f)) { return; }
            //AI reactions and karma are handled by the server
            if (GameMain.NetworkMember is { IsClient: true }) { return; }

            //negative karma change = positive "virtual damage"
            float virtualDamage = -karmaChange;
            if (virtualDamage > 0.0f)
            {
                AttackResult attackResult = AttackResult.FromKarmaPenalty(virtualDamage);
                OnAttacked?.Invoke(source, attackResult);
            }
#if SERVER
            //negative damage is treated as healing by the karma manager (= karma increase)
            GameMain.Server?.KarmaManager?.OnCharacterHealthChanged(this, source, damage: virtualDamage, stun: 0.0f);
#endif
        }

        public void TryAdjustAttackerSkill(Character attacker, AttackResult attackResult)
        {
            if (attacker == null) { return; }
            if (!attacker.IsOnPlayerTeam) { return; }
            bool isEnemy = AIController is EnemyAIController || TeamID != attacker.TeamID;
            if (!isEnemy) { return; }
            float weaponDamage = 0;
            float medicalDamage = 0;
            foreach (var affliction in attackResult.Afflictions)
            {
                if (affliction.Prefab.IsBuff) { continue; }
                if (Params.IsMachine && !affliction.Prefab.AffectMachines) { continue; }
                if (Params.Health.ImmunityIdentifiers.Contains(affliction.Identifier)) { continue; }
                if (affliction.Prefab.AfflictionType == AfflictionPrefab.PoisonType || affliction.Prefab.AfflictionType == AfflictionPrefab.ParalysisType)
                {
                    if (!Params.Health.PoisonImmunity)
                    {
                        float relativeVitality = MaxVitality / 100f;
                        // Undo the applied modifiers to get the base value. Poison damage is multiplied by max vitality when it's applied.
                        float dmg = affliction.Strength;
                        if (relativeVitality > 0)
                        {
                            dmg /= relativeVitality;
                        }
                        if (PoisonVulnerability > 0)
                        {
                            dmg /= PoisonVulnerability;
                        }
                        float strength = MaxVitality;
                        if (Params.AI != null)
                        {
                            strength = Params.AI.CombatStrength;
                        }
                        // Adjust the skill gain by the strength of the target. Combat strength >= 1000 gives 2x bonus, combat strength < 333 less than 1x.
                        float vitalityFactor = MathHelper.Lerp(0.5f, 2f, MathUtils.InverseLerp(0, 1000, strength));
                        dmg *= vitalityFactor;
                        medicalDamage += dmg * affliction.Prefab.MedicalSkillGain;
                    }
                }
                else
                {
                    medicalDamage += affliction.GetVitalityDecrease(null) * affliction.Prefab.MedicalSkillGain;
                }
                weaponDamage += affliction.GetVitalityDecrease(null) * affliction.Prefab.WeaponsSkillGain;
            }
            if (medicalDamage > 0)
            {
                IncreaseSkillLevel(Tags.MedicalSkill, medicalDamage);
            }
            if (weaponDamage > 0)
            {
                IncreaseSkillLevel(Tags.WeaponsSkill, weaponDamage);
            }

            void IncreaseSkillLevel(Identifier skill, float damage)
            {
                attacker.Info?.ApplySkillGain(skill, damage * SkillSettings.Current.SkillIncreasePerHostileDamage, false, 1f);
            }
        }

        public void TryAdjustHealerSkill(Character healer, float healthChange = 0, Affliction affliction = null)
        {
            if (healer == null) { return; }
            bool isEnemy = AIController is EnemyAIController || TeamID != healer.TeamID;
            if (isEnemy) { return; }
            float medicalGain = healthChange;
            if (affliction?.Prefab is { IsBuff: true } && (!Params.IsMachine || affliction.Prefab.AffectMachines))
            {
                medicalGain += affliction.Strength * affliction.Prefab.MedicalSkillGain;
            }
            if (medicalGain > 0)
            {
                healer.Info?.ApplySkillGain(Tags.MedicalItem, medicalGain * SkillSettings.Current.SkillIncreasePerFriendlyHealed);
            }
        }
        
        public bool IsKnockedDownOrRagdolled => (IsRagdolled && !AnimController.IsHangingWithRope) || IsKnockedDown;
        
        /// <summary>
        /// Is the character knocked down regardless whether the technical state is dead, unconcious, paralyzed, or stunned. 
        /// With stunning, the parameter uses a one-second delay before the character is treated as knocked down. The purpose of this is to ignore minor stunning. If you don't want to to ignore any stun, use the Stun property.
        /// </summary>
        public bool IsKnockedDown => CharacterHealth.StunTimer > 1.0f || IsIncapacitated;

        public void SetStun(float newStun, bool allowStunDecrease = false, bool isNetworkMessage = false)
        {
            if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsClient && !isNetworkMessage) { return; }
            if (Screen.Selected != GameMain.GameScreen) { return; }
            //don't allow stunning for less than one frame
            //fixes monsters/enemies that take some minuscule amount of stun from a weapon still being noticeable affected by the stun, 
            //because even a one-frame stun briefly disables the animations and makes the character stop
            if (newStun < Timing.Step && Stun <= 0.0f) { return; }
            if (GodMode)
            { 
                CharacterHealth.Stun = 0;
                return;
            }
            if (newStun > 0 && Params.Health.StunImmunity)
            {
                if (EmpVulnerability <= 0 || CharacterHealth.GetAfflictionStrengthByType(AfflictionPrefab.EMPType, allowLimbAfflictions: false) <= 0)
                {
                    return;
                }
            }
            
            // apply pvp stun resistance to humans (reduce stun amount via resist multiplier)
            if (newStun > 0 && GameMain.NetworkMember is { } networkMember && GameMain.GameSession?.GameMode is PvPMode && IsHuman)
            {
                newStun = Math.Max(0, newStun - (newStun * networkMember.ServerSettings.PvPStunResist));
            }
            
            if ((newStun <= Stun && !allowStunDecrease) || !MathUtils.IsValid(newStun)) { return; }
            if (Math.Sign(newStun) != Math.Sign(Stun))
            {
                AnimController.ResetPullJoints();
            }
            CharacterHealth.Stun = newStun;
            if (newStun > 0.0f)
            {
                if (!IsAttachedToController())
                {
                    SelectedItem = null;
                }

                SelectedSecondaryItem = null;
                if (SelectedCharacter != null) { DeselectCharacter(); }
            }
            HealthUpdateInterval = 0.0f;
        }

        private readonly List<ISerializableEntity> targets = new List<ISerializableEntity>();
        public void ApplyStatusEffects(ActionType actionType, float deltaTime, Limb targetLimb = null, ISerializableEntity useTarget = null)
        {
            if (actionType == ActionType.OnEating)
            {
                float eatingRegen = Params.Health.HealthRegenerationWhenEating;
                if (eatingRegen > 0)
                {
                    CharacterHealth.ReduceAfflictionOnAllLimbs(AfflictionPrefab.DamageType, eatingRegen * deltaTime);
                }
            }
            if (statusEffects.TryGetValue(actionType, out var statusEffectList))
            {
                foreach (StatusEffect statusEffect in statusEffectList)
                {
                    bool targetsNearbyEntities = 
                        statusEffect.HasTargetType(StatusEffect.TargetType.NearbyItems) || 
                        statusEffect.HasTargetType(StatusEffect.TargetType.NearbyCharacters);
                    if (statusEffect.Type == ActionType.OnDamaged)
                    {
                        if (!statusEffect.HasRequiredAfflictions(LastDamage)) { continue; }
                        if (statusEffect.OnlyWhenDamagedByPlayer)
                        {
                            if (LastAttacker == null || !LastAttacker.IsPlayer)
                            {
                                continue;
                            }
                        }
                    }
                    if (targetsNearbyEntities)
                    {
                        targets.Clear();
                        statusEffect.AddNearbyTargets(WorldPosition, targets);
                        if (targets.Any())
                        {
                            if (statusEffect.HasTargetType(StatusEffect.TargetType.This) || statusEffect.HasTargetType(StatusEffect.TargetType.Character))
                            {
                                targets.Add(this);
                            }
                        }
                        statusEffect.Apply(actionType, deltaTime, this, targets);
                    }
                    else if (targetLimb != null && statusEffect.HasTargetType(StatusEffect.TargetType.Limb))
                    {
                        ApplyToLimb(actionType, deltaTime, statusEffect, this, targetLimb);
                    }
                    else if (statusEffect.targetLimbs != null)
                    {
                        foreach (var limbType in statusEffect.targetLimbs)
                        {
                            if (statusEffect.HasTargetType(StatusEffect.TargetType.AllLimbs))
                            {
                                // Target all matching limbs
                                foreach (var limb in AnimController.Limbs)
                                {
                                    if (limb.IsSevered) { continue; }
                                    if (limb.type == limbType)
                                    {
                                        ApplyToLimb(actionType, deltaTime, statusEffect, this, limb);
                                    }
                                }
                            }
                            else if (statusEffect.HasTargetType(StatusEffect.TargetType.Limb))
                            {
                                // Target just the first matching limb
                                Limb limb = AnimController.GetLimb(limbType);
                                if (limb != null)
                                {
                                    ApplyToLimb(actionType, deltaTime, statusEffect, this, limb);
                                }
                            }
                            else if (statusEffect.HasTargetType(StatusEffect.TargetType.LastLimb))
                            {
                                // Target just the last matching limb
                                Limb limb = AnimController.Limbs.LastOrDefault(l => l.type == limbType && !l.IsSevered && !l.Hidden);
                                if (limb != null)
                                {
                                    ApplyToLimb(actionType, deltaTime, statusEffect, this, limb);
                                }
                            }
                        }
                    }
                    else if (statusEffect.HasTargetType(StatusEffect.TargetType.AllLimbs))
                    {
                        // Target all limbs
                        foreach (var limb in AnimController.Limbs)
                        {
                            if (limb.IsSevered) { continue; }
                            ApplyToLimb(actionType, deltaTime, statusEffect, character: this, limb);
                        }
                    }
                    //targeting self is already handled earlier in the method if we're also targeting nearby entities (passing self + the nearby entities to the Apply method in one go)
                    if ((statusEffect.HasTargetType(StatusEffect.TargetType.This) || statusEffect.HasTargetType(StatusEffect.TargetType.Character)) && !targetsNearbyEntities)
                    {
                        statusEffect.Apply(actionType, deltaTime, this, this);
                    }
                    if (statusEffect.HasTargetType(StatusEffect.TargetType.Hull) && CurrentHull != null)
                    {
                        statusEffect.Apply(actionType, deltaTime, this, CurrentHull);
                    }
                    if (statusEffect.HasTargetType(StatusEffect.TargetType.UseTarget) && useTarget != null)
                    {
                        statusEffect.Apply(actionType, deltaTime, this, target: useTarget);
                    }
                    if (statusEffect.HasTargetType(StatusEffect.TargetType.Contained) && Inventory != null)
                    {
                        foreach (var item in Inventory.AllItemsMod)
                        {
                            statusEffect.Apply(actionType, deltaTime, this, item.AllPropertyObjects);
                        }
                    }
                }
                if (actionType != ActionType.OnDamaged && actionType != ActionType.OnSevered)
                {
                    // OnDamaged is called only for the limb that is hit.
                    foreach (Limb limb in AnimController.Limbs)
                    {
                        limb.ApplyStatusEffects(actionType, deltaTime);
                    }
                }
            }
            //OnActive effects are handled by the afflictions themselves
            if (actionType != ActionType.OnActive)
            {
                CharacterHealth.ApplyAfflictionStatusEffects(actionType);
            }

            static void ApplyToLimb(ActionType actionType, float deltaTime, StatusEffect statusEffect, Character character, Limb limb)
            {
                statusEffect.sourceBody = limb.body;
                statusEffect.Apply(actionType, deltaTime, entity: character, target: limb);
            }
        }

        private void Implode(bool isNetworkMessage = false)
        {
            if (CharacterHealth.Unkillable || GodMode || IsDead) { return; }

            if (!isNetworkMessage)
            {
                if (GameMain.NetworkMember is { IsClient: true }) { return; }
            }

            CharacterHealth.ApplyAffliction(null, new Affliction(AfflictionPrefab.Pressure, AfflictionPrefab.Pressure.MaxStrength));
            if (GameMain.NetworkMember is not { IsClient: true } || isNetworkMessage)
            {
                Kill(CauseOfDeathType.Pressure, null, isNetworkMessage: true);
            }
            if (IsDead)
            {
                BreakJoints();
            }
        }

        public void BreakJoints()
        {
            Vector2 centerOfMass = AnimController.GetCenterOfMass();
            foreach (Limb limb in AnimController.Limbs)
            {
                if (limb.IsSevered) { continue; }
                limb.AddDamage(limb.SimPosition, 500.0f, 0.0f, 0.0f, false);

                Vector2 diff = centerOfMass - limb.SimPosition;

                if (!MathUtils.IsValid(diff))
                {
                    string errorMsg = "Attempted to apply an invalid impulse to a limb in Character.BreakJoints (" + diff + "). Limb position: " + limb.SimPosition + ", center of mass: " + centerOfMass + ".";
                    DebugConsole.ThrowError(errorMsg);
                    GameAnalyticsManager.AddErrorEventOnce("Ragdoll.GetCenterOfMass", GameAnalyticsManager.ErrorSeverity.Error, errorMsg);
                    return;
                }

                if (diff == Vector2.Zero) { continue; }
                limb.body.ApplyLinearImpulse(diff * 50.0f, maxVelocity: NetConfig.MaxPhysicsBodyVelocity);
            }

            ImplodeFX();

            foreach (var joint in AnimController.LimbJoints)
            {
                if (joint.LimbA.type == LimbType.Head || joint.LimbB.type == LimbType.Head) { continue; }
                if (joint.revoluteJoint != null)
                {
                    joint.revoluteJoint.LimitEnabled = false;
                }
            }
        }

        partial void ImplodeFX();
        
        public void TurnIntoHusk(AfflictionPrefabHusk huskInfection = null, bool? playDead = null)
        {
            huskInfection ??= AfflictionPrefab.HuskInfection as AfflictionPrefabHusk;
            if (huskInfection == null)
            {
                DebugConsole.ThrowError($"Cannot turn {Name} into husk, because husk infection was not found!", contentPackage: AfflictionPrefab.Prefabs.First().ContentPackage);
                return;
            }
            // Randomize the start strength a bit, so that the husks don't turn at the same time, which can cause performance issues when turning multiple characters to husk at the same time.
            float startStrength = Rand.Range(Math.Max(huskInfection.MaxStrength - 2, huskInfection.ActiveThreshold), huskInfection.MaxStrength);
            startStrength *= MaxVitality / 100f;
            CharacterHealth.ApplyAffliction(AnimController.MainLimb, huskInfection.Instantiate(startStrength));
            if (playDead.HasValue)
            {
                AllowPlayDead = playDead.Value;
            }
        }

        public bool IsAttachedToController()
        {
            if (SelectedItem == null) { return false; }

            var controller = SelectedItem.GetComponent<Controller>();
            if (controller == null) { return false; }

            return controller.IsAttachedUser(this);
        }

        public bool ShouldAvoidStayingAttachedToController()
        {
            if (!IsAttachedToController()) { return false; }

            var deconstructor = SelectedItem.GetComponent<Deconstructor>();
            if (deconstructor != null)
            {
                return true;
            }

            // Character is being carried by an enemy!
            if (IsHuman &&
                SelectedItem.GetRootInventoryOwner() is Character carryingCharacter &&
                TeamID != carryingCharacter.TeamID)
            {
                return true;
            }

            return false;
        }

        public void Kill(CauseOfDeathType causeOfDeath, Affliction causeOfDeathAffliction, bool isNetworkMessage = false, bool log = true)
        {
            if (IsDead || CharacterHealth.Unkillable || GodMode || Removed) { return; }

            HealthUpdateInterval = 0.0f;

            //clients aren't allowed to kill characters unless they receive a network message
            if (!isNetworkMessage && GameMain.NetworkMember is { IsClient: true })
            {
                return;
            }

#if SERVER
            if (GameMain.NetworkMember is { IsServer: true })
            {
                GameMain.NetworkMember.CreateEntityEvent(this, new CharacterStatusEventData(forceAfflictionData: true, forceLimbSeveringData: false, disableSeverEffects: false));
            }
#endif

            AnimController.Frozen = false;

            Character killer = causeOfDeathAffliction?.Source;
            if (IsBot)
            {
                foreach (var item in Inventory.AllItems)
                {
                    if (item.Equipper is { IsPlayer: true } &&
                        item.GetComponents<ItemContainer>().Any(ic => ic.BlameEquipperForDeath()))
                    {
                        killer = item.Equipper;
                        if (AIController is HumanAIController humanAi)
                        {
                            humanAi.OnAttacked(killer, new AttackResult(damage: MaxVitality));
                        }
                        break;
                    }
                }
            }

            CauseOfDeath = new CauseOfDeath(
                causeOfDeath, causeOfDeathAffliction?.Prefab,
                killer, LastDamageSource);

            // Save these resistances in the CharacterInfo object so that if they
            // are needed for respawning, they will be available (because there
            // will be no Character instance in the limbo/bardo state)
            if (info != null)
            {
                info.LastResistanceMultiplierSkillLossDeath = GetAbilityResistance(Tags.SkillLossDeathResistance);
                info.LastResistanceMultiplierSkillLossRespawn = GetAbilityResistance(Tags.SkillLossRespawnResistance);
            }

            //it's important that we set isDead before executing the status effects,
            //otherwise a statuseffect might kill the character "again" and trigger a loop that crashes the game
            isDead = true;
            if (TriggerDeathEffects)
            {
                ApplyStatusEffects(ActionType.OnDeath, 1.0f);
            }

#if CLIENT
            // Keep permadeath status in sync (to show it correctly in the UI, the server takes care of the actual logic)
            // NOTE: The opposite is done in Revive
            if (GameMain.NetworkMember is { ServerSettings.RespawnMode: RespawnMode.Permadeath } &&
                GameMain.Client.Character == this &&
                GameMain.Client.CharacterInfo is CharacterInfo characterInfo)
            {
                characterInfo.PermanentlyDead = true;
            }
            
            GameMain.GameSession?.RefreshAnyOpenPlayerInfo();
#endif

#if SERVER
            if (Info is not null)
            {
                Info.LastRewardDistribution = Option.Some(Wallet.RewardDistribution);
            }
#endif
            //we don't need info of every kill, we can get a good sample size just by logging 5%
            if (GameAnalyticsManager.SendUserStatistics &&
                Prefab?.ContentPackage == ContentPackageManager.VanillaCorePackage &&
                GameAnalyticsManager.ShouldLogRandomSample())
            {
                string causeOfDeathStr = causeOfDeathAffliction == null ?
                    causeOfDeath.ToString() : causeOfDeathAffliction.Prefab.Identifier.Value.Replace(" ", "");

                string characterType = GetCharacterType(this);
                GameAnalyticsManager.AddDesignEvent("Kill:" + characterType + ":" + causeOfDeathStr);
                if (CauseOfDeath.Killer != null)
                {
                    GameAnalyticsManager.AddDesignEvent("Kill:" + characterType + ":Killer:" + GetCharacterType(CauseOfDeath.Killer));
                }
                if (CauseOfDeath.DamageSource != null)
                {
                    string damageSourceStr = CauseOfDeath.DamageSource.ToString();
                    if (CauseOfDeath.DamageSource is Item damageSourceItem) { damageSourceStr = damageSourceItem.ToString(); }
                    GameAnalyticsManager.AddDesignEvent("Kill:" + characterType + ":DamageSource:" + damageSourceStr);
                }

                static string GetCharacterType(Character character)
                {
                    if (character.IsPlayer)
                        return "Player";
                    else if (character.AIController is EnemyAIController)
                        return "Enemy" + character.SpeciesName;
                    else if (character.AIController is HumanAIController && character.TeamID == CharacterTeamType.Team2)
                        return "EnemyHuman";
                    else if (character.Info != null && character.TeamID == CharacterTeamType.Team1)
                        return "AICrew";
                    else if (character.Info != null && character.TeamID == CharacterTeamType.FriendlyNPC)
                        return "FriendlyNPC";
                    return "Unknown";
                }
            }

            OnDeath?.Invoke(this, CauseOfDeath);

            if (CauseOfDeath.Type != CauseOfDeathType.Disconnected)
            {
                var abilityCharacterKiller = new AbilityCharacterKiller(CauseOfDeath.Killer);
                CheckTalents(AbilityEffectType.OnDieToCharacter, abilityCharacterKiller);
                CauseOfDeath.Killer?.RecordKill(this);
            }

            if (GameMain.GameSession != null && Screen.Selected == GameMain.GameScreen)
            {
                AchievementManager.OnCharacterKilled(this, CauseOfDeath);
            }

            KillProjSpecific(causeOfDeath, causeOfDeathAffliction, log, TriggerDeathEffects);

            if (info != null)
            {
                info.CauseOfDeath = CauseOfDeath;
                info.MissionsCompletedSinceDeath = 0;
            }
            AnimController.movement = Vector2.Zero;
            AnimController.TargetMovement = Vector2.Zero;

            if (!LockHands && causeOfDeath != CauseOfDeathType.Disconnected)
            {
                foreach (Item heldItem in HeldItems.ToList())
                {
                    //if the item is both wearable and holdable, and currently worn, don't drop the item
                    var wearable = heldItem.GetComponent<Wearable>();
                    if (wearable is { IsActive: true }) { continue; }
                    heldItem.Drop(this);
                }
            }

            SelectedItem = SelectedSecondaryItem = null;
            SelectedCharacter = null;
            
            AnimController.ResetPullJoints();
            if (AnimController.LimbJoints != null)
            {
                foreach (var joint in AnimController.LimbJoints)
                {
                    if (joint.revoluteJoint != null)
                    {
                        joint.revoluteJoint.MotorEnabled = false;
                    }
                }
            }

            GameMain.GameSession?.KillCharacter(this);
        }
        partial void KillProjSpecific(CauseOfDeathType causeOfDeath, Affliction causeOfDeathAffliction, bool log, bool triggerDeathEffects);

        /// <param name="removeAllInjuries">Should all injuries be healed (all afflictions removed and severed limbs restored)?</param>
        public void Revive(bool removeAllInjuries = true, bool createNetworkEvent = false)
        {
            if (Removed)
            {
                DebugConsole.ThrowError("Attempting to revive an already removed character\n" + Environment.StackTrace.CleanupStackTrace());
                return;
            }

            aiTarget?.Remove();

            aiTarget = new AITarget(this);
            if (removeAllInjuries)
            {
                CharacterHealth.RemoveAllAfflictions();
                SetAllDamage(0.0f, 0.0f, 0.0f);
                Bloodloss = 0.0f;
                SetStun(0.0f, true);
            }
            Oxygen = 100.0f;
            isDead = false;

            if (info != null)
            {
                info.CauseOfDeath = null;
                
                // Keep permadeath status in sync (to show it correctly in the UI, the server takes care of the actual logic)
                // NOTE: The opposite is done in Kill
                // FYI: In case you're wondering, it's alright to revive a "permanently" dead character here, because if
                //      this gets called, the character wasn't actually dead anyway (eg. returning to lobby without saving)
                if (GameMain.NetworkMember is { ServerSettings.RespawnMode: RespawnMode.Permadeath })
                {
                    info.PermanentlyDead = false;
                }
            }

            foreach (LimbJoint joint in AnimController.LimbJoints)
            {
                //keep amputations etc. if we're not healing the character (e.g. reviving a character killed due to disconnection),
                //severed joints are part of the persistent health state
                if (!removeAllInjuries && joint.IsSevered && CanJointStaySeveredWhenAlive(joint)) { continue; }
                joint.IsSevered = false;
            }

            bool CanJointStaySeveredWhenAlive(LimbJoint joint)
            {
                if (!joint.Params.CanBeSeveredAlive) { return false; }
                //the limb that got cut off is the one that's no longer connected to the main limb
                Limb severedLimb = joint.LimbA.IsSevered ? joint.LimbA : joint.LimbB;
                if (severedLimb == AnimController.MainLimb || severedLimb.type == LimbType.Head) { return false; }
                return severedLimb.CanBeSeveredAlive || severedLimb.IsAmputable;
            }

            //go through the limbs starting from the main limb to extremities
            foreach (Limb limb in AnimController.GetConnectedLimbs(AnimController.MainLimb))
            {
                limb.IsSevered = false;
#if CLIENT
                limb.EnableLights(setToInitialColorAndAlpha: true);
#endif
            }

            GameMain.GameSession?.ReviveCharacter(this);
#if SERVER
            GameMain.NetworkMember?.CreateEntityEvent(this, new CharacterStatusEventData(forceAfflictionData: true, forceLimbSeveringData: true, disableSeverEffects: true));
#endif
        }

        public override void Remove()
        {
            if (Removed)
            {
                DebugConsole.ThrowError("Attempting to remove an already removed character\n" + Environment.StackTrace.CleanupStackTrace());
                return;
            }
            DebugConsole.Log("Removing character " + Name + " (ID: " + ID + ")");

#if CLIENT
            //ensure we apply any pending inventory updates to drop any items that need to be dropped when the character despawns
            if (GameMain.Client?.ClientPeer is { IsActive: true })
            {
                Inventory?.ApplyReceivedState();
            }
#endif

            base.Remove();

            foreach (Item heldItem in HeldItems.ToList())
            {
                heldItem.Drop(this);
            }

            info?.Remove();

#if CLIENT
            GameMain.GameSession?.CrewManager?.KillCharacter(this, resetCrewListIndex: false);

            if (Controlled == this) { Controlled = null; }
#endif

            CharacterList.Remove(this);

            foreach (var attachedProjectile in AttachedProjectiles.ToList())
            {
                attachedProjectile.Unstick();
            }
            Latchers.ForEachMod(l => l?.DeattachFromBody(reset: true));
            Latchers.Clear();

            OnDeath = null;

            if (Inventory != null)
            {
                foreach (Item item in Inventory.AllItems)
                {
                    Spawner?.AddItemToRemoveQueue(item);
                }
            }

            itemSelectedDurations.Clear();

            DisposeProjSpecific();

            aiTarget?.Remove();
            AnimController?.Remove();
            CharacterHealth?.Remove();

            foreach (Character c in CharacterList)
            {
                if (c.FocusedCharacter == this) { c.FocusedCharacter = null; }
                if (c.SelectedCharacter == this) { c.SelectedCharacter = null; }
            }
        }
        partial void DisposeProjSpecific();

        public void TeleportTo(Vector2 worldPos)
        {
            CurrentHull = null;
            AnimController.CurrentHull = null;
            Submarine = null;
            AnimController.SetPosition(ConvertUnits.ToSimUnits(worldPos), lerp: false);
            AnimController.FindHull(worldPos, setSubmarine: true);
            CurrentHull = AnimController.CurrentHull;
            if (AIController is HumanAIController humanAI)
            {
                humanAI.PathSteering?.ResetPath();
            }
        }

        /// <param name="dropItemsStolenFromOutpost">Should stolen items be removed from the character if they weren't brought to the sub?</param>
        public static void SaveInventory(Inventory inventory, XElement parentElement, bool dropItemsStolenFromOutpost = false)
        {
            if (inventory == null || parentElement == null) { return; }
            var items = inventory.AllItems.Distinct();
            foreach (Item item in items)
            {
                item.Submarine = inventory.Owner.Submarine;

                var itemElement = item.Save(parentElement);
                List<int> slotIndices = inventory.FindIndices(item);
                itemElement.Add(new XAttribute("i", string.Join(",", slotIndices)));

                foreach (ItemContainer container in item.GetComponents<ItemContainer>())
                {
                    XElement childInvElement = new XElement("inventory");
                    itemElement.Add(childInvElement);
                    SaveInventory(container.Inventory, childInvElement, dropItemsStolenFromOutpost);
                }
            }
        }

        /// <summary>
        /// Calls <see cref="SaveInventory(Barotrauma.Inventory, XElement, bool)"/> using 'Inventory' and 'Info.InventoryData'
        /// </summary>
        /// <param name="removeStolenItemsOnOutpost">Should stolen items be removed from the character if they weren't brought to the sub?</param>
        public void SaveInventory(bool removeStolenItemsOnOutpost = true)
        {
            SaveInventory(Inventory, Info?.InventoryData, removeStolenItemsOnOutpost);
        }

        public void SpawnInventoryItems(Inventory inventory, ContentXElement itemData, bool createNetworkEvent = true)
        {
            SpawnInventoryItemsRecursive(inventory, itemData, new List<Item>(), createNetworkEvent);
        }

        /// <summary>
        /// Attempts to find a controller using it's <see cref="Controller.PermanentSaveId"/> and puts the character into the controller if found.
        /// </summary>
        public void TrySelectControllerBySaveId(Submarine submarine, int controllerId)
        {
            if (controllerId == 0) { return; }

            Item originalController = submarine.GetItems(alsoFromConnectedSubs: true)
                .FirstOrDefault(item => item.GetComponent<Controller>() is { } controller && controller.PermanentSaveId == controllerId);

            if (originalController != null)
            {
                SelectedItem = originalController;
                originalController.GetComponent<Controller>().Select(this);
            }
        }

        /// <summary>
        /// Loads a character from a XElement.
        /// </summary>
        /// <param name="savePosition">The character's saved position relative to the submarine at the time of saving.</param>
        /// <param name="saveSubmarine">The name of the submarine the character was in when saved, can be used to validate if <paramref name="savePosition"/> is valid.</param>
        /// <param name="controllerId">The <see cref="Controller.PermanentSaveId"/> of the controller selected by this character at the time of saving, or 0 if none.</param>
        public static Character LoadFromElement(XElement element, out Vector2 savePosition, out string saveSubmarine, out int controllerId)
        {
            string speciesName = element.GetAttributeString("speciesname", "");
            string seed = element.GetAttributeString("seed", "123");

            saveSubmarine = element.GetAttributeString("savesubmarine", "");
            savePosition = element.GetAttributeVector2("saveposition", Vector2.Zero);
            controllerId = element.GetAttributeInt("controllerid", 0);

            var characterPrefab = CharacterPrefab.FindBySpeciesName(speciesName.ToIdentifier());
            if (characterPrefab == null)
            {
                DebugConsole.ThrowError($"Failed to load the pet \"{speciesName}\". Character prefab not found.");
                return null;
            }

            CharacterInfo characterInfo = null;
            if (element.Element("characterinfo")?.Elements().FirstOrDefault() is XElement infoElement)
            {
                characterInfo = new CharacterInfo(new ContentXElement(characterPrefab.ContentPackage, infoElement));
            }

            Character character = Create(characterPrefab, Vector2.Zero, seed, characterInfo: characterInfo, spawnInitialItems: false, isLoadedFromSave: true);
            if (character != null)
            {
                if (element.GetAttributeEnum("team", CharacterTeamType.None) is var team && team != CharacterTeamType.None)
                {
                    character.SetOriginalTeamAndChangeTeam(team, processImmediately: true);
                }

                var petBehavior = (character.AIController as EnemyAIController)?.PetBehavior;
                if (petBehavior != null)
                {
                    var petBehaviorElement = element.Element("petbehavior");

                    if (petBehaviorElement != null)
                    {
                        // not in the pet behaviour element because for some reason originally it was on the main element
                        int ownerHash = element.GetAttributeInt("ownerhash", 0);
                        petBehavior.Owner = CharacterList.Find(c => c.Info?.GetIdentifier() == ownerHash);

                        petBehavior.Hunger = petBehaviorElement.GetAttributeFloat("hunger", 50.0f);
                        petBehavior.Happiness = petBehaviorElement.GetAttributeFloat("happiness", 50.0f);
                    }
                }
            }

            //load health before inventory items: prosthetics may require severed limbs
            var healthElement = element.Element("health");
            if (healthElement != null)
            {
                character.CharacterHealth.Load(healthElement);
            }

            var inventoryElement = element.Element("inventory");
            if (inventoryElement != null)
            {
                character.SpawnInventoryItems(character.Inventory, inventoryElement.FromPackage(null));
            }

            return character;
        }

        public void SaveToElement(XElement element)
        {
            PetBehavior petBehavior = (AIController as EnemyAIController)?.PetBehavior;

            element.SetAttributeValue("speciesname", SpeciesName);
            element.SetAttributeValue("seed", Seed);
            element.SetAttributeValue("team", TeamID.ToString());

            if (Submarine != null)
            {
                Vector2 relativePosition = WorldPosition - Submarine.WorldPosition;
                element.SetAttributeValue("saveposition", XMLExtensions.Vector2ToString(relativePosition));
                element.SetAttributeValue("savesubmarine", Submarine.Info.Name);

                if (SelectedItem != null)
                {
                    element.SetAttributeValue("controllerid", SelectedItem.GetComponent<Controller>()?.PermanentSaveId ?? 0);
                }
            }

            if (petBehavior != null)
            {
                // not in the pet behaviour element because for some reason originally it was on the main element
                element.SetAttributeValue("ownerhash", petBehavior.Owner?.Info?.GetIdentifier() ?? 0);

                var petBehaviorElement = new XElement("petbehavior",
                    new XAttribute("hunger", petBehavior.Hunger.ToString("G", CultureInfo.InvariantCulture)),
                    new XAttribute("happiness", petBehavior.Happiness.ToString("G", CultureInfo.InvariantCulture))
                    );

                element.Add(petBehaviorElement);
            }

            if (Info != null)
            {
                var infoElement = new XElement("characterinfo");
                Info.Save(infoElement);
                element.Add(infoElement);
            }

            var healthElement = new XElement("health");
            CharacterHealth.Save(healthElement);
            element.Add(healthElement);

            if (Inventory != null)
            {
                var inventoryElement = new XElement("inventory");
                Character.SaveInventory(Inventory, inventoryElement);
                element.Add(inventoryElement);
            }
        }

        private void SpawnInventoryItemsRecursive(Inventory inventory, ContentXElement element, List<Item> extraDuffelBags, bool createNetworkEvent = true)
        {
            List<(Item item, ContentXElement itemElement)> items = [];

            foreach (var itemElement in element.Elements())
            {
                // The spawn event for the item is only created further below (if at all), so defer creating the property change network events until after that.
                // SpawnWithId is also deferred until the saved contents are restored below.
                var newItem = Item.Load(itemElement, inventory.Owner.Submarine, idRemap: IdRemap.DiscardId, deferPropertyEvents: true, deferAlwaysContainedItemSpawns: true);
                if (newItem == null) { continue; }
                //If the item goes in prosthetic slots, process it first.
                //The character might need to first equip e.g. an arm prosthetic before they can equip an item in that hand.
                if (newItem.AllowedSlots.Any(slot => CharacterInventory.ProstheticSlots.HasAnyFlag(slot)))
                {
                    items.Insert(0, (newItem, itemElement));
                }
                else
                {
                    items.Add((newItem, itemElement));
                }
            }

            foreach ((Item newItem, ContentXElement itemElement) in items)
            { 
                if (createNetworkEvent)
                {
                    //set parentinventory at this point to correctly store it in EntitySpawner
                    newItem.ParentInventory = inventory;
#if SERVER
                    Spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(newItem));
#endif
                    if (!MathUtils.NearlyEqual(newItem.Condition, newItem.MaxCondition) &&
                        GameMain.NetworkMember != null && GameMain.NetworkMember.IsServer)
                    {
                        newItem.CreateStatusEvent(loadingRound: true);
                    }

                    foreach (ItemComponent component in newItem.Components)
                    {
                        component.OnLoadCharacterInventory(this);
                    }
#if SERVER
                    SyncInGameEditables(newItem);
#endif
                }

                // The item's spawn event (if any) has now been created, so the deferred property events can be created (or cleared if not needed)
                newItem.FlushPendingLoadedPropertyEvents(createNetworkEvent: createNetworkEvent);

                int[] slotIndices = itemElement.GetAttributeIntArray("i", new int[] { 0 });
                if (!slotIndices.Any())
                {
                    DebugConsole.ThrowError("Invalid inventory data in character \"" + Name + "\" - no slot indices found");
                    continue;
                }

                bool canBePutInOriginalInventory = true;
                if (slotIndices[0] >= inventory.Capacity)
                {
                    canBePutInOriginalInventory = false;
                    //legacy support: before item stacking was implemented, revolver for example had a separate slot for each bullet
                    //now there's just one, try to put the extra items where they fit (= stack them)
                    for (int i = 0; i < inventory.Capacity; i++)
                    {
                        if (inventory.CanBePutInSlot(newItem, i))
                        {
                            slotIndices[0] = i;
                            canBePutInOriginalInventory = true;
                            break;
                        }
                    }
                }
                else
                {
                    canBePutInOriginalInventory = inventory.CanBePutInSlot(newItem, slotIndices[0], ignoreCondition: true);
                }

                if (canBePutInOriginalInventory)
                {
                    inventory.TryPutItem(newItem, slotIndices[0], allowSwapping: false, allowCombine: false, user: null, createNetworkEvent: createNetworkEvent);
                    newItem.ParentInventory = inventory;

                    //force the item to the correct slots
                    //  e.g. putting the item in a hand slot will also put it in the first available Any-slot, 
                    //  which may not be where it actually was
                    for (int i = 0; i < inventory.Capacity; i++)
                    {
                        if (slotIndices.Contains(i))
                        {
                            if (!inventory.GetItemsAt(i).Contains(newItem)) { inventory.ForceToSlot(newItem, i); }
                        }
                        else if (inventory.FindIndices(newItem).Contains(i))
                        {
                            inventory.ForceRemoveFromSlot(newItem, i);
                        }
                    }
                }
                else
                {
                    // In case the inventory capacity is smaller than it was when saving:
                    // 1) Spawn a new duffel bag if none yet spawned or if the existing ones aren't enough
                    if (extraDuffelBags.None(i => i.OwnInventory.CanBePut(newItem)) && ItemPrefab.FindByIdentifier("duffelbag".ToIdentifier()) is ItemPrefab duffelBagPrefab)
                    {
                        var hull = Hull.FindHull(WorldPosition, guess: CurrentHull);
                        var mainSub = Submarine.MainSubs.FirstOrDefault(s => s != null && s.TeamID == TeamID);
                        if ((hull == null || hull.Submarine != mainSub) && mainSub != null)
                        {
                            var wp = WayPoint.GetRandom(spawnType: SpawnType.Cargo, sub: mainSub) ?? WayPoint.GetRandom(sub: mainSub);
                            if (wp != null)
                            {
                                hull = Hull.FindHull(wp.WorldPosition);
                            }
                        }
                        var newDuffelBag = new Item(duffelBagPrefab,
                            hull != null ? CargoManager.GetCargoPos(hull, duffelBagPrefab) : Position,
                            hull?.Submarine ?? Submarine);
                        extraDuffelBags.Add(newDuffelBag);
#if SERVER
                        if (createNetworkEvent)
                        {
                            Spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(newDuffelBag));
                        }
#endif
                    }

                    // 2) Find a slot for the new item
                    for (int i = 0; i < extraDuffelBags.Count; i++)
                    {
                        var duffelBag = extraDuffelBags[i];
                        for (int j = 0; j < duffelBag.OwnInventory.Capacity; j++)
                        {
                            if (duffelBag.OwnInventory.TryPutItem(newItem, j, allowSwapping: false, allowCombine: false, user: null, createNetworkEvent: createNetworkEvent))
                            {
                                newItem.ParentInventory = duffelBag.OwnInventory;
                                break;
                            }
                        }
                    }
                }

#if SERVER
                foreach (var circuitBox in newItem.GetComponents<CircuitBox>())
                {
                    circuitBox.MarkServerRequiredInitialization();
                }
#endif

                int itemContainerIndex = 0;
                var itemContainers = newItem.GetComponents<ItemContainer>().ToList();
                foreach (var childInvElement in itemElement.Elements())
                {
                    if (itemContainerIndex >= itemContainers.Count) break;
                    if (!childInvElement.Name.ToString().Equals("inventory", StringComparison.OrdinalIgnoreCase)) { continue; }
                    SpawnInventoryItemsRecursive(itemContainers[itemContainerIndex].Inventory, childInvElement, extraDuffelBags, createNetworkEvent);
                    itemContainerIndex++;
                }

                // The saved contents are in place now, so SpawnWithId only fills what they left empty (rather than spawning duplicates ending in duffel bags)
                foreach (var itemContainer in itemContainers)
                {
                    itemContainer.SpawnDeferredAlwaysContainedItems();
                }
            }
        }

        private readonly HashSet<AttackContext> currentContexts = new HashSet<AttackContext>();

        public IEnumerable<AttackContext> GetAttackContexts()
        {
            currentContexts.Clear();
            if (AnimController.InWater)
            {
                currentContexts.Add(AttackContext.Water);
            }
            else
            {
                currentContexts.Add(AttackContext.Ground);
            }
            if (CurrentHull == null)
            {
                currentContexts.Add(AttackContext.Outside);
            }
            else
            {
                currentContexts.Add(AttackContext.Inside);
            }
            return currentContexts;
        }

        private readonly List<Hull> visibleHulls = new List<Hull>();
        private readonly HashSet<Hull> tempList = new HashSet<Hull>();

        /// <summary>
        /// Returns hulls that are visible to the character, including the current hull. 
        /// Note that this is not an accurate visibility check, it only checks for open gaps between the adjacent and linked hulls.
        /// Can be heavy if used every frame.
        /// </summary>
        public List<Hull> GetVisibleHulls()
        {
            visibleHulls.Clear();
            tempList.Clear();
            if (CurrentHull != null)
            {
                visibleHulls.Add(CurrentHull);
                var adjacentHulls = CurrentHull.GetConnectedHulls(true, 1);
                float maxDistance = 1000f;
                foreach (var hull in adjacentHulls)
                {
                    if (hull.ConnectedGaps.Any(g => 
                        g.Open > 0.9f && 
                        g.linkedTo.Contains(CurrentHull) &&
                        Vector2.DistanceSquared(g.WorldPosition, WorldPosition) < Math.Pow(maxDistance / 2, 2)))
                    {
                        if (Vector2.DistanceSquared(hull.WorldPosition, WorldPosition) < Math.Pow(maxDistance, 2))
                        {
                            visibleHulls.Add(hull);
                        }
                    }
                }
                visibleHulls.AddRange(CurrentHull.GetLinkedEntities(tempList, filter: h =>
                {
                    // Ignore adjacent hulls because they were already handled above
                    if (adjacentHulls.Contains(h))
                    {
                        return false;
                    }
                    else
                    {
                        if (h.ConnectedGaps.Any(g =>
                            g.Open > 0.9f &&
                            Vector2.DistanceSquared(g.WorldPosition, WorldPosition) < Math.Pow(maxDistance / 2, 2) &&
                            CanSeeTarget(g)))
                        {
                            return Vector2.DistanceSquared(h.WorldPosition, WorldPosition) < Math.Pow(maxDistance, 2);
                        }
                        else
                        {
                            return false;
                        }
                    }
                }));
            }
            return visibleHulls;
        }

        public Vector2 GetRelativeSimPosition(ISpatialEntity target, Vector2? worldPos = null) => Submarine.GetRelativeSimPosition(this, target, worldPos);

        public bool IsCaptain => HasJob("captain");
        public bool IsEngineer => HasJob("engineer");
        public bool IsMechanic => HasJob("mechanic");
        /// <summary>
        /// Checks if the job identifier contains "medicaldoctor", to also include variants like "dweller_medicaldoctor".
        /// </summary>
        public bool IsMedic => Info?.Job?.Prefab.Identifier.Contains("medicaldoctor") ?? false;
        public bool IsSecurity => HasJob("securityofficer") || HasJob("vipsecurityofficer") || HasJob("outpostsecurityofficer");
        public bool IsAssistant => HasJob("assistant");
        public bool IsWatchman => HasJob("watchman");
        public bool IsVip => HasJob("prisoner");
        public bool IsPrisoner => HasJob("prisoner");

        private bool forceOffensiveCombatBehavior;
        public bool ForceOffensiveCombatBehavior
        {
            get => forceOffensiveCombatBehavior || Params.ForceOffensiveCombatBehavior || HasJob("killer");
            set
            {
                forceOffensiveCombatBehavior = value;
            }
        }

        public Color? UniqueNameColor { get; set; } = null;

        public bool HasJob(string identifier) => Info?.Job?.Prefab.Identifier == identifier;

        public bool HasJob(Identifier identifier) => Info?.Job?.Prefab.Identifier == identifier;

        /// <summary>
        /// Is the character currently protected from the pressure by immunity/ability or a status effect (e.g. from a diving suit).
        /// </summary>
        public bool IsProtectedFromPressure => IsImmuneToPressure || PressureProtection >= (Level.Loaded?.GetRealWorldDepth(WorldPosition.Y) ?? 1.0f);

        public bool IsImmuneToPressure => !NeedsAir || HasAbilityFlag(AbilityFlags.ImmuneToPressure) || GodMode;

#region Talents
        private readonly List<CharacterTalent> characterTalents = new List<CharacterTalent>();

        public IReadOnlyCollection<CharacterTalent> CharacterTalents => characterTalents;

        /// <summary>
        /// Removes the talents the character has unlocked in their talent tree.
        /// </summary>
        public void ResetTalents(int talentPointReduction)
        {
            characterTalents.Clear();
            abilityResistances.Clear();
            abilityFlags = AbilityFlags.None;
            CharacterHealth.RemoveAfflictions(affliction => affliction.Prefab.AfflictionType == Tags.AfflictionTypeTalentBuff);
            statValues.Clear();

            for (int i = 0; i < talentPointReduction; i++)
            {
                int currentLevel = info.GetCurrentLevel();
                if (currentLevel > 0)
                {
                    info.SetExperience(info.ExperiencePoints - CharacterInfo.ExperienceRequiredPerLevel(currentLevel));
                }
                else
                {
                    break;
                }
            }
        }

        public void LoadTalents()
        {
            List<Identifier> toBeRemoved = null;
            foreach (Identifier talent in info.UnlockedTalents)
            {
                if (!GiveTalent(talent, addingFirstTime: false))
                {
                    DebugConsole.AddWarning(Name + " had talent that did not exist! Removing talent from CharacterInfo.");
                    toBeRemoved ??= new List<Identifier>();
                    toBeRemoved.Add(talent);
                }
            }

            if (toBeRemoved != null)
            {
                foreach (Identifier removeTalent in toBeRemoved)
                {
                    Info.UnlockedTalents.Remove(removeTalent);
                }
            }
        }

        public bool GiveTalent(Identifier talentIdentifier, bool addingFirstTime = true)
        {
            TalentPrefab talentPrefab = TalentPrefab.TalentPrefabs.Find(c => c.Identifier == talentIdentifier);
            if (talentPrefab == null)
            {
                DebugConsole.AddWarning($"Tried to add talent by identifier {talentIdentifier} to character {Name}, but no such talent exists.");
                return false;
            }
            return GiveTalent(talentPrefab, addingFirstTime);
        }

        public bool GiveTalent(UInt32 talentIdentifier, bool addingFirstTime = true)
        {
            TalentPrefab talentPrefab = TalentPrefab.TalentPrefabs.Find(c => c.UintIdentifier == talentIdentifier);
            if (talentPrefab == null)
            {
                DebugConsole.AddWarning($"Tried to add talent by identifier {talentIdentifier} to character {Name}, but no such talent exists.");
                return false;
            }
            return GiveTalent(talentPrefab, addingFirstTime);
        }

        public bool GiveTalent(TalentPrefab talentPrefab, bool addingFirstTime = true)
        {
            if (info == null) { return false; }
            info.UnlockedTalents.Add(talentPrefab.Identifier);
            if (characterTalents.Any(t => t.Prefab == talentPrefab)) { return false; }
#if SERVER
            GameMain.NetworkMember.CreateEntityEvent(this, new UpdateTalentsEventData());
#endif
            CharacterTalent characterTalent = new CharacterTalent(talentPrefab, this);
            characterTalents.Add(characterTalent);
            characterTalent.ActivateTalent(addingFirstTime);
            characterTalent.AddedThisRound = addingFirstTime;

            if (addingFirstTime)
            {
                OnTalentGiven(talentPrefab);
                GameAnalyticsManager.AddDesignEvent("TalentUnlocked:" + (info.Job?.Prefab.Identifier ?? "None".ToIdentifier()) + ":" + talentPrefab.Identifier,
                    GameMain.GameSession?.Campaign?.TotalPlayTime ?? 0.0);
            }
            return true;
        }

        public bool HasTalent(Identifier identifier)
        {
            if (info == null) { return false; }
            return info.UnlockedTalents.Contains(identifier);
        }

        public bool IsTalentLocked(Identifier talentIdentifier)
        {
            if (info == null) { return true; }
            return Info.GetSavedStatValue(StatTypes.LockedTalents, talentIdentifier) >= 1;
        }

        public bool HasUnlockedAllTalents()
        {
            if (TalentTree.JobTalentTrees.TryGet(Info.Job.Prefab.Identifier, out TalentTree talentTree))
            {
                foreach (TalentSubTree talentSubTree in talentTree.TalentSubTrees)
                {
                    foreach (TalentOption talentOption in talentSubTree.TalentOptionStages)
                    {
                        if (talentOption.HasMaxTalents(info.UnlockedTalents))
                        {
                            continue; // already at the normal max, nothing more to check for this tier
                        }

                        // Some talents in this tier might be permanently locked (LockedTalents stat), so the
                        // player may never be able to reach MaxChosenTalents. Cap the target at however many
                        // talents in this tier are actually still unlockable.
                        int unlockableCount = talentOption.TalentIdentifiers.Count(id => !IsTalentLocked(id));
                        int effectiveMax = Math.Min(talentOption.MaxChosenTalents, unlockableCount);

                        if (talentOption.CountMatchingTalents(info.UnlockedTalents) < effectiveMax)
                        {
                            return false;
                        }
                    }
                }
            }
            return true;
        }

        public bool HasTalents()
        {
            return characterTalents.Any();
        }

        public void CheckTalents(AbilityEffectType abilityEffectType, AbilityObject abilityObject)
        {
            foreach (CharacterTalent characterTalent in CharacterTalents)
            {
                characterTalent.CheckTalent(abilityEffectType, abilityObject);
            }
        }

        public void CheckTalents(AbilityEffectType abilityEffectType)
        {
            foreach (var characterTalent in characterTalents)
            {
                characterTalent.CheckTalent(abilityEffectType, null);
            }
        }

        /// <summary>
        /// Same as <see cref="CheckTalents(AbilityEffectType, AbilityObject)"/>, but without side effects, so it's safe to use for things like showing the effect of the talents in the UI.
        /// Only the abilities that just modify the ability object are applied.
        /// </summary>
        public void PreviewTalentEffects(AbilityEffectType abilityEffectType, AbilityObject abilityObject)
        {
            foreach (CharacterTalent characterTalent in CharacterTalents)
            {
                characterTalent.PreviewTalentEffects(abilityEffectType, abilityObject);
            }
        }

        partial void OnTalentGiven(TalentPrefab talentPrefab);

#endregion

        private readonly HashSet<Hull> sameRoomHulls = new();

        /// <summary>
        /// Check if the character is in the same room
        /// Room and hull differ in that a room can consist of multiple linked hulls
        /// </summary>
        public bool IsInSameRoomAs(Character character)
        {
            if (character == this) { return true; }

            if (character.CurrentHull is null || CurrentHull is null)
            {
                // Outside doesn't count as a room
                return false;
            }

            if (character.Submarine != Submarine) { return false; }
            if (character.CurrentHull == CurrentHull) { return true; }

            sameRoomHulls.Clear();
            CurrentHull.GetLinkedEntities(sameRoomHulls);
            sameRoomHulls.Add(CurrentHull);

            return sameRoomHulls.Contains(character.CurrentHull);
        }

        /// <summary>
        /// Returns all friendly crew members that are alive.
        /// Filters out pets and characters that don't have <see cref="CharacterInfo"/>.
        /// </summary>
        public static IEnumerable<Character> GetFriendlyCrew(Character character)
        {
            if (character is null)
            {
                return Enumerable.Empty<Character>();
            }
            return CharacterList.Where(c => c.Info != null && !c.IsDead && !c.IsPet && HumanAIController.IsFriendly(character, c, onlySameTeam: true));
        }

        public bool HasRecipeForItem(Identifier recipeIdentifier)
        {
            if (GameMain.GameSession != null && GameMain.GameSession.HasUnlockedRecipe(this, recipeIdentifier)) { return true; }
            return characterTalents.Any(t => t.UnlockedRecipes.Contains(recipeIdentifier));
        }

        public bool HasStoreAccessForItem(ItemPrefab prefab)
        {
            foreach (CharacterTalent talent in characterTalents)
            {
                foreach (Identifier unlockedItem in talent.UnlockedStoreItems)
                {
                    if (prefab.Tags.Contains(unlockedItem)) { return true; }
                }
            }

            return false;
        }

        /// <summary>
        /// Shows visual notification of money gained by the specific player. Useful for mid-mission monetary gains.
        /// </summary>
        public void GiveMoney(int amount)
        {
            if (!(GameMain.GameSession?.Campaign is { } campaign)) { return; }
            if (amount <= 0) { return; }

            Wallet wallet;
#if SERVER
            if (!(campaign is MultiPlayerCampaign mpCampaign)) { throw new InvalidOperationException("Campaign on a server is not a multiplayer campaign"); }
            Client targetClient = null;

            foreach (Client client in GameMain.Server.ConnectedClients)
            {
                if (client.Character == this)
                {
                    targetClient = client;
                    break;
                }
            }

            wallet = targetClient is null ? mpCampaign.Bank : mpCampaign.GetWallet(targetClient);
#else
            wallet = campaign.Wallet;
#endif

            int prevAmount = wallet.Balance;
            wallet.Give(amount);
            OnMoneyChanged(prevAmount, wallet.Balance);
        }

#if CLIENT
        public void SetMoney(int amount)
        {
            if (Wallet == null) { return; }
            if (amount == Wallet.Balance) { return; }

            int prevAmount = Wallet.Balance;
            Wallet.Balance = amount;
            OnMoneyChanged(prevAmount, Wallet.Balance);
        }
#endif

        partial void OnMoneyChanged(int prevAmount, int newAmount);

        /// <summary>
        /// This dictionary is used for stats that are required very frequently. Not very performant, but easier to develop with for now.
        /// If necessary, the approach of using a dictionary could be replaced by an encapsulated class that contains the stats as attributes.
        /// </summary>
        private readonly Dictionary<StatTypes, float> statValues = new Dictionary<StatTypes, float>();

        /// <summary>
        /// A dictionary with temporary values, updated when the character equips/unequips wearables. Used to reduce unnecessary inventory checking.
        /// </summary>
        private readonly Dictionary<StatTypes, float> wearableStatValues = new Dictionary<StatTypes, float>();

        /// <summary>
        /// A dictionary with temporary values, updated when the character equips/unequips wearables. Used to reduce unnecessary inventory checking.
        /// </summary>
        private readonly Dictionary<Identifier, float> wearableSkillModifiers = new Dictionary<Identifier, float>();

        public float GetStatValue(StatTypes statType, bool includeSaved = true)
        {
            if (Info == null) { return 0f; }

            float statValue = 0f;
            if (statValues.TryGetValue(statType, out float value))
            {
                statValue += value;
            }
            if (CharacterHealth != null)
            {
                statValue += CharacterHealth.GetStatValue(statType);
            }
            if (includeSaved)
            {
                // could be optimized by instead updating the Character.cs statvalues dictionary whenever the CharacterInfo.cs values change
                statValue += Info.GetSavedStatValue(statType);
            }
            if (wearableStatValues.TryGetValue(statType, out float wearableValue))
            {
                statValue += wearableValue;
            }
            foreach (var heldItem in HeldItems)
            {
                if (heldItem.GetComponent<Holdable>() is Holdable holdable  &&
                    holdable.HoldableStatValues.TryGetValue(statType, out float holdableValue))
                {
                    statValue += holdableValue;
                }
            }
            return statValue;
        }

        public void OnWearablesChanged()
        {
            HashSet<Wearable> handledWearables = new HashSet<Wearable>();
            wearableStatValues.Clear();
            wearableSkillModifiers.Clear();
            for (int i = 0; i < Inventory.Capacity; i++)
            {
                if (Inventory.SlotTypes[i] != InvSlotType.Any && Inventory.SlotTypes[i] != InvSlotType.LeftHand && Inventory.SlotTypes[i] != InvSlotType.RightHand
                    && Inventory.GetItemAt(i)?.GetComponent<Wearable>() is Wearable wearable)
                {
                    if (handledWearables.Contains(wearable)) { continue; }
                    if (!wearable.HasRequiredContainedItems(this, addMessage: false)) { continue; }

                    handledWearables.Add(wearable);

                    foreach (var statValuePair in wearable.WearableStatValues)
                    {
                        if (wearableStatValues.ContainsKey(statValuePair.Key))
                        {
                            wearableStatValues[statValuePair.Key] += statValuePair.Value;
                        }
                        else
                        {
                            wearableStatValues.Add(statValuePair.Key, statValuePair.Value);
                        }
                    }
                    foreach (var skillModifier in wearable.SkillModifiers)
                    {
                        if (wearableSkillModifiers.ContainsKey(skillModifier.Key))
                        {
                            wearableSkillModifiers[skillModifier.Key] += skillModifier.Value;
                        }
                        else
                        {
                            wearableSkillModifiers.Add(skillModifier.Key, skillModifier.Value);
                        }
                    }
                }
            }
        }

        public void ChangeStat(StatTypes statType, float value)
        {
            if (statValues.ContainsKey(statType))
            {
                statValues[statType] += value;
            }
            else
            {
                statValues.Add(statType, value);
            }
        }
        
        private static StatTypes GetSkillStatType(Identifier skillIdentifier)
        {
            // Using this method to translate between skill identifiers and stat types. Feel free to replace it if there's a better way
            switch (skillIdentifier.Value.ToLowerInvariant())
            {
                case "electrical":
                    return StatTypes.ElectricalSkillBonus;
                case "helm":
                    return StatTypes.HelmSkillBonus;
                case "mechanical":
                    return StatTypes.MechanicalSkillBonus;
                case "medical":
                    return StatTypes.MedicalSkillBonus;
                case "weapons":
                    return StatTypes.WeaponsSkillBonus;
                default:
                    return StatTypes.None;
            }
        }

        private AbilityFlags abilityFlags;

        public void AddAbilityFlag(AbilityFlags abilityFlag)
        {
            abilityFlags |= abilityFlag;
        }

        public void RemoveAbilityFlag(AbilityFlags abilityFlag)
        {
            abilityFlags &= ~abilityFlag;
        }

        public bool HasAbilityFlag(AbilityFlags abilityFlag)
        {
            return abilityFlags.HasFlag(abilityFlag) || CharacterHealth.HasFlag(abilityFlag);
        }

        private readonly Dictionary<TalentResistanceIdentifier, float> abilityResistances = new();

        public float GetAbilityResistance(Identifier resistanceId)
        {
            float resistance = 1f;
            bool hadResistance = false;

            foreach (var (key, value) in abilityResistances)
            {
                if (key.ResistanceIdentifier == resistanceId)
                {
                    resistance *= value;
                    hadResistance = true;
                }
            }

            // NOTE: Resistance is handled as a multiplier here, so 1.0 == 0% resistance
            return hadResistance ? Math.Max(0, resistance) : 1f;
        }

        public float GetAbilityResistance(AfflictionPrefab affliction)
        {
            float resistance = 1f;
            bool hadResistance = false;

            foreach (var (key, value) in abilityResistances)
            {
                if (key.ResistanceIdentifier == affliction.AfflictionType ||
                    key.ResistanceIdentifier == affliction.Identifier)
                {
                    resistance *= value;
                    hadResistance = true;
                }
            }

            // NOTE: Resistance is handled as a multiplier here, so 1.0 == 0% resistance
            return hadResistance ? Math.Max(0, resistance) : 1f;
        }

        public void ChangeAbilityResistance(TalentResistanceIdentifier identifier, float value)
        {
            if (!MathUtils.IsValid(value))
            {
#if DEBUG
                DebugConsole.ThrowError($"Attempted to set ability resistance to an invalid value ({value})\n" + Environment.StackTrace.CleanupStackTrace());
#endif
                return;
            }

            if (abilityResistances.ContainsKey(identifier))
            {
                abilityResistances[identifier] *= value;
            }
            else
            {
                abilityResistances.Add(identifier, value);
            }
        }

        public void RemoveAbilityResistance(TalentResistanceIdentifier identifier) => abilityResistances.Remove(identifier);

        public bool IsFriendly(Character other) => IsFriendly(this, other);

        public static bool IsFriendly(Character me, Character other) => IsOnFriendlyTeam(me, other) && IsSameSpeciesOrGroup(me, other);

        public static bool IsOnFriendlyTeam(CharacterTeamType myTeam, CharacterTeamType otherTeam)
        {
            if (myTeam == otherTeam) { return true; }
            return myTeam switch
            {
                // NPCs are friendly to the same team and the friendly NPCs
                CharacterTeamType.Team1 or CharacterTeamType.Team2 => otherTeam == CharacterTeamType.FriendlyNPC,
                // Friendly NPCs are friendly to both player teams
                CharacterTeamType.FriendlyNPC => otherTeam is CharacterTeamType.Team1 or CharacterTeamType.Team2,
                // None (bandits and such) consider friendly NPCs friendly, not attacking them unless they attack first
                // Otherwise bandits would for example attach the hostages.
                CharacterTeamType.None => otherTeam == CharacterTeamType.FriendlyNPC,
                _ => true
            };
        }

        public static bool IsOnFriendlyTeam(Character me, Character other) => IsOnFriendlyTeam(me.TeamID, other.TeamID);
        public bool IsOnFriendlyTeam(Character other) => IsOnFriendlyTeam(TeamID, other.TeamID);
        public bool IsOnFriendlyTeam(CharacterTeamType otherTeam) => IsOnFriendlyTeam(TeamID, otherTeam);

        public bool IsTryingToAttack(Entity other)
        {
            if (AIController == null) { return false; }
            if (other is Character character)
            {
                if (character.IsDead || character.IsIncapacitated)
                {
                    return false;
                }
            }

            return AIController.TryGetAttackTarget(out Entity attackTarget) && attackTarget == other;
        }

        /// <summary>
        /// Can this character interact with items on the given sub for purposes such as cleanup, refueling, and finding items to use?
        /// </summary>
        public bool IsAllowedToInteractWithItemsOnSub(Submarine sub) => IsHomeSubmarine(sub);

        public bool IsHomeSubmarine(Submarine sub)
        {
            // Any sub belonging to the character's team always works
            if (sub.TeamID == TeamID)
            {
                return true;
            }
            
            // For FriendlyNPCs, allow if both they and the target are in a friendly outpost (assuming there can only ever be one outpost loaded...)
            if (TeamID == CharacterTeamType.FriendlyNPC
                && sub.Info.IsOutpost
                && IsOnFriendlyTeam(sub.TeamID))
            {
                return true;
            }
            
            return false;
        }

        /// <summary>
        /// Can the AI spawn items it needs for its objectives (fuel, medicine, oxygen, etc) if it can't find any?
        /// Not allowed for player teams, nor in player-owned outposts, because the spawned items could be duplicated endlessly.
        /// </summary>
        public bool CanSpawnMissingItems => !IsOnPlayerTeam && !Level.IsLoadedTeam1Outpost;

        public bool IsSameSpeciesOrGroup(Character other) => IsSameSpeciesOrGroup(this, other);

        public static bool IsSameSpeciesOrGroup(Character me, Character other) => 
            other.SpeciesName == me.SpeciesName || 
            CharacterParams.CompareGroup(me.Group, other.Group) || 
            CharacterParams.CompareGroup(me.Group, other.ForceFriendlyWithGroup) || 
            CharacterParams.CompareGroup(me.ForceFriendlyWithGroup, other.ForceFriendlyWithGroup);
        
        public bool MatchesSpeciesNameOrGroup(Identifier speciesNameOrGroup) => Prefab.MatchesSpeciesNameOrGroup(speciesNameOrGroup);

        public void StopClimbing()
        {
            AnimController.StopClimbing();
            ReleaseSecondaryItem();
        }
    }

    public class ActiveTeamChange
    {
        public CharacterTeamType DesiredTeamId { get; }
        public enum TeamChangePriorities
        {
            Base, // given to characters when generated or when their base team is set
            Willful, // cognitive, willful team changes, such as prisoners escaping 
            Absolute // possession, insanity, the like
        }
        public TeamChangePriorities TeamChangePriority { get; }
        public bool AggressiveBehavior { get; }

        public ActiveTeamChange(CharacterTeamType desiredTeamId, TeamChangePriorities teamChangePriority, bool aggressiveBehavior = false)
        {
            DesiredTeamId = desiredTeamId;
            TeamChangePriority = teamChangePriority;
            AggressiveBehavior = aggressiveBehavior;
        }
    }

    internal sealed class AbilityCharacterLoot : AbilityObject, IAbilityCharacter
    {
        public Character Character { get; set; }

        public AbilityCharacterLoot(Character character)
        {
            Character = character;
        }
    }

    class AbilityCharacterKill : AbilityObject, IAbilityCharacter
    {
        public AbilityCharacterKill(Character character, Character killer)
        {
            Character = character;
            Killer = killer;
        }
        public Character Character { get; set; }
        public Character Killer { get; set; }
    }

    class AbilityAttackData : AbilityObject, IAbilityCharacter
    {
        public float DamageMultiplier { get; set; } = 1f;
        public float AddedPenetration { get; set; } = 0f;
        public List<Affliction> Afflictions { get; set; }
        public bool ShouldImplode { get; set; } = false;
        public Attack SourceAttack { get; }
        public Character Character { get; set; }
        public Character Attacker { get; set; }

        public AbilityAttackData(Attack sourceAttack, Character target, Character attacker)
        {
            SourceAttack = sourceAttack;
            Character = target;
            if (attacker != null)
            {
                Attacker = attacker;
                attacker.CheckTalents(AbilityEffectType.OnAttack, this);
                target.CheckTalents(AbilityEffectType.OnAttacked, this);
                DamageMultiplier *= 1 + attacker.GetStatValue(StatTypes.AttackMultiplier);
                if (attacker.TeamID == target.TeamID)
                {
                    DamageMultiplier *= 1 + attacker.GetStatValue(StatTypes.TeamAttackMultiplier);
                }
            }
        }
    }

    class AbilityAttackResult : AbilityObject, IAbilityAttackResult
    {
        public AttackResult AttackResult { get; set; }

        public AbilityAttackResult(AttackResult attackResult)
        {
            AttackResult = attackResult;
        }
    }

    class AbilityCharacterKiller : AbilityObject, IAbilityCharacter
    {
        public AbilityCharacterKiller(Character character)
        {
            Character = character;
        }
        public Character Character { get; set; }
    }

    class AbilityOrderedCharacter : AbilityObject, IAbilityCharacter
    {
        public AbilityOrderedCharacter(Character character)
        {
            Character = character;
        }
        public Character Character { get; set; }
    }

    class AbilityItemSelected : AbilityObject, IAbilityItem
    {
        public AbilityItemSelected(Item item)
        {
            Item = item;
        }
        public Item Item { get; set; }
    }
}
