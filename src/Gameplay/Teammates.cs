#nullable disable
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using UnityEngine;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        static ConfigEntry<bool> trackTeammates;
        static Player observedPlayer;
        static float lastHP, lastMaxHP, hurtUntil, trackerRetry;
        static bool observedDown;
        static readonly List<DarkwoodRemotePlayers.PeerView> trackedPeers=new(8);
        static readonly FieldInfo mapType=typeof(Map).GetField("currentType",
            BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public);
        static readonly Rect[] nameBounds=new Rect[8];
        static GUIStyle trackerLabel;
        static readonly GUIContent trackerText=new GUIContent();

        static void ClearTracker()
        {
            observedPlayer=null;trackTeammates=null;
            trackerRetry=hurtUntil=0;trackedPeers.Clear();
        }
        // Send one short flag in existing poses. No coordinate history or extra
        // network requests. A knocked-down character can have MORE HP after the hit.
        internal static bool RecentHit(Player player)
        {
            if(!player || !Underway || ChapterConcealed || InLobby || Core.EnteringDream)
            {observedPlayer=null;hurtUntil=0;return false;}
            bool down=DarkwoodDownedPatch.LocalDowned;
            if(observedPlayer!=player)hurtUntil=0;
            else if((down && !observedDown) || (down==observedDown && player.maxHealth==lastMaxHP &&
                     player.health<lastHP-.0001f && !player.endingSleep))
                hurtUntil=Now+.65f;
            observedPlayer=player;lastHP=player.health;lastMaxHP=player.maxHealth;observedDown=down;
            return Now<hurtUntil;
        }
        static bool Tracking()
        {
            if(Now<trackerRetry)return false;
            if(trackTeammates==null &&
               BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("local.darkwood.personal",out var plugin) &&
               plugin.Instance && plugin.Instance.isActiveAndEnabled)
                plugin.Instance.Config.TryGetEntry<bool>("Options","TrackTeammates",out trackTeammates);
            return trackTeammates?.Value==true;
        }
        static bool Paper(Map map,out Map.Type type,out Vector3 origin)
        {
            origin=Vector3.zero;
            type=mapType?.GetValue(map) as Map.Type;
            if(type==null || !map.iconHolder || Mathf.Abs(type.scale)<.0001f)return false;
            if(type.name=="World" || !Core.randomGeneration)return true;
            var areas=Singleton<OutsideLocations>.Instance;
            if(!areas || !areas.spawnedLocations.TryGetValue(type.name,out var location) || !location)return false;
            origin=location.transform.position;
            return true;
        }
        internal static void DrawTracker()
        {
            if(!Underway || InLobby || ChapterConcealed || Core.mainMenu || Core.EnteringDream ||
               DarkwoodDownedPatch.AllDowned || ControlGuide.InputBlocked || !Tracking())return;
            var p=Player.Instance;
            var c=Singleton<Controller>.Instance;
            var map=Singleton<Map>.Instance;
            bool paper=map && map.opened;
            if(!p || !c || c.playingCutscene || p.inDialogue || p.inShop || p.endingSleep ||
               (!paper && (p.inMenu() || !Singleton<CamMain>.Instance)))return;
            var oldColor=GUI.color;var oldMatrix=GUI.matrix;int depth=GUI.depth;
            try
            {
                Map.Type kind=null;Vector3 center=Vector3.zero;
                Camera camera=null;
                if(paper)
                {
                    if(!Core.CamUI || !Paper(map,out kind,out center))return;
                    camera=Core.CamUI.GetComponent<Camera>();
                    if(!camera)return;
                }
                if(namesDirty)RefreshNames();
                var peers=Game.Players.RemotePlayers;
                peers.CollectPeers(trackedPeers,Game.LocalPeerId,1.2f);
                if(trackedPeers.Count==0)return;
                string area=Hosting?AreaKey():null;
                if(trackerLabel==null)
                {
                    trackerLabel=new GUIStyle(GUI.skin.label){richText=false,wordWrap=false,
                        clipping=TextClipping.Clip,alignment=TextAnchor.MiddleCenter,fontStyle=FontStyle.Bold,
                        padding=new RectOffset(),font=Font.CreateDynamicFontFromOSFont(new[]{"Microsoft YaHei","SimHei","Arial"},19)};
                    trackerLabel.normal.textColor=Color.white;
                }
                GUI.matrix=Matrix4x4.identity;GUI.depth=-920;
                float scale=Mathf.Clamp(Screen.height/1080f,.8f,1.65f);
                trackerLabel.fontSize=Mathf.RoundToInt((paper?15:14)*scale);
                int count=0;
                foreach(var peer in trackedPeers)
                {
                    if(count>=nameBounds.Length || peers.HiddenByChapter(peer.Id) ||
                       !nicknames.TryGetValue(peer.Id,out var name) || (area!=null && !HasReport(peer.Id,area,false)))continue;
                    Vector2 at;
                    if(paper)
                    {
                        var pos=(peer.Feet-center)/kind.scale;pos.y=9;
                        var spot=map.iconHolder.transform.TransformPoint(pos);
                        spot.x+=kind.iconOffset.x*Core.ResolutionWidthModifier;
                        spot.z+=kind.iconOffset.y*Core.ResolutionHeightModifier;
                        var screen=camera.WorldToScreenPoint(spot);
                        if(screen.z<=0 || screen.x<0 || screen.x>Screen.width || screen.y<0 || screen.y>Screen.height)continue;
                        at=new Vector2(screen.x,Screen.height-screen.y);
                    }
                    else
                    {
                        var point=Core.worldToUIPos(peer.Visual.position,true);
                        at=new Vector2(point.x,Screen.height-point.z);
                    }
                    DrawTrackedName(name,at,peer.Down,peer.Hurt,paper,scale,count++);
                }
            }
            catch(Exception e){trackerRetry=Now+4;Warning("Teammate markers",e);}
            finally{GUI.matrix=oldMatrix;GUI.color=oldColor;GUI.depth=depth;}
        }
        static void MarkerStroke(Rect rect,Color color)
        {
            GUI.color=color;GUI.DrawTexture(rect,Texture2D.whiteTexture);
        }
        static void DrawTrackedName(string name,Vector2 at,bool down,bool hurt,bool paper,float s,int count)
        {
            var ink=paper?new Color(.13f,.21f,.20f):new Color(.90f,.89f,.74f);
            if(hurt)ink=Color.Lerp(ink,paper?new Color(.78f,.03f,.02f):new Color(1f,.12f,.09f),
                .72f+.28f*Mathf.Cos(Now*24));
            var contrast=paper?new Color(.92f,.89f,.79f,.8f):new Color(0,0,0,.92f);
            trackerText.text=name;
            float w=Mathf.Min(260*s,trackerLabel.CalcSize(trackerText).x+8*s),h=22*s;
            var middle=new Vector2(Screen.width*.5f,Screen.height*.5f);
            var dir=at-middle;
            float ratio=Mathf.Max(Mathf.Abs(dir.x)/Mathf.Max(1,middle.x-17*s),Mathf.Abs(dir.y)/Mathf.Max(1,middle.y-17*s));
            bool edge=!paper && ratio>1;
            if(edge)
            {
                at=middle+dir/ratio;
                var saved=GUI.matrix;
                GUIUtility.RotateAroundPivot(Mathf.Atan2(dir.y,dir.x)*Mathf.Rad2Deg,at);
                for(int i=0;i<5;i++)
                {
                    float extent=(5-i)*s;
                    MarkerStroke(new Rect(at.x+(i*2-5)*s,at.y-extent,2*s,2*extent),ink);
                }
                GUI.matrix=saved;
            }
            else if(paper)
            {
                MarkerStroke(new Rect(at.x-4*s,at.y-4*s,8*s,8*s),contrast);
                MarkerStroke(new Rect(at.x-3*s,at.y-3*s,6*s,6*s),ink);
            }
            float margin=(edge?30:5)*s;
            float x=Mathf.Clamp(at.x-w/2,margin,Screen.width-w-margin);
            float y=at.y-h/2+(paper?-17*s:edge?0:down?38*s:-Mathf.Max(28*Singleton<Controller>.Instance.cameraZoom,34*s));
            var box=new Rect(Mathf.Round(x),Mathf.Round(Mathf.Clamp(y,margin,Screen.height-h-margin)),w,h);
            float step=box.y<middle.y?h:-h;
            for(int i=0;i<count;i++)
            {
                bool overlap=false;
                for(int j=0;j<count;j++)if(nameBounds[j].Overlaps(box)){overlap=true;break;}
                if(!overlap || box.y+step<0 || box.y+step+h>Screen.height)break;
                box.y+=step;
            }
            nameBounds[count]=box;
            var shadow=box;shadow.x+=s;shadow.y+=s;
            GUI.color=contrast;GUI.Label(shadow,trackerText,trackerLabel);
            GUI.color=ink;GUI.Label(box,trackerText,trackerLabel);
        }
    }
}
