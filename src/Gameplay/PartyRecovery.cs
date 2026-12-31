// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;
using System.Collections;
using System.Linq;
using DarkwoodMultiplayerFramework.Core;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

public sealed partial class DarkwoodCombatService
{
    private int recoveryEpoch;

    // The upstream two-second shutdown lands in the middle of the vanilla
    // respawn on Normal. Keep the room until the hideout transition finishes.
    // Dreams and irreversible endings have their own rules.
    private bool StartPartyRecovery()
    {
        var player = Player.Instance;
        if (player == null || player.inEpilogue || global::Core.currentProfile == null ||
            global::Core.currentProfile.difficulty != GameProfile.Difficulty.normal ||
            Singleton<Dreams>.Instance?.dreaming == true ||
            runtime.Session.State != ConnectionState.Ready) return false;
        var onDeath = AccessTools.Method(typeof(Player), "onDeath");
        if (onDeath == null) return false;
        int epoch = ++recoveryEpoch;
        try
        {
            int beforeDay = Singleton<Controller>.Instance.day;
            EndDownedLife();
            downRounds.Clear();
            downUntil.Clear();
            DarkwoodDownedPatch.PrepareVanillaDeath();
            DarkwoodTogether.Fix.DropCarried(player);
            player.die();
            if (onDeath.Invoke(player, null) is not IEnumerator respawn)
                throw new InvalidOperationException("Missing vanilla respawn sequence.");
            player.StartCoroutine(RecoverParty(player, respawn, epoch, beforeDay));
        }
        catch (Exception error)
        {
            runtime.LogWarning("[RESCUE] Could not start party recovery. " + error.Message);
            runtime.ScheduleStop(PostDownedEndingDelay);
        }
        return true;
    }

    private IEnumerator RecoverParty(Player player, IEnumerator respawn, int epoch, int beforeDay)
    {
        // Keep the original death drops, day transition, saves and animations.
        for (;;)
        {
            object? current;
            try
            {
                if (!respawn.MoveNext()) break;
                current = respawn.Current;
                // The native night branch already calls skipDay. A daytime wipe
                // must also advance once, after respawn and before the native save.
                var clock = Singleton<Controller>.Instance;
                if (clock && clock.isAfterDeath && player.alive && !player.dying &&
                    clock.day == beforeDay && !player.skippedDay && global::Core.randomGeneration)
                {
                    player.skippedDay = true;
                    clock.skipDay();
                }
            }
            catch (Exception error)
            {
                runtime.LogWarning("[RESCUE] Respawn interrupted. " + error.Message);
                if (epoch == recoveryEpoch) runtime.ScheduleStop(PostDownedEndingDelay);
                yield break;
            }
            yield return current;
        }
        if (epoch != recoveryEpoch || !player || player != Player.Instance ||
            runtime.Session.State != ConnectionState.Ready) yield break;
        if (!player.alive || player.health <= 0f)
        {
            runtime.LogWarning("[RESCUE] The game did not complete respawn.");
            runtime.ScheduleStop(PostDownedEndingDelay);
            yield break;
        }
        hostDownedLocal = allDownedHandled = localDownConfirmed = false;
        DarkwoodDownedPatch.Reset();
        if (runtime.Session.IsHost)
        {
            foreach (int peer in runtime.ReadyPeers.ToArray())
            {
                peerDowned[peer] = false;
                waitingForUprightPose.Add(peer);
                float health = PeerMaxHealth(peer);
                peerHealths[peer] = health;
                nextGuestHitAllowed[peer] = Time.unscaledTime + ReviveInvulnerableSeconds;
                BroadcastHealth(peer, health, health, false);
            }
            SyncHostHealth();
        }
        DarkwoodTogether.Fix.PartyRecovered();
        runtime.LogInfo("[RESCUE] Returned to the hideout with the room open.");
    }
}
