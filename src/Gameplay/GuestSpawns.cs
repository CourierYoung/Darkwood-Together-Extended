#nullable disable
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using HarmonyLib;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        // Stages 1 and 2 are prologue scenes. Stage 3 runs once on arrival in chapter one.
        static int SpawnStage
        {
            get
            {
                if(TutorialActive)return 1;
                if(SecondPart)return 2;
                return returnUntil>Now && Player.Instance && !Player.Instance.firstPlay && Singleton<Dreams>.Instance && !Singleton<Dreams>.Instance.dreaming ? 3 : 0;
            }
        }
        static readonly Dictionary<int,Vector3> assigned=new Dictionary<int,Vector3>();
        static readonly Dictionary<int,int> waitingSeats=new Dictionary<int,int>();
        static readonly AccessTools.FieldRef<DarkwoodPlayerService,Dictionary<int,Vector3>> guestPositions=
            AccessTools.FieldRefAccess<DarkwoodPlayerService,Dictionary<int,Vector3>>("remotePositions");
        static float returnUntil,checkSeats,nextRequest;
        static int assignmentStage,placedStage;
        static Vector3? waitingPoint;
        static int waitingStage;
        static Player chapterOneSleeper;
        static float releaseChapterOne;
        static void InstallSpawns()
        {
            Hook(typeof(DarkwoodPlayerService),"ResolveGuestProfile",after:nameof(DecideSpawn));
            Hook(typeof(Dreams),"endDreaming",nameof(BeforeWake));
            Hook(typeof(DreamTransition),"transition",nameof(StartingChapterMovie),args:Type.EmptyTypes);
            Hook(typeof(WorldGenerator),"tweenLoading",nameof(StartingChapterLoad),args:Type.EmptyTypes);
            Hook(typeof(UI),"showChapter1Text",after:nameof(ShowingFirstChapter));
            Hook(typeof(InvSlot),"select",nameof(DeferGuestEquip));
            Hook(typeof(Player),"ProcessAnims",nameof(GuestWakeAnimation));
        }
        // While loading a join the local world still contains the host's hotbar.
        // Selecting the host's pistol here switches to a library with no Sleep
        // animation. The normal completion event selects the guest's own slot.
        static bool DeferGuestEquip(InvSlot __instance)
        {
            var p=Player.Instance;
            if(!p || !p.endingSleep || !CoopSaves.IsGuest || __instance.inventory!=p.Hotbar ||
               p.naked || p.inEpilogue || p.isAntagonist || p.gettingUpFromBed)return true;
            __instance.selected=true;
            return false;
        }

        static void GuestWakeAnimation(Player __instance)
        {
            if(!__instance.endingSleep || __instance!=Player.Instance || !CoopSaves.IsGuest ||
               __instance.naked || __instance.inEpilogue || __instance.isAntagonist ||
               !__instance.alive || __instance.crawling || __instance.dying ||
               __instance.gettingUpFromBed || __instance.inDialogue)return;
            var anim=__instance.torsoAnimator;
            if(!anim || !anim.Library || anim.Library.name=="PlayerNoneAnims" ||
               anim.Library.GetClipByName("Sleep")!=null)return;
            if(Singleton<Controller>.Instance?.playingCutscene==true || Singleton<Dreams>.Instance?.dreaming==true)return;
            __instance.hidingItem=__instance.switchingItem=false;
            __instance.lieDown();
        }

        static void ClearSpawns()
        {
            ChapterConcealed=false;
            chapterOneSleeper=null;
            examinedWorld=null;pendingSites=null;
            waitingSeats.Clear();assigned.Clear();assignmentStage=placedStage=waitingStage=0;
            waitingPoint=null;returnUntil=checkSeats=nextRequest=0;
        }
        static void ForgetSpawn(int peer){assigned.Remove(peer);waitingSeats.Remove(peer);}
        internal static void PartyRecovered()
        {
            // The party may be returning to a different hideout. Discard the
            // prologue assignments and wait for both local maps to be usable.
            waitingSeats.Clear();
            assigned.Clear();
            assignmentStage = placedStage = waitingStage = 0;
            waitingPoint = null;
            returnUntil = Now + 25;
            nextRequest = checkSeats = 0;
            if (Visiting) PushBag();
        }

        static void BeforeWake()
        {
            if(!Hosting && !Visiting || !Playing || !SecondPart)return;
            ChapterConcealed=true;
            returnUntil=Now+55;
            waitingPoint=null;checkSeats=nextRequest=0;
        }
        // The vanilla title card only calls unpause once, after seven seconds.
        // A map open at that instant makes Core.unpause return without waking up.
        static void ShowingFirstChapter()
        {
            if(CoopSaves.Active)ChapterConcealed=true;
            if(!Playing || !CoopSaves.Active || Game.CurrentScene!="chapter1")return;
            var movie=Singleton<Dreams>.Instance?.currentTransition;
            if(!movie || !movie.isChapter1Transition)return;
            chapterOneSleeper=Player.Instance;
            releaseChapterOne=Now+7.5f;
        }
        static void CheckChapterWake()
        {
            var p=chapterOneSleeper;
            if(!p || Now<releaseChapterOne)return;
            var d=Singleton<Dreams>.Instance;
            if(p!=Player.Instance || !p.endingSleep || !d || d.dreaming || d.dreamPrepared ||
               !d.currentTransition || !d.currentTransition.isChapter1Transition)
            { chapterOneSleeper=null;return; }
            if(d.currentTransition.isPlaying || Core.loadingGame || Core.EnteringDream || Core.forbidInputs ||
               p.inMenu() || p.Inventory.open || Singleton<MainMenu>.Instance.gameObject.activeInHierarchy ||
               Singleton<Controller>.Instance.playingCutscene || Game.HostPausePending)return;
            if(Core.Paused && Time.timeScale==0f)
            {
                Core.unpause();
                if(!Core.Paused)Log.LogInfo("[Together] Resumed chapter one after the introductory map closed.");
            }
            if(!Core.Paused){returnUntil=Now+55;chapterOneSleeper=null;}
        }
        static bool CanPlace()
        {
            var controller=Singleton<Controller>.Instance;
            var p=Player.Instance;
            if(!p || !controller || Core.loadingGame || Core.forbidInputs || Core.Paused || Time.timeScale<=0 ||
                p.immobilised || p.inDialogue || controller.playingCutscene || (p.endingSleep && !TutorialActive))return false;
            var w=Singleton<WorldGenerator>.Instance;
            if(!w || !w.finished || w.playingIntro)return false;
            var d=Singleton<Dreams>.Instance;
            if(d && d.dreaming)return d.dreamLocation && d.dreamLocation.gameObject.activeInHierarchy && (!d.currentTransition || !d.currentTransition.isPlaying);
            return w.playerBase;
        }
        // Test a vertical capsule at player height. Indoor flooring also contains triggers.
        const int SolidMask=(1<<0)|(1<<9)|(1<<11)|(1<<12)|(1<<14)|(1<<15)|(1<<21)|(1<<23)|(1<<24);
        static readonly Vector3 upBody=Vector3.up*27;
        static bool HasFloor(Vector3 pos)
        {
            foreach(var hit in Physics.RaycastAll(pos+Vector3.up*36,Vector3.down,350f,1<<1,QueryTriggerInteraction.Collide))
            {
                var c=hit.collider;
                if(!c)continue;
                string n=c.name;
                if(n.StartsWith("InsideTile",StringComparison.Ordinal) || n.StartsWith("Floor_",StringComparison.Ordinal))return true;
            }
            return false;
        }
        static bool ClearFeet(Vector3 pos)
        {
            if(!HasFloor(pos))return false;
            foreach(var hit in Physics.OverlapCapsule(pos-upBody,pos+upBody,24f,SolidMask,QueryTriggerInteraction.Collide))
            {
                if(!hit || hit.transform.IsChildOf(Player.Instance.transform))continue;
                if(!hit.isTrigger || hit.gameObject.layer==9 || (hit.gameObject.layer==12 &&
                    !(hit.transform.parent && hit.transform.parent.name.StartsWith("AreaEffect_shadowWard",StringComparison.Ordinal))) ||
                    hit.GetComponentInParent<Trigger>() || hit.GetComponentInParent<Door>())return false;
            }
            return true;
        }
        static bool Reachable(Vector3 start,Vector3 dest)
        {
            var delta=dest-start;
            if(!HasFloor(start+delta*.5f))return false;
            foreach(var hit in Physics.CapsuleCastAll(start-upBody,start+upBody,21.9f,delta.normalized,
                        delta.magnitude,SolidMask,QueryTriggerInteraction.Ignore))
            {
                var obstacle=hit.collider;
                if(!obstacle || obstacle.transform.IsChildOf(Player.Instance.transform))continue;
                // The autopsy table overlaps the starting point slightly. Allow movement away from it.
                if(hit.distance>.01f || Vector3.Dot(start-obstacle.ClosestPoint(start),delta.normalized)<.1f)return false;
                for(float step=8;step<delta.magnitude;step+=8)
                {
                    var sample=start+delta.normalized*step;
                    if((sample-obstacle.ClosestPoint(sample)).sqrMagnitude<21.88f*21.88f)return false;
                }
            }
            return true;
        }
        static float Dist2(Vector3 a,Vector3 b){a.y=b.y;return (a-b).sqrMagnitude;}
        static void InitSeats(int stage)
        {
            if(assignmentStage==stage)return;
            assigned.Clear();
            assignmentStage=stage;
        }
        static bool LocateSeat(int stage,int peer,Vector3 origin,out Vector3 result)
        {
            InitSeats(stage);
            if(assigned.TryGetValue(peer,out result))return true;
            origin.y=16;
            var neighbors=new List<Vector3>{Player.Instance.transform.position,origin};
            foreach(var kv in assigned)if(kv.Key!=peer)neighbors.Add(kv.Value);
            foreach(int id in Live(Game))
                if(id!=peer && Game.Players.RemotePlayers.TryGetPosition(id,out var pos))neighbors.Add(pos);

            // Try open spots within two floor tiles, with closer fallbacks for moved furniture.
            // Maximize spacing on each ring so the first guest leaves room in narrow corners.
            float fallbackGap=49f;
            Vector3 fallback=origin;
            foreach(float radius in new[]{84f,104f,68f,123f,57f,140f,50f})
            {
                float best=0;
                Vector3 candidate=origin;
                for(int n=0;n<32;n++)
                {
                    int i=(n%8)*4+n/8;
                    float theta=i*(Mathf.PI/16);
                    var point=origin+new Vector3(Mathf.Cos(theta),0,Mathf.Sin(theta))*radius;
                    float comfort=float.MaxValue;
                    foreach(var neighbor in neighbors)comfort=Mathf.Min(comfort,Dist2(neighbor,point));
                    if(comfort<49*49 || comfort<=best*best+1 || !ClearFeet(point) || !Reachable(origin,point))continue;
                    candidate=point;best=Mathf.Sqrt(comfort);
                    if(best>=radius-.1f)break;
                }
                if(best>fallbackGap){fallbackGap=best;fallback=candidate;}
                if(best>=64f)break;
            }
            if(fallbackGap>49f)
            {
                assigned[peer]=result=fallback;
                Log.LogInfo($"[Together] Spawn stage {stage}, peer {peer} at {result:F1}, nearest gap {fallbackGap:F1}");
                return true;
            }
            result=origin;
            Log.LogWarning($"[Together] No free spot for peer {peer} at stage {stage}. Keeping the game spawn.");
            return false;
        }

        // Update the host's remote position along with the initial guest profile.
        static void DecideSpawn(DarkwoodPlayerService __instance,int __0,Vector3 __3,ref Vector3 __4)
        {
            if(!Hosting || !Player.Instance || !CanPlace())return;
            try
            {
                // Keep the game's regular hideout choice when the spot is free.
                // Split a shared spawn after loading a save or changing chapter.
                bool story = StoryScene;
                var origin = story ? __3 : __4;
                if(!story)
                {
                    var dreams = Singleton<Dreams>.Instance;
                    var outside = Singleton<OutsideLocations>.Instance;
                    if((dreams && dreams.dreaming) || (outside && outside.playerInOutsideLocation))return;
                    bool occupied = Dist2(Player.Instance.transform.position, origin) < 49*49;
                    foreach(int id in Live(Game))
                        if(id!=__0 && Game.Players.RemotePlayers.TryGetPosition(id,out var pt) && Dist2(pt,origin)<49*49)
                            occupied = true;
                    if(!occupied && !assigned.Values.Any(pt => Dist2(pt,origin)<49*49)) return;
                }
                origin.y=16;
                if(!HasFloor(origin) || !LocateSeat(SpawnStage,__0,origin,out var pos))return;
                __4=pos;
                guestPositions(__instance)[__0]=pos;
            }
            catch(Exception ex){Warning("Choosing a guest spawn",ex);}
        }
        static Vector3 OriginFor(int stage)
        {
            var loc=stage==3 ? Singleton<WorldGenerator>.Instance.playerBase.GetComponent<Location>()
                         : Singleton<Dreams>.Instance.dreamLocation;
            return loc && loc.playerSpawn?loc.playerSpawn.transform.position:Player.Instance.transform.position;
        }
        // The cabin floor and furniture activate late in the movie. Wait for both scenes.
        static void SeatPacket(int peer,Op op,BinaryReader f)
        {
            if(!Playing)return;
            int stage=Range(f.ReadByte(),1,3);
            if(op==Op.Scene && Hosting && peer>0 && Live(Game).Contains(peer))
            {
                if(stage==SpawnStage)waitingSeats[peer]=stage;
            }
            else if(op==Op.Spawn && Visiting && peer==0 && stage==SpawnStage && placedStage!=stage)
            {
                Vector3 dest=ReadPos(f);
                if(Dist2(dest,OriginFor(stage))<=145*145)
                {
                    waitingPoint=dest;waitingStage=stage;
                }
            }
        }
        static WorldGenerator examinedWorld;
        static Queue<Location> pendingSites;
        static int repairedSites;
        // A prologue save transfer can register chapter-one locations on the tutorial grid.
        // Register only missing nodes on the restored world and let the game handle visibility.
        static void CheckSites()
        {
            if(!Visiting || !Playing || StoryScene)return;
            var w=Singleton<WorldGenerator>.Instance;
            if(!w || !w.finished || !w.playerBase || !w.playerBase.activeInHierarchy)return;
            if(w==examinedWorld && pendingSites==null)return;
            var grids=Singleton<WorldGrid>.Instance;
            var grid=grids?grids.currentGrid:null;
            if(grid==null || grid.name!="World" || grid.nodes.Count==0)return;
            if(examinedWorld!=w)
            {
                var baseCull=w.playerBase.GetComponent<CullableObject>();
                if(!baseCull)return;
                examinedWorld=w;repairedSites=0;
                if(baseCull.nodes.Count!=0 && grid.cullables.Contains(baseCull))return;
                var home=w.playerBase.GetComponent<Location>();
                if(!home)return;
                pendingSites=new Queue<Location>();pendingSites.Enqueue(home);
                foreach(var loc in home.transform.root.GetComponentsInChildren<Location>(true))
                    if(loc && loc!=home && !loc.isOutsideLocation && !loc.isSubLocation)pendingSites.Enqueue(loc);
            }
            for(int i=0;i<8 && pendingSites.Count>0;i++)
            {
                var site=pendingSites.Dequeue();
                if(!site || !site.gameObject.activeInHierarchy || !site.GetComponent<BoxCollider>())continue;
                var part=site.GetComponent<CullableObject>();
                if(!part || part.nodes.Count>0)continue;
                site.addToWorldGrid();
                if(part.nodes.Count==0)continue;
                repairedSites++;
                if(!site.entered && part.nodes.Any(node=>node.entered))site.enter(false);
            }
            if(pendingSites.Count==0)
            {
                Log.LogInfo($"[Together] Registered {repairedSites} missing world locations on the guest");
                pendingSites=null;
            }
        }
        static void SeatFrame()
        {
            if(!Playing || Now<checkSeats)return;
            checkSeats=Now+.15f;
            if(!Hosting && !Visiting)return;
            CheckChapterWake();
            CheckSites();
            int stage=SpawnStage;
            if(stage==0 || !CanPlace() || placedStage==stage && Visiting)return;
            var anchor=OriginFor(stage);
            if(!HasFloor(anchor))return;
            if(Hosting)
            {
                if(waitingSeats.Count==0)return;
                foreach(var entry in waitingSeats.ToArray())
                {
                    int peer=entry.Key;
                    waitingSeats.Remove(peer);
                    if(entry.Value!=stage || !Live(Game).Contains(peer))continue;
                    if(!LocateSeat(stage,peer,anchor,out var dest))
                    {
                        assigned[peer]=anchor;
                        dest=anchor;
                    }
                    Send(peer,Op.Spawn,w=>{w.Write((byte)stage);WritePos(w,dest);});
                }
            }
            else if(placedStage!=stage)
            {
                var p=Player.Instance;
                if(Dist2(p.transform.position,anchor)>48*48)
                {
                    // A player who has already moved on a slow connection should stay where they are.
                    placedStage=stage;waitingPoint=null;
                    return;
                }
                if(waitingPoint.HasValue && waitingStage==stage)
                {
                    var dest=waitingPoint.Value;
                    waitingPoint=null;placedStage=stage;
                    if(Dist2(dest,anchor)<48*48 || !ClearFeet(dest))
                    {
                        Log.LogWarning($"[Together] No usable spawn at stage {stage}. Keeping current guest position.");
                        return;
                    }
                    dest.y=p.transform.position.y;
                    p.transform.position=dest;
                    var body=p.GetComponent<Rigidbody>();
                    if(body){body.position=dest;body.velocity=Vector3.zero;}
                    Log.LogInfo($"[Together] Guest spawn stage {stage} at {dest:F1}");
                }
                else if(Now>=nextRequest)
                {
                    nextRequest=Now+1;
                    Send(0,Op.Scene,w=>w.Write((byte)stage));
                }
            }
        }
    }
}
