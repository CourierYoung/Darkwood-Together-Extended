// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.IO;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        // The controller owns the world's recipes. Workbench.normalInventory is
        // still the private view opened by PersonalStorage, never a recipe list.
        static int BenchMinimum=>Singleton<WorldGenerator>.Instance?.chapterID==2 ? 4 : 1;
        static int BenchLevel=>Singleton<Controller>.Instance
            ? Mathf.Clamp(Singleton<Controller>.Instance.workbenchLevel,BenchMinimum,8) : BenchMinimum;
        static string benchFile;
        static int guestBench, announcedBench;

        // The native save already checkpoints host spending. Guest supplies save
        // independently, so keep their paid levels with this world's co-op data.
        static void SaveBenchFloor(int level)
        {
            string staged=benchFile+".new";
            CoopSavePaths.Validate(staged);
            Directory.CreateDirectory(Path.GetDirectoryName(benchFile));
            using(var f=new FileStream(staged,FileMode.Create,FileAccess.Write,FileShare.None))
            {f.WriteByte((byte)level);f.Flush(true);}
            CoopSavePaths.Commit(staged,benchFile);
        }

        static int ReadBenchFloor(string path)
        {
            CoopSavePaths.Validate(path);
            if(!File.Exists(path))return 0;
            try
            {
                using var stream=File.OpenRead(path);
                if(stream.Length!=1)throw new InvalidDataException("Invalid shared workbench record.");
                return Range(stream.ReadByte(),1,8);
            }
            catch(Exception e){Warning("Reading shared workbench level",e);return 0;}
        }

        static void LoadWorldWorkbench()
        {
            if(benchFile!=null || !CoopSaves.IsHost || !DarkwoodAdapterRuntime.HostWorldLoaded ||
                !Singleton<Controller>.Instance || string.IsNullOrEmpty(CoopSaves.WorldId) ||
                Player.Instance.inEpilogue || Singleton<Dreams>.Instance && Singleton<Dreams>.Instance.dreaming)return;
            string folder=Path.GetDirectoryName(RecordPath(0));
            string path=Path.Combine(folder,"workbench.level");
            int floor=ReadBenchFloor(path);
            if(floor==0)floor=ReadBenchFloor(path+".bak");
            bool importing=floor==0 && Directory.Exists(folder);
            if(importing)
            {
                // One pass over this world's old character records, including
                // absent players. Do not open, combine or copy any supply rows.
                foreach(string record in Directory.EnumerateFiles(folder,"*.dat"))
                {
                    string name=Path.GetFileNameWithoutExtension(record);
                    if(name!="host" && !Guid.TryParseExact(name,"N",out _))continue;
                    try
                    {
                        CoopSavePaths.Validate(record);
                        if(new FileInfo(record).Length>16384)continue;
                        floor=Math.Max(floor,Growth.Decode(File.ReadAllBytes(record)).LegacyBench);
                    }
                    catch(Exception e){Warning("Reading legacy workbench level",e);}
                }
            }
            benchFile=path;
            Singleton<Controller>.Instance.workbenchLevel=Math.Max(floor,BenchLevel);
            if(importing && floor>0)
            {
                try{SaveBenchFloor(floor);}
                catch(Exception e){Warning("Saving legacy workbench level",e);}
            }
        }

        static void SetGuestWorkbench(int level)
        {
            guestBench=Math.Max(BenchMinimum,level);
            if(Singleton<Controller>.Instance)Singleton<Controller>.Instance.workbenchLevel=guestBench;
        }

        static void WorkbenchFrame()
        {
            if(!Singleton<Controller>.Instance || !DarkwoodAdapterRuntime.HostWorldLoaded)return;
            if(benchLease!=null && Now>=benchLease.Expires)benchLease=null;
            if(benchOrder!=null && Now>=benchOrder.Expires)CancelWorkbenchOrder(null);
            if(Visiting && waitingBench!=null && Now>=waitingBench.Expires)
            {
                waitingBench.Expires=Now+3;
                SendBench(0,BenchAction.Check,waitingBench.Token,waitingBench.Id,waitingBench.Level);
            }
            if(Visiting && guestBench!=0 && Singleton<Controller>.Instance.workbenchLevel!=guestBench)
                SetGuestWorkbench(guestBench);
            if(Hosting && benchFile!=null && announcedBench!=BenchLevel)PublishWorkbench();

            var p=Player.Instance;
            if(!p)return;
            var inv=p.openedItemInventory;
            if(!inv || !inv.open || !inv.isWorkbench || !inv.workbench || inv.workbench.currentLevel==BenchLevel ||
                p.crafting || p.upgradingItem || p.repairingItem || !InvItemClass.isNull(Singleton<Controller>.Instance.pickedUpItem))return;
            // Never clear the player's storage, or replace it during a drag.
            var bench=inv.workbench;
            if(bench.workbenchInventory!=inv || bench.normalInventory==inv || BenchLevel>bench.levels.Count)return;
            inv.clear();
            bench.setRecipes();
            p.refreshRecipes();
        }

        // The progress bar is native. At its end the host can grant exactly one
        // client permission to pay for the current level. The host's own craft
        // checks that same reservation before doCraft removes any ingredients.
        // Leave the legacy request / bare "paid" codes unused. A peer that
        // cannot send a bundled payment never receives permission to spend.
        enum BenchAction : byte { Grant=1, Cancel=2, Denied=4, Level=5, Request=6, Paid=7, Check=8, Result=9 }
        sealed class BenchOrder
        {
            internal int Peer, Token, Id, Level;
            internal float Expires;
            internal Workbench Bench;
            internal CraftingRecipes Craft;
            internal CraftingRecipes.Recipe Recipe;
            internal View Storage;
            internal Shelf BagBefore,BeltBefore,StorageBefore,BagAfter,BeltAfter,StorageAfter;
        }
        static BenchOrder benchLease,benchOrder,payingOrder,waitingBench;
        static bool BenchSending=>payingOrder!=null || waitingBench!=null;
        static bool BenchStoragePending(View view)=>payingOrder!=null || waitingBench!=null && waitingBench.Storage.Key==view.Key;

        static void ResetWorkbench()
        {
            benchFile=null;guestBench=announcedBench=0;
            benchLease=benchOrder=payingOrder=waitingBench=null;
        }
        static void ReleaseWorkbench(int peer)
        {
            if(benchLease?.Peer==peer)benchLease=null;
        }
        static bool SendBench(int peer,BenchAction action,int token,int id,int level)=>
            Send(peer,Op.Bench,w=>{w.Write((byte)action);w.Write(token);w.Write(id);w.Write((byte)level);});

        static void PublishWorkbench()
        {
            announcedBench=BenchLevel;
            foreach(var entry in links)
                SendBench(entry.Key,BenchAction.Level,entry.Value,0,announcedBench);
        }
        static void CancelWorkbenchOrder(Inventory closed)
        {
            var order=benchOrder;
            if(order==null || closed && order.Bench && order.Bench.normalInventory!=closed && order.Bench.workbenchInventory!=closed)return;
            benchOrder=null;
            SendBench(0,BenchAction.Cancel,order.Token,order.Id,order.Level);
        }
        static void WorkbenchBusy()=>Tip("Someone else is upgrading the workbench.");

        static bool BeforeWorkbenchCraft(CraftingRecipes __instance,CraftingRecipes.Recipe __0,out int __state)
        {
            __state=0;
            if(!CoopSaves.Active)return true;
            var item=__instance.GetComponent<InvItem>();
            if(!item || !item.isWorkbenchUpgrade)return true;
            if(!SuppliesActive || !bookOnline || __0==null || !__instance.recipes.Contains(__0))return false;
            var p=Player.Instance;
            var inv=p.openedItemInventory;
            var bench=inv && inv.isWorkbench?inv.workbench:null;
            int level=BenchLevel;
            if(!bench || !inv.open || !bench.normalInventory || !bench.normalInventory.open ||
                p.openedItemInventory2!=bench.normalInventory || !views.TryGetValue(bench.normalInventory,out var view) ||
                !ReferenceEquals(view.Local,bench.normalInventory.slots) ||
                level!=bench.currentLevel || level>=bench.levels.Count || level>=8)return false;
            var upgrade=bench.levels[level-1].upgradeRecipe;
            if(!upgrade || upgrade.GetComponent<InvItem>().type!=item.type)return false;
            __0.refresh();
            if(!__0.requirementsMet() || !__instance.canCraft(__0))return false;
            if(CoopSaves.IsHost)
            {
                if(benchLease!=null && Now<benchLease.Expires){WorkbenchBusy();return false;}
                benchLease=null;
                __state=level;
                return true;
            }
            if(!Visiting || guestBench!=level)return false;
            if(payingOrder!=null)return payingOrder.Bench==bench && payingOrder.Craft==__instance &&
                payingOrder.Recipe==__0 && payingOrder.Level==level;
            if(benchOrder!=null || waitingBench!=null)return false;
            // Make the pre-payment balance recoverable even if Grant is the
            // last message we ever receive from this host.
            if(!SaveView(view))PushBag();
            var order=new BenchOrder{Token=bookToken,Id=++nextId,Level=level,Bench=bench,
                Craft=__instance,Recipe=__0,Expires=Now+8};
            if(SendBench(0,BenchAction.Request,bookToken,order.Id,level))benchOrder=order;
            return false;
        }
        static void AfterWorkbenchCraft(int __state)
        {
            if(__state>0 && Hosting && BenchLevel==__state+1)PublishWorkbench();
        }

        static bool SameBenchItem(InvItemClass a,InvItemClass b)=>
            InvItemClass.isNull(a)?InvItemClass.isNull(b):!InvItemClass.isNull(b) &&
            a.type==b.type && a.amount==b.amount && a.durability==b.durability && a.ammo==b.ammo;

        static void RestoreBenchIngredients(Inventory inv,Shelf before,Shelf after=null)
        {
            if(!inv || before==null)return;
            for(int i=0;i<Math.Min(before.Items.Length,inv.slots.Count);i++)
            {
                var cell=inv.slots[i];
                var old=before.Items[i];
                var current=cell.invItem;
                if(after!=null)
                {
                    if(i>=after.Items.Length || SameBenchItem(old,after.Items[i]))continue;
                    // Never overwrite a later drag or pickup on a delayed refusal.
                    if(!SameBenchItem(current,after.Items[i]))
                    {
                        int count=(old?.amount??0)-(after.Items[i]?.amount??0);
                        if(count>0)Player.Instance.Inventory.addItemTypeToPlayer(old.type,count,true);
                        continue;
                    }
                }
                else if(SameBenchItem(old,current))continue;
                var icon=current?.UIInvItem;
                cell.invItem=old??new InvItemClass();
                if(old!=null)old.initialize(cell);
                try
                {
                    if(icon)icon.despawn();
                    if(inv.open && inv.thisUI && cell.UIInvSlot)
                    {
                        cell.switchTexture();
                        if(old!=null)cell.createInvItemIcon(false);
                    }
                }
                catch(Exception e){Warning("Refreshing a refunded workbench slot",e);}
            }
            inv.RefreshingItems=true;
        }

        static void PayWorkbench(BenchOrder order)
        {
            benchOrder=null;
            var p=Player.Instance;
            bool posted=false;
            Shelf bag=null,belt=null,storage=null;
            Inventory box=null;
            try
            {
                if(!p || Now>=order.Expires || !order.Bench || !order.Craft || p.crafting || p.upgradingItem || p.repairingItem ||
                    !InvItemClass.isNull(Singleton<Controller>.Instance.pickedUpItem) || BenchLevel!=order.Level)return;
                box=order.Bench.normalInventory;
                if(!box || !views.TryGetValue(box,out var view) || view.Kind!=Source.Container ||
                    !ReferenceEquals(view.Local,box.slots) || view.Key==0)return;
                bag=new Shelf(p.Inventory);belt=new Shelf(p.Hotbar);storage=new Shelf(box);
                // Re-enter the original recipe exactly once, and only if the same
                // private inventory and the same upgrade still pass the checks.
                payingOrder=order;
                order.Craft.doCraft(order.Recipe);
                if(BenchLevel!=order.Level+1 || !Visiting || order.Token!=bookToken || Now>=order.Expires)return;
                var row=Row(view);
                ValidateRow(row);
                var owner=DarkwoodWorldAuthorityService.CaptureLocalPlayerInventory();
                if(owner.Backpack.Length==0 || owner.Hotbar.Length==0)return;
                int serial=++localSerial,peer=Game.LocalPeerId;
                var body=ReplicationProtocolCodec.Encode(new InventoryCommitMessage(peer,Game.NextLocalInventoryRevision(peer),
                    owner.Backpack,owner.Hotbar));
                if(row.Length>60000 || body.Length>60000)return;
                order.Storage=view;
                order.BagBefore=bag;order.BeltBefore=belt;order.StorageBefore=storage;
                order.BagAfter=new Shelf(p.Inventory);order.BeltAfter=new Shelf(p.Hotbar);order.StorageAfter=new Shelf(box);
                // One reliable message crosses the disconnect boundary. The host
                // cannot receive a paid inventory without the matching upgrade.
                posted=Send(0,Op.Bench,w=>{
                    w.Write((byte)BenchAction.Paid);w.Write(order.Token);w.Write(order.Id);w.Write((byte)order.Level);
                    w.Write(view.Key);w.Write(serial);w.Write(row.Length);w.Write(row);w.Write(body.Length);w.Write(body);
                });
                if(!posted)return;
                order.Expires=Now+3;
                waitingBench=order;
                guestBench=BenchLevel;
                pendingRows.Remove(view.Key);
                view.Last=row;
                mine.Set(view.Key,row);
            }
            finally
            {
                try
                {
                    if(!posted && payingOrder==order)
                    {
                        SetGuestWorkbench(order.Level);
                        RestoreBenchIngredients(p.Inventory,bag);
                        RestoreBenchIngredients(p.Hotbar,belt);
                        RestoreBenchIngredients(box,storage);
                        p.refreshRecipes();
                    }
                }
                finally
                {
                    payingOrder=null;
                    if(!posted)SendBench(0,BenchAction.Cancel,order.Token,order.Id,order.Level);
                }
            }
        }

        static void SettleBenchPayment(int token,int id,int level)
        {
            var order=waitingBench;
            if(order==null || order.Token!=token || order.Id!=id)return;
            SetGuestWorkbench(level);
            var view=order.Storage;
            if(views.TryGetValue(view.Inv,out var live) && live.Key==view.Key)view=live;
            try
            {
                if(level<=order.Level)
                {
                    var p=Player.Instance;
                    RestoreBenchIngredients(p.Inventory,order.BagBefore,order.BagAfter);
                    RestoreBenchIngredients(p.Hotbar,order.BeltBefore,order.BeltAfter);
                    if(ReferenceEquals(view.Inv.slots,view.Local))
                        RestoreBenchIngredients(view.Inv,order.StorageBefore,order.StorageAfter);
                    else
                    {
                        // The private view has already closed. Leave the public
                        // storage alone and restore the private balance only.
                        for(int i=0;i<Math.Min(view.Local.Count,order.StorageBefore.Items.Length);i++)
                        {
                            if(i>=order.StorageAfter.Items.Length || SameBenchItem(order.StorageBefore.Items[i],order.StorageAfter.Items[i]))continue;
                            var slot=view.Local[i];
                            slot.invItem=order.StorageBefore.Items[i]??new InvItemClass();
                            if(!InvItemClass.isNull(slot.invItem))slot.invItem.initialize(slot);
                        }
                    }
                    Tip("Workbench upgrade cancelled. Materials returned.");
                }
            }
            finally{waitingBench=null;}
            if(!SaveView(view))PushBag();
        }

        static void ApplyBenchPayment(int peer,int level,BinaryReader f)
        {
            ulong key=f.ReadUInt64();
            int serial=f.ReadInt32();
            var row=SupplyBook.Block(f);
            var body=ReplicationProtocolCodec.DecodeInventoryCommit(SupplyBook.Block(f));
            var bag=Bag(peer);
            if(f.BaseStream.Position!=f.BaseStream.Length || key==0 || serial<=0 || row[0]!=(byte)Source.Container ||
                body.PlayerId!=peer || bag==null || body.Revision<=bag.Revision ||
                body.Backpack.Length==0 || body.Hotbar.Length==0 ||
                byRow.TryGetValue((peer,key),out int last) && serial<=last)throw new InvalidDataException("Stale workbench payment");
            ValidateRow(row);
            var book=ForPeer(peer);
            // Store the shared level before writing any paid balance. An I/O
            // error must not leave a paid character with the old workbench.
            SaveBenchFloor(level+1);
            Singleton<Controller>.Instance.workbenchLevel=level+1;
            Game.Players.RebuildInventoryFromSnapshot(peer,body.Backpack,body.Hotbar,body.Revision);
            book.Set(key,row);
            byRow[(peer,key)]=serial;
            book.Flush();
        }

        static void WorkbenchPacket(int peer,BinaryReader f)
        {
            var action=(BenchAction)f.ReadByte();
            int token=f.ReadInt32(),id=f.ReadInt32(),level=Range(f.ReadByte(),1,8);
            if(peer==0)
            {
                if(!Visiting || !bookOnline || token!=bookToken)return;
                if(action==BenchAction.Result){SettleBenchPayment(token,id,level);return;}
                if(action==BenchAction.Level){SetGuestWorkbench(level);return;}
                var order=benchOrder;
                if(order==null || order.Id!=id || order.Token!=token)return;
                if(action==BenchAction.Grant && level==order.Level)PayWorkbench(order);
                else if(action==BenchAction.Denied)
                {
                    benchOrder=null;
                    if(guestBench==level)WorkbenchBusy();
                    SetGuestWorkbench(level);
                }
                return;
            }
            if(!Hosting || !CoopSaves.IsHost || benchFile==null || id<=0 ||
                !links.TryGetValue(peer,out int expected) || token!=expected)return;
            if(action==BenchAction.Request)
            {
                if(level!=BenchLevel || level>=8 || benchLease!=null && Now<benchLease.Expires ||
                    !Game.Players.IsInventoryBootstrapReady(peer) || Game.Players.InTemporaryInventory(peer))
                {
                    SendBench(peer,BenchAction.Denied,token,id,BenchLevel);
                    return;
                }
                if(SendBench(peer,BenchAction.Grant,token,id,level))
                    benchLease=new BenchOrder{Peer=peer,Token=token,Id=id,Level=level,Expires=Now+30};
                return;
            }
            if(action==BenchAction.Check)
            {
                SendBench(peer,BenchAction.Result,token,id,BenchLevel);
                return;
            }
            if(benchLease==null || benchLease.Peer!=peer || benchLease.Token!=token || benchLease.Id!=id || benchLease.Level!=level)
            {
                if(action==BenchAction.Paid)SendBench(peer,BenchAction.Result,token,id,BenchLevel);
                return;
            }
            if(action==BenchAction.Cancel){benchLease=null;return;}
            if(action!=BenchAction.Paid)return;
            benchLease=null;
            try
            {
                if(level==BenchLevel && level<8)ApplyBenchPayment(peer,level,f);
            }
            catch(Exception e){Warning("Saving shared workbench",e);Tip("Could not save the workbench upgrade.");}
            finally
            {
                SendBench(peer,BenchAction.Result,token,id,BenchLevel);
                PublishWorkbench();
            }
        }
    }
}
