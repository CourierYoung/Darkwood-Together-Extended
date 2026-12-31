// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.IO;
using UnityEngine;

namespace DarkwoodTogether;
internal static partial class Fix
{
    // The sender never chooses a sound path. Every machine uses its local game sounds.
    enum ContactCue : byte { PlayerHit, DogHit, DogDeath }
    const float DogImpactRange=320f, DogCryRange=420f, DogIdleRange=380f;
    static CharacterSounds prologueDog;
    static bool dogDeathHeard;
    static float lastDogHit, nextDogLoop, nextDogSearch;
    static int contactReports;
    static AudioSource wallImpact;
    static void ClearPrologueSound()
    {
        prologueDog=null;
        dogDeathHeard=false; contactReports=0;
        lastDogHit=-1;nextDogLoop=nextDogSearch=0;
    }
    static bool DoctorDog(CharacterSounds s) => s && (s.idleLoop=="dog_whimper_doc" ||
        s.name.StartsWith("Dog_doctor",StringComparison.OrdinalIgnoreCase));
    static bool NearDog(CharacterSounds s) => Player.Instance &&
        Dist2(Player.Instance.transform.position,s.transform.position)<DogIdleRange*DogIdleRange;

    static bool LimitDogIdle(CharacterSounds __instance,string __0)
    {
        if(!Underway || !TutorialActive || !DoctorDog(__instance) || string.IsNullOrEmpty(__0) ||
           __0!=__instance.idleLoop)return true;
        prologueDog=__instance;
        return !dogDeathHeard && NearDog(__instance);
    }

    static void CheckDogVoice()
    {
        if (dogDeathHeard || Now<nextDogLoop || Core.Paused) return;
        nextDogLoop=Now+.25f;
        try
        {
            // The dream can become current several updates before the dog
            // appears. Don't cache a miss for the lifetime of the prologue.
            if (!prologueDog && Now>=nextDogSearch)
            {
                nextDogSearch=Now+2f;
                foreach(var sound in currentHouse.GetComponentsInChildren<CharacterSounds>(true))
                    if(DoctorDog(sound)){prologueDog=sound;break;}
                if(!prologueDog)
                    foreach(var sound in UnityEngine.Object.FindObjectsOfType<CharacterSounds>())
                        if(DoctorDog(sound)){prologueDog=sound;break;}
            }
            var s=prologueDog;
            if(!s)return;
            if(!s.gameObject.activeInHierarchy || !(s.character is Character dog) ||
                !dog.alive || dog.dying || dog.health<=0 || !NearDog(s))
            {
                if(s.idleAudioObject)s.destroySounds();
                return;
            }
            // OnEnable normally starts the loop, but a guest may still be loading
            // then. Do not re-enable the simulated character or restart a live loop.
            if(s.idleAudioObject && s.idleAudioObject.IsPlaying())return;
            string loop=string.IsNullOrEmpty(s.idleLoop)?"dog_whimper_doc":s.idleLoop;
            if(AudioController.GetAudioItem(loop)==null)return;
            s.playIdleLoop(loop,true);
            if(s.idleAudioObject && (contactReports&8)==0)
            {
                contactReports|=8;
                Log.LogInfo("[Sound] Restored prologue dog loop.");
            }
        }
        catch(Exception e){Warning("Prologue dog ambience",e);}
    }

    // A guest swing runs Character.getHit on the host. Intercept before
    // the original play call, even if that host cannot hear this event.
    static bool DogStruck(CharacterSounds __instance)
    {
        if(!Underway || !TutorialActive || !DoctorDog(__instance))return true;
        return LocalDogCue(__instance,ContactCue.DogHit);
    }
    static bool DogVoice(CharacterSounds __instance,string __0)
    {
        if(!Underway || !TutorialActive || string.IsNullOrEmpty(__0) || !DoctorDog(__instance))return true;
        if(__0==__instance.getHitByAxe)return LocalDogCue(__instance,ContactCue.DogHit);
        return __0!=__instance.death || LocalDogCue(__instance,ContactCue.DogDeath);
    }
    static bool LocalDogCue(CharacterSounds dog,ContactCue cue)
    {
        prologueDog=dog;
        if(dogDeathHeard || (cue==ContactCue.DogHit && Now-lastDogHit<.15f))return false;
        Vector3 at=dog.transform.position;
        // Each listener evaluates their own distance. A far-away host still
        // has to notify the player standing next to the dog.
        try{if(Hosting)SendContactSound(cue,at);}
        catch(Exception e){Warning("Sending prologue dog sound",e);}
        try{PlayContactSound(cue,at);}
        catch(Exception e){Warning("Playing prologue dog sound",e);}
        return false;
    }
    static void SendContactSound(ContactCue cue,Vector3 at,int victim=-1)
    {
        string area=AreaKey();
        foreach(int id in Live(Game))
        {
            if(id==victim || !HasReport(id,area,false))continue;
            Send(id,Op.ContactSound,w=>{w.Write((byte)cue);WritePos(w,at);w.Write(area);});
        }
    }
    static void PlayerContactSound(int victim,Vector3 at)
    {
        // The victim hears the existing getHit / downed response.
        try
        {
            SendContactSound(ContactCue.PlayerHit,at,victim);
            if(victim!=0)PlayContactSound(ContactCue.PlayerHit,at);
        }
        catch(Exception e){Warning("Player impact",e);}
    }
    static void ReceiveContactSound(int peer,BinaryReader reader)
    {
        if(peer!=0 || !Visiting || !Playing || InLobby)return;
        var cue=(ContactCue)reader.ReadByte();
        var at=ReadPos(reader);
        if(Short(reader,160)!=AreaKey())return;
        PlayContactSound(cue,at);
    }
    static void PlayContactSound(ContactCue cue,Vector3 at)
    {
        if(!Player.Instance)return;
        string sound;
        switch(cue)
        {
            case ContactCue.PlayerHit:
                sound="player_melee_hit";
                break;
            case ContactCue.DogHit:
                if(!TutorialActive || Now-lastDogHit<.15f || dogDeathHeard)return;
                lastDogHit=Now;
                sound=prologueDog && !string.IsNullOrEmpty(prologueDog.getHitByAxe)
                    ? prologueDog.getHitByAxe : "character_hitByAxe";
                break;
            case ContactCue.DogDeath:
                if(!TutorialActive || dogDeathHeard)return;
                dogDeathHeard=true;
                if(prologueDog)prologueDog.destroySounds();
                sound=prologueDog && !string.IsNullOrEmpty(prologueDog.death)
                    ? prologueDog.death : "dog_death";
                break;
            default: return;
        }
        // Local player_melee_hit is normally played at the listener. Playing that
        // same sample at ground level can put it outside the preset's audible
        // radius. Attenuate once by distance on the ground, keeping game mixing.
        Vector3 delta=at-Player.Instance.transform.position;
        delta.y=0;
        float d=delta.magnitude;
        float radius=cue==ContactCue.DogHit ? DogImpactRange : cue==ContactCue.DogDeath ? DogCryRange : StepRange;
        if(!(d<radius))return;
        var ear=AudioController.GetCurrentAudioListener();
        if(!ear || AudioController.GetAudioItem(sound)==null)return;
        float level=Mathf.SmoothStep(1f,0f,Mathf.InverseLerp(80,radius,d));
        if(cue!=ContactCue.PlayerHit)level*=level;
        float side=Mathf.Clamp(Vector3.Dot(ear.transform.right,delta)/Mathf.Max(120,d),-.85f,.85f);
        var from=ear.transform.position+(ear.transform.forward+ear.transform.right*side).normalized;
        float obstruction=Obstacles(Player.Instance.transform.position,at);
        bool playing=false;
        if(obstruction>0)
        {
            float cutoff=16000;
            Muffle(obstruction,false,ref level,ref cutoff);
            if(!wallImpact)wallImpact=AddSource(ear.gameObject,"Together impacts");
            playing=PlaySpatialClip(wallImpact,sound,level,side,cutoff);
        }
        if(!playing)playing=AudioController.Play(sound,from,null,level);
        int marker=1<<(int)cue;
        if(playing && (contactReports&marker)==0)
        {
            contactReports|=marker;
            Log.LogInfo($"[Sound] Local {cue} source started, distance={d:F0}.");
        }
    }
}
