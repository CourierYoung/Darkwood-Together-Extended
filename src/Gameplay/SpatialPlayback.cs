#nullable disable
using System;
using System.Collections.Generic;
using UnityEngine;
using U=UnityEngine.Object;
namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        sealed class Speaker
        {
            public GameObject Root;
            public ProximitySpeaker Chat;
            public bool Radio;
            public AudioSource Voice,Steps,Shots;
            public float Heard;
            public bool Lobby;
            public readonly List<(int seq,byte[] data,bool radio,float arrived)> Pending=new(4);
            public int Next,Missing;
            public bool Begun;
            public void ResetVoice()
            {
                Pending.Clear();Begun=false;Radio=false;Chat.Clear();
            }
            public void Enqueue(int seq,byte[] data,bool radio,float now)
            {
                if(!Begun){Next=seq;Begun=true;}
                if(unchecked(seq-Next)<0)return;
                int i=Pending.Count;
                while(i>0 && unchecked(seq-Pending[i-1].seq)<0)i--;
                Pending.Insert(i,(seq,data,radio,now));
                Heard=now;
                Drain(now);
            }
            public void Drain(float now)
            {
                // Most frames play in order. Wait briefly for an overtaken
                // packet, but never block on a lost frame or a range change.
                while(Pending.Count>0)
                {
                    var part=Pending[0];
                    int gap=unchecked(part.seq-Next);
                    if(gap>0 && gap<=3 && Pending.Count<3 && now-part.arrived<.065f)return;
                    Pending.RemoveAt(0);
                    if(gap<0)continue;
                    if(gap>0 && gap<=3)Missing+=gap;
                    Next=unchecked(part.seq+1);
                    Radio=part.radio;
                    Chat.Put(part.data,part.radio,gap,now);
                }
            }
        }
        static readonly Dictionary<int,Speaker> speakers=new Dictionary<int,Speaker>();
        static readonly System.Random fxChoice=new System.Random();
        static AudioSource AddSource(GameObject parent,string label)
        {
            var g=new GameObject(label);g.transform.SetParent(parent.transform,false);
            var a=g.AddComponent<AudioSource>();
            a.playOnAwake=false;a.spatialBlend=0;a.dopplerLevel=0;
            if(label!="Voice")g.AddComponent<AudioLowPassFilter>().lowpassResonanceQ=1f;
            return a;
        }
        static Speaker GetSpeaker(int id)
        {
            if(speakers.TryGetValue(id,out var s) && s.Root)return s;
            if(speakers.Count>=MaxChannels)return null;
            s=new Speaker{Root=new GameObject("DarkwoodMultiplayer_Audio_"+id)};
            U.DontDestroyOnLoad(s.Root);
            s.Steps=AddSource(s.Root,"Steps");
            s.Shots=AddSource(s.Root,"Shots");
            speakers[id]=s;return s;
        }
        static void Listen(int id,int seq,byte[] data,bool lobby,bool radio)
        {
            if(!Stereo(id,VoiceRange,lobby,out float gain,out float pan,out float cutoff) && !radio)return;
            var s=GetSpeaker(id);if(s==null)return;
            if(!s.Chat)
            {
                int rate=AudioSettings.outputSampleRate;
                if(rate<8000 || rate>192000)return;
                if(!silence)silence=AudioClip.Create("Darkwood room voice",rate,2,rate,false);
                s.Voice=AddSource(s.Root,"Voice");
                s.Voice.ignoreListenerPause=true;s.Voice.loop=true;
                s.Voice.clip=silence;
                s.Chat=s.Voice.gameObject.AddComponent<ProximitySpeaker>();s.Chat.Setup(rate);
            }
            if(s.Lobby!=lobby || Now-s.Heard>1.1f)s.ResetVoice();
            s.Lobby=lobby;s.Chat.Mix(gain,pan,cutoff);s.Enqueue(seq,data,radio,Now);
            if(!s.Voice.isPlaying)s.Voice.Play();
        }
        static float nextVoiceReport;
        static void UpdateSpeakers()
        {
            bool report=Now>=nextVoiceReport;
            if(report)nextVoiceReport=Now+15f;
            foreach(var p in speakers)
            {
                var s=p.Value;
                if(!s.Chat || !s.Voice || !s.Voice.isPlaying)continue;
                s.Drain(Now);
                if(report)
                {
                    s.Chat.Report(out int stalls,out int trimmed,out int buffered);
                    Log.LogInfo($"[Voice] peer={p.Key} missing={s.Missing} stalls={stalls} trimmedMs={trimmed} queuedMs={buffered} gamePingMs={(Visiting?pingMs:-1)}");
                    s.Missing=0;
                }
                bool near=Stereo(p.Key,VoiceRange,s.Lobby,out float gain,out float pan,out float cutoff);
                if(Now-s.Heard>1.1f || s.Lobby!=LobbyChat || !near && !s.Radio && s.Pending.Count==0)
                {
                    s.ResetVoice();s.Voice.Stop();
                }
                else
                {
                    s.Chat.Mix(gain,pan,cutoff);
                    if(Now-s.Heard>.16f)s.Chat.PlayTail(Now);
                }
            }
        }
        static void RemoveSpeaker(int peer)
        {
            if(!speakers.TryGetValue(peer,out var s))return;
            if(s.Chat)s.Chat.Clear();
            if(s.Root){s.Root.SetActive(false);U.Destroy(s.Root);}
            speakers.Remove(peer);
        }
        static void StopSpeakers()
        {
            foreach(var id in new List<int>(speakers.Keys))RemoveSpeaker(id);
            if(wallImpact)U.Destroy(wallImpact.gameObject);
            wallImpact=null;
            if(silence)U.Destroy(silence);
            silence=null;heardPeers.Clear();
        }
        static string StepName(CharacterSounds s,byte type)
        {
            if(!s)return "";
            switch(type)
            {
                case 1:return s.footstepWater;
                case 2:return s.footstepTiles;
                case 3:return s.footstepCarpet;
                case 4:return s.footstepBridge;
                case 5:return s.footstepInfection;
                case 6:return s.footstepWood;
                case 7:return "footsteps_epilogue_player";
                default:return s.footstepGrass;
            }
        }
        // Play local weapon and surface sounds. Never accept file paths or arbitrary sound IDs.
        static void PlayNoise(int id,byte kind,byte surface,float loud,string weapon)
        {
            if(!Stereo(id,RangeFor(kind),false,out float gain,out float pan,out float cutoff))return;
            string sound;
            if(kind==Footfall)
            {
                var feet=Player.Instance.GetComponent<CharacterSounds>();
                if(!feet)return;
                sound=StepName(feet,surface);
                gain*=feet.footstepVolume*loud;
            }
            else
            {
                var db=Singleton<ItemsDatabase>.Instance;
                if(!db || string.IsNullOrEmpty(weapon) || !db.itemsDict.ContainsKey(weapon))return;
                var gun=db.getItem(weapon,false);
                if(!gun || !gun.isFirearm)return;
                sound=string.IsNullOrEmpty(gun.attackSound)?gun.type+"_attack_1":gun.attackSound;
            }
            if(string.IsNullOrEmpty(sound))return;
            var s=GetSpeaker(id);if(s==null)return;
            var src=kind==Footfall?s.Steps:s.Shots;
            PlaySpatialClip(src,sound,gain,pan,cutoff);
        }
        // Filter only our dedicated sources. AudioController pools native
        // objects and may reuse them for a completely unrelated sound.
        static bool PlaySpatialClip(AudioSource src,string sound,float gain,float pan,float cutoff)
        {
            var item=AudioController.GetAudioItem(sound);
            for(int i=0;i<4 && item!=null && item.subItems!=null && item.subItems.Length>0;i++)
            {
                int first=fxChoice.Next(item.subItems.Length);
                var sub=item.subItems[first];
                if(sub==null)return false;
                gain*=item.Volume*sub.Volume;
                if(sub.Clip)
                {
                    if(item.category!=null)gain*=item.category.VolumeTotal;
                    var ctrl=SingletonMonoBehaviour<AudioController>.Instance;
                    if(ctrl)gain*=ctrl.Volume;
                    src.panStereo=pan;
                    var filter=src.GetComponent<AudioLowPassFilter>();
                    if(filter)filter.cutoffFrequency=cutoff;
                    src.PlayOneShot(sub.Clip,Mathf.Clamp01(gain));
                    return true;
                }
                if(string.IsNullOrEmpty(sub.ItemModeAudioID))return false;
                item=AudioController.GetAudioItem(sub.ItemModeAudioID);
            }
            return false;
        }
    }
}
