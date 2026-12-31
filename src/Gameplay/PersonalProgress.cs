#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using UnityEngine.SceneManagement;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        // The host selects the account using the connection identity. Guests cannot request other accounts.
        static readonly Dictionary<int,SupplyBook> records=new Dictionary<int,SupplyBook>();
        static readonly Dictionary<int,int> links=new Dictionary<int,int>();
        static readonly Dictionary<int,Queue<Action>> pages=new Dictionary<int,Queue<Action>>();
        static readonly Dictionary<EntityId,ulong> keyed=new Dictionary<EntityId,ulong>();
        static readonly Dictionary<Inventory,EntityId> registry=new Dictionary<Inventory,EntityId>();
        static readonly HashSet<ulong> sharedFloor=new HashSet<ulong>();
        sealed class PendingRow {internal int Serial;internal byte[] Data;internal float Retry;}
        static readonly Dictionary<ulong,PendingRow> pendingRows=new Dictionary<ulong,PendingRow>();
        static SupplyBook mine,incoming,hostSupplies;
        // The host's backpack is part of the vanilla save. Preserve unsaved
        // changes across closing and reopening a room, but never persist one
        // side of a host transfer without that same world checkpoint.
        static bool InHostWorld=>CoopSaves.IsHost && Player.Instance && !Core.loadingGame &&
            Game && !Game.IsClient && Game.CurrentScene.StartsWith("chapter",StringComparison.Ordinal);
        static bool SuppliesActive=>Underway || InHostWorld;
        static void CommitHostSupplies(SaveManager __instance)
        {
            if(hostSupplies==null || !CoopSaves.IsHostProfile(__instance))return;
            try
            {
                if(mine==hostSupplies && bookOnline)
                {
                    SweepViews();
                    FinishGiftSave();
                }
                hostSupplies.Flush();
                FlushBooks();
            }
            catch(Exception e){Warning("Saving personal world supplies",e);Tip("Cannot save items. Check free disk space.");}
        }
        static int bookToken,sceneCode,expectedRows,localSerial;
        static float nextAsk,nextFlush,nextCatalog,nextCheck;
        static string rootWorld;
        static bool bookOnline;
        static SupplyBook ForPeer(int peer)
        {
            if(records.TryGetValue(peer,out var b))return b;
            if(!(Hosting || InHostWorld) || string.IsNullOrEmpty(rootWorld))throw new InvalidOperationException("No active co-op world");
            string name="host";
            if(peer!=0)
            {
                if(!Game.Players.TryGetGuestKey(peer,out var unique))throw new InvalidDataException("Missing player identity");
                name=SupplyBook.Account(unique);
            }
            string path=Path.Combine(rootWorld,name+".dat");
            foreach(var entry in records)
            {
                if(entry.Value.FileName!=path)continue;
                if(Connected.Contains(entry.Key))throw new InvalidDataException("Duplicate identity. Access to another inventory was blocked.");
                entry.Value.Flush();
                break;
            }
            if(peer==0 && hostSupplies?.FileName==path)return records[0]=hostSupplies;
            b=SupplyBook.Load(path);
            if(peer==0)hostSupplies=b;
            return records[peer]=b;
        }
        static void CloseBooks(int id)
        {
            if(id!=0 && records.TryGetValue(id,out var b))
            {
                try{b.Flush();records.Remove(id);}catch(Exception ex){Warning("Saving a guest inventory",ex);}
            }
            pages.Remove(id);links.Remove(id);ForgetWrites(id);
            DropClaimsFor(id);
            ReleaseWorkbench(id);
        }
        static void FlushBooks()
        {
            foreach(var book in records.Values)
            {
                if(!book.Dirty || book==hostSupplies)continue;
                try{book.Flush();}catch(Exception ex){Warning("Writing personal supplies",ex);Tip("Cannot save items. Check free disk space.");}
            }
        }
        internal static void StoreOnQuit() { try{FinishViews();FlushBooks();}catch(Exception e){Warning("Saving on room exit",e);} }
        static void EndBooks()
        {
            try{FinishViews();}catch(Exception ex){Warning("Closing personal storage",ex);}
            ResetWorkbench();
            FlushBooks();
            pages.Clear();links.Clear();records.Clear();byRow.Clear();
            pendingRows.Clear();keyed.Clear();registry.Clear();sharedFloor.Clear();
            bookToken=sceneCode=expectedRows=localSerial=0;nextAsk=nextFlush=nextCatalog=nextCheck=0;
            mine=incoming=null;rootWorld=null;bookOnline=false;ClearFloor();recoveries.Clear();
        }
        static bool PrepareBook()
        {
            if(!SuppliesActive)return false;
            int scene=SceneManager.GetActiveScene().handle;
            if(scene!=sceneCode)
            {
                if(sceneCode!=0)
                {
                    FinishViews();FlushBooks();registry.Clear();keyed.Clear();ClearFloor();recoveries.Clear();
                    pages.Clear();links.Clear();byRow.Clear();pendingRows.Clear();
                    incoming=null;bookOnline=false;mine=null;sharedFloor.Clear();
                }
                ResetWorkbench();
                nextAsk=nextCatalog=0;sceneCode=scene;
            }
            if(Hosting || InHostWorld)
            {
                // An unreadable upgrade record must not lock the rest of the player's supplies.
                try{LoadWorldWorkbench();}catch(Exception e){Warning("Loading the workbench",e);}
            }
            if(bookOnline)return true;
            if(Hosting || InHostWorld)
            {
                string world=DarkwoodMultiplayerFramework.DarkwoodAdapter.CoopSaves.WorldId;
                if(string.IsNullOrWhiteSpace(world))return false;
                string path=Path.Combine(Property<string>(Adapter("CoopSavePaths"),"Root"),"PrivateLoot",SupplyBook.Account(world));
                if(rootWorld!=null && rootWorld!=path){FlushBooks();records.Clear();}
                rootWorld=path;
                mine=ForPeer(0);
                sharedFloor.UnionWith(mine.Shared);
                bookOnline=true;
                RestorePersonalChests();
                Log.LogInfo($"[Together] Single-player quantities, {mine.Rows.Count} personal records for host");
            }
            else if(Visiting && Now>=nextAsk)
            {
                nextAsk=Now+5;bookToken=++nextId;incoming=null;
                Send(0,Op.GetBook,w=>w.Write(bookToken));
            }
            return bookOnline;
        }
        static void BookFrame()
        {
            if(!SuppliesActive || Now<nextCheck)return;
            nextCheck=Now+.15f;
            try
            {
                if(!PrepareBook())return;
                try{WorkbenchFrame();}catch(Exception e){Warning("Refreshing the workbench",e);}
                SweepViews();TickDrops();TickRecoveries();
                if(Now>=nextCatalog)
                {
                    nextCatalog=Now+1.25f;
                    Catalog();
                }
                if(Hosting)
                {
                    foreach(var a in pages.ToArray())
                    {
                        for(int i=0;i<8 && a.Value.Count!=0;i++)a.Value.Dequeue()();
                        if(a.Value.Count==0)pages.Remove(a.Key);
                    }
                    if(Now>=nextFlush){nextFlush=Now+1.2f;FlushBooks();}
                }
                else
                    foreach(var q in pendingRows.ToArray())if(Now>=q.Value.Retry)SendRow(q.Key,q.Value);
            }
            catch(Exception e){Warning("Personal supplies",e);}
        }
        static void BeginRows(int peer,int token)
        {
            if(!PrepareBook() || token<=0 || links.TryGetValue(peer,out var prior) && token<=prior)return;
            var b=ForPeer(peer);
            var queue=pages[peer]=new Queue<Action>();
            links[peer]=token;ForgetWrites(peer);ReleaseWorkbench(peer);
            int count=b.Rows.Count;
            Send(peer,Op.BookStart,w=>{w.Write(token);w.Write(count);});
            Catalog();
            foreach(var mapping in keyed.ToArray())
                if(!mapping.Key.IsPersistent || sharedFloor.Contains(mapping.Value) || mapping.Key.Value!=mapping.Value)
                    SendMap(peer,mapping.Key,mapping.Value);
            // Send only this player's changes in pages up to 32 KiB to leave room for movement and voice.
            var group=new List<KeyValuePair<ulong,byte[]>>();int size=0;
            void Page()
            {
                if(group.Count==0)return;
                var slice=group.ToArray();
                queue.Enqueue(()=>Send(peer,Op.BookRow,w=>{
                    w.Write(token);w.Write(slice.Length);
                    foreach(var r in slice){w.Write(r.Key);w.Write(r.Value.Length);w.Write(r.Value);}
                }));
                group.Clear();size=0;
            }
            foreach(var row in b.Rows)
            {
                if(size+row.Value.Length+12>32000 || group.Count>=128)Page();
                group.Add(row);size+=row.Value.Length+12;
            }
            Page();
            // Snapshot the current level when the last page goes out, not when paging starts.
            queue.Enqueue(()=>Send(peer,Op.BookEnd,w=>{w.Write(token);w.Write((byte)BenchLevel);w.Write(RefusalFor(peer));}));
            Log.LogInfo($"[Together] Loaded {count} personal records for peer {peer}");
        }
        static void SendRow(ulong key,PendingRow row)
        {
            row.Retry=Now+2;
            Send(0,Op.BookSave,w=>{
                w.Write(bookToken);w.Write(row.Serial);w.Write(key);w.Write(row.Data.Length);w.Write(row.Data);
            });
        }
        static void Keep(ulong key,byte[] payload)
        {
            if(!bookOnline || !mine.Set(key,payload))return;
            if(Visiting)
            {
                var q=pendingRows[key]=new PendingRow{Serial=++localSerial,Data=payload};
                SendRow(key,q);
            }
        }
        static void BookPacket(int peer,Op op,BinaryReader f)
        {
            if(op>=Op.Reserve){DropPacket(peer,op,f);return;}
            if(op==Op.ObjectKey)
            {
                if(peer!=0)return;
                var id=ReadKey(f);ulong k=f.ReadUInt64();bool gift=f.ReadBoolean();
                if(k==0)return;
                keyed[id]=k;if(gift)sharedFloor.Add(k);
                nextCatalog=0;return;
            }
            int token=f.ReadInt32();
            if(peer!=0)
            {
                if(op==Op.GetBook){if(Playing)BeginRows(peer,token);return;}
                if(op!=Op.BookSave || !links.TryGetValue(peer,out int latest) || latest!=token)return;
                int seq=f.ReadInt32();ulong key=f.ReadUInt64();
                if(key==0 || seq<=0)return;
                var seqKey=(peer,key);
                if(!byRow.TryGetValue(seqKey,out int previous) || seq>previous)
                {
                    byte[] payload=SupplyBook.Block(f);
                    ValidateRow(payload);
                    var b=ForPeer(peer);
                    b.Set(key,payload);byRow[seqKey]=seq;
                }
                Send(peer,Op.BookAck,w=>{w.Write(token);w.Write(seq);w.Write(key);});
                return;
            }
            if(token!=bookToken || token==0 || bookOnline && op!=Op.BookAck)return;
            switch(op)
            {
                case Op.BookStart:
                    expectedRows=Range(f.ReadInt32(),0,SupplyBook.Limit);incoming=new SupplyBook();
                    nextAsk=Now+8;break;
                case Op.BookRow:
                    if(incoming==null)break;
                    int n=Range(f.ReadInt32(),1,128);
                    for(int i=0;i<n;i++)
                    {
                        if(incoming.Rows.Count>=expectedRows)throw new InvalidDataException();
                        incoming.AddFresh(f.ReadUInt64(),SupplyBook.Block(f));
                    }
                    nextAsk=Now+8;break;
                case Op.BookEnd:
                    if(incoming==null || incoming.Rows.Count!=expectedRows){nextAsk=0;break;}
                    SetGuestWorkbench(Range(f.ReadByte(),1,8));
                    refusedDay=f.BaseStream.Length-f.BaseStream.Position>=4?f.ReadInt32():-1;
                    mine=incoming;incoming=null;bookOnline=true;nextCatalog=0;
                    RestoreRecoveries();
                    Catalog();
                    RestorePersonalChests();
                    Log.LogInfo($"[Together] Personal supplies ready, {mine.Rows.Count} changes, {sharedFloor.Count} shared drops");
                    break;
                case Op.BookAck:
                    int seq=f.ReadInt32();ulong k=f.ReadUInt64();
                    if(pendingRows.TryGetValue(k,out var q) && q.Serial==seq)pendingRows.Remove(k);
                    break;
            }
        }
        static readonly Dictionary<(int,ulong),int> byRow=new Dictionary<(int,ulong),int>();
        static void ForgetWrites(int peer)
        {
            foreach(var p in byRow.Keys.Where(k=>k.Item1==peer).ToArray())byRow.Remove(p);
        }
    }
}
