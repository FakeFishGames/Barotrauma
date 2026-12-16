using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma.Extensions;
using Barotrauma.MapCreatures.Behavior;

namespace Barotrauma.Items.Components
{
    public interface IRepairToolDamageable
    {
        void OnDamageRepairTool(RepairTool repairTool, Character user, Vector2 hitPosition, float damage, float deltaTime, float degreeOfSuccess, Body targetBody);
    }

    public partial class RepairTool : ItemComponent
    {
        public enum UseEnvironment
        {
            Air, Water, Both, None
        };

        private readonly HashSet<Identifier> fixableEntities;
        private readonly HashSet<Identifier> nonFixableEntities;
        private Vector2 pickedPosition;
        private float activeTimer;

        /// <summary>
        /// If set, controls the rotation of the tool.
        /// </summary>
        private Turret turret;

        private Vector2 debugRayStartPos, debugRayEndPos;

        /// <summary>
        /// Is the repair tool currently firing (being used)?
        /// </summary>
        private bool isFiring;

        private readonly List<Body> ignoredBodies = new List<Body>();

        [Serialize("Both", IsPropertySaveable.No, description: "Can the item be used in air, water or both.")]
        public UseEnvironment UsableIn
        {
            get; set;
        }

        [Serialize(false, IsPropertySaveable.No, description: "When set to true, the item cannot be used by a character. Used by repair tools that are part of turrets.")]
        public bool DisallowUsingByCharacters
        {
            get;
            set;
        }

        [Serialize(0.0f, IsPropertySaveable.No, description: "The distance at which the item can repair targets.")]
        public float Range { get; set; }

        [Serialize(0.0f, IsPropertySaveable.No, description: "Random spread applied to the firing angle when used by a character with sufficient skills to use the tool (in degrees).")]
        public float Spread
        {
            get;
            set;
        }

        [Serialize(0.0f, IsPropertySaveable.No, description: "Random spread applied to the firing angle when used by a character with insufficient skills to use the tool (in degrees).")]
        public float UnskilledSpread
        {
            get;
            set;
        }

        [Serialize(0.0f, IsPropertySaveable.No, description: "How many units of damage the item removes from structures per second.")]
        public float StructureFixAmount
        {
            get; set;
        }

        [Serialize(0.0f, IsPropertySaveable.No, description: "How much damage is applied to ballast flora.")]
        public float FireDamage
        {
            get; set;
        }

        [Serialize(0.0f, IsPropertySaveable.No, description: "How many units of damage the item removes from destructible level walls per second.")]
        public float LevelWallFixAmount
        {
            get; set;
        }

        [Serialize(0.0f, IsPropertySaveable.No, description: "How much the item decreases the size of fires per second.")]
        public float ExtinguishAmount
        {
            get; set;
        }

        [Serialize(0.0f, IsPropertySaveable.No, description: "How much water the item provides to planters per second.")]
        public float WaterAmount { get; set; }
        
        [Serialize(0.0f, IsPropertySaveable.No, description: "How much fertilizer the item provides to planters per second.")]
        public float FertilizerAmount { get; set; }

        [Serialize("0.0,0.0", IsPropertySaveable.No, description: "The position of the barrel as an offset from the item's center (in pixels).")]
        public Vector2 BarrelPos { get; set; }

        [Serialize(false, IsPropertySaveable.No, description: "Can the item repair things through walls.")]
        public bool RepairThroughWalls { get; set; }

        [Serialize(false, IsPropertySaveable.No, description: "Can the item repair multiple things at once, or will it only affect the first thing the ray from the barrel hits.")]
        public bool RepairMultiple { get; set; }

        [Serialize(true, IsPropertySaveable.No, description: "Can the item repair multiple walls at once? Only relevant if RepairMultiple is true.")]
        public bool RepairMultipleWalls { get; set; }

        [Serialize(false, IsPropertySaveable.No, description: "Can the item repair things through holes in walls.")]
        public bool RepairThroughHoles { get; set; }

        [Serialize(100.0f, IsPropertySaveable.No, description: "How far two walls need to not be considered overlapping and to stop the ray.")]
        public float MaxOverlappingWallDist { get; set; }

        [Serialize(1.0f, IsPropertySaveable.No, description: "How fast the tool detaches level resources (e.g. minerals). Acts as a multiplier on the speed: with a value of 2, detaching an item whose DeattachDuration is set to 30 seconds would take 15 seconds.")]
        public float DeattachSpeed { get; set; }

        [Serialize(true, IsPropertySaveable.No, description: "Can the item hit doors.")]
        public bool HitItems { get; set; }

        [Serialize(false, IsPropertySaveable.No, description: "Can the item hit broken doors.")]
        public bool HitBrokenDoors { get; set; }

        [Serialize(false, IsPropertySaveable.No, description: "Should the tool ignore characters? Enabled e.g. for fire extinguisher.")]
        public bool IgnoreCharacters { get; set; }

        [Serialize(0.0f, IsPropertySaveable.No, description: "The probability of starting a fire somewhere along the ray fired from the barrel (for example, 0.1 = 10% chance to start a fire during a second of use).")]
        public float FireProbability { get; set; }

        [Serialize(0.0f, IsPropertySaveable.No, description: "Force applied to the entity the ray hits.")]
        public float TargetForce { get; set; }

        [Serialize(0.0f, IsPropertySaveable.No, description: "Rotation of the barrel in degrees."), Editable(MinValueFloat = 0, MaxValueFloat = 360, VectorComponentLabels = new string[] { "editable.minvalue", "editable.maxvalue" })]
        public float BarrelRotation
        {
            get; set;
        }

        public Vector2 TransformedBarrelPos
        {
            get
            {
                if (item.body == null && turret == null) { return BarrelPos; }
                Matrix bodyTransform = Matrix.CreateRotationZ((item.body?.Rotation ?? 0.0f) + MathHelper.ToRadians(BarrelRotation) + TurretRotation);
                Vector2 flippedPos = BarrelPos;
                if (item.body != null && item.body.Dir < 0.0f) { flippedPos.X = -flippedPos.X; }
                return Vector2.Transform(flippedPos, bodyTransform);
            }
        }

        private float TurretRotation => -(turret?.BarrelRotation ?? 0.0f);

        public RepairTool(Item item, ContentXElement element)
            : base(item, element)
        {
            this.item = item;

            if (element.GetAttribute("limbfixamount") != null)
            {
                DebugConsole.ThrowError("Error in item \"" + item.Name + "\" - RepairTool damage should be configured using a StatusEffect with Afflictions, not the limbfixamount attribute.",
                    contentPackage: element.ContentPackage);
            }

            fixableEntities = new HashSet<Identifier>();
            nonFixableEntities = new HashSet<Identifier>();
            foreach (var subElement in element.Elements())
            {
                switch (subElement.Name.ToString().ToLowerInvariant())
                {
                    case "fixable":
                        if (subElement.GetAttribute("name") != null)
                        {
                            DebugConsole.ThrowError("Error in RepairTool " + item.Name + " - use identifiers instead of names to configure fixable entities.",
                                contentPackage: element.ContentPackage);
                            fixableEntities.Add(subElement.GetAttribute("name").Value.ToIdentifier());
                        }
                        else
                        {
                            foreach (Identifier id in subElement.GetAttributeIdentifierArray("identifier", Array.Empty<Identifier>()))
                            {
                                fixableEntities.Add(id);
                            }
                        }
                        break;
                    case "nonfixable":
                        foreach (Identifier id in subElement.GetAttributeIdentifierArray("identifier", Array.Empty<Identifier>()))
                        {
                            nonFixableEntities.Add(id);
                        }
                        break;
                }
            }
            item.IsShootable = true;
            item.RequireAimToUse = element.Parent.GetAttributeBool(nameof(item.RequireAimToUse), true);
            InitProjSpecific(element);
        }

        partial void InitProjSpecific(ContentXElement element);

        public override void OnItemLoaded()
        {
            base.OnItemLoaded();
            turret = item.GetComponent<Turret>();
        }

        public override void Update(float deltaTime, Camera cam)
        {
            if (Parent is Engine engine)
            {
                if (engine.IsOperating)
                {
                    Use(deltaTime, character: null);
                    isFiring = true;
                }
                else
                {
                    isFiring = false;
                }
            }
            else
            {
                activeTimer -= deltaTime;
                if (activeTimer <= 0.0f) 
                { 
                    IsActive = false;
                    isFiring = false;
                }
            }
        }

        public override bool Use(float deltaTime, Character character = null)
        {
            if (character != null)
            {
                if (DisallowUsingByCharacters) { return false; }
                if (item.RequireAimToUse && !character.IsKeyDown(InputType.Aim)) { return false; }
            }
            
            float degreeOfSuccess = character == null ? 0.5f : DegreeOfSuccess(character);

            bool failed = false;
            if (Rand.Range(0.0f, 0.5f) > degreeOfSuccess)
            {
                ApplyStatusEffects(ActionType.OnFailure, deltaTime, character);
                failed = true;
            }
            if (UsableIn == UseEnvironment.None)
            {
                ApplyStatusEffects(ActionType.OnFailure, deltaTime, character);
                failed = true;
            }
            if (item.InWater)
            {
                if (UsableIn == UseEnvironment.Air)
                {
                    ApplyStatusEffects(ActionType.OnFailure, deltaTime, character);
                    failed = true;
                }
            }
            else
            {
                if (UsableIn == UseEnvironment.Water)
                {
                    ApplyStatusEffects(ActionType.OnFailure, deltaTime, character);
                    failed = true;
                }
            }
            if (failed)
            {
                // Always apply ActionType.OnUse. If doesn't fail, the effect is called later.
                ApplyStatusEffects(ActionType.OnUse, deltaTime, character);
                return false;
            }

            isFiring = true;

            Vector2 rayStart;
            Vector2 rayStartWorld;
            Vector2 sourcePos = character?.AnimController == null ? item.SimPosition : character.AnimController.AimSourceSimPos;

            Vector2 turretFiringPosWorld = turret == null ? Vector2.Zero : turret.GetFiringPosition();

            Vector2 barrelPos =
                turret == null ?
                item.SimPosition + ConvertUnits.ToSimUnits(TransformedBarrelPos) :
                item.SimPosition + ConvertUnits.ToSimUnits(turretFiringPosWorld - item.WorldPosition);
            //make sure there's no obstacles between the base of the item (or the shoulder of the character) and the end of the barrel
            if (Submarine.PickBody(sourcePos, barrelPos, collisionCategory: Physics.CollisionWall | Physics.CollisionLevel | Physics.CollisionItemBlocking) == null)
            {
                //no obstacles -> we start the raycast at the end of the barrel
                rayStart =
                    turret == null ?
                    ConvertUnits.ToSimUnits(item.Position + TransformedBarrelPos) :
                    ConvertUnits.ToSimUnits(item.Position + turretFiringPosWorld - item.WorldPosition);
                rayStartWorld =
                    turret == null ?
                    ConvertUnits.ToSimUnits(item.WorldPosition + TransformedBarrelPos) :
                    ConvertUnits.ToSimUnits(turretFiringPosWorld);
            }
            else
            {
                rayStart = rayStartWorld = Submarine.LastPickedPosition + Submarine.LastPickedNormal * 0.1f;
                if (item.Submarine != null) { rayStartWorld += item.Submarine.SimPosition; }
            }

            //if the calculated barrel pos is in another hull, use the origin of the item to make sure the particles don't end up in an incorrect hull
            if (item.CurrentHull != null)
            {
                var barrelHull = Hull.FindHull(ConvertUnits.ToDisplayUnits(rayStartWorld), item.CurrentHull, useWorldCoordinates: true);
                if (barrelHull != null && barrelHull != item.CurrentHull)
                {
                    if (MathUtils.GetLineWorldRectangleIntersection(ConvertUnits.ToDisplayUnits(sourcePos), ConvertUnits.ToDisplayUnits(rayStart), item.CurrentHull.Rect, out Vector2 hullIntersection))
                    {
                        if (!item.CurrentHull.ConnectedGaps.Any(g => g.Open > 0.0f && Submarine.RectContains(g.Rect, hullIntersection))) 
                        { 
                            Vector2 rayDir = rayStart.NearlyEquals(sourcePos) ? Vector2.Zero : Vector2.Normalize(rayStart - sourcePos);
                            rayStartWorld = ConvertUnits.ToSimUnits(hullIntersection - rayDir * 5.0f);
                            if (item.Submarine != null) { rayStartWorld += item.Submarine.SimPosition; }
                        }
                    }
                }
            }

            float spread = MathHelper.ToRadians(MathHelper.Lerp(UnskilledSpread, Spread, degreeOfSuccess));

            float angle = MathHelper.ToRadians(BarrelRotation) + TurretRotation + spread * Rand.Range(-0.5f, 0.5f);
            float dir = 1;
            if (item.body != null)
            {
                angle += item.body.Rotation;
                dir = item.body.Dir;
            }

            Vector2 ray = ConvertUnits.ToSimUnits(new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * Range * dir);
            Vector2 rayEnd = rayStartWorld + ray;

            ignoredBodies.Clear();
            if (character != null)
            {
                foreach (Limb limb in character.AnimController.Limbs)
                {
                    if (Rand.Range(0.0f, 0.5f) > degreeOfSuccess) { continue; }
                    ignoredBodies.Add(limb.body.FarseerBody);
                }
                ignoredBodies.Add(character.AnimController.Collider.FarseerBody);
            }

            IsActive = true;
            activeTimer = 0.1f;
            
            debugRayStartPos = ConvertUnits.ToDisplayUnits(rayStartWorld);
            debugRayEndPos = ConvertUnits.ToDisplayUnits(rayEnd);

            Submarine parentSub = character?.Submarine ?? item.Submarine;
            if (parentSub == null || item.CurrentHull == null)
            {
                //item is outside -> need to do the ray cast in nearby subs' coordinate spaces too
                //characters outside subs are in world space, so the casts in the subs' coordinate spaces can't see them:
                //check how far the ray can go before hitting one, so the walls behind the character don't get hit
                float maxFractionInSubs = 1.0f;
                if (!RepairMultiple && !IgnoreCharacters &&
                    Submarine.PickBody(rayStartWorld, rayEnd, ignoredBodies, Physics.CollisionCharacter) != null)
                {
                    maxFractionInSubs = Submarine.LastPickedFraction;
                }
                foreach (Submarine sub in Submarine.Loaded)
                {
                    Rectangle subBorders = sub.Borders;
                    subBorders.Location += new Point((int)sub.WorldPosition.X, (int)sub.WorldPosition.Y - sub.Borders.Height);
                    if (!MathUtils.CircleIntersectsRectangle(item.WorldPosition, Range * 5.0f, subBorders))
                    {
                        continue;
                    }
                    Repair(rayStartWorld - sub.SimPosition, rayEnd - sub.SimPosition, deltaTime, character, degreeOfSuccess, ignoredBodies, maxFractionInSubs);
                }
                Repair(rayStartWorld, rayEnd, deltaTime, character, degreeOfSuccess, ignoredBodies);
            }
            else
            {
                Repair(rayStartWorld - parentSub.SimPosition, rayEnd - parentSub.SimPosition, deltaTime, character, degreeOfSuccess, ignoredBodies);
            }
            
            UseProjSpecific(deltaTime, rayStartWorld, rayStartWorld + ray * lastPickedFraction);

            return true;
        }


        partial void UseProjSpecific(float deltaTime, Vector2 raystart, Vector2 rayEnd);

        private static readonly List<Body> hitBodies = new List<Body>();
        private readonly HashSet<Character> hitCharacters = new HashSet<Character>();
        private readonly List<FireSource> fireSourcesInRange = new List<FireSource>();
        private float lastPickedFraction = 0.0f;

        /// <param name="maxFraction">Bodies further along the ray than this are not affected. Only used when RepairMultiple is false.</param>
        private void Repair(Vector2 rayStart, Vector2 rayEnd, float deltaTime, Character user, float degreeOfSuccess, List<Body> ignoredBodies, float maxFraction = 1.0f)
        {
            var collisionCategories = Physics.CollisionWall | Physics.CollisionItem | Physics.CollisionLevel | Physics.CollisionRepairableWall | Physics.CollisionItemBlocking;
            if (!IgnoreCharacters)
            {
                collisionCategories |= Physics.CollisionCharacter;
            }

            //if the item can cut off limbs, activate nearby bodies to allow the raycast to hit them
            if (CanSeverJoints(ActionType.OnUse) || CanSeverJoints(ActionType.OnSuccess))
            {
                float rangeSqr = ConvertUnits.ToSimUnits(Range);
                rangeSqr *= rangeSqr;
                foreach (Character c in Character.CharacterList)
                {
                    if (!c.Enabled || !c.AnimController.BodyInRest) { continue; }
                    //do a broad check first
                    if (Math.Abs(c.WorldPosition.X - item.WorldPosition.X) > 1000.0f) { continue; }
                    if (Math.Abs(c.WorldPosition.Y - item.WorldPosition.Y) > 1000.0f) { continue; }
                    foreach (Limb limb in c.AnimController.Limbs)
                    {
                        if (Vector2.DistanceSquared(limb.SimPosition, item.SimPosition) < rangeSqr && Vector2.Dot(rayEnd - rayStart, limb.SimPosition - rayStart) > 0)
                        {
                            c.AnimController.BodyInRest = false;
                            break;
                        }
                    }
                }
            }

            bool CanSeverJoints(ActionType type)
            {
                foreach (StatusEffect statusEffect in GetStatusEffectsOfType(type))
                {
                    if (statusEffect.SeverLimbsProbability > 0) { return true; }
                }
                if (turret?.GetActiveTurretAmmo() is TurretAmmo turretAmmo)
                {
                    foreach (StatusEffect statusEffect in turretAmmo.GetHitStatusEffects(type))
                    {
                        if (statusEffect.SeverLimbsProbability > 0) { return true; }
                    }
                }
                return false;
            }

            lastPickedFraction = 0.0f;
            if (RepairMultiple)
            {
                var bodies = Submarine.PickBodies(rayStart, rayEnd, ignoredBodies, collisionCategories,
                    ignoreSensors: false,
                    customPredicate: (Fixture f) =>
                    {
                        if (TriggerComponent.IsTriggerComponentSensor(f)) { return false; }
                        if (f.IsSensor || f.CollisionCategories == Physics.CollisionRepairableWall)
                        {
                            if (RepairThroughHoles && f.Body?.UserData is Structure) { return false; }
                            if (f.Body?.UserData is PhysicsBody) { return false; }
                        }
                        if (item.StaticFixtures.Contains(f)) { return false; }
                        if (f.Body?.UserData is Item it && it.GetComponent<Planter>() != null) { return false; }
                        if (f.Body?.UserData as string == "ruinroom") { return false; }
                        if (f.Body?.UserData is VineTile && !(FireDamage > 0)) { return false; }
                        return true;
                    },
                    allowInsideFixture: true);

                hitBodies.Clear();
                hitBodies.AddRange(bodies.Distinct());

                lastPickedFraction = Submarine.LastPickedFraction;
                Type lastHitType = null;
                hitCharacters.Clear();
                foreach (Body body in hitBodies)
                {
                    //trigger hitboxes should block the ray the same way as the item itself would
                    Type bodyType = body.UserData is TriggerComponent ? typeof(Item) : body.UserData?.GetType();
                    if (!RepairThroughWalls && bodyType != null && bodyType != lastHitType)
                    {
                        //stop the ray if it already hit a door/wall and is now about to hit some other type of entity
                        if (lastHitType == typeof(Item) || lastHitType == typeof(Structure)) { break; }
                    }
                    if (!RepairMultipleWalls && (bodyType == typeof(Structure) || (body.UserData as Item)?.GetComponent<Door>() != null)) { break; }

                    Character hitCharacter = null;
                    if (body.UserData is Limb limb)
                    {
                        hitCharacter = limb.character;
                    }
                    else if (body.UserData is Character character)
                    {
                        hitCharacter = character;
                    }
                    //only do damage once to each character even if they ray hit multiple limbs
                    if (hitCharacter != null)
                    {
                        if (hitCharacters.Contains(hitCharacter)) { continue; }
                        hitCharacters.Add(hitCharacter);
                    }

                    //if repairing through walls is not allowed and the next wall is more than 100 pixels away from the previous one, stop here
                    //(= repairing multiple overlapping walls is allowed as long as the edges of the walls are less than MaxOverlappingWallDist pixels apart)
                    float thisBodyFraction = Submarine.LastPickedBodyDist(body);
                    if (!RepairThroughWalls && lastHitType == typeof(Structure) && Range * (thisBodyFraction - lastPickedFraction) > MaxOverlappingWallDist)
                    {
                        break;
                    }
                    pickedPosition = rayStart + (rayEnd - rayStart) * thisBodyFraction;
                    if (FixBody(user, pickedPosition, deltaTime, degreeOfSuccess, body))
                    {
                        lastPickedFraction = thisBodyFraction;
                        if (bodyType != null) { lastHitType = bodyType; }
                    }
                }
            }
            else
            {
                var pickedBody = Submarine.PickBody(rayStart, rayEnd,
                    ignoredBodies, collisionCategories,
                    ignoreSensors: false,
                    customPredicate: (Fixture f) =>
                    {
                        if (f.Body?.UserData is Gap) { return false; }
                        if (TriggerComponent.IsTriggerComponentSensor(f)) { return false; }
                        if (f.IsSensor || f.CollisionCategories == Physics.CollisionRepairableWall)
                        {
                            if (RepairThroughHoles && f.Body?.UserData is Structure) { return false; }
                            if (f.Body?.UserData is PhysicsBody) { return false; }
                        }
                        if (f.Body?.UserData as string == "ruinroom") { return false; }
                        if (f.Body?.UserData is VineTile && !(FireDamage > 0)) { return false; }
                        if (item.StaticFixtures.Contains(f)) { return false; }

                        if ((f.Body?.UserData as Item ?? TriggerComponent.GetTriggerComponentItem(f)) is Item targetItem)
                        {
                            if (!HitItems) { return false; }
                            if (HitBrokenDoors)
                            {
                                if (targetItem.GetComponent<Door>() == null && targetItem.Condition <= 0) { return false; }
                            }
                            else
                            {
                                if (targetItem.Condition <= 0) { return false; }
                            }
                        }
                        return f.Body?.UserData != null;
                    },
                    allowInsideFixture: true);
                pickedPosition = Submarine.LastPickedPosition;
                if (Submarine.LastPickedFraction <= maxFraction)
                {
                    FixBody(user, pickedPosition, deltaTime, degreeOfSuccess, pickedBody);
                }
                lastPickedFraction = Submarine.LastPickedFraction;
            }
            
            if (ExtinguishAmount > 0.0f && item.CurrentHull != null)
            {
                fireSourcesInRange.Clear();
                //step along the ray in 10% intervals, collecting all fire sources in the range
                for (float x = 0.0f; x <= lastPickedFraction; x += 0.1f)
                {
                    Vector2 displayPos = ConvertUnits.ToDisplayUnits(rayStart + (rayEnd - rayStart) * x);
                    if (item.CurrentHull.Submarine != null) { displayPos += item.CurrentHull.Submarine.Position; }

                    Hull hull = Hull.FindHull(displayPos, item.CurrentHull);
                    if (hull == null) continue;
                    foreach (FireSource fs in hull.FireSources)
                    {
                        if (fs.IsInDamageRange(displayPos, 100.0f) && !fireSourcesInRange.Contains(fs))
                        {
                            fireSourcesInRange.Add(fs);
                        }
                    }
                    foreach (FireSource fs in hull.FakeFireSources)
                    {
                        if (fs.IsInDamageRange(displayPos, 100.0f) && !fireSourcesInRange.Contains(fs))
                        {
                            fireSourcesInRange.Add(fs);
                        }
                    }
                }

                foreach (FireSource fs in fireSourcesInRange)
                {
                    fs.Extinguish(deltaTime, ExtinguishAmount);
#if SERVER
                    if (!(fs is DummyFireSource))
                    {
                        GameMain.Server.KarmaManager.OnExtinguishingFire(user, deltaTime);     
                    }               
#endif
                }
            }

            if (WaterAmount > 0.0f
                && (UsableIn != UseEnvironment.Air || !item.InWater)) // if the watering tool itself is in water, respect the UsableIn definition
            {
                ApplySprayToPlanters(rayStart, collisionCategories, watering: true, fertilizing: false, deltaTime, user);
            }

            if (FertilizerAmount > 0.0f)
            {
                ApplySprayToPlanters(rayStart, collisionCategories, watering: false, fertilizing: true, deltaTime, user);
            }

            if (GameMain.NetworkMember == null || GameMain.NetworkMember.IsServer)
            {
                if (Rand.Range(0.0f, 1.0f) < FireProbability * deltaTime && item.CurrentHull != null)
                {
                    Vector2 displayPos = ConvertUnits.ToDisplayUnits(rayStart + (rayEnd - rayStart) * lastPickedFraction * 0.9f);
                    if (item.CurrentHull.Submarine != null) { displayPos += item.CurrentHull.Submarine.Position; }
                    new FireSource(displayPos, sourceCharacter: user);
                }
            }
        }

        private void ApplySprayToPlanters(Vector2 rayStart, Category collisionCategories, bool watering, bool fertilizing, float deltaTime, Character user)
        {
            if (item.Submarine == null) { return; }

            Vector2 sprayedPos = ConvertUnits.ToDisplayUnits(rayStart + item.Submarine.SimPosition);

            foreach (Item planterItem in Item.PlanterItems)
            {
                if (planterItem.Submarine != item.Submarine) { continue; }
                if (planterItem.GetComponent<Planter>() is not Planter planter) { continue; }
                if (!planter.HasBeenPlaced) { continue; }
                if (watering && planterItem.InWater) { continue; } // if the planter itself is in water, watering cans are no use

                Rectangle planterRect = planterItem.WorldRect;
                planterRect.Y -= planterRect.Height;

                bool canHit = false;
                
                // Check that the spray hits the planter (horizontally aligned, below the spray, within range)
                if (planterRect.Left < sprayedPos.X && planterRect.Right > sprayedPos.X
                    && planterRect.Bottom < sprayedPos.Y
                    && sprayedPos.Y - planterRect.Bottom <= Range)
                {
                    // Check that the spray doesn't get blocked by the sub
                    if (Submarine.PickBody(rayStart, planterItem.SimPosition, ignoredBodies, collisionCategories) == null)
                    {
                        canHit = true;
                    }
                }

                if (!canHit && user is { IsBot: true })
                {
                    //aiming with the fertilizer and watering can is quite finicky:
                    //let's cut the bots some slack and let them hit the planter they're trying to hit
                    canHit = 
                        user.AIController is HumanAIController humanAi && 
                        humanAi.ObjectiveManager.GetActiveObjective() is AIObjectiveOperateItem operateObjective &&
                        operateObjective.Component == this && operateObjective.OperateTarget == planter.Item;
                }

                if (canHit)
                {
                    if (watering) { planter.AddWater(WaterAmount, user, deltaTime); }
                    if (fertilizing) { planter.AddFertilizer(FertilizerAmount, user, deltaTime); }
                }                
            }
        }

        private bool FixBody(Character user, Vector2 hitPosition, float deltaTime, float degreeOfSuccess, Body targetBody)
        {
            if (targetBody?.UserData == null) { return false; }

            float prevItemCondition = 0.0f;
            float prevDoorStuck = 0.0f;

            if (targetBody.UserData is Structure targetStructure)
            {
                if (targetStructure.IsPlatform) { return false; }
                int sectionIndex = targetStructure.FindSectionIndex(ConvertUnits.ToDisplayUnits(pickedPosition));
                if (sectionIndex < 0) { return false; }

                if (!fixableEntities.Contains("structure") && !fixableEntities.Contains(targetStructure.Prefab.Identifier)) { return true; }
                if (nonFixableEntities.Contains(targetStructure.Prefab.Identifier) || nonFixableEntities.Any(t => targetStructure.Tags.Contains(t))) { return false; }

                ApplyStatusEffectsOnTarget(user, deltaTime, ActionType.OnUse, structure: targetStructure);
                ApplyStatusEffectsOnTarget(user, deltaTime, ActionType.OnSuccess, structure: targetStructure);
                FixStructureProjSpecific(user, deltaTime, targetStructure, sectionIndex);

                float structureFixAmount = StructureFixAmount * (turret?.GetActiveTurretAmmo()?.StructureFixAmountMultiplier ?? 1.0f);
                if (user != null)
                {
                    if (structureFixAmount >= 0f)
                    {
                        structureFixAmount *= 1 + user.GetStatValue(StatTypes.RepairToolStructureRepairMultiplier);
                        structureFixAmount *= 1 + item.GetQualityModifier(Quality.StatType.RepairToolStructureRepairMultiplier);
                    }
                    else
                    {
                        structureFixAmount *= 1 + user.GetStatValue(StatTypes.RepairToolStructureDamageMultiplier);
                        structureFixAmount *= 1 + item.GetQualityModifier(Quality.StatType.RepairToolStructureDamageMultiplier);
                    }
                }

                var didLeak = targetStructure.SectionIsLeakingFromOutside(sectionIndex);

                targetStructure.AddDamage(sectionIndex, -structureFixAmount * degreeOfSuccess, user);

                if (didLeak && !targetStructure.SectionIsLeakingFromOutside(sectionIndex))
                {
                    user.CheckTalents(AbilityEffectType.OnRepairedOutsideLeak);
                }

                //if the next section is small enough, apply the effect to it as well
                //(to make it easier to fix a small "left-over" section)
                for (int i = -1; i < 2; i += 2)
                {
                    int nextSectionLength = targetStructure.SectionLength(sectionIndex + i);
                    if ((sectionIndex == 1 && i == -1) ||
                        (sectionIndex == targetStructure.SectionCount - 2 && i == 1) ||
                        (nextSectionLength > 0 && nextSectionLength < Structure.WallSectionSize * 0.3f))
                    {
                        //targetStructure.HighLightSection(sectionIndex + i);
                        targetStructure.AddDamage(sectionIndex + i, -structureFixAmount * degreeOfSuccess);
                    }
                }
                return true;
            }
            else if (targetBody.UserData is Voronoi2.VoronoiCell cell && cell.IsDestructible)
            {
                if (Level.Loaded?.ExtraWalls.Find(w => w.Body == cell.Body) is DestructibleLevelWall levelWall)
                {
                    levelWall.AddDamage(-LevelWallFixAmount * deltaTime, ConvertUnits.ToDisplayUnits(hitPosition));
                }
                return true;
            }
            else if (targetBody.UserData is LevelObject levelObject && levelObject.Prefab.TakeLevelWallDamage)
            {
                levelObject.AddDamage(-LevelWallFixAmount, deltaTime, item);                
                return true;
            }
            else if (targetBody.UserData is Character targetCharacter)
            {
                if (targetCharacter.Removed) { return false; }
                targetCharacter.LastDamageSource = item;
                Limb closestLimb = null;
                float closestDist = float.MaxValue;
                foreach (Limb limb in targetCharacter.AnimController.Limbs)
                {
                    if (limb.Removed || limb.IgnoreCollisions || limb.Hidden || limb.IsSevered) { continue; }
                    float dist = Vector2.DistanceSquared(item.SimPosition, limb.SimPosition);
                    if (dist < closestDist)
                    {
                        closestLimb = limb;
                        closestDist = dist;
                    }
                }

                if (closestLimb != null && !MathUtils.NearlyEqual(TargetForce, 0.0f))
                {
                    Vector2 dir = closestLimb.WorldPosition - item.WorldPosition;
                    dir = dir.LengthSquared() < 0.0001f ? Vector2.UnitY : Vector2.Normalize(dir);
                    closestLimb.body.ApplyForce(dir * TargetForce, maxVelocity: 10.0f);
                }

                ApplyStatusEffectsOnTarget(user, deltaTime, ActionType.OnUse, character: targetCharacter, limb: closestLimb);
                ApplyStatusEffectsOnTarget(user, deltaTime, ActionType.OnSuccess, character: targetCharacter, limb: closestLimb);
                FixCharacterProjSpecific(user, deltaTime, targetCharacter);
                return true;
            }
            else if (targetBody.UserData is Limb targetLimb)
            {
                if (targetLimb.character == null || targetLimb.character.Removed) { return false; }

                if (!MathUtils.NearlyEqual(TargetForce, 0.0f))
                {
                    Vector2 dir = targetLimb.WorldPosition - item.WorldPosition;
                    dir = dir.LengthSquared() < 0.0001f ? Vector2.UnitY : Vector2.Normalize(dir);
                    targetLimb.body.ApplyForce(dir * TargetForce, maxVelocity: 10.0f);
                }

                targetLimb.character.LastDamageSource = item;
                ApplyStatusEffectsOnTarget(user, deltaTime, ActionType.OnUse, character: targetLimb.character, limb: targetLimb);
                ApplyStatusEffectsOnTarget(user, deltaTime, ActionType.OnSuccess, character: targetLimb.character, limb: targetLimb);
                FixCharacterProjSpecific(user, deltaTime, targetLimb.character);
                return true;
            }
            else if (targetBody.UserData is Barotrauma.Item or Holdable or TriggerComponent)
            {
                //sensor triggers are filtered out when picking the bodies, so any trigger here is a hitbox of the item
                Item targetItem = targetBody.UserData switch
                {
                    Holdable holdable => holdable.Item,
                    TriggerComponent trigger => trigger.Item,
                    _ => (Item)targetBody.UserData
                };
                if (!HitItems || !targetItem.IsInteractable(user)) { return false; }

                prevDoorStuck = targetItem.GetComponent<Door>()?.Stuck ?? 0.0f;
                prevItemCondition = targetItem.Condition;

                var levelResource = targetItem.GetComponent<LevelResource>();
                if (levelResource != null && levelResource.Attached &&
                    levelResource.RequiredItems.Any() &&
                    (SelfMatchesRequiredItems(levelResource) || levelResource.HasRequiredItems(user, addMessage: false)))
                {
                    //user can be null if the tool isn't operated by a character (e.g. turret-mounted cutters)
                    float addedDetachTime = deltaTime *
                        DeattachSpeed *
                        (1f + (user?.GetStatValue(StatTypes.RepairToolDeattachTimeMultiplier) ?? 0f)) *
                        (1f + item.GetQualityModifier(Quality.StatType.RepairToolDeattachTimeMultiplier));
                    levelResource.DeattachTimer += addedDetachTime;
#if CLIENT
                    if (targetItem.Prefab.ShowHealthBar && Character.Controlled != null &&
                        (user == Character.Controlled || Character.Controlled.CanSeeTarget(item)))
                    {
                        Character.Controlled.UpdateHUDProgressBar(
                            this,
                            targetItem.WorldPosition,
                            levelResource.DeattachTimer / levelResource.DeattachDuration,
                            GUIStyle.Red, GUIStyle.Green, "progressbar.deattaching");
                    }
#endif
                    FixItemProjSpecific(user, deltaTime, targetItem, showProgressBar: false);
                    return true;
                }

                //does this item itself match the requirements of the levelresource
                bool SelfMatchesRequiredItems(LevelResource levelResource)
                {
                    if (!levelResource.RequiredItems.TryGetValue(RelatedItem.RelationType.Equipped, out List<RelatedItem> requiredItems)) { return false; }
                    return requiredItems.Any(ri => ri.MatchesItem(item));
                }

                if (targetItem.Prefab.DamagedByRepairTools) 
                { 
                    if (HitBrokenDoors)
                    {
                        if (targetItem.GetComponent<Door>() == null && targetItem.Condition <= 0) { return false; }
                    }
                    else
                    {
                        if (targetItem.Condition <= 0) { return false; }
                    }

                    targetItem.IsHighlighted = true;
                
                    ApplyStatusEffectsOnTarget(user, deltaTime, ActionType.OnUse, targetItem);
                    ApplyStatusEffectsOnTarget(user, deltaTime, ActionType.OnSuccess, targetItem);

                    if (targetItem.body != null && !MathUtils.NearlyEqual(TargetForce, 0.0f))
                    {
                        Vector2 dir = targetItem.WorldPosition - item.WorldPosition;
                        dir = dir.LengthSquared() < 0.0001f ? Vector2.UnitY : Vector2.Normalize(dir);
                        targetItem.body.ApplyForce(dir * TargetForce, maxVelocity: 10.0f);
                    }

                    FixItemProjSpecific(user, deltaTime, targetItem, showProgressBar: true);                
                }

                float currentDoorStuck = targetItem.GetComponent<Door>()?.Stuck ?? 0.0f;

                targetItem.Components
                    .OfType<IRepairToolDamageable>()
                    .ForEach(c => c.OnDamageRepairTool(this, user, hitPosition, 
                    //react to welding doors as if it was damage, since it's also a harmful action
                    damage: (prevItemCondition - targetItem.Condition) + (currentDoorStuck - prevDoorStuck), 
                    deltaTime, degreeOfSuccess, targetBody));

                return targetItem.Prefab.DamagedByRepairTools;
            }
            else if (targetBody.UserData is BallastFloraBranch branch)
            {
                if (branch.ParentBallastFlora is { } ballastFlora)
                {
                    ballastFlora.DamageBranch(branch, FireDamage * deltaTime, BallastFloraBehavior.AttackType.Fire, user);
                }
            }
            return false;
        }
    
        partial void FixStructureProjSpecific(Character user, float deltaTime, Structure targetStructure, int sectionIndex);
        partial void FixCharacterProjSpecific(Character user, float deltaTime, Character targetCharacter);
        partial void FixItemProjSpecific(Character user, float deltaTime, Item targetItem, bool showProgressBar);

        /// <summary>
        /// Approximate reach of the repair tool, taking the length of the character's arm and the barrel position into account.
        /// </summary>
        public float CalculateReach(Character character)
        {
            float armLength =
                character.AnimController is HumanoidAnimController humanoidAnimController ?
                humanoidAnimController.ArmLength :
                0.0f;
            // This is an approximation, because we don't know the exact reach until the pose is taken.
            // And even then the actual range depends on the direction we are aiming to.
            // Found out that without any multiplier the value (209) is often too short.
            return Range + BarrelPos.X + armLength * 2;
        }

        private float sinTime;
        private float repairTimer;
        private Gap previousGap;
        private readonly float repairTimeOut = 5;
        
        /// <summary>
        /// How far above the planter the cursor should be positioned when watering/fertilizing
        /// </summary>
        private const float AbovePlanterHeight = 10.0f;
        
        public override bool CrewAIOperate(float deltaTime, Character character, AIObjectiveOperateItem objective)
        {
            Gap leak = objective.OperateTarget as Gap;
            Planter planter = (objective.OperateTarget as Item)?.GetComponent<Planter>();
            if (leak == null && planter == null)
            {
                Reset();
                return true;
            }
            if (leak != null)
            {
                if (leak.Submarine == null || leak.Submarine != character.Submarine)
                {
                    Reset();
                    return true;
                }
                if (leak != previousGap)
                {
                    Reset();
                    previousGap = leak;
                }
            }
            Vector2 fromCharacterToTarget = objective.OperateTarget.WorldPosition - character.AnimController.AimSourceWorldPos;
            float dist = fromCharacterToTarget.Length();
            float reach = CalculateReach(character);
            if (dist > reach * 2)
            {
                // Too far away -> consider this done and hope the AI is smart enough to move closer
                Reset();
                return true;
            }
            character.AIController.SteeringManager.Reset();
            if (character.AIController.SteeringManager is IndoorsSteeringManager pathSteering)
            {
                pathSteering.ResetPath();
            }
            if (!character.AnimController.InWater && leak != null)
            {
                if (!character.AnimController.InWater && character.AnimController is HumanoidAnimController humanAnim &&
                    Math.Abs(fromCharacterToTarget.X) < 100.0f && fromCharacterToTarget.Y < 0.0f)
                {
                    humanAnim.Crouch();
                }
            }
            if (!character.IsClimbing)
            {
                if (dist > reach * 0.75f || dist > reach * 0.5f && character.AnimController.Limbs.Any(l => l.InWater))
                {
                    // Steer closer
                    Vector2 dir = Vector2.Normalize(fromCharacterToTarget);
                    if (!character.InWater)
                    {
                        dir.Y = 0;
                    }
                    character.AIController.SteeringManager.SteeringManual(deltaTime, dir);
                }
                else if (!character.IsClimbing)
                {
                    if (dist < reach * 0.25f || 
                        //don't stand right at the position of the planter when watering/fertilizing, it looks weird
                        (planter != null && Math.Abs(fromCharacterToTarget.X) < reach * 0.2f))
                    {
                        // Too close -> steer away
                        character.AIController.SteeringManager.SteeringManual(deltaTime, Vector2.Normalize(character.SimPosition - objective.OperateTarget.SimPosition));
                    }
                }
            }
            if (dist <= reach || character.IsClimbing)
            {
                // In range
                character.CursorPosition = objective.OperateTarget.WorldPosition;
                if (character.Submarine != null)
                {
                    character.CursorPosition -= character.Submarine.Position;
                }
                if (planter != null)
                {
                    //watering/fertilizing plants: we want the cursor (and the watering can) to be above the item
                    character.CursorPosition = 
                        new Vector2(planter.Item.Position.X + MathF.Sin(sinTime) * planter.Item.RectWidth / 2, planter.Item.Position.Y + planter.Item.Rect.Height / 2 + AbovePlanterHeight);
                }
                else
                {
                    character.CursorPosition += VectorExtensions.Forward(Item.body.TransformedRotation + MathF.Sin(sinTime) / 2, dist / 2);
                }
                if (character.AnimController.InWater && leak != null)
                {
                    var torso = character.AnimController.GetLimb(LimbType.Torso);
                    // Turn facing the target when not moving (handled in the animcontroller if not moving)
                    Vector2 mousePos = ConvertUnits.ToSimUnits(character.CursorPosition);
                    Vector2 diff = (mousePos - torso.SimPosition) * character.AnimController.Dir;
                    float newRotation = MathUtils.VectorToAngle(diff);
                    character.AnimController.Collider.SmoothRotate(newRotation, 5.0f);

                    if (VectorExtensions.Angle(VectorExtensions.Forward(torso.body.TransformedRotation), fromCharacterToTarget) < MathHelper.PiOver4)
                    {
                        // Swim past
                        Vector2 moveDir = leak.IsHorizontal ? Vector2.UnitY : Vector2.UnitX;
                        moveDir *= character.AnimController.Dir;
                        character.AIController.SteeringManager.SteeringManual(deltaTime, moveDir);
                    }
                }
                if (item.RequireAimToUse)
                {
                    character.SetInput(InputType.Aim, false, true);
                    sinTime += deltaTime * 5;
                }
                // Press the trigger only when the tool is approximately facing the target.
                Vector2 fromItemToTarget = objective.OperateTarget.WorldPosition - item.WorldPosition;
                var angle = VectorExtensions.Angle(VectorExtensions.Forward(item.body.TransformedRotation), fromItemToTarget);
                bool repair = true;
                if (angle < MathHelper.PiOver4 || planter != null)
                {
                    if (Submarine.PickBody(item.SimPosition, objective.OperateTarget.SimPosition, collisionCategory: Physics.CollisionWall, allowInsideFixture: true)?.UserData is Item i)
                    { 
                        if (i.GetComponent<Door>() is Door door && !door.CanBeTraversed )
                        {
                            // Hit a door, don't repair so that we don't weld it shut.
                            if (door.Stuck > 90)
                            {
                                // Almost stuck -> just abandon.
                                return false;
                            }
                            if (door.Stuck > 50)
                            {
                                repair = false;
                            }
                        }
                    }
                    if (repair)
                    {
                        // Check that we don't hit any friendlies
                        if (Submarine.PickBodies(item.SimPosition, objective.OperateTarget.SimPosition, collisionCategory: Physics.CollisionCharacter).None(hit =>
                        {
                            if (hit.UserData is Character c)
                            {
                                if (c == character) { return false; }
                                return HumanAIController.IsFriendly(character, c);
                            }
                            return false;
                        }))
                        {
                            character.SetInput(InputType.Shoot, false, true);
                            Use(deltaTime, character);
                        }
                    }
                    repairTimer += deltaTime;
                    if (repairTimer > repairTimeOut)
                    {
#if DEBUG
                        if (leak != null)
                        {
                            DebugConsole.NewMessage($"{character.Name}: timed out while welding a leak in {leak.FlowTargetHull.DisplayName}.", color: Color.Yellow);
                        }
                        else
                        {
                            DebugConsole.NewMessage($"{character.Name}: timed out while repairing a target {objective.OperateTarget}.", color: Color.Yellow);
                        }
#endif
                        Reset();
                        return true;
                    }
                }
            }
            else
            {
                // Reset the timer so that we don't time out if the water forces push us away
                repairTimer = 0;
            }

            if (leak != null)
            {
                bool leakFixed = (leak.Open <= 0.0f || leak.Removed) && 
                    (leak.ConnectedWall == null || leak.ConnectedWall.Sections.Max(s => s.damage) < 0.1f);

                if (leakFixed && leak.FlowTargetHull?.DisplayName != null && character.IsOnPlayerTeamOrPlayerOutpostDweller)
                {
                    if (!leak.FlowTargetHull.ConnectedGaps.Any(g => !g.IsRoomToRoom && g.Open > 0.0f))
                    {
                        character.Speak(TextManager.GetWithVariable("DialogLeaksFixed", "[roomname]", leak.FlowTargetHull.DisplayName, FormatCapitals.Yes).Value, null, 0.0f, "leaksfixed".ToIdentifier(), 10.0f);
                    }
                    else
                    {
                        character.Speak(TextManager.GetWithVariable("DialogLeakFixed", "[roomname]", leak.FlowTargetHull.DisplayName, FormatCapitals.Yes).Value, null, 0.0f, "leakfixed".ToIdentifier(), 10.0f);
                    }
                }

                return leakFixed;
            }
            else if (planter != null)
            {
                bool canWater = WaterAmount > 0; // watering can or equivalent
                bool canFertilize = FertilizerAmount > 0; // fertilizer canister or equivalent
                
                if (!canWater && !canFertilize)
                {
                    DebugConsole.ThrowError($"{character.DisplayName} is trying to use {Name} for gardening, but it doesn't seem to be useful for that?");
                    return true;
                }
                
                bool needsWork = false;
                foreach (Growable growable in planter.GrowableSeeds)
                {
                    if (growable == null) { continue; }

                    if (canWater && planter.CurrentWater < growable.OverwaterThreshold)
                    {
                        needsWork = true;
                    }
                    
                    if (canFertilize && planter.Fertilizer < growable.OverfertilizedThreshold)
                    {
                        needsWork = true;
                    }
                }
                
                // Return an answer to the question "are we done here"
                return !needsWork;
            }

            return true;

            void Reset()
            {
                sinTime = 0;
                repairTimer = 0;
            }
        }

        private static List<ISerializableEntity> currentTargets = new List<ISerializableEntity>();
        private void ApplyStatusEffectsOnTarget(Character user, float deltaTime, ActionType actionType, Item targetItem = null, Character character = null, Limb limb = null, Structure structure = null)
        {
            user ??= turret?.User;

            foreach (StatusEffect statusEffect in GetStatusEffectsOfType(actionType))
            {
                ApplyStatusEffectOnTarget(statusEffect, user, deltaTime, actionType, targetItem, character, limb, structure);
            }
            //effects defined by the turret's ammo (e.g. different damage per ammo type)
            if (turret?.GetActiveTurretAmmo() is TurretAmmo turretAmmo)
            {
                foreach (StatusEffect statusEffect in turretAmmo.GetHitStatusEffects(actionType))
                {
                    ApplyStatusEffectOnTarget(statusEffect, user, deltaTime, actionType, targetItem, character, limb, structure);
                }
            }
        }

        private void ApplyStatusEffectOnTarget(StatusEffect statusEffect, Character user, float deltaTime, ActionType actionType, Item targetItem, Character character, Limb limb, Structure structure)
        {
            currentTargets.Clear();
            statusEffect.SetUser(user);
            if (statusEffect.HasTargetType(StatusEffect.TargetType.UseTarget))
            {
                if (targetItem != null)
                {
                    currentTargets.AddRange(targetItem.AllPropertyObjects);
                }
                if (structure != null)
                {
                    currentTargets.Add(structure);
                }
                if (character != null)
                {
                    currentTargets.Add(character);
                }
                statusEffect.Apply(actionType, deltaTime, item, currentTargets);
            }
            else if (statusEffect.HasTargetType(StatusEffect.TargetType.Character))
            {
                currentTargets.Add(user);
                statusEffect.Apply(actionType, deltaTime, item, currentTargets);
            }
            else if (statusEffect.HasTargetType(StatusEffect.TargetType.Limb))
            {
                currentTargets.Add(limb);
                statusEffect.Apply(actionType, deltaTime, item, currentTargets);
            }

#if CLIENT
            if (user == null) { return; }
            // Hard-coded progress bars for welding doors stuck.
            // A general purpose system could be better, but it would most likely require changes in the way we define the status effects in xml.
            foreach (ISerializableEntity target in currentTargets)
            {
                if (target is not Door door) { continue; }
                if (!door.CanBeWelded || !door.Item.IsInteractable(user)) { continue; }
                foreach (var propertyEffect in statusEffect.PropertyEffects)
                {
                    if (propertyEffect.propertyName != "stuck") { continue; }
                    if (door.SerializableProperties == null || !door.SerializableProperties.TryGetValue(propertyEffect.propertyName, out SerializableProperty property)) { continue; }
                    object value = property.GetValue(target);
                    if (door.Stuck > 0)
                    {
                        bool isCutting = propertyEffect.value is float and < 0;
                        var progressBar = user.UpdateHUDProgressBar(door, door.Item.WorldPosition, door.Stuck / 100, Color.DarkGray * 0.5f, Color.White,
                            textTag: isCutting ? "progressbar.cutting" : "progressbar.welding");
                        if (progressBar != null) { progressBar.Size = new Vector2(60.0f, 20.0f); }
                        if (!isCutting) { HintManager.OnWeldingDoor(user, door); }
                    }
                }
            }
#endif
        }
    }
}
