using Barotrauma.Extensions;
using Barotrauma.Lights;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System.Collections.Generic;

namespace Barotrauma.Items.Components
{
    partial class LightComponent : Powered, IServerSerializable, IDrawableComponent
    {
        private bool? lastReceivedState;

        private CoroutineHandle resetPredictionCoroutine;
        private float resetPredictionTimer;

        /// <summary>
        /// The current multiplier for the light color (usually equal to <see cref="lightBrightness"/>, but in the case of e.g. blinking lights the multiplier
        /// doesn't go to 0 when the light turns off, because otherwise it'd take a while for it turn back on based on the lightBrightness which is interpolated
        /// towards the current voltage).
        /// </summary>
        private float lightColorMultiplier;

        [Serialize(1.0f, IsPropertySaveable.Yes, description: "The scale of the light sprite.")]
        public float LightSpriteScale { get; set; }

        public Vector2 DrawSize
        {
            get { return new Vector2(Light.Range * 2, Light.Range * 2); }
        }

        public LightSource Light { get; }

        public bool CountsTowardsLightLimit => LightColor.A > 0 && Range >= 1.0f;
        public bool CountsTowardsShadowCastingLightLimit => CountsTowardsLightLimit && CastShadows && !DrawBehindSubs;

        public override void OnScaleChanged()
        {
            Light.SpriteScale = Vector2.One * item.Scale;
            Light.Position = ParentBody != null ? ParentBody.Position : item.Position;
            SetLightSourceTransformProjSpecific();
        }

        /// <summary>
        /// The color of the light, taking into account the ammo of the turret the light is attached to.
        /// Only lights with an identifier can have their color defined by the ammo (see <see cref="TurretAmmo.GetLightColor"/>).
        /// </summary>
        private Color CurrentLightColor =>
            !Identifier.IsEmpty && turret?.GetActiveTurretAmmo()?.GetLightColor(Identifier) is Color ammoLightColor ? ammoLightColor : LightColor;

        partial void SetLightSourceState(bool enabled, float brightness)
        {
            if (Light == null) { return; }
            if (item.IsHidden) { enabled = false; }
            Light.Enabled = enabled;
            lightColorMultiplier = brightness;
            if (enabled)
            {
                Light.Color = CurrentLightColor.Multiply(lightColorMultiplier);
            }
        }

        partial void SetLightSourceTransformProjSpecific()
        {
            Vector2 offset = LightOffset * item.Scale;
            if (offset != Vector2.Zero)
            {
                offset = GetLightOffset();
            }

            if (ParentBody != null)
            {
                Light.ParentBody = ParentBody;
                Light.OffsetFromBody = offset;
            }
            else if (turret != null)
            {
                Light.Position = new Vector2(item.Rect.X + turret.TransformedBarrelPos.X, item.Rect.Y - turret.TransformedBarrelPos.Y) + offset;
            }
            else if (item.body != null)
            {
                Light.ParentBody = item.body;
                Light.OffsetFromBody = offset;
            }
            else
            {
                Light.Position = item.Position + offset;
            }
            PhysicsBody body = Light.ParentBody;
            if (body != null)
            {
                Light.Rotation = body.Dir > 0.0f ? body.DrawRotation : body.DrawRotation - MathHelper.Pi;
                if (body.Enabled)
                {
                    Light.LightSpriteEffect = (body.Dir > 0.0f) ? SpriteEffects.None : SpriteEffects.FlipVertically;                    
                }
                else
                {
                    Light.LightSpriteEffect = item.SpriteEffects;
                }
            }
            else
            {
                Light.Rotation = -Rotation - item.RotationRad;
                Light.LightSpriteEffect = item.SpriteEffects;
            }
        }

        public void Draw(SpriteBatch spriteBatch, bool editing = false, float itemDepth = -1, Color? overrideColor = null)
        {
            if (Light?.LightSprite == null) { return; }
            if ((item.body == null || item.body.Enabled) && lightBrightness > 0.0f && IsOn && Light.Enabled)
            {
                Vector2 offset = GetLightOffset();

                Vector2 origin = Light.LightSprite.Origin;
                if ((Light.LightSpriteEffect & SpriteEffects.FlipHorizontally) == SpriteEffects.FlipHorizontally) { origin.X = Light.LightSprite.SourceRect.Width - origin.X; }
                if ((Light.LightSpriteEffect & SpriteEffects.FlipVertically) == SpriteEffects.FlipVertically) { origin.Y = Light.LightSprite.SourceRect.Height - origin.Y; }

                Vector2 drawPos = item.body?.DrawPosition ?? item.DrawPosition + offset;

                Color color = CurrentLightColor;
                if (Light.OverrideLightSpriteAlpha.HasValue)
                {
                    color = new Color(color, Light.OverrideLightSpriteAlpha.Value);
                }

                Light.LightSprite.Draw(spriteBatch, 
                    new Vector2(drawPos.X, -drawPos.Y), 
                    color * lightBrightness, 
                    origin, 
                    -Light.Rotation, 
                    item.Scale * LightSpriteScale, 
                    Light.LightSpriteEffect, itemDepth - 0.0001f);
            }
        }

        private Vector2 GetLightOffset()
        {
            Vector2 flippedLightOffset = LightOffset * item.Scale;
            if (item.FlippedX) { flippedLightOffset.X *= -1; }
            if (item.FlippedY) { flippedLightOffset.Y *= -1; }
            return Vector2.Transform(flippedLightOffset, Matrix.CreateRotationZ(-item.RotationRad));
        }

        public override void FlipX(bool relativeToSub)
        {
            if (Light?.LightSprite != null && item.Prefab.CanSpriteFlipX)
            {
                Light.LightSpriteEffect ^= SpriteEffects.FlipHorizontally;
            }
            SetLightSourceTransformProjSpecific();
        }

        public override void FlipY(bool relativeToSub)
        {
            if (Light?.LightSprite != null && item.Prefab.CanSpriteFlipY)
            {
                Light.LightSpriteEffect ^= SpriteEffects.FlipVertically;
            }
            SetLightSourceTransformProjSpecific();
        }

        partial void OnStateChanged()
        {
            if (GameMain.Client == null || !lastReceivedState.HasValue) { return; }
            //reset to last known server state after the state hasn't changed in 1.0 seconds client-side
            resetPredictionTimer = 1.0f;
            if (resetPredictionCoroutine == null || !CoroutineManager.IsCoroutineRunning(resetPredictionCoroutine))
            {
                resetPredictionCoroutine = CoroutineManager.StartCoroutine(ResetPredictionAfterDelay());
            }
        }

        /// <summary>
        /// Reset client-side prediction of the light's state to the last known state sent by the server after resetPredictionTimer runs out
        /// </summary>
        private IEnumerable<CoroutineStatus> ResetPredictionAfterDelay()
        {
            while (resetPredictionTimer > 0.0f)
            {
                resetPredictionTimer -= CoroutineManager.DeltaTime;
                yield return CoroutineStatus.Running;
            }
            if (lastReceivedState.HasValue) { IsActive = lastReceivedState.Value; }
            resetPredictionCoroutine = null;
            yield return CoroutineStatus.Success;
        }

        public void ClientEventRead(IReadMessage msg, float sendingTime)
        {
            IsActive = msg.ReadBoolean();
            lastReceivedState = IsActive;
        }

        protected override void RemoveComponentSpecific()
        {
            base.RemoveComponentSpecific();
            Light.Remove();
            ActivePlantLightSources.Remove(this);
        }
    }
}
