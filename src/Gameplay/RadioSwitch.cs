// Switch recordings adapted from "Walkie Talkie on/off.wav" by cs2975871.
// https://freesound.org/people/cs2975871/sounds/514185/ (CC BY 4.0)
// Public preview trimmed, faded and resampled to mono 24 kHz.
#nullable disable
using System;
using System.IO;
using UnityEngine;
using U=UnityEngine.Object;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        static AudioSource switchSource;
        static AudioClip radioOn,radioOffClip;

        static void SwitchTransmit()
        {
            // Never arm transmission in advance of consent, spawning or reconnect.
            if(!transmitting && (!AudioSession || !Playing || LobbyChat || !micAgreed ||
                 !Player.Instance || !Player.Instance.alive))return;
            radioOwner=Player.Instance;
            transmitting=!transmitting;
            RadioCue(transmitting);
        }
        static void SwitchReceive()
        {
            bool enabled=!ControlGuide.ReceiveRadio.Value;
            ControlGuide.ReceiveRadio.Value=enabled;
            if(!enabled)
            {
                foreach(var s in speakers.Values)
                {
                    s.Radio=false;
                    for(int i=0;i<s.Pending.Count;i++)
                    {
                        var frame=s.Pending[i];
                        frame.radio=false;
                        s.Pending[i]=frame;
                    }
                    if(s.Chat)s.Chat.MuteRadio();
                }
            }
            RadioCue(enabled);
        }
        static AudioClip LoadRadioCue(string key)
        {
            using var stream=typeof(Fix).Assembly.GetManifestResourceStream(key);
            if(stream==null || stream.Length<=0 || stream.Length>96000)throw new InvalidDataException(key);
            using var input=new BinaryReader(stream);
            var samples=new float[(int)stream.Length/2];
            for(int i=0;i<samples.Length;i++)samples[i]=input.ReadInt16()/32768f;
            var clip=AudioClip.Create(key,samples.Length,1,24000,false);
            if(!clip.SetData(samples,0)){U.Destroy(clip);throw new InvalidDataException(key);}
            return clip;
        }
        static void RadioCue(bool enabled)
        {
            refreshStatus=0;
            try
            {
                if(!switchSource)
                {
                    switchSource=new GameObject("Walkie-talkie switch").AddComponent<AudioSource>();
                    switchSource.playOnAwake=false;switchSource.spatialBlend=0;
                    switchSource.ignoreListenerPause=true;
                    U.DontDestroyOnLoad(switchSource.gameObject);
                }
                if(enabled && !radioOn)radioOn=LoadRadioCue("Radio.on");
                if(!enabled && !radioOffClip)radioOffClip=LoadRadioCue("Radio.off");
                var ctrl=SingletonMonoBehaviour<AudioController>.Instance;
                var ui=AudioController.GetAudioItem("UI_grabItem");
                float gain=(ctrl ? ctrl.Volume : 1f)*(ui?.category?.VolumeTotal ?? 1f);
                switchSource.Stop();
                switchSource.clip=enabled?radioOn:radioOffClip;
                switchSource.volume=Mathf.Clamp01(gain*(enabled ? .7f : 1f));
                switchSource.Play();
            }
            catch(Exception e){Warning("Walkie-talkie switch",e);}
        }
        static void ReleaseRadioCues()
        {
            if(switchSource)U.Destroy(switchSource.gameObject);
            if(radioOn)U.Destroy(radioOn);
            if(radioOffClip)U.Destroy(radioOffClip);
            switchSource=null;radioOn=radioOffClip=null;
        }
    }
}
