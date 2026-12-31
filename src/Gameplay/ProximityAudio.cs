#nullable disable
using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using U=UnityEngine.Object;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        const float VoiceRange=1450f, StepRange=660f, ShotRange=3200f;
        // A full eight-player room can have seven audible teammates.
        const int MaxChannels=7;
        const byte Footfall=1, Gunshot=2;
        static bool transmitting;
        static Player radioOwner;
        static bool micRequested,micAgreed,enteringRoom;
        static float requestedUntil,retryDevice,lastRead,checkDevice,checkLevels;
        static AudioClip capture,silence;
        static int cursor,frameSamples,encoder,sequence,noiseSeq;
        static float[] input;
        static readonly float[] mono=new float[Speech.Count];
        static readonly byte[] compressed=new byte[Speech.Size];
        static bool LobbyChat=>room!=null && room.Phase==Stage.Lounge;
        static bool AudioSession=>Game && !Game.IsQuitting && Game.State!=DarkwoodMultiplayerFramework.Core.ConnectionState.Failed &&
            (Visiting || Hosting && Connected.Count>0) && (LobbyChat || Playing);
        static void InstallSound()
        {
            Hook(typeof(DarkwoodMultiplayerFramework.DarkwoodAdapter.DarkwoodRemotePlayers),"Apply",after:nameof(SoundPresence));
            Hook(typeof(DarkwoodMultiplayerFramework.DarkwoodAdapter.DarkwoodRemotePlayers),"Remove",after:nameof(SoundGone));
            Hook(typeof(CharacterSounds),"playFootHitGround",after:nameof(WalkingSound));
            Hook(typeof(Player),"fireWeapon",after:nameof(ShotSound));
            Hook(RT,"OnPeerDisconnected",nameof(VoicePeerLeft));
            Hook(RT,"RequestChapter",after:nameof(AwaitChapterVoice));
            Hook(RT,"ConnectClient",nameof(BeforeReconnect),nameof(AfterReconnect));
        }
        // Chapter changes briefly return guests to the title before reconnecting to the room.
        // Retain consent only for that same transition. Stop capture while at the title.
        static string voiceChapter;
        static float chapterUntil;
        static void AwaitChapterVoice(string __0)
        {
            if(!micAgreed || !Visiting || string.IsNullOrEmpty(__0))return;
            voiceChapter=__0;
            chapterUntil=Now+65f;
        }
        static void BeforeReconnect(out bool __state)
        {
            __state=!string.IsNullOrEmpty(voiceChapter) && Now<=chapterUntil &&
                (string)Read(Game,"waitingChapter")==voiceChapter;
            voiceChapter=null;
        }
        static void AfterReconnect(bool __state)
        {
            if(!__state || Client(Game)==null || Game.State==DarkwoodMultiplayerFramework.Core.ConnectionState.Failed)return;
            micRequested=true;requestedUntil=Now+300;
        }
        static bool EntersRoom(string key)=>key=="Launch" || key=="Lobby" || key=="Direct" || key=="Reopen" ||
            key.Length==5 && key.StartsWith("Room",StringComparison.Ordinal) && char.IsDigit(key[4]);
        // The room sheet warns about live microphones before a connection. Only capture when another player is present.
        internal static void VoiceAction(string __0,ref string __1,ref float __3,ref Action __5)
        {
            if(string.IsNullOrEmpty(__0))return;
            __1=MenuLabel(__0,__1);
            if(__5==null || !EntersRoom(__0))return;
            if(English && __1.Length>28)__3=Math.Min(__3,17f);
            Action pressed=__5;
            __5=()=>{
                voiceChapter=null;enteringRoom=true;
                try
                {
                    pressed();
                    var page=Menu==null?"":Menu.page.ToString();
                    micRequested=page=="Busy" || CoopRooms.Busy || CoopRooms.Active || Hosting || Visiting;
                    requestedUntil=Now+300;
                }
                finally{enteringRoom=false;}
            };
        }
        static void ClearSound()
        {
            transmitting=false;radioOwner=null;
            StopCapture();StopSpeakers();
            micAgreed=false;
            if(!enteringRoom && (requestedUntil<Now || !micRequested))micRequested=false;
            checkLevels=checkDevice=retryDevice=0;
            budgets.Clear();
        }
        static void VoicePeerLeft(int __0)
        {
            RemoveSpeaker(__0);budgets.Remove(__0);
            if(Hosting && Connected.Count-(Connected.Contains(__0)?1:0)==0)StopCapture();
        }
        static void StopCapture()
        {
            if(capture)
            {
                try{Microphone.End(null);}catch(Exception ex){Warning("Stopping microphone capture",ex);}
                U.Destroy(capture);
            }
            capture=null;cursor=encoder=0;
            if(input!=null)Array.Clear(input,0,input.Length);
            input=null;Array.Clear(mono,0,mono.Length);Array.Clear(compressed,0,compressed.Length);
        }
        static void StartCapture()
        {
            if(!micAgreed || !AudioSession || Now<retryDevice)return;
            retryDevice=Now+5;
            if(Microphone.devices.Length==0 || Microphone.IsRecording(null))return;
            Microphone.GetDeviceCaps(null,out int low,out int high);
            int hz=Speech.Rate;
            if(low>0 && high>=low)hz=Mathf.Clamp(hz,low,high);
            if(hz<8000 || hz>192000)return;
            capture=Microphone.Start(null,true,1,hz);
            if(!capture)return;
            frameSamples=capture.frequency/25;
            if(frameSamples<320 || frameSamples>7680 || capture.channels<1 || capture.channels>8)
            {StopCapture();return;}
            input=new float[frameSamples*capture.channels];
            cursor=0;lastRead=Now;checkDevice=Now+1.5f;
            Log.LogInfo("[Together] Room proximity voice ready");
        }
        static void SubmitFrame()
        {
            Speech.Encode(mono,compressed,ref encoder);
            RouteSound(0,Op.Voice,++sequence,LobbyChat,(byte)0,(byte)0,0,null,compressed,true,transmitting && !LobbyChat);
        }
        static void CaptureFrame()
        {
            if(!capture){StartCapture();return;}
            if(Now>=checkDevice)
            {
                checkDevice=Now+2;
                if(!Microphone.IsRecording(null) || Now-lastRead>3){StopCapture();return;}
            }
            int write=Microphone.GetPosition(null);
            if(write<0 || write>=capture.samples)return;
            int unread=(write-cursor+capture.samples)%capture.samples;
            // Preserve up to 240 ms across render stalls, including the
            // partial frame. Do not replay a whole turn of the mic ring.
            if(Now-lastRead>=1f || unread>frameSamples*6)
            {
                unread=frameSamples*6;
                cursor=(write+capture.samples-unread)%capture.samples;
            }
            int channels=capture.channels;
            while(unread>=frameSamples)
            {
                if(!capture.GetData(input,cursor))break;
                unread-=frameSamples;cursor=(cursor+frameSamples)%capture.samples;lastRead=Now;
                // Average the source channels and covered samples without a volume gate.
                for(int i=0;i<mono.Length;i++)
                {
                    int first=i*frameSamples/mono.Length,end=(i+1)*frameSamples/mono.Length;
                    if(end<=first)end=first+1;
                    float sum=0;
                    for(int j=first*channels;j<end*channels;j++)sum+=input[j];
                    mono[i]=Mathf.Clamp(sum/((end-first)*channels),-1f,1f);
                }
                SubmitFrame();
            }
        }
        static void SoundFrame()
        {
            try
            {
                if(micRequested && !enteringRoom)
                {
                    if(Now>requestedUntil)micRequested=false;
                    else if(Hosting || Visiting){micAgreed=true;micRequested=false;}
                    // The title disappears before a continued or skipped-prologue
                    // world starts its server. Keep the selected + Mic action pending.
                    else if(Client(Game)==null && Menu!=null && !Menu.LoadingHostWorld && !CoopRooms.Busy && !CoopRooms.Active && Menu.page!=CoopMenu.Page.Busy)
                        micRequested=false;
                }
                if(!AudioSession)
                {
                    transmitting=false;radioOwner=null;
                    if(capture)StopCapture();
                    if(speakers.Count>0 || wallImpact)StopSpeakers();
                    return;
                }
                var actor=Player.Instance;
                if(!micAgreed || !Playing || LobbyChat || radioOwner!=actor || !actor || !actor.alive)
                {transmitting=false;radioOwner=actor;}
                if(Playing && !LobbyChat && actor && actor.alive && micAgreed && Application.isFocused &&
                   !Core.Paused && !Core.mainMenu && !Core.forbidInputs && !ControlGuide.InputBlocked &&
                   !actor.inMenu() && actor.Inventory && !actor.Inventory.open && Input.GetKeyDown(ControlGuide.Radio))
                    SwitchTransmit();
                if(micAgreed)CaptureFrame();
                if(Now>=checkLevels){checkLevels=Now+.034f;UpdateSpeakers();}
            }
            catch(Exception ex)
            {
                StopCapture();retryDevice=Now+5;
                Warning("Room voice",ex);
            }
        }
        internal static void AudioQuit(){micRequested=false;micAgreed=false;StopCapture();StopSpeakers();ReleaseRadioCues();}
        static string VoiceLabel()
        {
            if(!ControlGuide.ShowVoice.Value || !micAgreed || !AudioSession)return "";
            if(!capture)return Fix.Translate("No mic input  ·  Retrying");
            if(!LobbyChat)
            {
                bool hear=ControlGuide.ReceiveRadio.Value;
                if(transmitting && hear)return Fix.Translate("MIC ON  ·  Radio send & receive");
                if(transmitting)return Fix.Translate("MIC ON  ·  Radio send only");
                if(hear)return Fix.Translate("MIC ON  ·  Radio listen only");
            }
            return Fix.Translate("MIC ON  ·  Proximity");
        }
    }
}
