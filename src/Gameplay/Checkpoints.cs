// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        enum Meeting : byte { None, Clue, Scene, Entrance, Oven }
        const float ReadySeconds=1.25f, PulseTimeout=.68f;
        sealed class Press
        {
            internal float Since, Last;
        }
        sealed class Checkpoint
        {
            internal int Id, Source, Total, Ready;
            internal Meeting Kind;
            internal string Area;
            internal Vector3 At;
            internal float LastCheck, NextStatus, NextPulse;
            internal bool Armed, WasHeld, Done;
            internal float Began;
            internal readonly Dictionary<int,Press> Fingers=new Dictionary<int,Press>();
            internal readonly HashSet<int> Confirmed=new HashSet<int>();
        }
        static int checkpointId;
        static Checkpoint meeting;

        static void ResetCheckpoint()
        {
            var c=meeting;
            meeting=null;
            if(c!=null && Hosting)Broadcast(Op.Checkpoint,w=>{w.Write(c.Id);w.Write((byte)Meeting.None);});
        }
        static void EndCheckpoint(Meeting kind)
        {
            if(meeting?.Kind==kind)ResetCheckpoint();
        }
        static void ShareCheckpoint(Checkpoint c)
        {
            c.NextStatus=Now+.45f;
            c.Done=c.Confirmed.Contains(0);
            c.Ready=c.Confirmed.Count;
            Broadcast(Op.Checkpoint,w=>
            {
                w.Write(c.Id); w.Write((byte)c.Kind);w.Write(c.Area);WritePos(w,c.At);
                w.Write(c.Total);w.Write(c.Ready);
                foreach(var member in c.Confirmed)w.Write(member);
            });
        }
        // Recheck everyone's position before starting the hold and again in the
        // caller's transition frame. A changed roster or a walk-away ends the round.
        static bool ConfirmAt(Meeting kind,Vector3 at,int source)
        {
            if(!Hosting || !Playing)return false;
            if(Connected.Count==0){ResetCheckpoint();return true;}
            if(heldScene && kind!=Meeting.Scene || kind==Meeting.Oven && entranceRound!=0)return false;
            var c=meeting;
            if(c!=null && (c.Kind!=kind || c.Source!=source || c.Area!=AreaKey() || Dist2(at,c.At)>1f))
            {
                // While two events are pending the scripted exit takes precedence.
                if(c.Kind==Meeting.Scene || c.Kind==Meeting.Clue && kind!=Meeting.Scene)return false;
                ResetCheckpoint();c=null;
            }
            if(!AllHere(at,true,kind==Meeting.Oven) || !LocalCanConfirm())
            {
                EndCheckpoint(kind);return false;
            }
            if(c==null)
            {
                meeting=c=new Checkpoint{Id=++checkpointId,Kind=kind,Source=source,
                    Area=AreaKey(),At=at,Total=1+Connected.Count};
                ShareCheckpoint(c);
            }
            c.LastCheck=Now;
            if(c.NextStatus<=Now || c.Ready!=c.Confirmed.Count)ShareCheckpoint(c);
            return c.Confirmed.Count==c.Total && c.Confirmed.Contains(0) && Connected.IsSubsetOf(c.Confirmed);
        }
        static bool LocalCanConfirm()
        {
            if(!Playing || InLobby || ControlGuide.InputBlocked || !Application.isFocused ||
                DarkwoodDownedPatch.LocalDowned || DarkwoodDownedPatch.AllDowned ||
                OccupiedHands() || Player.Instance.inItemMenu || Player.Instance.dying || !Player.Instance.alive)return false;
            var journal=Singleton<UI>.Instance?.journal;
            if(journal && (journal.opened || journal.note && journal.note.activeInHierarchy))return false;
            return true;
        }
        static void CheckpointPacket(int peer,Op op,BinaryReader f)
        {
            int id=f.ReadInt32();
            if(op==Op.CheckpointHold)
            {
                if(Hosting && peer>0 && meeting!=null && meeting.Id==id && Connected.Contains(peer))
                    RegisterHold(meeting,peer,f.ReadBoolean());
                return;
            }
            if(!Visiting || peer!=0)return;
            var kind=(Meeting)f.ReadByte();
            if(kind==Meeting.None){if(meeting?.Id==id)meeting=null;return;}
            if(kind>Meeting.Oven || id<=0)return;
            var area=Short(f,160);var at=ReadPos(f);
            int total=Range(f.ReadInt32(),1,256),ready=Range(f.ReadInt32(),0,total);
            bool mine=false;
            for(int i=0;i<ready;i++)if(f.ReadInt32()==Game.LocalPeerId)mine=true;
            if(!Playing || area!=AreaKey())return;
            if(meeting==null || meeting.Id!=id)
                meeting=new Checkpoint{Id=id,Kind=kind,At=at,Area=area};
            meeting.Total=total;meeting.Ready=ready;meeting.Done=mine;meeting.LastCheck=Now;
        }
        static void RegisterHold(Checkpoint c,int peer,bool held)
        {
            if(!held)
            {
                c.Fingers.Remove(peer);
                return;
            }
            if(c.Confirmed.Contains(peer) || c.Area!=AreaKey() || !AllHere(c.At,true,false,false))return;
            if(!c.Fingers.TryGetValue(peer,out var p) || Now-p.Last>PulseTimeout)
                c.Fingers[peer]=p=new Press{Since=Now};
            p.Last=Now;
            if(Now-p.Since<ReadySeconds)return;
            c.Confirmed.Add(peer);
            c.Fingers.Remove(peer);
            ShareCheckpoint(c);
        }
        static void PollCheckpoint()
        {
            var c=meeting;
            if(c==null)return;
            if(!Underway || c.Area!=AreaKey() || Now-c.LastCheck>(Hosting ? .8f:2.2f))
            {ResetCheckpoint();return;}
            if(c.Done)return;
            bool enabled=LocalCanConfirm() && Dist2(Player.Instance.transform.position,c.At)<=GatherRadius*GatherRadius;
            bool down=Input.GetKey(ControlGuide.Confirm) ||
                (ControlGuide.Confirm==KeyCode.Return && Input.GetKey(KeyCode.KeypadEnter));
            // Don't reuse the key that dismissed a menu or the previous checkpoint.
            if(!enabled)c.Armed=false;
            else if(!down)c.Armed=true;
            bool held=down && enabled && c.Armed;
            if(c.WasHeld==held && (!held || Now<c.NextPulse))return;
            if(held && !c.WasHeld)c.Began=Now;
            c.WasHeld=held;c.NextPulse=Now+.115f;
            if(Hosting)RegisterHold(c,0,held);
            else Send(0,Op.CheckpointHold,w=>{w.Write(c.Id);w.Write(held);});
        }
        static string CheckpointPrompt()
        {
            var c=meeting;
            if(c==null || !Playing || OccupiedHands())return "";
            string key=ControlGuide.Display(ControlGuide.Confirm);
            string status=c.Done?Fix.Translate("Ready"):
                Fix.Format($"Hold {key} to continue");
            if(!c.Done && c.WasHeld)status+="  "+Mathf.Clamp((int)((Now-c.Began)*100/ReadySeconds),0,99)+"%";
            return status+"    "+c.Ready+"/"+c.Total;
        }
    }
}
