// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.Collections.Generic;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodTogether;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

// The current owner handles native armour and hit reactions while standing.
// The host owns the window between falling, a rescue and a final hit.
public sealed partial class DarkwoodCombatService
{
    private readonly Dictionary<int,int> downRounds = new();
    // Only the host owns expiry. Use simulation seconds, independent of the
    // accelerated day clock and the guest's ping. Pause game stops Time.time.
    private const float DownedLifetime = 30f;
    private readonly Dictionary<int,float> downUntil = new();
    private readonly List<int> dueDeaths = new(8);
    private float rescueFinishesAt;
    private int nextDownRound, downRound, nextDownHit, lastDownHit;
    internal bool TryDownRound(int peer,out int round)=>downRounds.TryGetValue(peer,out round);
    internal bool AcceptDownHit(int round,int hit)
    {
        if(round<=0 || round!=downRound || hit<=lastDownHit || !DarkwoodDownedPatch.LocalDowned ||
           DarkwoodDownedPatch.AllDowned || returningHome)return false;
        lastDownHit=hit;
        return true;
    }
    internal int NextDownHit()=>++nextDownHit;
    private float pendingDamage, sendAfter;
    private bool returningHome;
    private float nextFeedback;
    private void BeginDownedLife(int peer)
    {
        if (downUntil.ContainsKey(peer)) return;
        downUntil.Add(peer, Time.time + DownedLifetime);
        if (peer == 0) return;
        int round = ++nextDownRound;
        downRounds[peer] = round;
        Fix.SendRound(peer, round);
    }

    private void ForgetDownedLife(int peer)
    {
        downRounds.Remove(peer);
        downUntil.Remove(peer);
    }

    private void ExpireDownedLives()
    {
        if (downUntil.Count == 0 || !runtime.Session.IsHost || allDownedHandled || returningHome) return;
        var now = Time.time;
        dueDeaths.Clear();
        foreach (var entry in downUntil)
            if (now >= entry.Value) dueDeaths.Add(entry.Key);
        // Death may drop items, cancel a rescue and clear a player's timer.
        // Never mutate the timer dictionary while enumerating it.
        foreach (var id in dueDeaths)
        {
            if (DarkwoodDownedPatch.AllDowned || allDownedHandled) break;
            if (!downUntil.TryGetValue(id, out float due) || now < due) continue;
            if (!IsDown(id)) { ForgetDownedLife(id); continue; }
            if (id == 0 && !Player.Instance) continue;
            if (id != 0 && !peerHealths.ContainsKey(id)) { ForgetDownedLife(id); continue; }
            float max = id == 0 ? Player.Instance.maxHealth : PeerMaxHealth(id);
            if (id == 0) Player.Instance.health = 0f;
            else peerHealths[id] = 0f;
            runtime.LogInfo($"[RESCUE] Timeout peer={id} after {DownedLifetime:F0}s");
            // Use the same death message as a final hit, without a fake
            // attack sound, a second damage event or a scripted transition.
            BroadcastHealth(id, 0f, max, true);
            FinishIndividualDeath(id, max);
        }
    }

    internal void ConfirmRound(int round)
    {
        if (!DarkwoodDownedPatch.AllDowned && DarkwoodDownedPatch.LocalDowned && round > downRound)
            downRound = round;
    }

    private void EndDownedLife()
    {
        pendingDamage = sendAfter = 0f;
        downRound = lastDownHit = 0;
    }

    internal void SendWounds()
    {
        if (pendingDamage <= 0 || downRound == 0 || Time.unscaledTime < sendAfter ||
            !DarkwoodDownedPatch.LocalDowned || DarkwoodDownedPatch.AllDowned) return;
        if (Fix.ReportWounds(downRound, pendingDamage))
        {
            sendAfter = Time.unscaledTime + .05f;
            pendingDamage = 0;
        }
    }

    internal void ReceiveWounds(int peer, int round, float damage)
    {
        if (runtime.Session.IsHost && downRounds.TryGetValue(peer, out var expected) && round == expected)
            Wound(peer, damage);
    }

    internal void WoundLocal(float damage)
    {
        if (!DarkwoodDownedPatch.LocalDowned || DarkwoodDownedPatch.AllDowned ||
            !(damage > 0) || float.IsInfinity(damage) || returningHome) return;
        if (runtime.Session.IsHost) Wound(0, damage);
        else
        {
            pendingDamage += damage;
            SendWounds();
        }
    }

    private void DownFeedback()
    {
        if (Time.unscaledTime < nextFeedback) return;
        nextFeedback = Time.unscaledTime + .22f;
        try
        {
            var ui = Singleton<UI>.Instance;
            if (ui) ui.bloodOverlayHit(new Color(1f, .2f, .2f, 1f));
            AudioController.Play("player_melee_hit");
        }
        catch (Exception ex) { runtime.LogWarning("[RESCUE] feedback " + ex.Message); }
    }

    internal bool CanBeHit(int id) => !DarkwoodDownedPatch.AllDowned && (id == 0
       ? Player.Instance && !Player.Instance.invulnerable && !returningHome
       : !waitingForUprightPose.Contains(id) && (!nextGuestHitAllowed.TryGetValue(id, out var until) || Time.unscaledTime >= until));

    internal void Wound(int id, float damage)
    {
        if (!runtime.Session.IsHost || allDownedHandled || !IsDown(id) || returningHome ||
            !(damage > 0) || float.IsInfinity(damage)) return;
        float max = id == 0 ? Player.Instance.maxHealth : PeerMaxHealth(id);
        if (id != 0 && !peerHealths.ContainsKey(id)) return;
        float left = Mathf.Max(0f, (id == 0 ? Player.Instance.health : peerHealths[id]) - damage);
        if (left < .0001f) left = 0;
        if (id == 0) { Player.Instance.health = left; DownFeedback(); }
        else peerHealths[id] = left;
        BroadcastHealth(id, left, max, true);
        if (left <= 0f) FinishIndividualDeath(id, max);
    }

    private void FinishIndividualDeath(int id, float max)
    {
        ForgetDownedLife(id);
        if (activeRescue != null && activeRescue.TargetId == id) CancelRescue();
        if (id == 0) ReturnToBase();
        else
        {
            peerDowned[id] = false;
            waitingForUprightPose.Add(id);
            nextGuestHitAllowed[id] = Time.unscaledTime + ReviveInvulnerableSeconds;
            peerHealths[id] = max;
        }
        BroadcastHealth(id, max, max, false);
        runtime.LogInfo($"[RESCUE] Individual death {id}. No time skip.");
    }

    private void ReturnToBase()
    {
        var p = Player.Instance;
        if (!p || returningHome || !DarkwoodDownedPatch.LocalDowned || DarkwoodDownedPatch.AllDowned) return;
        returningHome = true;
        try
        {
            // Finish transfers while the player is pinned at the actual death site.
            Fix.DropCarried(p);
            ReviveLocal(p.maxHealth);
            p.stopWhatImDoing();
            p.effects.removeAllEffects();
            p.inBearTrap = p.startingInBearTrap = p.endingInBearTrap = false;
            var trap = p.GetComponent<ConfigurableJoint>();
            if (trap) UnityEngine.Object.Destroy(trap);
            p.dying = false;
            p.diedAtLeastOnce = true;
            p.setHealth(p.maxHealth);
            p.stamina = p.maxStamina;
            p.torsoAnimator.Resume();
            p.Hotbar.selectSlot(0, true, true);
            p.halt();
            Fix.PlaceAtHome(p);
            runtime.LogInfo($"[RESCUE] Returned to base id={runtime.LocalPeerId} pos={p.transform.position} day={Singleton<Controller>.Instance.day}");
        }
        catch (Exception ex)
        {
            runtime.LogWarning("[RESCUE] Return to base interrupted " + ex);
            if (DarkwoodDownedPatch.LocalDowned) ReviveLocal(p.maxHealth);
            Fix.PlaceAtHome(p);
        }
        finally { returningHome = false; }
    }
}
