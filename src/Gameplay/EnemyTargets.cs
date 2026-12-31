#nullable disable
using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        // The existing AI handles sight, cover, factions, hearing, sleep, stealth, and downed players.
        static readonly Type Guest = Adapter("GuestTarget");
        static readonly List<Character> following = new List<Character>();
        static readonly Dictionary<Character,float> recent = new Dictionary<Character,float>();
        static readonly Dictionary<Character,int> actor = new Dictionary<Character,int>();
        static void InstallAggro()
        {
            Hook(typeof(DarkwoodEntityStateAdapter),"Apply",after:nameof(KeepRemoteAnimation));
            Hook(typeof(DarkwoodCombatService),"ObserveGuests",after:nameof(WatchTarget),rewrite:nameof(SelectVictim));
            Hook(typeof(Character),"getHit",after:nameof(HitByParty),args:new[]{
                typeof(float),typeof(Transform),typeof(bool),typeof(bool),typeof(bool),typeof(bool),typeof(bool),typeof(bool),typeof(bool)});
        }
        static void KeepRemoteAnimation(Component __0)
        {
            // A snapshot attack flag and frame are insufficient to simulate another local attack.
            // Keep the host animation and avoid a missing attack in a reactivated NPC's getMoveSpeed.
            if(__0 is Character ch && ch && ch.attacking && ch.currentAttack==null && Visiting)
                ch.attacking=false;
        }
        static void HitByParty(Character __instance, float __0, Transform __1)
        {
            if(!Hosting || !__1 || !Player.Instance || __0<=0 || !__instance || !__instance.alive || Game.ReadyPeerCount==0 ||
                TraderHome(__instance)) return;
            int attacker=0;
            if(__1!=Player.Instance.transform)
            {
                string id=__1.name;
                const string prefix="RemoteAttackAnchor_";
                if(!id.StartsWith(prefix,StringComparison.Ordinal) ||
                   !int.TryParse(id.Substring(prefix.Length),out attacker) || !Live(Game).Contains(attacker)) return;
            }
            actor[__instance]=attacker;
            recent[__instance]=Now+2.5f;
        }
        static IEnumerable<CodeInstruction> SelectVictim(IEnumerable<CodeInstruction> codes)
        {
            var check=AccessTools.Method(typeof(GuestPerception),"PreferGuest");
            int count=0;
            foreach(var c in codes)
            {
                if(c.Calls(check))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(c);
                    c.operand=AccessTools.Method(typeof(Fix),nameof(PickGuest));
                    count++;
                }
                yield return c;
            }
            if(count!=1) throw new InvalidOperationException("Unexpected target selection API");
        }
        static bool PickGuest(float guest, float owner, bool visible, bool down, Character enemy)
        {
            if(!visible || down || float.IsNaN(guest) || float.IsInfinity(guest) || guest<0)
                return GuestPerception.PreferGuest(guest,owner,visible,down);
            // Keep the target mid-swing. At similar distances prefer retaliation and spread out attackers.
            if(enemy.attacking) return enemy.superTarget && enemy.superTarget.GetComponent(Guest);
            if(guest<owner*.65f) return true;
            if(owner<guest*.65f) return false;
            if(recent.TryGetValue(enemy,out var until) && Now<until) return actor[enemy]>0;
            if(enemy.superTarget && enemy.superTarget.GetComponent(Guest)) return true;
            int hosts=0, visitors=0;
            foreach(var other in following)
            {
                if(!other || !other.isActiveAndEnabled || !other.alive || other==enemy || !other.target) continue;
                if((other.transform.position-enemy.transform.position).sqrMagnitude>650*650) continue;
                if(other.target==Player.Instance.transform) hosts++;
                else if(other.target.GetComponent(Guest)) visitors++;
            }
            if(hosts!=visitors) return hosts>visitors;
            return guest<=owner;
        }
        static void WatchTarget(Character __0)
        {
            var e=__0;
            if(!Hosting || Game.ReadyPeerCount==0 || !e || !e.alive || !e.isActiveAndEnabled || !Player.Instance) return;
            if(e.attacking && e.superTarget && e.superTarget!=e.target &&
               (!e.target || e.target==Player.Instance.transform) && e.superTarget.GetComponent(Guest)
               && FreshGuest(e.superTarget))
                e.target=e.superTarget;
            if(e.target && (e.target==Player.Instance.transform || e.target.GetComponent(Guest)) &&
                !following.Contains(e)) following.Add(e);
        }
        static bool FreshGuest(Transform target)
        {
            var marker=target.GetComponent(Guest);
            if(!marker || !target.gameObject.activeInHierarchy) return false;
            int id=(int)Read(marker,"Peer");
            return Live(Game).Contains(id) && Game.Players.RemotePlayers.TryGetPosition(id,out _);
        }
        // Remote players have no physics body. Stop melee enemies moving into a targeted guest.
        // Reuse the host shape for overlap tests to avoid extra players triggering events or pickups.
        internal static void EnemyStep()
        {
            if(following.Count==0 || !Hosting || !Playing || Core.Paused) return;
            var shape=Player.Instance.GetComponent<Collider>();
            if(!shape) return;
            for(int i=following.Count-1;i>=0;--i)
            {
                Character e=following[i];
                if(!e || !e.isActiveAndEnabled || !e.alive || !e.target)
                {
                    following.RemoveAt(i); recent.Remove(e); actor.Remove(e); continue;
                }
                if(e.target==Player.Instance.transform || e.sleeping || e.inBearTrap || e.isUnderground ||
                   e.isUnderwater || e.ethereal || e.hasRangedAttack || !e.collider || e.collider.isTrigger ||
                   !e.collider.enabled || !e._rigidBody || e._rigidBody.isKinematic) continue;
                var guest=e.target;
                if((e.transform.position-guest.position).sqrMagnitude>180*180 || !FreshGuest(guest)) continue;
                var rb=e._rigidBody;
                Vector3 v=rb.velocity;
                Vector3 move=v*Time.fixedDeltaTime;
                if(!Physics.ComputePenetration(e.collider,e.collider.transform.position+move,e.collider.transform.rotation,
                    shape,guest.position,guest.rotation,out var normal,out float overlap)) continue;
                normal.y=0;
                if (normal.sqrMagnitude<.01f) continue;
                normal.Normalize();
                float into=-Vector3.Dot(v,normal);
                if(into>0) rb.velocity=v+normal*Mathf.Min(into,overlap/Mathf.Max(Time.fixedDeltaTime,.001f));
            }
        }
        static void ClearCombat() { following.Clear(); recent.Clear();actor.Clear(); }
    }
}
