// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using UnityEngine;
using Object=UnityEngine.Object;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        static GameObject displayRoot;
        static tk2dTextMesh voiceLine, latencyLine, eventLine, checkpointLine, rescueLine;
        static ProgressBar rescueBar;
        static float displayRetry, refreshStatus;
        static bool displayEnglish;
        static int lastWidth, lastHeight;
        internal static void ClearDisplay()
        {
            ClearNames();
            if(displayRoot)Object.Destroy(displayRoot);
            displayRoot=null;voiceLine=latencyLine=eventLine=checkpointLine=rescueLine=null;rescueBar=null;
            refreshStatus=0;
        }
        static void CaptionAt(ref tk2dTextMesh mesh,string name,string value,float x,float z,
            TextAnchor anchor,float size,Color color)
        {
            if(string.IsNullOrEmpty(value))
            {
                if(mesh && mesh.gameObject.activeSelf)mesh.gameObject.SetActive(false);
                return;
            }
            if(!mesh)
            {
                mesh=NativeControls.Label(displayRoot.transform,name,0,0,"",anchor,color,false,1);
                mesh.maxChars=440;
            }
            if(!mesh.gameObject.activeSelf)mesh.gameObject.SetActive(true);
            mesh.transform.localPosition=new Vector3(x,0,z);
            if(mesh.text==value)return;
            NativeControls.SelectFont(mesh,value,false);
            mesh.text=value;
            mesh.scale=Vector3.one;
            mesh.ForceBuild();
            float w=mesh.GetEstimatedMeshBoundsForString(value).size.x;
            float fit=Mathf.Min(size,(Screen.width-64)/Mathf.Max(1,w));
            mesh.scale=new Vector3(fit,fit,1);
            mesh.ForceBuild();
        }
        static void UpdateDisplay()
        {
            if(Now<displayRetry)return;
            try
            {
                var ui=Singleton<UI>.Instance;
                var menu=Singleton<MainMenu>.Instance;
                bool available=ui && menu && Core.CamUI && !Core.mainMenu && !ChapterConcealed && !ControlGuide.InputBlocked &&
                    Player.Instance && !Core.loadingGame && (Playing || AudioSession || Now<tipEnd || InLobby);
                if(!available)
                {
                    if(displayRoot)displayRoot.SetActive(false);
                    refreshStatus=0;
                    return;
                }
                if(!displayRoot || displayRoot.transform.parent!=ui.transform ||
                    lastWidth!=Screen.width || lastHeight!=Screen.height || displayEnglish!=English)
                {
                    ClearDisplay();
                    displayEnglish=English;
                    lastWidth=Screen.width;lastHeight=Screen.height;
                    displayRoot=new GameObject("RoomStatus");
                    displayRoot.layer=menu.optionsBtn.layer;
                    displayRoot.transform.SetParent(ui.transform,true);
                    displayRoot.transform.position=new Vector3(0,ui.clock?ui.clock.transform.position.y:menu.optionsBtn.transform.position.y,0);
                }
                if(!displayRoot.activeSelf)displayRoot.SetActive(true);
                float scale=Mathf.Clamp(Core.ResolutionHeightModifier,.7f,2.4f);
                if(Now>=refreshStatus)
                {
                    refreshStatus=Now+.1f;
                    float top=Screen.height-27*scale,right=Screen.width-26*scale;
                    var ping=ConnectionStatus();
                    var mic=VoiceLabel();
                    var notice=Translate(Now<tipEnd?tip:LobbyStatus);
                    CaptionAt(ref latencyLine,"Latency",ping,right,top,TextAnchor.MiddleRight,scale*1.1f,new Color(.78f,.77f,.69f));
                    CaptionAt(ref voiceLine,"Voice",mic,right,top-(ping.Length>0?21*scale:0),TextAnchor.MiddleRight,scale*1.1f,new Color(.76f,.78f,.67f));
                    CaptionAt(ref checkpointLine,"Checkpoint",CheckpointPrompt(),Screen.width*.5f,top-83*scale,TextAnchor.MiddleCenter,scale*1.32f,new Color(.96f,.84f,.62f));
                    CaptionAt(ref eventLine,"RoomEvent",notice,Screen.width*.5f,top-48*scale,TextAnchor.MiddleCenter,scale*1.28f,new Color(.87f,.81f,.67f));
                }
                DrawRescue(scale);
                DrawNames(scale);
            }
            catch(Exception e){ClearDisplay();displayRetry=Now+5;Warning("Room display",e);}
        }
        static void DrawRescue(float scale)
        {
            var runtime=DarkwoodAdapterRuntime.Instance;
            var camera=Singleton<CamMain>.Instance;
            var progress=runtime.LastRescueProgress;
            var target=runtime.Combat!=null && !DarkwoodDownedPatch.AllDowned?
                (progress.Active?progress.TargetId:runtime.Combat.NearbyDowned):-1;
            Vector3 screen=default;
            if(camera && target>=0 && runtime.Players?.RemotePlayers?.HiddenByChapter(target)!=true &&
               runtime.TryGetKnownPlayerPosition(target,out var pos))
                screen=camera.GetComponent<Camera>().WorldToScreenPoint(pos);
            bool seen=screen.z>0 && screen.x>=0 && screen.x<=Screen.width && screen.y>=0 && screen.y<=Screen.height;
            bool showBar=seen && progress.Active;
            if(rescueBar && rescueBar.gameObject.activeSelf!=showBar)rescueBar.gameObject.SetActive(showBar);
            var key=ControlGuide.Display(ControlGuide.Revive);
            string hint = seen && !progress.Active ? Fix.Format($"Hold {key} to revive (7s)") : "";
            float x=Mathf.Clamp(screen.x,95*scale,Screen.width-95*scale);
            float z=Mathf.Min(Screen.height-36*scale,screen.y+63*scale);
            CaptionAt(ref rescueLine,"Revive",hint,x,z,TextAnchor.MiddleCenter,1.22f*scale,new Color(.88f,.86f,.76f));
            if(!showBar)return;
            if(!rescueBar)
            {
                var obj=Core.AddPrefab("UI/ProgressBar",Vector3.zero,Quaternion.Euler(90,0,0),displayRoot,false);
                // The same prefab is usually drawn by the world camera. All its
                // sprites must follow the menu camera when positioned in UI pixels.
                foreach(var node in obj.GetComponentsInChildren<Transform>(true))
                    node.gameObject.layer=displayRoot.layer;
                rescueBar=obj.GetComponent<ProgressBar>();
                // The room owns the rescue timer. The vanilla bar is a display only.
                rescueBar.enabled=false;
            }
            rescueBar.transform.localScale=new Vector3(scale,scale,1);
            rescueBar.transform.localPosition=new Vector3(x,0,z);
            rescueBar.full.clipTopRight=new Vector2(Mathf.Clamp01(progress.Progress),1f);
            rescueBar.full.Build();
        }
    }
}
