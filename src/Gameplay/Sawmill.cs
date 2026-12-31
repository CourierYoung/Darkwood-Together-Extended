#nullable disable
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Reflection.Emit;
using UnityEngine;
using HarmonyLib;
using DarkwoodMultiplayerFramework.Core;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        sealed class Pouring
        {
            public int Peer, Id;
            public Saw Machine;
            public InvItemClass Can;
            public float Start;
        }
        static readonly List<Pouring> pours=new List<Pouring>();
        static readonly Dictionary<int,int> lastPump=new Dictionary<int,int>();
        static float checkOil,nextFuelRead;
        static bool sawOnline;
        static int cutting;
        static float cutAt;
        static void InstallSaws()
        {
            Patch(AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(Player),"waitToSpillLiquid")),
                rewrite:nameof(PourFromCan));
            Hook(typeof(Saw),"addFuel",after:nameof(FuelChanged));
            Hook(typeof(Saw),"convert",nameof(BeforeCut),nameof(AfterCut));
            Hook(typeof(Saw),"refresh",nameof(HaveSawPanel));
        }
        static void ClearOil()
        {
            pours.Clear(); cutTokens.Clear(); pendingSaw=null; lastPump.Clear();fuelChecks.Clear(); sawOnline=false; cutting=0; nextFuelRead=checkOil=0;
        }
        static void ReleaseOil(int peer)
        {
            cutTokens.RemoveAll(q=>q.Peer==peer);pours.RemoveAll(q=>q.Peer==peer);lastPump.Remove(peer);fuelChecks.Remove(peer);
        }
        static void WriteKey(BinaryWriter w, EntityId id) { w.Write(id.Value); w.Write(id.IsPersistent); }
        static EntityId ReadKey(BinaryReader r) => new EntityId(r.ReadUInt64(),r.ReadBoolean());
        static bool SawId(Saw saw,out EntityId id)
        {
            id=default;
            return saw && World(Game).TryGetId(saw.GetComponent<Inventory>(),out id);
        }
        static Saw Machine(EntityId id) => World(Game).TryGetInventory(id,out var inv) && inv ? inv.GetComponent<Saw>() : null;
        static bool HaveSawPanel(Saw __instance) => __instance.convertFuelBtn;
        static void DisplayFuel(Saw saw)
        {
            if(!saw)return;
            if(saw.convertFuelBtn && saw.GetComponent<Inventory>().open)saw.refresh();
            if(Player.Instance.selectedObject==saw.transform)Singleton<UI>.Instance.enemyHealthBar.show(saw.gameObject,false);
        }
        // The native coroutine adds and spends fuel in one frame. Intercept only the sawmill.
        // Preserve generators, pouring on the ground, and single-player behavior.
        static IEnumerable<CodeInstruction> PourFromCan(IEnumerable<CodeInstruction> codes)
        {
            var seq=codes.ToList();
            int changes=0;
            for(int i=0;i+1<seq.Count;i++)
                if(seq[i].Calls(AccessTools.Method(typeof(Saw),"addFuel")) && seq[i+1].LoadsConstant(1))
                {
                    seq[i].opcode=OpCodes.Call;seq[i].operand=AccessTools.Method(typeof(Fix),nameof(PourOne));
                    seq[i+1].opcode=OpCodes.Nop;seq[i+1].operand=null;changes++;
                }
            if(changes!=1)throw new InvalidOperationException("Missing fuel transfer branch");
            return seq;
        }
        static bool PourOne(Saw saw,float amount)
        {
            if(!Playing || !Visiting && !Hosting || amount!=1) {saw.addFuel(amount);return true;}
            if(saw.fuel+pours.Count(q=>q.Machine==saw)>=saw.maxFuel)return false;
            if(Hosting) {saw.addFuel(amount);return true;}
            var gas=Player.Instance.currentItem;
            if(InvItemClass.isNull(gas) || gas.type!="gasoline" || gas.durability<=pours.Count(q=>q.Can==gas)
                || !SawId(saw,out var id) || pours.Count>=16)return false;
            int num=++nextId;
            var req=new Pouring{Machine=saw,Id=num,Start=Now,Can=gas};
            if(Send(0,Op.Fuel,w=>{w.Write(num);WriteKey(w,id);}))pours.Add(req);
            return false;
        }
        // Reserve space on the host. Debit the held can and credit the mill on confirmation.
        static void Grant(int peer, int num,EntityId id)
        {
            var saw=Machine(id);
            bool ok=saw && Nearby(peer,saw.transform.position) && pours.Count(q=>q.Peer==peer)<16
                 && saw.fuel+pours.Count(q=>q.Machine==saw)<saw.maxFuel;
            if(ok)pours.Add(new Pouring{Peer=peer,Machine=saw,Id=num,Start=Now});
            Send(peer,Op.FuelGrant,w=>{w.Write(num);w.Write(ok);});
            if(!ok && saw)PublishFuel(saw,peer);
        }
        static void PayFuel(int num,bool ok)
        {
            var q=pours.FirstOrDefault(p=>p.Id==num);
            if(q==null)return;
            pours.Remove(q);
            if(!ok)return;
            var gas=q.Can;
            var p=Player.Instance;
            ok=Now-q.Start<8 && q.Machine && !InvItemClass.isNull(gas) && gas.type=="gasoline" && gas.durability>0
                && (p.Hotbar.slots.Any(s=>s.invItem==gas) || p.Inventory.slots.Any(s=>s.invItem==gas));
            if(ok)
            {
                gas.drainDurability(1f);
                Game.MarkContainerOrInventoryChangedEx(Player.Instance.Hotbar);
            }
            Send(0,Op.FuelPaid,w=>{w.Write(num);w.Write(ok);});
        }
        static void Fill(int peer,int num,bool paid)
        {
            var q=pours.FirstOrDefault(p=>p.Peer==peer && p.Id==num);
            if(q==null)return;
            pours.Remove(q);
            if(paid && q.Machine)q.Machine.addFuel(1);
        }
        static void PublishFuel(Saw saw,int peer=0,int cut=0,int by=-1)
        {
            if(!SawId(saw,out var id))return;
            void State(BinaryWriter w){WriteKey(w,id);w.Write(saw.fuel);w.Write(cut);w.Write(by);}
            if(peer==0)Broadcast(Op.FuelState,State);
            else Send(peer,Op.FuelState,State);
        }
        static void FuelChanged(Saw __instance)
        {
            if(Playing && Hosting)
            {
                PublishFuel(__instance);
                if(__instance.convertFuelBtn && __instance.GetComponent<Inventory>().open)__instance.refresh();
            }
        }
        sealed class Reservation
        {
            public Saw Saw;
            public int Peer,Number;
            public float Expiry;
        }
        static readonly List<Reservation> cutTokens=new List<Reservation>();
        static Saw pendingSaw;
        static int FreeFuel(Saw saw)=>(int)saw.fuel-saw.fuelToConvert*cutTokens.Count(q=>q.Saw==saw);
        // Fuel belongs to the world. Move logs and planks through the operator's own slots.
        static bool BeforeCut(Saw __instance)
        {
            if(!Underway)return true;
            if(!__instance.canConvert(false))return false;
            var inv=__instance.GetComponent<Inventory>();
            if(!inv || !views.ContainsKey(inv))return false;
            if(Hosting)return FreeFuel(__instance)>=__instance.fuelToConvert;
            if(cutting!=0 || !SawId(__instance,out var key))return false;
            pendingSaw=__instance;cutting=++nextId;cutAt=Now;
            if(!Send(0,Op.CutWood,w=>{w.Write(cutting);WriteKey(w,key);})){cutting=0;pendingSaw=null;}
            return false;
        }
        static void AfterCut(Saw __instance,bool __runOriginal)
        {
            if(!__runOriginal || !Playing || !Hosting)return;
            if(views.TryGetValue(__instance.GetComponent<Inventory>(),out var v))SaveView(v);
            PublishFuel(__instance);
        }
        static void ProcessLog(int peer,int num,EntityId key)
        {
            var saw=Machine(key);
            bool ok=saw && Nearby(peer,saw.transform.position) && FreeFuel(saw)>=saw.fuelToConvert &&
                 !cutTokens.Any(q=>q.Peer==peer);
            if(ok)cutTokens.Add(new Reservation{Saw=saw,Peer=peer,Number=num,Expiry=Now+20});
            Send(peer,Op.CutGrant,w=>{w.Write(num);w.Write(ok);});
        }
        static void OwnPlanks(int id,bool ok)
        {
            if(id!=cutting || id==0)return;
            var saw=pendingSaw;pendingSaw=null;cutting=0;
            bool paid=false;
            try
            {
                if(!ok || !saw || Now-cutAt>8){Tip("Saw state changed. Try again.");return;}
                var inv=saw.GetComponent<Inventory>();
                if(!inv || !inv.open || !views.TryGetValue(inv,out var view) || !saw.canConvert(false))return;
                inv.getItem("woodLog",0).removeAmount(1);
                inv.addItemType("wood",saw.produceAmount);
                paid=true;SaveView(view);DisplayFuel(saw);AudioController.Play("saw_wood_01");
            }
            finally {Send(0,Op.CutDone,w=>{w.Write(id);w.Write(paid);});}
        }
        static void SettleCut(int peer,int id,bool paid)
        {
            var q=cutTokens.FirstOrDefault(t=>t.Peer==peer && t.Number==id);
            if(q==null)return;
            cutTokens.Remove(q);
            if(paid && q.Saw)
            {
                q.Saw.fuel=Mathf.Max(0,q.Saw.fuel-q.Saw.fuelToConvert);
                PublishFuel(q.Saw);DisplayFuel(q.Saw);
            }
        }
        static void SawPacket(int peer,Op op,BinaryReader r)
        {
            if(peer==0)
            {
                if(op==Op.CutGrant){OwnPlanks(r.ReadInt32(),r.ReadBoolean());return;}
                if(op==Op.FuelGrant)PayFuel(r.ReadInt32(),r.ReadBoolean());
                if(op!=Op.FuelState)return;
                var saw=Machine(ReadKey(r));
                float fuel=r.ReadSingle();int cut=r.ReadInt32(),by=r.ReadInt32();
                if(!saw || !Finite(fuel))return;
                saw.fuel=Mathf.Clamp(fuel,0,saw.maxFuel);
                DisplayFuel(saw);
                if(cut!=0 && by==Game.LocalPeerId && cutting==Math.Abs(cut))
                {
                    cutting=0;
                    if(cut<0)Tip("Saw state changed. Try again.");
                    else AudioController.Play("saw_wood_01");
                }
                return;
            }
            if(op==Op.CutDone){SettleCut(peer,r.ReadInt32(),r.ReadBoolean());return;}
            if(op==Op.FuelPaid){Fill(peer,r.ReadInt32(),r.ReadBoolean());return;}
            if(op==Op.AskFuel)
            {
                if(!fuelChecks.TryGetValue(peer,out float when) || Now>=when)
                {
                    fuelChecks[peer]=Now+3;
                    foreach(var saw in UnityEngine.Object.FindObjectsOfType<Saw>(true))PublishFuel(saw,peer);
                }
                return;
            }
            int id=r.ReadInt32();
            if(id<=0 || lastPump.TryGetValue(peer,out var last) && id<=last)return;
            lastPump[peer]=id;
            if(op==Op.Fuel)Grant(peer,id,ReadKey(r));
            if(op==Op.CutWood)ProcessLog(peer,id,ReadKey(r));
        }
        static readonly Dictionary<int,float> fuelChecks=new Dictionary<int,float>();
        static void SawFrame()
        {
            if(!Playing){sawOnline=false;return;}
            if(Now<checkOil)return;
            checkOil=Now+.25f;
            cutTokens.RemoveAll(q=>!q.Saw || Now>q.Expiry);
            pours.RemoveAll(q=>!q.Machine || Now-q.Start>15);
            if(!Visiting)return;
            if(!sawOnline || Now>=nextFuelRead)
            {
                sawOnline=true; nextFuelRead=Now+45;
                Send(0,Op.AskFuel);
            }
            if(cutting!=0 && Now-cutAt>9){cutting=0;pendingSaw=null;Tip("Saw timed out. Check materials.");}
        }
    }
}
