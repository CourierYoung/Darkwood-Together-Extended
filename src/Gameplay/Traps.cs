#nullable disable
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Protocol;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using U=UnityEngine.Object;
using Service=DarkwoodMultiplayerFramework.DarkwoodAdapter.DarkwoodRuntimeEntityService;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        sealed class Placement
        {
            public Trigger Trigger;
            public Inventory Contents;
            public int Key, Owner, Serial, Saved, Locked;
            public float Time, Until;
            public string Type;
            public ulong Runtime;
            public bool Spent, NoRecovery;
        }
        const string TrapPrefix="dwtrap/";
        static readonly Dictionary<int,Placement> traps=new Dictionary<int,Placement>();
        static readonly Dictionary<Trigger,Placement> placed=new Dictionary<Trigger,Placement>();
        static readonly Dictionary<Inventory,Placement> trapBags=new Dictionary<Inventory,Placement>();
        static readonly Dictionary<int,Placement> waitingTraps=new Dictionary<int,Placement>();
        static readonly Dictionary<int,int> lastTrap=new Dictionary<int,int>();
        static Service Runtime => Property<Service>(Game,"RuntimeEntities");
        static bool Tracked(Inventory inv)=>trapBags.ContainsKey(inv);
        static int trapScene;
        static bool replayTrap, allowDisarm, needTraps=true;
        static float trapSweep;
        static void InstallTraps()
        {
            Hook(typeof(Player),"progressBarCompleted",nameof(Placing),rewrite:nameof(PlacedCall));
            Hook(typeof(Service),"IsKnownDroppedMirror",nameof(KeepPlacedTrap));
            Hook(typeof(Service),"TryApplySnapshotSpawn",nameof(LoadPlacedTrap));
            Hook(typeof(Service),"SpawnDroppedItemMirror",nameof(SpawnPlacedTrap));
            Hook(typeof(Trigger),"checkCollision",nameof(CheckTrap));
            Hook(typeof(Trigger),"OnAfterTrigger",nameof(OnCaught));
            Hook(typeof(Trigger),"switchToTriggered",after:nameof(OnFired));
            Hook(typeof(Item),"disarm",nameof(AskDisarm));
            Hook(typeof(Item),"switchTriggerState",nameof(OnDisarmed));
        }
        static void ClearTraps()
        {
            traps.Clear();placed.Clear();trapBags.Clear();waitingTraps.Clear();lastTrap.Clear();
            trapScene=0;needTraps=true;trapSweep=0;allowDisarm=false;replayTrap=false;
        }
        static void NewTrapScene()
        {
            int scene=SceneManager.GetActiveScene().handle;
            if(trapScene==scene)return;
            ClearTraps();trapScene=scene;
        }
        static GameObject TrapPrefab(string type)
        {
            var db=Singleton<ItemsDatabase>.Instance;
            if(!db || !db.itemsDict.ContainsKey(type) || type.IndexOf('/')>=0)return null;
            var item=db.getItem(type,false);
            if(!item || !item.canBePlaced)return null;
            var obj=item.item as GameObject;
            return obj && obj.GetComponent<Trigger>() && obj.GetComponent<Item>() ? obj : null;
        }
        static void Placing(Player __instance)
        {
            if(!Playing || !Visiting || __instance!=Player.Instance || !__instance.placingItem)return;
            var item=__instance.currentItem;
            if(!InvItemClass.isNull(item) && item.baseClass.canBePlaced)PushBag();
        }
        // Use the saveable object from placement completion to identify the exact trap.
        static IEnumerable<CodeInstruction> PlacedCall(IEnumerable<CodeInstruction> codes)
        {
            int n=0;
            var save=AccessTools.Method(typeof(Core),"addToSaveable");
            foreach(var c in codes)
            {
                yield return c;
                if(c.Calls(save))
                {
                    yield return new CodeInstruction(OpCodes.Dup);
                    yield return CodeInstruction.Call(typeof(Fix),nameof(PlacedTrap));
                    n++;
                }
            }
            if(n!=1)throw new InvalidOperationException("Unexpected placement API");
        }
        static string TrapType(GameObject obj)
        {
            var db=Singleton<ItemsDatabase>.Instance;
            string name=obj.name.Replace("(Clone)","");
            foreach(var kv in db.itemsDict)
                if(kv.Value.IndexOf("/traps/",StringComparison.OrdinalIgnoreCase)>=0)
                {
                    var target=TrapPrefab(kv.Key);
                    if(target && target.name==name)return kv.Key;
                }
            return null;
        }
        static Placement Follow(Trigger t,string type)
        {
            var p=new Placement{Trigger=t,Contents=t.GetComponent<Inventory>(),Type=type,Time=Now,
                Saved=Core.getIDFrom(t.gameObject),Spent=t.triggered,NoRecovery=IsSpentPlacement(t)};
            placed[t]=p;
            if(p.Contents)trapBags[p.Contents]=p;
            return p;
        }
        static void Forget(Placement p)
        {
            traps.Remove(p.Key);placed.Remove(p.Trigger);
            if(!ReferenceEquals(p.Contents,null))trapBags.Remove(p.Contents);
        }
        static void PlacedTrap(SaveableObject obj)
        {
            if(!obj)return;
            var t=obj.GetComponent<Trigger>();
            if(!t || !t.setByPlayer)return;
            if(IsSpentPlacement(t) && !Visiting)SaveExpense(t);
            if(!Playing || !Hosting && !Visiting)return;
            try
            {
                NewTrapScene();
                var type=TrapType(obj.gameObject);
                if(type==null)return;
                var p=Follow(t,type);
                if(Hosting){RegisterTrap(p);return;}
                p.Owner=Game.LocalPeerId;p.Serial=++nextId;
                waitingTraps[p.Serial]=p;
                Send(0,Op.Trap,w=>{
                    w.Write(p.Serial);w.Write(type);WritePos(w,t.transform.position);
                    w.Write(t.transform.eulerAngles.y);w.Write(p.NoRecovery);
                });
                PushBag();
            }
            catch(Exception e){Warning("Registering a trap",e);}
        }
        static bool KeepPlacedTrap(Component __0,ref bool __result)
        {
            if(__0 is Inventory inv && inv && (Tracked(inv) || inv.GetComponent<ProxyItem>()))
            { __result=true;return false; }
            return true;
        }
        static Trigger Place(GameObject prefab, Vector3 pos, Quaternion rot)
        {
            var g=Core.AddPrefab(prefab,pos,rot,null,false);
            var t=g.GetComponent<Trigger>();t.setByPlayer=true;
            Core.addToSaveable(g,true,true);
            Singleton<WorldGrid>.Instance.registerToNode(g,WorldGrid.Cullable.Type.normal);
            return t;
        }
        static void BindTrap(Placement p)
        {
            // Trap parts use shared container and pickup messages. Send the trap state separately.
            World(Game).RegisterBinding(new WorldEntityBinding{Id=new EntityId(p.Runtime,false),Root=p.Trigger.gameObject,
                Primary=p.Contents,Inventory=p.Contents,Kind=WorldEntityKind.DroppedItem});
        }
        static void RegisterTrap(Placement p)
        {
            var tr=p.Trigger.transform;
            p.Key=++nextId;traps.Add(p.Key,p);
            if(p.Contents)
            {
                string proto=TrapPrefix+p.Type+"/"+p.Key+"/"+p.Owner+"/"+p.Serial+"/"+p.Saved+"/"+(p.NoRecovery?"1":"0");
                p.Runtime=Runtime.BroadcastSpawn(RuntimeEntityKind.DroppedItem,proto,tr.position,tr.rotation,
                    ReplicationProtocolCodec.Encode(World(Game).CaptureInventoryState(p.Contents,0)));
                BindTrap(p);
            }
            else PublishTrap(p);
            Log.LogInfo($"[Together] Peer {p.Owner} placed {p.Type}, key {p.Key}, entity {p.Runtime}");
        }
        static void PublishTrap(Placement p,int target=0)
        {
            if(!p.Trigger)return;
            void WriteTrap(BinaryWriter w)
            {
                w.Write(p.Key);w.Write(p.Type);w.Write(p.Owner);w.Write(p.Serial);w.Write(p.Saved);w.Write(p.NoRecovery);
                WritePos(w,p.Trigger.transform.position);w.Write(p.Trigger.transform.eulerAngles.y);w.Write(p.Trigger.triggered);
            }
            if(target==0)Broadcast(Op.TrapState,WriteTrap);
            else Send(target,Op.TrapState,WriteTrap);
        }
        static void RequestPlacement(int peer,BinaryReader f)
        {
            int serial=f.ReadInt32();
            if(serial<=0 || lastTrap.TryGetValue(peer,out var old) && serial<=old)return;
            lastTrap[peer]=serial;
            string type=Short(f);var pos=ReadPos(f);float yaw=f.ReadSingle();bool noRecovery=f.ReadBoolean();
            var prefab=TrapPrefab(type);
            var bag=Bag(peer);
            bool has=false;
            if(bag!=null)
            {
                var pack=bag.CaptureState(peer);
                has=pack.Backpack.Concat(pack.Hotbar).Any(i=>i.Type==type && i.Amount>0);
            }
            if(!prefab || !has || !Finite(yaw) || !Nearby(peer,pos,510))
            {
                Send(peer,Op.TrapAck,w=>w.Write(serial));
                Log.LogWarning($"[Together] Declined {type}, inventory {has}, within range {Nearby(peer,pos,510)}");
                return;
            }
            var t=Place(prefab,pos,Quaternion.Euler(90,yaw,0));
            if(noRecovery){DisableRecovery(t);SaveExpense(t);}
            var p=Follow(t,type);p.Owner=peer;p.Serial=serial;
            RegisterTrap(p);
        }
        static bool LoadPlacedTrap(Service __instance,RuntimeEntitySpawnMessage __0,ref bool __result)
        {
            if(!__0.PrototypeId.StartsWith(TrapPrefix,StringComparison.Ordinal))return true;
            __instance.HandleSpawn(__0,true);
            __result=World(Game).TryGetBinding(new EntityId(__0.RuntimeEntityId,false),out var binding)&&binding.Primary;
            return false;
        }
        static bool SpawnPlacedTrap(Service __instance,RuntimeEntitySpawnMessage __0, bool __1)
        {
            var s=__0;
            if(!s.PrototypeId.StartsWith(TrapPrefix,StringComparison.Ordinal))return true;
            NewTrapScene();
            var parts=s.PrototypeId.Split('/');
            if(parts.Length!=7)throw new InvalidDataException("Invalid trap ID");
            var p=ObserveTrap(int.Parse(parts[2]),parts[1],int.Parse(parts[3]),int.Parse(parts[4]),int.Parse(parts[5]),parts[6]=="1",
                new Vector3(s.X,s.Y,s.Z),new Quaternion(s.Qx,s.Qy,s.Qz,s.Qw),__1);
            if(p==null || !p.Contents)throw new InvalidDataException("Missing trap inventory");
            p.Runtime=s.RuntimeEntityId;
            BindTrap(p);
            var mirrors=(Dictionary<ulong,Transform>)Read(__instance,"clientInventoryMirrors");
            mirrors[p.Runtime]=p.Trigger.transform;
            return false;
        }
        static Placement ObserveTrap(int key,string type,int peer,int serial,int saved,bool noRecovery,Vector3 pos,Quaternion rot,bool fromSave)
        {
            if(traps.TryGetValue(key,out var p) && p.Trigger)
            {
                if(noRecovery){p.NoRecovery=true;DisableRecovery(p.Trigger);}
                return p;
            }
            var prefab=TrapPrefab(type);
            if(!prefab)return null;
            if(peer==Game.LocalPeerId && waitingTraps.TryGetValue(serial,out p) && p.Type==type && p.Trigger)
                waitingTraps.Remove(serial);
            else
            {
                Trigger t=null;
                if(fromSave && saved>0 && Singleton<SaveManager>.Instance.uniqueIdDict.TryGetValue(saved,out var known) && known)
                {
                    var old=known.GetComponent<Trigger>();
                    if(old && old.setByPlayer && old.name.Replace("(Clone)","")==prefab.name && (old.transform.position-pos).sqrMagnitude<3600)t=old;
                }
                if(!t && fromSave)
                    t=U.FindObjectsOfType<Trigger>(true).FirstOrDefault(z=>z.setByPlayer && z.name.Replace("(Clone)","")==prefab.name &&
                        !placed.ContainsKey(z) && (z.transform.position-pos).sqrMagnitude<625);
                if(!t)t=Place(prefab,pos,rot);
                p=Follow(t,type);
            }
            p.Key=key;p.Owner=peer;p.Serial=serial;p.Saved=saved;
            p.NoRecovery=noRecovery;
            if(noRecovery)DisableRecovery(p.Trigger);
            traps[key]=p;
            Log.LogInfo($"[Together] Synchronized {type}, key {key}, placed by {peer}");
            return p;
        }
        static bool CheckTrap(Trigger __instance, Collider __0)
        {
            if(!__instance || !placed.TryGetValue(__instance,out var p))return true;
            if(p.Key==0 || p.Locked>0 && p.Until>Now)return false;
            // The host simulates enemies. Guests process their own collisions.
            return !Visiting || !__0 || __0.GetComponent<Player>() || !__0.GetComponent<Character>();
        }
        static void TrapSignal(Placement p,bool remove)
        {
            if(replayTrap || p.Key==0 || p.Spent && !remove)return;
            p.Spent=true;
            if(Hosting)
            {
                if(remove)RemoveTrap(p);
                else Broadcast(Op.TrapEvent,w=>{w.Write(p.Key);w.Write(false);});
            }
            else if(Visiting)Send(0,Op.TrapUse,w=>{w.Write(p.Key);w.Write(remove);});
        }
        static void OnCaught(Trigger __instance)
        {
            if(__instance && IsSpentPlacement(__instance))DisableRecovery(__instance);
            if(!replayTrap && __instance && placed.TryGetValue(__instance,out var p) && !__instance.multipleTrigger)
                TrapSignal(p,!__instance.staysAfterTriggering);
        }
        static void OnFired(Trigger __instance)
        {
            if(!replayTrap && __instance && placed.TryGetValue(__instance,out var p) && !__instance.multipleTrigger)
                TrapSignal(p,false);
        }
        static void OnDisarmed(Item __instance)
        {
            if(replayTrap || !__instance)return;
            var t=__instance.GetComponent<Trigger>();
            if(t && placed.TryGetValue(t,out var p))TrapSignal(p,!t.staysAfterDisarming);
        }
        static bool AskDisarm(Item __instance)
        {
            if(!__instance)return true;
            var t=__instance.GetComponent<Trigger>();
            if(t && IsSpentPlacement(t))DisableRecovery(t);
            if(allowDisarm || !Playing)return true;
            if(Visiting && t && t.setByPlayer && !placed.ContainsKey(t) && TrapType(t.gameObject)!=null)
            {
                Send(0,Op.TrapList);return false;
            }
            if(!t || !t.canDisarm || !placed.TryGetValue(t,out var p))return true;
            if(p.Key==0 || p.Locked!=0 && p.Until>Now)return false;
            if(Hosting)return true;
            if(!Visiting)return false;
            p.Locked=Game.LocalPeerId;p.Until=Now+6f;
            Send(0,Op.TrapDisarm,w=>w.Write(p.Key));
            return false;
        }
        static void GivePermit(int peer,Placement p)
        {
            if(!p.Trigger || !p.Trigger.canDisarm || !Nearby(peer,p.Trigger.transform.position)
                || p.Locked!=0 && p.Until>Now)return;
            p.Locked=peer;p.Until=Now+9f;
            Send(peer,Op.TrapPermit,w=>w.Write(p.Key));
        }
        static void FinishDisarm(Placement p)
        {
            if(p.Locked!=Game.LocalPeerId)return;
            p.Locked=0;
            try
            {
                if(p.Until<Now || !p.Trigger || !p.Trigger.canDisarm || (Player.Instance.transform.position-p.Trigger.transform.position).sqrMagnitude>450*450)return;
                allowDisarm=true;
                p.Trigger.GetComponent<Item>().disarm();
                PushBag();
            }
            finally {allowDisarm=false;Send(0,Op.TrapEnd,w=>w.Write(p.Key));}
        }
        static void RemoveTrap(Placement p)
        {
            if(Hosting)
            {
                Broadcast(Op.TrapEvent,w=>{w.Write(p.Key);w.Write(true);});
                if(p.Runtime!=0)
                {
                    Runtime.BroadcastDespawn(p.Runtime,RuntimeEntityDespawnReason.Destroyed);
                    World(Game).UnregisterRuntimeEntity(new EntityId(p.Runtime,false));
                }
            }
            Forget(p);
        }
        static void Replay(Placement p,bool remove)
        {
            if(!p.Trigger)return;
            replayTrap=true;
            try
            {
                p.Spent=true;
                if(remove)
                {
                    U.Destroy(p.Trigger.gameObject);
                    RemoveTrap(p);
                }
                else if(!p.Trigger.triggered)p.Trigger.switchToTriggered();
            }
            finally { replayTrap=false; }
        }
        static void RejectTrap(int id)
        {
            if(!waitingTraps.TryGetValue(id,out var p))return;
            waitingTraps.Remove(id);
            if(p.Trigger)U.Destroy(p.Trigger.gameObject);
            Forget(p);
            if(p.NoRecovery){Tip("Placement declined. Your trap was not consumed.");return;}
            Player.Instance.Inventory.addItemTypeToPlayer(p.Type,1,true);
            PushBag();
            Tip("Trap placement failed. Item returned.");
        }
        static void TrapPacket(int peer,Op op,BinaryReader f)
        {
            NewTrapScene();
            if(peer==0)
            {
                if(op==Op.TrapAck){RejectTrap(f.ReadInt32());return;}
                int key=f.ReadInt32();
                if(op==Op.TrapState)
                {
                    var p=ObserveTrap(key,Short(f),f.ReadInt32(),f.ReadInt32(),f.ReadInt32(),f.ReadBoolean(),ReadPos(f),
                        Quaternion.Euler(90,f.ReadSingle(),0),true);
                    if(p!=null && f.ReadBoolean())Replay(p,false);
                }
                else if(traps.TryGetValue(key,out var p))
                {
                    if(op==Op.TrapEvent)Replay(p,f.ReadBoolean());
                    if(op==Op.TrapPermit)FinishDisarm(p);
                }
                return;
            }
            if(op==Op.Trap){RequestPlacement(peer,f);return;}
            if(op==Op.TrapList)
            {
                foreach(var t in traps.Values)if(t.Trigger)PublishTrap(t,peer);
                return;
            }
            if(!traps.TryGetValue(f.ReadInt32(),out var current) || !current.Trigger)return;
            if(op==Op.TrapDisarm){GivePermit(peer,current);return;}
            if(op==Op.TrapEnd && current.Locked==peer){current.Locked=0;return;}
            if(op!=Op.TrapUse || !Nearby(peer,current.Trigger.transform.position,540))return;
            bool gone=f.ReadBoolean();
            if(gone && current.Trigger.staysAfterTriggering && current.Locked!=peer && current.Trigger.canDisarm)
            {
                // Vanilla can remove traps on a failed disarm. Require a nearby player.
                if(!Nearby(peer,current.Trigger.transform.position,260))return;
            }
            Replay(current,gone);
            if(!gone)Broadcast(Op.TrapEvent,w=>{w.Write(current.Key);w.Write(false);});
        }
        static void TrapFrame()
        {
            if(!Playing){needTraps=true;return;}
            NewTrapScene();
            if(Visiting && needTraps){needTraps=false;Send(0,Op.TrapList);}
            if(Hosting && needTraps && Core.worldGenFinished())
            {
                needTraps=false;
                // Loaded traps are already in the native save. Rebind them before
                // permitting a disarm, including traps placed while the room was closed.
                foreach(var t in U.FindObjectsOfType<Trigger>(true))
                {
                    if(!t || !t.setByPlayer || placed.ContainsKey(t) || t.triggered || !t.canDisarm)continue;
                    var type=TrapType(t.gameObject);
                    if(type==null)continue;
                    var restored=Follow(t,type);
                    RegisterTrap(restored);
                }
            }
            if(Now<trapSweep)return;
            trapSweep=Now+.4f;
            if(traps.Count!=0)
            {
                foreach(var p in traps.Values.ToArray())
                {
                    if(p.Locked!=0 && Now>=p.Until)p.Locked=0;
                    if(!p.Trigger)RemoveTrap(p);
                }
            }
            if(waitingTraps.Count!=0)
                foreach(var p in waitingTraps.Values)
                    if(Now-p.Time>9){Tip("Waiting for the host to confirm the trap");p.Time=Now+30;Send(0,Op.TrapList);}
        }
    }
}
