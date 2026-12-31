// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.Collections.Generic;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using UnityEngine;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        // Remote avatars stay visual only. Restrict the local body's own travel,
        // never register a second Player, trigger doors or transfer momentum.
        struct PeerObstacle
        {
            internal Vector3 Center;
            internal float Diameter;
        }
        static readonly List<DarkwoodRemotePlayers.PeerView> nearbyPeers = new(8);
        static readonly List<PeerObstacle> obstacles = new(8);
        static Rigidbody stepBody;
        static Vector3 stepStart, stepCenter;
        static float stepRadius;

        static void ClearPlayerStep()
        {
            stepBody = null;
            nearbyPeers.Clear();
            obstacles.Clear();
        }

        static bool CanBlock(Player p) =>
            Underway && !InLobby && !Core.Paused && !Core.EnteringDream && !Core.forbidInputs &&
            !DarkwoodDownedPatch.LocalDowned && !DarkwoodDownedPatch.AllDowned &&
            p && p.alive && !p.dying && !p.endingSleep && !p.noClipMode &&
            Singleton<Controller>.Instance?.playingCutscene != true &&
            Singleton<OutsideLocations>.Instance?.loading != true;

        internal static void BeginPlayerStep()
        {
            // There may be several physics steps before the next network update.
            EndPlayerStep();
            try
            {
                var p = Player.Instance;
                if (!CanBlock(p)) return;
                Game.Players.RemotePlayers.CollectPeers(nearbyPeers,Game.LocalPeerId,.55f);
                if (nearbyPeers.Count == 0) return;
                var body = p.Rigidbody;
                if (!body || body.isKinematic || !body.detectCollisions) return;
                var shape = p.GetComponent<Collider>();
                if (!shape || !shape.enabled || shape.isTrigger) return;
                var bounds = shape.bounds;
                // The native upright capsule is round in the game's X/Z plane.
                stepRadius = Mathf.Min(bounds.extents.x,bounds.extents.z);
                if (!(stepRadius > 0)) return;
                stepStart = body.position;
                Vector3 centerOffset = bounds.center - shape.transform.position;
                stepCenter = stepStart + centerOffset;
                var localOffset = Quaternion.Inverse(shape.transform.rotation) * centerOffset;
                float diameter = 2f * stepRadius;
                float reach = diameter * 4f;
                string area = null;
                foreach (var peer in nearbyPeers)
                {
                    if (peer.Down) continue;
                    Vector3 other = peer.Feet + peer.Facing * localOffset;
                    Vector3 away = stepCenter - other;
                    if (Mathf.Abs(away.y) > 2f*bounds.extents.y) continue;
                    away.y = 0;
                    if (away.sqrMagnitude > reach*reach) continue;
                    if (Hosting && (!Live(Game).Contains(peer.Id) || Game.Combat.IsDown(peer.Id) ||
                        !HasReport(peer.Id,area ??= AreaKey(),false))) continue;
                    if (Physics.Linecast(stepCenter,other,16809985,QueryTriggerInteraction.Ignore)) continue;

                    // A small approach margin covers the time between 15 Hz poses.
                    // It vanishes for a stationary player. Never move either player
                    // apart if a teleport or a network update already placed them together.
                    var lead = peer.Feet - peer.Visual.position;
                    lead.y = 0;
                    float margin = lead.sqrMagnitude < diameter*diameter
                        ? Mathf.Clamp(Vector3.Dot(lead,away.normalized),0,stepRadius*.5f) : 0;
                    obstacles.Add(new PeerObstacle { Center = other, Diameter = diameter + margin });
                }
                if (obstacles.Count == 0) return;
                stepBody = body;
                var v = body.velocity;
                if (TrimSpeed(stepCenter,ref v)) body.velocity = v;
            }
            catch (Exception e) { ClearPlayerStep(); Warning("Player contact",e); }
        }

        // Keep sideways and outward speed, even when several players stand at one door.
        static bool TrimSpeed(Vector3 center,ref Vector3 velocity)
        {
            bool changed = false;
            foreach (var peer in obstacles)
            {
                Vector3 delta = center - peer.Center;
                delta.y = 0;
                float distance = delta.magnitude;
                if (distance < .001f) continue;
                var normal = delta / distance;
                float forward = -Vector3.Dot(velocity,normal);
                float limit = Mathf.Max(0,distance-peer.Diameter)/Mathf.Max(.001f,Time.fixedDeltaTime);
                if (forward <= limit) continue;
                velocity += normal * (forward-limit);
                changed = true;
            }
            return changed;
        }

        // Earliest point of contact along the step. Testing the segment also
        // catches a fast player whose final position is beyond the other body.
        static float FirstContact(Vector3 start,Vector3 motion,out Vector3 normal)
        {
            normal = Vector3.zero;
            float best = 1f, speed2 = motion.sqrMagnitude;
            if (speed2 < 1e-10f) return best;
            float tangentTolerance = 1e-5f * stepRadius * Mathf.Sqrt(speed2);
            foreach (var peer in obstacles)
            {
                var offset = start - peer.Center;
                offset.y = 0;
                float approach = -Vector3.Dot(offset,motion);
                if (approach <= tangentTolerance || offset.sqrMagnitude < 1e-6f) continue;
                float gap = offset.sqrMagnitude - peer.Diameter*peer.Diameter;
                float discriminant = approach*approach - speed2*gap;
                if (discriminant <= 0) continue;
                float fraction = gap <= 0 ? 0 : gap/(approach+Mathf.Sqrt(discriminant));
                if (fraction >= best) continue;
                normal = (offset + motion*fraction).normalized;
                best = fraction;
            }
            return best;
        }

        // AddForce is integrated after FixedUpdate. Finish that move before
        // DarkwoodAdapterRuntime samples the position for the next outgoing pose.
        static void EndPlayerStep()
        {
            if (obstacles.Count == 0) return;
            try
            {
                var p = Player.Instance;
                if (!stepBody || !CanBlock(p) || stepBody != p.Rigidbody || stepBody.isKinematic) return;
                Vector3 end = stepBody.position;
                Vector3 motion = end - stepStart;
                motion.y = 0;
                // A relocation by the level, checkpoint or respawn code is not a walk.
                if (motion.sqrMagnitude > 36f*stepRadius*stepRadius) return;
                float hit = FirstContact(stepCenter,motion,out var normal);
                if (hit >= 1f) return;
                Vector3 allowed = motion*hit;
                var slide = Vector3.ProjectOnPlane(motion-allowed,normal);
                if (slide.sqrMagnitude > 1e-6f)
                {
                    slide *= FirstContact(stepCenter+allowed,slide,out _);
                    Vector3 correction = allowed + slide - motion;
                    // If the projected path would enter scenery, stay on the
                    // portion of the actual movement that Unity already resolved.
                    if (correction.sqrMagnitude < 1e-8f ||
                        !stepBody.SweepTest(correction.normalized,out _,correction.magnitude,QueryTriggerInteraction.Ignore))
                        allowed += slide;
                }
                var corrected = end + (allowed-motion);
                stepBody.position = corrected;
                if ((p.transform.position-corrected).sqrMagnitude > 1e-6f) p.transform.position = corrected;
                var v = stepBody.velocity;
                if (TrimSpeed(stepCenter+allowed,ref v)) stepBody.velocity = v;
            }
            catch (Exception e) { Warning("Player contact resolution",e); }
            finally { ClearPlayerStep(); }
        }
    }
}
