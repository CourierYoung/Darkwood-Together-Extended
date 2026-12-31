// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;

namespace DarkwoodTogether
{
    /// <summary>Other inventory UIs can query ownership without bypassing the co-op transaction path.</summary>
    public static partial class InventoryAccess
    {
        public static bool CanEdit(Inventory inventory) => Fix.CanEditHere(inventory);
        public static bool PersonalPickup(Inventory inventory) => Fix.PersonalGround(inventory);
        public static void Commit(Inventory inventory) => Fix.LocalEdit(inventory);
    }

    internal static partial class Fix
    {
        // The base game spends ammunition and wears tools in place. Waiting for a
        // slot move leaves the host's copy at the pre-use value on disconnect.
        static void InstallUseReports()
        {
            foreach(var method in new[]{"removeAmount","drainDurability","reload","repair","addUpgrade","convertToRotten"})
                Hook(typeof(InvItemClass),method,nameof(BeforeOwnedUse),nameof(AfterOwnedUse));
            Hook(typeof(Player),"fireWeapon",nameof(BeforeFiring),nameof(AfterFiring));
            Hook(typeof(InvSlot),"createItem",after:nameof(CreatedInBag),args:new[]{typeof(InvItemClass),typeof(int)});
            Hook(typeof(CraftingRecipes),"doCraft",after:nameof(CraftedInBag));
        }

        static bool ReportOwnItems()
        {
            var p=Player.Instance;
            if(!Visiting || !Playing || !p || p!=growthPlayer || applyingGrowth || localGrowth==null ||
               !p.alive || p.dying || p.inShop || p.inEpilogue || Game.ApplyingAuthoritativeInventory ||
               Core.mainMenu || Core.EnteringDream || Core.loadingGame || Game.CoopChangingChapter)return false;
            var d=Singleton<Dreams>.Instance;
            return d && !d.dreaming && !d.dreamPrepared && !d.switchingDream;
        }
        static bool OwnSlot(InvSlot slot)
        {
            var p=Player.Instance;
            var inv=slot?.inventory;
            return p && inv && (inv==p.Inventory || inv==p.Hotbar) && inv.slots.Contains(slot);
        }

        struct BeforeSpend
        {
            internal InvSlot Slot;
            internal InvItemClass Item;
            internal int Ammo, Amount, Upgrades;
            internal float Durability;
        }
        static void BeforeOwnedUse(InvItemClass __instance,out BeforeSpend __state)
        {
            __state=default;
            if(!Visiting || !OwnSlot(__instance.slot) || !ReferenceEquals(__instance.slot.invItem,__instance) ||
               InvItemClass.isNull(__instance) || !ReportOwnItems())return;
            __state=new BeforeSpend{Slot=__instance.slot,Item=__instance,Ammo=__instance.ammo,
                Amount=__instance.amount,Durability=__instance.durability,Upgrades=__instance.upgrades.Count};
        }
        static void AfterOwnedUse(BeforeSpend __state)
        {
            if(__state.Slot==null || !ReportOwnItems())return;
            var item=__state.Slot.invItem;
            if(InvItemClass.isNull(item) || !ReferenceEquals(item,__state.Item) ||
               item.amount!=__state.Amount || item.ammo!=__state.Ammo ||
               item.durability!=__state.Durability || item.upgrades.Count!=__state.Upgrades)
                Game.MarkContainerOrInventoryChangedEx(Player.Instance.Inventory);
        }
        static void BeforeFiring(Player __instance,out BeforeSpend __state)
        {
            __state=default;
            if(__instance==Player.Instance && !InvItemClass.isNull(__instance.currentItem))
                BeforeOwnedUse(__instance.currentItem,out __state);
        }
        static void AfterFiring(BeforeSpend __state)=>AfterOwnedUse(__state);
        static void CreatedInBag(InvSlot __instance)
        {
            if(Visiting && OwnSlot(__instance) && ReportOwnItems())
                Game.MarkContainerOrInventoryChangedEx(__instance.inventory);
        }
        static void CraftedInBag()
        {
            if(ReportOwnItems())Game.MarkContainerOrInventoryChangedEx(Player.Instance.Inventory);
        }

        internal static void FlushOwnedItems()
        {
            // Keep the same transaction path and cursor/trading guards as a normal tick.
            if(!ReportOwnItems() || !InvItemClass.isNull(Singleton<Controller>.Instance?.pickedUpItem))return;
            Write(Game,"nextDirtyReportAt",0f);
            Game.TickDirtyReport();
        }

        internal static bool CanEditHere(Inventory inv)
        {
            if (!inv || !inv.open || inv.invType != Inventory.InvType.itemInv || Tracked(inv)) return false;
            if (!CoopSaves.Active) return true;
            return SuppliesActive && bookOnline && views.TryGetValue(inv,out var v) &&
                v.Kind == Source.Container && ReferenceEquals(v.Local, inv.slots);
        }
        internal static bool PersonalGround(Inventory inv)
        {
            if (!inv || Tracked(inv)) return false;
            if (!CoopSaves.Active) return true;
            return SuppliesActive && bookOnline && !invisible.ContainsKey(inv) &&
                FindKey(inv,out var id,out _) && !sharedFloor.Contains(id) && !mine.Shared.Contains(id);
        }
        internal static void LocalEdit(Inventory inv)
        {
            if (!SuppliesActive || !bookOnline) return;
            if (inv && CanEditHere(inv) && views.TryGetValue(inv,out var v) && SaveView(v)) return;
            PushBag();
        }
        // Vanilla calculates the space again after filling a partial stack. At that point
        // the free space is zero. Save the actual argument before addToItem mutates the slot.
        static IEnumerable<CodeInstruction> ExactOutput(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var il = instructions.ToList();
            var add = AccessTools.Method(typeof(InvSlot), "addToItem", new[]{typeof(int)});
            var writes = il.Select((op,i) => (op,i)).Where(x=>x.op.Calls(add)).Select(x=>x.i).ToArray();
            if (writes.Length != 2) throw new InvalidOperationException("Unknown crafting stack layout.");
            // Release builds can invert the branch order. Match the computed
            // (maxAmount - amount) argument and its corresponding subtraction.
            int at = writes.Single(i=>i>0 && il[i-1].opcode==OpCodes.Sub), gap = -1;
            var count = AccessTools.Field(typeof(InvItemClass), "amount");
            for (int i = at+2; i+1 < il.Count && i < at+15; i++)
                if (il[i-1].LoadsField(count) && il[i].opcode==OpCodes.Sub && il[i+1].opcode==OpCodes.Sub)
                { gap=i; break; }
            if (gap<0) throw new InvalidOperationException("Missing partial output calculation.");
            var amount = generator.DeclareLocal(typeof(int));
            for (int i=0;i<il.Count;i++)
            {
                if (i==at)
                {
                    yield return new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(il[i]);
                    yield return new CodeInstruction(OpCodes.Stloc,amount);
                }
                if (i==gap)
                {
                    yield return new CodeInstruction(OpCodes.Pop).MoveLabelsFrom(il[i]);
                    yield return new CodeInstruction(OpCodes.Pop);
                    yield return new CodeInstruction(OpCodes.Ldloc,amount);
                }
                else yield return il[i];
            }
        }
    }
}
