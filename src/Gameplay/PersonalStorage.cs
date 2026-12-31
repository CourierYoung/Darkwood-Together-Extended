#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using HarmonyLib;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        enum Source:byte { Container=1, Floor, Trader, Recovery }
        sealed class View
        {
            internal Inventory Inv;
            internal ulong Key;
            internal List<InvSlot> Original,Local;
            internal bool Remove;
            internal Source Kind;
            internal int Day,BaseRep,PersonalRep;
            internal NPC Vendor;
            internal byte[] Last;
        }
        static readonly Dictionary<Inventory,View> views=new Dictionary<Inventory,View>();
        static void InstallBooks()
        {
            // Prevent multiplication during generation and the first scan while satisfying the ready gate.
            Hook(Adapter("DarkwoodLootScalingPatch"),"Scale",nameof(SingleStock));
            Hook(Adapter("DarkwoodLootScalingPatch"),"ScaleExistingInventory",nameof(SingleStock));
            Hook(RT,"EnsureHostExistingLootScaled",nameof(NoScalePass));
            Hook(typeof(Inventory),"show",nameof(ShowPersonal));
            Hook(typeof(Inventory),"hide",after:nameof(HidePersonal));
            Hook(typeof(Player),"initiateOpenCloseInventory",nameof(CanOpenInventory),args:new[]{typeof(Inventory)});
            Hook(typeof(Workbench),"open",nameof(CanOpenWorkbench));
            Hook(RT,"MarkContainerOrInventoryChangedEx",nameof(MarkLocal));
            Hook(RT,"NotifyHostContainerChanged",nameof(ShouldNotify));
            Hook(RT,"ReportSharedContainerChanged",nameof(ShouldNotify));
            Hook(typeof(DarkwoodInventoryAdapter),"Capture",nameof(Baseline),final:nameof(PutBack));
            Hook(typeof(DarkwoodInventoryAdapter),"Apply",nameof(Baseline),final:nameof(PutBack));
            Patch(AccessTools.Constructor(typeof(Inventory.SaveState),new[]{typeof(Inventory)}),nameof(Baseline),final:nameof(PutBack));
            Hook(typeof(CraftingRecipes),"doCraft",nameof(BeforeWorkbenchCraft),nameof(AfterWorkbenchCraft),nameof(ExactOutput));
            InstallUseReports();
            InstallPersonalChests();
            InstallFloor();
            InstallRecoveryBags();
        }
        static bool SingleStock()=>false;
        static bool NoScalePass(ref bool ___hostLootScaleScanComplete)
        {
            ___hostLootScaleScanComplete=true;
            return false;
        }
        static bool Underway=>Playing && (Hosting || Visiting);
        static bool AllowedInventory(Inventory inv)
        {
            if(!inv || inv.isWorkbench || inv.slots==null || Tracked(inv) || inv.GetComponent<ProxyItem>() || inv.GetComponent<DeathDrop>())return false;
            if(inv.invType!=Inventory.InvType.itemInv && inv.invType!=Inventory.InvType.deathDrop && inv.invType!=Inventory.InvType.shop)return false;
            var ui=Singleton<InventoryController>.Instance;
            if(ui && (ui.tempPlayerInv==inv || ui.tempTraderInv==inv))return false;
            if(Player.Instance && (Player.Instance.Hotbar==inv || Player.Instance.Inventory==inv || Player.Instance.Crafting==inv))return false;
            return true;
        }
        static bool ShouldNotify(Inventory __0)=>!__0 || !views.ContainsKey(__0);
        static bool MarkLocal(Inventory __0)
        {
            if(!__0 || !SuppliesActive)return true;
            var ui=Singleton<InventoryController>.Instance;
            if(ui && (__0==ui.tempPlayerInv || __0==ui.tempTraderInv))return false;
            if(!views.ContainsKey(__0) && !__0.GetComponent<DeathDrop>())return true;
            if(Visiting)Write(Game,"inventoryDirty",true);
            return false;
        }
        // Serialize the original stock without replacing the open UI or dragged-item references.
        static void Baseline(Inventory __0,out View __state)
        {
            __state=null;
            if(!__0 || !views.TryGetValue(__0,out var v) || !ReferenceEquals(__0.slots,v.Local))return;
            __state=v;__0.slots=v.Original;
        }
        static void PutBack(View __state)
        {
            if(__state==null || !__state.Inv)return;
            __state.Original=__state.Inv.slots;
            __state.Inv.slots=__state.Local;
        }
        static bool ReadyForItems()
        {
            if(!SuppliesActive)return !Visiting || !Player.Instance;
            try{if(PrepareBook())return true;}catch(Exception e){Warning("Opening personal supplies",e);}
            Tip("Loading your items. Try again shortly.");return false;
        }
        static bool CanOpenInventory(Inventory __0)
        {
            if(!ChestAccess(__0))return false;
            if(__0 && Visiting && __0.GetComponent<DeathDrop>())return bookOnline && recoveries.ContainsKey(__0);
            if(!__0 || !AllowedInventory(__0))return true;
            if(!ReadyForItems())return false;
            if(!SuppliesActive || views.ContainsKey(__0) || __0.invType==Inventory.InvType.shop)return true;
            if(FindKey(__0,out ulong id,out _) && !sharedFloor.Contains(id))return true;
            Tip("Syncing this item. Try again shortly.");
            return false;
        }
        static bool CanOpenWorkbench(Workbench __instance)
        {
            if(!ReadyForItems())return false;
            if(!SuppliesActive)return true;
            var storage=__instance.normalInventory;
            if(!storage || !CanOpenInventory(storage))return false;
            // The native open method continues even if Inventory.show is skipped.
            // Resolve the player's actual slots before any recipe can see the stock.
            try{return OpenView(storage,Source.Container)!=null;}
            catch(Exception e){Warning("Opening workbench storage",e);return false;}
        }
        static bool ShowPersonal(Inventory __instance)
        {
            if(!ChestAccess(__instance))return false;
            if(__instance && Visiting && __instance.GetComponent<DeathDrop>())return bookOnline && recoveries.ContainsKey(__instance);
            if(!SuppliesActive || !AllowedInventory(__instance))return true;
            if(!ReadyForItems())return false;
            try
            {
                var kind=__instance.invType==Inventory.InvType.shop?Source.Trader:Source.Container;
                return OpenView(__instance,kind)!=null;
            }
            catch(Exception ex){Warning("Reading personal storage",ex);Tip("Storage unavailable. Your save is intact.");return false;}
        }
        static void HidePersonal(Inventory __instance)
        {
            if(__instance && !__instance.open)CancelWorkbenchOrder(__instance);
            if(__instance && Visiting && recoveries.ContainsKey(__instance))SaveRecovery(__instance);
            if(!__instance || !views.TryGetValue(__instance,out var v) || __instance.open)return;
            // closeTrade returns pending items after hide. Finish the view once both sides have settled.
            if(v.Kind!=Source.Trader)CloseView(v);
        }
        static ulong TextKey(string text)
        {
            ulong n=14695981039346656037UL;
            foreach(char ch in text)n=unchecked((n^ch)*1099511628211UL);
            return n==0?1UL:n;
        }
        static int Today=>Singleton<Controller>.Instance?Singleton<Controller>.Instance.day:0;
        static List<InvSlot> MakeSlots(Inventory inv,InvItemClass[] items)
        {
            int count=Math.Max(inv.slots.Count,items.Length);
            var r=new List<InvSlot>(count);
            for(int i=0;i<count;i++)
            {
                InvSlot src=i<inv.slots.Count?inv.slots[i]:null;
                var item=i<items.Length?items[i]:null;
                var slot=new InvSlot(new InvSlot{invItem=item,name=src?.name},inv){showMe=src?.showMe??true,itemAmount=1,itemDurability=1f};
                slot.invItem.UIInvItem=null;
                r.Add(slot);
            }
            return r;
        }
        static View OpenView(Inventory inv,Source kind,ulong key=0)
        {
            if(views.TryGetValue(inv,out var prev))return prev;
            var npc=kind==Source.Trader?inv.GetComponent<NPC>():null;
            if(key==0)
            {
                if(npc)key=TextKey("store|"+Game.CurrentScene+"|"+npc.name);
                else if(!FindKey(inv,out key,out _)) {Tip("Syncing this item. Try again shortly.");return null;}
            }
            if(key==0 || sharedFloor.Contains(key))return null;
            var v=new View{Key=key,Inv=inv,Original=inv.slots,Remove=inv.removeWhenEmpty,Kind=kind,
                Day=npc && !npc.dontRandomizeInventory?Today:-1,Vendor=npc,BaseRep=npc?npc.reputation:0};
            InvItemClass[] goods=null;
            int rep=v.BaseRep;
            if(mine.Rows.TryGetValue(key,out var existing))
            {
                using var r=new BinaryReader(new MemoryStream(existing,false));
                if((Source)r.ReadByte()!=kind)throw new InvalidDataException("Container type changed");
                int day=r.ReadInt32();int baseRep=r.ReadInt32();int personal=r.ReadInt32();
                if(npc)rep=(int)Math.Max(-9999999L,Math.Min(9999999L,(long)personal+v.BaseRep-baseRep));
                if(!npc || day==v.Day)goods=new Shelf(r,1024).Items;
            }
            if(goods==null)goods=new Shelf(inv).Items;
            if(kind==Source.Container)PrepareStoryView(inv,ref goods);
            v.Local=MakeSlots(inv,goods);
            if(npc)
            {
                int target=Math.Min(48,goods.Count(x=>x!=null)+6);
                while(v.Local.Count<target)v.Local.Add(new InvSlot(new InvSlot(),inv));
            }
            views.Add(inv,v);inv.slots=v.Local;inv.removeWhenEmpty=false;
            try
            {
                if(npc)v.PersonalRep=rep;
                v.Last=Row(v);
                ValidateRow(v.Last);
                if(kind==Source.Container && existing!=null && BitConverter.ToInt32(existing,1)==ChestUnsearched)
                    Keep(key,v.Last);
                if(npc)Keep(key,v.Last);
                return v;
            }
            catch{UndoView(v);throw;}
        }
        static byte[] Row(View v)
        {
            using var ms=new MemoryStream();
            using var w=new BinaryWriter(ms);
            w.Write((byte)v.Kind);w.Write(v.Day);w.Write(v.BaseRep);
            w.Write(v.Vendor?v.PersonalRep:0);
            w.Write(v.Local.Count);
            foreach(var slot in v.Local)SerializeItem(w,slot?.invItem);
            return ms.ToArray();
        }
        static void ValidateRow(byte[] data)
        {
            using var ms=new MemoryStream(data,false);
            using var r=new BinaryReader(ms);
            if(data.Length>0 && data[0]==(byte)Source.Recovery){ReadRecovery(data);return;}
            Range(r.ReadByte(),1,3);
            r.ReadInt32();Range(r.ReadInt32(),-10000000,10000000);Range(r.ReadInt32(),-10000000,10000000);
            var shelf=new Shelf(r,1024);
            if(ms.Position!=ms.Length)throw new InvalidDataException();
        }
        static bool SaveView(View v)
        {
            if(!bookOnline || v==null || v.Local==null || BenchStoragePending(v) || v.Kind==Source.Trader && window && AnyGoods(window))return false;
            var payload=Row(v);
            if(v.Last!=null && v.Last.SequenceEqual(payload))return false;
            ValidateRow(payload);
            Keep(v.Key,payload);v.Last=payload;
            if(Visiting && v.Kind!=Source.Trader)PushBag();
            Log.LogInfo($"[Together] Personal {(v.Kind==Source.Trader?"trade":v.Kind==Source.Floor?"pickup":"storage")} {v.Key:X16}, {v.Local.Count(x=>!InvItemClass.isNull(x.invItem))} occupied slots");
            return true;
        }
        static void UndoView(View v)
        {
            views.Remove(v.Inv);
            if(v.Inv){v.Inv.slots=v.Original;v.Inv.removeWhenEmpty=v.Remove;}
            // Personal trade balances stay separate from shared quest and reputation state.
        }
        static void CloseView(View v)
        {
            try{SaveView(v);}catch(Exception e){Warning("Saving personal supplies",e);Tip("Could not save your items. Check the log.");}
            finally{UndoView(v);}
        }
        static void SweepViews()
        {
            if(views.Count==0)return;
            bool held=Singleton<Controller>.Instance && !InvItemClass.isNull(Singleton<Controller>.Instance.pickedUpItem);
            foreach(var v in views.Values.ToArray())
            {
                if(!v.Inv || !v.Inv.open){CloseView(v);continue;}
                if(!held && v.Kind==Source.Container)SaveView(v);
            }
        }
        static void FinishViews()
        {
            foreach(var v in views.Values.ToArray())CloseView(v);
        }
    }
}
