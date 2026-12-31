// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace DarkwoodTogether;

internal static partial class Fix
{
    // The native SpawnMonsters event includes both the captive's last words and
    // world changes. Mirror only its CharacterMessage, never fire it twice.
    static readonly string[] lastWords={
        "dream_tutorial_captive_onKill_01","dream_tutorial_captive_onKill_02",
        "dream_tutorial_captive_onKill_03","dream_tutorial_captive_onKill_04",
        "dream_tutorial_captive_onKill_05"};
    static Location speechRoom;
    static CharacterMessage captiveCopy;
    static GameObject speechPoint;
    static bool heardCaptive;
    static readonly HashSet<int> awaitingSpeech=new HashSet<int>();
    static float speechRetry,speechExpires;
    static Vector3 speakerPosition,speakerOffset;

    static void ClearSpeechCopy()
    {
        if(captiveCopy && speechPoint && captiveCopy.parentTransform==speechPoint.transform)
            Object.Destroy(captiveCopy.gameObject);
        if(speechPoint)Object.Destroy(speechPoint);
        speechPoint=null;
        captiveCopy=null;
    }
    static void ClearCaptiveSpeech()
    {
        ClearSpeechCopy();
        speechRoom=null;
        heardCaptive=false;
        awaitingSpeech.Clear();
        speechRetry=speechExpires=0;
    }
    static bool InCaptiveRoom()
    {
        if(!Underway || !SecondPart)return false;
        var location=Singleton<Dreams>.Instance.dreamLocation;
        if(!location)return false;
        if(speechRoom!=location){ClearCaptiveSpeech();speechRoom=location;}
        return true;
    }
    static void WatchCaptiveSpeech(CharacterMessage __instance)
    {
        try
        {
            var lines=__instance.texts;
            if(lines==null || lines.Count!=lastWords.Length || !__instance.parentTransform)return;
            for(int i=0;i<lines.Count;i++)if(lines[i]!=lastWords[i])return;
            if(!InCaptiveRoom())return;
            // A local script can beat the packet. Keep exactly one native bubble.
            if(Visiting)
            {
                ClearSpeechCopy();
                heardCaptive=true;
                return;
            }
            if(!Hosting || heardCaptive)return;
            heardCaptive=true;
            speakerPosition=__instance.parentTransform.position-speechRoom.transform.position;
            speakerOffset=__instance.offset;
            awaitingSpeech.UnionWith(Live(Game));
            speechExpires=Now+8;
            Log.LogInfo($"[Prologue] Captive speech, {lines.Count} lines, listeners={awaitingSpeech.Count}");
            NotifyCaptiveListeners();
        }
        catch(System.Exception e){Warning("Captive speech",e);}
    }
    static void NotifyCaptiveListeners()
    {
        speechRetry=Now+.6f;
        foreach(var id in awaitingSpeech)
            if(Live(Game).Contains(id))Send(id,Op.CaptiveSpeech,w=>{
                WritePos(w,speakerPosition);
                WritePos(w,speakerOffset);
            });
    }
    static void CaptivePacket(int peer,BinaryReader reader)
    {
        if(peer!=0)
        {
            if(Hosting && reader.BaseStream.Position==reader.BaseStream.Length && awaitingSpeech.Remove(peer))
                Log.LogInfo($"[Prologue] Captive speech acknowledged by peer={peer}");
            return;
        }
        if(!Visiting || !InCaptiveRoom() || !speechRoom.gameObject.activeInHierarchy ||
           !Singleton<UI>.Instance || !Singleton<Controller>.Instance)return;
        var relative=ReadPos(reader);
        var offset=ReadPos(reader);
        if(!heardCaptive)
        {
            ClearSpeechCopy();
            // The Character may already be gone on the guest. Keep an invisible
            // anchor at the body without adding an actor, collider or event.
            speechPoint=new GameObject("CaptiveSpeechPoint");
            speechPoint.transform.SetParent(speechRoom.transform,false);
            speechPoint.transform.position=speechRoom.transform.position+relative;
            captiveCopy=Core.displayMessage(Language.Get(lastWords[0],"Dialogue"),speechPoint.transform,1f,false);
            captiveCopy.texts=new List<string>(lastWords);
            captiveCopy.offset=offset;
            captiveCopy.currentText=0;
            heardCaptive=true;
            Log.LogInfo("[Prologue] Started localized captive speech at body.");
        }
        Send(0,Op.CaptiveSpeech);
    }
    static void CaptiveFrame()
    {
        if(ReferenceEquals(speechRoom,null))return;
        if(!SecondPart || speechRoom!=Singleton<Dreams>.Instance.dreamLocation)
        {ClearCaptiveSpeech();return;}
        if(Hosting && awaitingSpeech.Count!=0 && Now>=speechRetry)
        {
            if(Now<speechExpires)NotifyCaptiveListeners();
            else
            {
                Log.LogWarning($"[Prologue] Captive speech unconfirmed peers={awaitingSpeech.Count}");
                awaitingSpeech.Clear();
            }
        }
        if(speechPoint && (!captiveCopy || !captiveCopy.gameObject.activeSelf))ClearSpeechCopy();
    }
}
