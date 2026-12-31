#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using DarkwoodMultiplayerFramework.Network;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        sealed class SoundBudget
        {
            public float Start,LastVoice;
            float checkWall,depth,previousCheck;
            Vector3 from,to;
            bool sampled;
            public float Obstruction(Vector3 listener,Vector3 source)
            {
                float now=Now;
                if(!sampled || now>=checkWall || (listener-from).sqrMagnitude>6400f || (source-to).sqrMagnitude>6400f)
                {
                    float next=Obstacles(listener,source);
                    depth=sampled ? Mathf.Lerp(depth,next,1f-Mathf.Exp(-20f*(now-previousCheck))) : next;
                    if(Mathf.Abs(depth-next)<.015f)depth=next;
                    sampled=true;
                    previousCheck=now;checkWall=now+.095f;
                    from=listener;to=source;
                }
                return depth;
            }
            public int Frames,Effects,Seq,Event,Time;
            uint received;
            public bool Accept(bool speech,int seq,int stamp)
            {
                if(Now-Start>1){Frames=Effects=0;Start=Now;}
                if(!speech)
                {
                    if(++Effects>35 || Event!=0 && unchecked(seq-Event)<=0)return false;
                    Event=seq;return true;
                }
                // 25 frames/s. A network stall may deliver several old frames
                // in the same tick as the new ones. Bound bursts and replays.
                if(++Frames>48)return false;
                int transit=unchecked(Environment.TickCount-stamp);
                int delta=unchecked(seq-Seq);
                if(received==0 || Now-LastVoice>1.5f)
                {
                    Seq=seq;Time=transit;received=1;
                }
                else if(delta>0)
                {
                    received=delta>=32?1u:(received<<delta)|1u;
                    Seq=seq;
                }
                else
                {
                    if(delta < -3 || (received & (1u<<-delta))!=0)return false;
                    received|=1u<<-delta;
                }
                LastVoice=Now;
                // Compare transit variation only, not absolute clocks. A new
                // route must not silence the next several seconds of speech.
                int lag=unchecked(transit-Time);
                if(lag<0)Time=transit;
                else if(lag>1100){Time=transit;return false;}
                else Time=unchecked(Time+Math.Min(5,lag/12));
                return true;
            }
        }
        static readonly Dictionary<int,SoundBudget> budgets=new Dictionary<int,SoundBudget>();
        static bool AudioAt(int id,out Vector3 location)
        {
            location=default;
            if(!Playing || !Player.Instance)return false;
            if(id==Game.LocalPeerId){location=Player.Instance.transform.position;return true;}
            return Game.Players.RemotePlayers.TryGetPosition(id,out location);
        }
        static float RangeFor(byte type)=>type==Gunshot?ShotRange:type==Footfall?StepRange:VoiceRange;
        static bool Within(int sender,int listener,float range,bool lounge)
        {
            if(sender==listener || lounge!=LobbyChat)return false;
            if(lounge)return true;
            if(!AudioAt(sender,out var s) || !AudioAt(listener,out var p))return false;
            float x=p.x-s.x,z=p.z-s.z;
            return x*x+z*z<range*range;
        }
        static bool Stereo(int peer,float range,bool lounge,out float gain,out float pan,out float cutoff)
        {
            gain=pan=0;cutoff=16000;
            if(lounge!=LobbyChat)return false;
            if(lounge){gain=.92f;return true;}
            if(!AudioAt(peer,out var s) || !AudioAt(Game.LocalPeerId,out var p))return false;
            Vector3 diff=s-p;diff.y=0;
            float distance=diff.magnitude;
            if(!(distance<range))return false;
            var cam=Singleton<CamMain>.Instance;
            var right=cam?cam.transform.right:Vector3.right;right.y=0;
            if(right.sqrMagnitude<.001f)right=Vector3.right;
            // Never cut off an ear when two players pass shoulder to shoulder.
            pan=Mathf.Clamp(Vector3.Dot(diff,right.normalized)/Mathf.Max(distance,125),-1,1)*.77f;
            float t=Mathf.Clamp01((distance-72)/(range-72));
            bool speech=range==VoiceRange;
            float roll=t*(range==ShotRange?3.3f:range==StepRange?4f:6.2f);
            float fade=Mathf.SmoothStep(1,0,Mathf.InverseLerp(speech?.48f:.68f,1f,t));
            gain=fade/Mathf.Sqrt(1+roll*roll);
            cutoff=1350+14650*(1-t)*(1-t)*(1-t);
            if(speech)
            {
                // Speech is sampled at 16 kHz. Keep the audible part of the
                // roll-off inside that band, including at medium distances.
                float clear=1f-t;
                cutoff=1050+6650*clear*clear;
            }
            // The separate radio samples are added downstream of this mix.
            if(budgets.TryGetValue(peer,out var room))
                Muffle(room.Obstruction(p,s),range==ShotRange,ref gain,ref cutoff);
            return gain>0;
        }
        static bool CanSendAudio(int id,Op op)
        {
            if (id == 0 ? !Visiting : !Connected.Contains(id)) return false;
            var queue = DarkwoodMultiplayerFramework.DarkwoodAdapter.CoopRooms.QueueFor(id);
            if(op==Op.Voice && queue is SteamLink link)return link.Online && !link.Closed;
            return queue != null && queue.Frames < 28 && queue.Bytes < 65536;
        }
        static void RouteSound(int sender,Op op,int seq,bool lounge,byte type,byte surface,float power,
            string weapon,byte[] data,bool local,bool radio=false,HashSet<int> excluded=null)
        {
            if(!AudioSession || lounge!=LobbyChat)return;
            if(local)sender=Game.LocalPeerId;
            if(!local && sender==Game.LocalPeerId)return;
            if(local && radio)excluded=radioOff;
            // A nearby listener excluded from this transmission gets a normal
            // proximity packet. Out of earshot they get no voice packet at all.
            bool Receives(int listener)=>radio && (excluded==null || !excluded.Contains(listener));
            // The host's receiver switch must never silence relayed speech between guests.
            bool listen=Receives(Game.LocalPeerId) && ControlGuide.ReceiveRadio.Value;
            if(!local && (listen || Within(sender,Game.LocalPeerId,RangeFor(type),lounge)))
            {
                if(op==Op.Voice)Listen(sender,seq,data,lounge,listen);
                else PlayNoise(sender,type,surface,power,weapon);
            }
            void WriteFrame(BinaryWriter w,bool withRadio,bool upstream)
            {
                w.Write(sender);w.Write(seq);w.Write(Environment.TickCount);w.Write(lounge);
                if(op!=Op.Voice){w.Write(type);w.Write(surface);w.Write(power);w.Write(weapon??"");return;}
                w.Write(data);
                if(!withRadio)return;
                w.Write((byte)1);
                // Only the host needs the sender's exception list. Send it in
                // the very same frame so a late settings packet cannot leak audio.
                if(upstream && excluded!=null && excluded.Count>0)
                {
                    w.Write((byte)excluded.Count);
                    foreach(int id in excluded)w.Write(id);
                }
            }
            if(Hosting)
            {
                foreach(int id in lounge?Connected:Live(Game))
                {
                    if(sender==id)continue;
                    bool include=Receives(id);
                    if((include || Within(sender,id,RangeFor(type),lounge)) && CanSendAudio(id,op))
                        Send(id,op,w=>WriteFrame(w,include,false));
                }
            }
            else if(local && CanSendAudio(0,op))
            {
                bool relay=radio || Within(sender,0,RangeFor(type),lounge);
                if(!relay)
                    foreach(var other in heardPeers)
                        if(Within(sender,other,RangeFor(type),lounge)){relay=true;break;}
                if(relay)Send(0,op,w=>WriteFrame(w,radio,true));
            }
        }
        static readonly HashSet<int> heardPeers=new HashSet<int>();
        static void SoundPresence(DarkwoodMultiplayerFramework.Protocol.PlayerPoseMessage __0,int __1)
        {
            if(__0.PlayerId!=__1 && heardPeers.Count<24)heardPeers.Add(__0.PlayerId);
        }
        static void SoundGone(int __0)
        {
            heardPeers.Remove(__0);RemoveSpeaker(__0);budgets.Remove(__0);
        }
        static void SoundPacket(int peer,Op op,BinaryReader f)
        {
            if(!AudioSession || op!=Op.Voice && op!=Op.Noise)return;
            int speaker=f.ReadInt32(),seq=f.ReadInt32(),time=f.ReadInt32();
            bool lounge=f.ReadBoolean();
            if(lounge!=LobbyChat || speaker<0 || speaker==Game.LocalPeerId ||
                peer!=0 && (speaker!=peer || !(lounge?Connected:Live(Game)).Contains(peer)))return;
            if(!budgets.TryGetValue(speaker,out var budget))
            {
                if(budgets.Count>=32)return;
                budgets[speaker]=budget=new SoundBudget();
            }
            if(!budget.Accept(op==Op.Voice,seq,time))return;
            if(op==Op.Voice)
            {
                long bytes=f.BaseStream.Length-f.BaseStream.Position;
                bool radio=!lounge && bytes>Speech.Size;
                if(bytes!=Speech.Size && !radio || bytes>Speech.Size+2+MaxChannels*4)return;
                var data=f.ReadBytes(Speech.Size);
                if(data[2]>88 || radio && f.ReadByte()!=1)return;
                HashSet<int> excluded=null;
                if(radio && bytes>Speech.Size+1)
                {
                    if(!Hosting || peer<=0)return;
                    int count=f.ReadByte();
                    if(count>MaxChannels || bytes!=Speech.Size+2+count*4)return;
                    excluded=new HashSet<int>();
                    for(int i=0;i<count;i++)
                    {
                        int listener=f.ReadInt32();
                        if(listener<0 || listener==speaker || !excluded.Add(listener))return;
                    }
                }
                RouteSound(speaker,op,seq,lounge,0,0,0,null,data,false,radio,excluded);
            }
            else if(!lounge)
            {
                byte t=f.ReadByte(),ground=f.ReadByte();float v=f.ReadSingle();string gun=Short(f,80);
                if((t!=Footfall && t!=Gunshot) || ground>8 || !Finite(v) || v<0 || v>2)return;
                RouteSound(speaker,op,seq,false,t,ground,v,gun,null,false);
            }
        }
        static void WalkingSound(CharacterSounds __instance,float __0)
        {
            if(!AudioSession || LobbyChat || !Player.Instance || __instance.character!=Player.Instance)return;
            var p=Player.Instance;
            byte surface=0;
            if(p.naked)surface=7;
            else if(p.inWater)surface=1;
            else switch(p.groundType)
            {
                case GroundType.tiles:surface=2;break;
                case GroundType.rug:surface=3;break;
                case GroundType.bridge:surface=4;break;
                case GroundType.infection:surface=5;break;
                case GroundType.wood:surface=6;break;
            }
            try{RouteSound(0,Op.Noise,++noiseSeq,false,Footfall,surface,Mathf.Clamp(__0,0f,2f),null,null,true);}
            catch(Exception e){Warning("Sending footsteps",e);}
        }
        static void ShotSound(Player __instance,bool __runOriginal)
        {
            if(!__runOriginal || __instance!=Player.Instance || !AudioSession || LobbyChat)return;
            var item=__instance.currentItem;
            if(InvItemClass.isNull(item) || !item.baseClass.isFirearm)return;
            try{RouteSound(0,Op.Noise,++noiseSeq,false,Gunshot,0,1,item.type,null,true);}
            catch(Exception e){Warning("Sending gunfire",e);}
        }
    }
}
