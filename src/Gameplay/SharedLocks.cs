// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System.IO;
using System.Linq;
using UnityEngine;
using DarkwoodMultiplayerFramework.Core;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        // The journal key stays on the user's machine. Only the resulting
        // change to the lock is replicated. Ordinary lockpicks stay vanilla.
        static bool KeyedDoor(Locked d)=>d && d.locked && !string.IsNullOrEmpty(d.keyType) &&
            (Door.getDoorScript(d.transform) || d.keyType==CabinKey);
        static EntityId DoorId(Locked d)
        {
            var door=Door.getDoorScript(d.transform);
            if(door && World(Game).TryGetId(door,out var key))return key;
            return ids.ToPersistentId(d);
        }
        static Locked DoorFor(EntityId id,string type)
        {
            if(World(Game).TryGetComponent(id,out var obj) && obj)
            {
                var gate=obj.GetComponent<Locked>()??obj.GetComponentInChildren<Locked>(true);
                if(gate && gate.keyType==type && DoorId(gate).Equals(id))return gate;
            }
            return !id.IsPersistent?null:UnityEngine.Object.FindObjectsOfType<Locked>()
                .FirstOrDefault(d=>d.keyType==type && DoorId(d).Equals(id));
        }
        static bool RequestDoor(Locked d)
        {
            if(!CloseToStory(0,d) || DarkwoodMultiplayerFramework.DarkwoodAdapter.DarkwoodDownedPatch.LocalDowned)return false;
            var id=DoorId(d);
            if(Hosting)return CommitDoor(0,d,id);
            if(id.Value==0)return false;
            ReportEntrance();
            Send(0,Op.UnlockDoor,w=>{w.Write(AreaKey());WriteKey(w,id);w.Write(d.keyType);});
            return false;
        }
        static void ReceiveDoor(int peer,BinaryReader f)
        {
            if(!Underway || InLobby || Short(f,160)!=AreaKey())return;
            var id=ReadKey(f);string type=Short(f,96);
            if(id.Value==0 || type.Length==0 || type==CabinKey)return;
            var door=DoorFor(id,type);
            if(!door)return;
            if(Hosting && peer>0)CommitDoor(peer,door,id);
            else if(Visiting && peer==0 && KeyedDoor(door))door.unlock();
        }
        static bool CommitDoor(int actor,Locked d,EntityId id)
        {
            if(!KeyedDoor(d) || Game.Combat.IsDown(actor) || !CloseToStory(actor,d))return false;
            string area=AreaKey(),type=d.keyType;
            d.unlock();
            Core.sendTriggerInfo(d.gameObject,EventTrigger.Type.onActivate,false);
            Broadcast(Op.UnlockDoor,w=>{w.Write(area);WriteKey(w,id);w.Write(type);});
            return true;
        }
    }
}
