#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Network;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        static int loadGeneration;
        [ThreadStatic] static bool rebuilding;
        static void ScopeClientScan(ref IEnumerator __result)
        {
            if(rebuilding || !Game || __result==null)return;
            var owner=Client(Game);
            if(owner==null || !owner.HandshakeComplete)return;
            __result=RegistryForConnection(__result,owner,owner.HostSessionId,++loadGeneration);
        }
        static bool InSameLoad(ClientHandshakeSession owner,Guid session,int generation)
        {
            if(generation!=loadGeneration || !Game || Game.IsQuitting || !ReferenceEquals(Client(Game),owner) ||
                !owner.HandshakeComplete || owner.HostSessionId!=session)return false;
            var state=owner.Session.Lifecycle.State;
            return state==ConnectionState.BuildingRegistry || state==ConnectionState.LoadingSave;
        }
        // Coroutines on persistent objects can survive a room change. Check connection and load ID
        // before reporting readiness, clearing flags, or declaring a timeout in a different room.
        static IEnumerator RegistryForConnection(IEnumerator work,ClientHandshakeSession owner,Guid session,int generation)
        {
            int attempts=0;
            float since=Now;
            try
            {
                while(InSameLoad(owner,session,generation))
                {
                    // Rebuilding the iterator preserves the original 90-second deadline.
                    if(attempts!=0 && Now-since>=90f)
                    {
                        Invoke(Game,"FailClient","REGISTRY_BUILD_FAILED",new TimeoutException("Scene validation timed out after 90 seconds."));
                        yield break;
                    }
                    Exception fault=null;
                    bool advance=false;
                    object current=null;
                    try
                    {
                        advance=work.MoveNext();
                        if(advance)current=work.Current;
                    }
                    catch(Exception ex){fault=ex;}
                    if(fault==null)
                    {
                        if(!advance)yield break;
                        yield return current;
                        continue;
                    }
                    if(!InSameLoad(owner,session,generation))yield break;
                    bool transient=fault is MissingReferenceException || fault is NullReferenceException;
                    if(!transient || attempts>=2 || Now-since>80f)
                    {
                        Invoke(Game,"FailClient","REGISTRY_BUILD_FAILED",fault);
                        yield break;
                    }
                    // A location can unload after enumeration but before its transform is read.
                    // Start the three consecutive stability checks over without using partial results.
                    attempts++;
                    Log.LogWarning($"[Together] An object unloaded during registration. Retrying {attempts}/2. {fault}");
                    (work as IDisposable)?.Dispose();work=null;
                    yield return new WaitForSecondsRealtime(.4f*attempts);
                    if(!InSameLoad(owner,session,generation))yield break;
                    rebuilding=true;
                    try{work=(IEnumerator)Invoke(Game,"WaitForRegistryThenReady");}
                    finally{rebuilding=false;}
                }
            }
            finally{ (work as IDisposable)?.Dispose(); }
        }

        static float firstProbe,checkView,lastGoodView,bodyRetry,slowLog,previousFrame;
        static int missingChecks,modelRebuilds;
        static bool waitingForHost;
        static string stall="";
        static void ClearJoin()
        {
            loadGeneration++;
            firstProbe=checkView=lastGoodView=bodyRetry=slowLog=previousFrame=0;
            missingChecks=modelRebuilds=0;waitingForHost=false;stall="";
        }
        static string ConnectionLabel
        {
            get
            {
                if(pingMs<0)return firstProbe>0 && Now-firstProbe>5?"Connected, waiting for first ping":"Measuring ping";
                return Now-lastPong>4?"Waiting for host...":Fix.Format($"Ping {pingMs} ms");
            }
        }
        static void WatchConnection()
        {
            float now=Now;
            if(!Visiting){previousFrame=0;stall="";return;}
            if(firstProbe==0)firstProbe=now;
            if(previousFrame>0 && now-previousFrame>=.75f && now>=slowLog)
            {
                var w=Singleton<WorldGenerator>.Instance;
                string progress=w && Core.loadingGame?$" {w.percentLoaded:F0}%":"";
                Log.LogInfo($"[Together] Guest frame gap {now-previousFrame:F2}s at {Game.State}{progress}, last ping {pingMs} ms");
                slowLog=now+1;
            }
            previousFrame=now;
            if(!Playing || InLobby || Core.Paused || Core.forbidInputs || Player.Instance.endingSleep)
            {
                lastGoodView=now;waitingForHost=false;missingChecks=0;stall="";return;
            }
            if(now<checkView)return;
            checkView=now+.5f;
            if(lastGoodView==0)lastGoodView=now;
            var remote=Game.Players.RemotePlayers;
            object[] args={0,null,(byte)0,0f};
            bool received=(bool)Invoke(remote,"TryObserve",args);
            var root=args[1] as Transform;
            if(received && root)
            {
                lastGoodView=now;
                if(waitingForHost)Log.LogInfo("[Together] Host position synchronization resumed");
                waitingForHost=false;stall="";
                if(now<bodyRetry || modelRebuilds>=2)return;
                // Only rebuild actors missing their torso. Distance, occlusion and hidden renderers are valid.
                var torso=root.Find("Torso");
                if(torso && torso.GetComponent<Renderer>() && torso.GetComponent<tk2dSpriteAnimator>())
                {missingChecks=0;return;}
                var source=Player.Instance.torsoAnimator;
                if(!source || !source.GetComponent<tk2dSprite>() || !source.GetComponent<Renderer>())
                {missingChecks=0;return;}
                if(++missingChecks<4)return;
                missingChecks=0;modelRebuilds++;bodyRetry=now+10;
                Log.LogWarning("[Together] Missing host torso. Rebuilding on the next valid position.");
                remote.Remove(0);
                return;
            }
            missingChecks=0;
            if(now-lastGoodView<2.5f)return;
            if(!waitingForHost)
            {
                waitingForHost=true;
                Log.LogInfo($"[Together] Waiting for host position in {Game.CurrentScene}, last ping {pingMs} ms");
            }
            stall=now-lastPong<4 && lastPong>0?"Host online, waiting for position":"";
        }
        static bool ReportDisconnect(string __0)
        {
            if(!Game || Game.IsQuitting)return true;
            if(outcomePlaying && Game.CurrentScene=="chapter2" && __0=="TRANSPORT_DISCONNECTED")
            {
                Game.Session.IsMultiplayerActive=false;
                Game.Session.Error=string.Empty;
                Log.LogInfo("[Together] Room closed during ending. Continuing locally.");
                return false;
            }
            var code=(__0??"").Split(' ',':','(')[0];
            string stage=lastState.ToString();
            string elapsed=joinAt>0?(Now-joinAt).ToString("F1"):"0";
            string gap=lastPong>0?(Now-lastPong).ToString("F1")+"s":"no response yet";
            Log.LogWarning($"[Together] Disconnected {code} at {stage} after {elapsed}s, last reply {gap}, last ping {pingMs} ms");
            return true;
        }
    }
}
