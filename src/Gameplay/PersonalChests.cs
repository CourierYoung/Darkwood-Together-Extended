// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using UnityEngine;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Protocol;

namespace DarkwoodTogether;

internal static partial class Fix
{
    static void InstallPersonalChests()
    {
        Hook(RT,"RequestPadlockUnlock",nameof(SolveOwnChest));
        Hook(RT,"HandlePadlockUnlock",nameof(SharedPadlockRequest));
        Hook(typeof(Item),"activate",nameof(CheckOwnChest),args:Type.EmptyTypes);
        Hook(typeof(Item),"openInventory",nameof(CheckChestContents),args:Type.EmptyTypes);
    }

    // These are the three inventory-bearing padlocks in the first chapter.
    // Never infer ownership from a code, scene order, proximity or a partial name.
    internal static bool PrivateChest(Padlock p)
    {
        if(!p || !CoopSaves.Active)return false;
        switch(p.gameObject.name)
        {
            case "cote_container_locked_01":
            case "LootContainer_MetalCrate_1A":
            case "LootContainer_MetalCrate_1B":
                return p.GetComponent<Inventory>() && !p.GetComponent<Door>();
            default:return false;
        }
    }
    static bool ChestRecord(Inventory inv,out ulong key)
    {
        key=0;
        return bookOnline && mine!=null && AllowedInventory(inv) && FindKey(inv,out key,out _) &&
               key!=0 && !sharedFloor.Contains(key) && !mine.Shared.Contains(key);
    }
    static bool HasChest(ulong key) => mine.Rows.TryGetValue(key,out var row) &&
        row.Length>=17 && row[0]==(byte)Source.Container;

    // One and the same record owns both access and stock. Existing personal
    // withdrawals remain valid. A shared world flag alone never grants access.
    static bool RefreshChest(Padlock p)
    {
        var inv=p.GetComponent<Inventory>();
        bool ready=ChestRecord(inv,out ulong key);
        bool opened=ready && HasChest(key);
        p.locked=!opened;
        if(!opened && p.currentCombination==p.combination)
            p.currentCombination=p.combination=="0000"?"1111":"0000";
        var item=p.GetComponent<Item>();
        if(item)item.searched=opened && BitConverter.ToInt32(mine.Rows[key],1)!=ChestUnsearched;
        return ready;
    }
    static void RestorePersonalChests()
    {
        foreach(var pad in Resources.FindObjectsOfTypeAll<Padlock>())
            if(pad && pad.gameObject.scene.isLoaded && PrivateChest(pad))RefreshChest(pad);
    }
    static bool CheckOwnChest(Item __instance)
    {
        if(!__instance || !__instance.TryGetComponent<Padlock>(out var pad) || !PrivateChest(pad))return true;
        return SuppliesActive && ReadyForItems() && RefreshChest(pad);
    }
    static bool CheckChestContents(Item __instance) => !__instance ||
        !__instance.TryGetComponent<Padlock>(out var pad) || !PrivateChest(pad) || ChestAccess(pad.GetComponent<Inventory>());
    static bool ChestAccess(Inventory inv)
    {
        if(!inv || !inv.TryGetComponent<Padlock>(out var pad) || !PrivateChest(pad))return true;
        return SuppliesActive && !pad.locked && ChestRecord(inv,out ulong key) && HasChest(key);
    }

    // RequestPadlockUnlock is called after vanilla verifies the four dials.
    // A false result allows that player's own success sound, script and close.
    // Never relay the input to the party or run someone else's keypad.
    const int ChestUnsearched=-2; // Day is otherwise unused for non-vendor containers.
    static bool SolveOwnChest(Padlock __0,ref bool __result)
    {
        if(!PrivateChest(__0))return true;
        __result=true;
        try
        {
            var inv=__0.GetComponent<Inventory>();
            if(!SuppliesActive || !ReadyForItems() || !ChestRecord(inv,out ulong key) ||
               __0.combination?.Length!=4 || __0.currentCombination!=__0.combination)return false;
            if(!HasChest(key))
            {
                if(mine.Rows.ContainsKey(key))return false;
                var row=Row(new View{Kind=Source.Container,Local=inv.slots,Day=ChestUnsearched});
                ValidateRow(row);
                Keep(key,row);
            }
            __result=false;
        }
        catch(Exception ex){Warning("Saving personal chest",ex);}
        return false;
    }
    static bool SharedPadlockRequest(ActionRequestMessage __1)
    {
        var id=new EntityId(__1.TargetValue,__1.TargetPersistent);
        return !World(Game).TryGetComponent(id,out var obj) || !obj ||
               !obj.TryGetComponent<Padlock>(out var pad) || !PrivateChest(pad);
    }
}
