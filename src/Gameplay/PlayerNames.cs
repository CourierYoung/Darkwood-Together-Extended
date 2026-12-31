// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.Collections.Generic;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter
{
    public sealed partial class DarkwoodRemotePlayers
    {
        internal const byte JustHurt=64;
        internal struct PeerView
        {
            internal int Id;
            internal Transform Visual;
            internal Vector3 Feet;
            internal Quaternion Facing;
            internal bool Down,Hurt;
        }

        // Read accepted poses only. A local visual can trail the last position received.
        internal void CollectPeers(List<PeerView> peers, int self, float maxAge)
        {
            peers.Clear();
            foreach (var entry in avatars)
            {
                if (entry.Key == self || !TryObserve(entry.Key, out var visual, out var flags, out var age)
                    || age > maxAge) continue;
                var feet = entry.Value.Target;
                if (!(feet.sqrMagnitude < float.PositiveInfinity)) continue;
                peers.Add(new PeerView { Id = entry.Key, Visual = visual, Feet = feet, Facing = entry.Value.Rotation,
                    Down = (flags & PlayerPoseFlags.Downed) != 0, Hurt = (flags & JustHurt) != 0 });
            }
        }
    }
}

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        sealed class Overhead
        {
            public tk2dTextMesh Text, Shadow;
            public string Value;
            public int Frame;
            public float HalfWidth;
            public Rect Bounds;
            public void Visible(bool show)
            {
                if (Text && Text.gameObject.activeSelf != show) Text.gameObject.SetActive(show);
                if (Shadow && Shadow.gameObject.activeSelf != show) Shadow.gameObject.SetActive(show);
            }
        }
        static readonly List<DarkwoodRemotePlayers.PeerView> visiblePeers = new(8);
        static readonly Dictionary<int,Overhead> captions = new();
        static readonly Dictionary<int,string> nicknames = new();
        static readonly List<int> expiredNames = new();
        static bool namesDirty = true;
        static BepInEx.Configuration.ConfigEntry<bool> fullView;
        static float retryNames;

        static void ClearNames()
        {
            captions.Clear();
            visiblePeers.Clear();
            namesDirty = true;
            retryNames = 0;
            fullView = null;
            trackTeammates=null;
        }

        static bool FullPlayerView()
        {
            // Personal is optional and owned locally. Never create or change its settings.
            if (fullView == null &&
                BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("local.darkwood.personal",out var plugin) &&
                plugin.Instance && plugin.Instance.isActiveAndEnabled)
                plugin.Instance.Config.TryGetEntry<bool>("Options","FullVisibility",out fullView);
            return fullView?.Value == true;
        }

        // The room directory is independent of whether a mic is present or transmitting.
        static void RefreshNames()
        {
            nicknames.Clear();
            foreach (var pair in radioNames)
            {
                string text = pair.Value;
                foreach (var other in radioNames)
                    if (pair.Key != other.Key && string.Equals(other.Value,text,StringComparison.OrdinalIgnoreCase))
                    {
                        text += " #" + pair.Key;
                        break;
                    }
                nicknames[pair.Key] = text;
            }
            expiredNames.Clear();
            foreach (var entry in captions)
                if (!nicknames.ContainsKey(entry.Key))
                {
                    var label = entry.Value;
                    label.Visible(false);
                    if (label.Text) UnityEngine.Object.Destroy(label.Text.gameObject);
                    if (label.Shadow) UnityEngine.Object.Destroy(label.Shadow.gameObject);
                    expiredNames.Add(entry.Key);
                }
            foreach (var id in expiredNames) captions.Remove(id);
            namesDirty = false;
        }

        static void NameText(ref tk2dTextMesh mesh, string label, bool shadow, float scale)
        {
            if (!mesh)
            {
                mesh = NativeControls.Label(displayRoot.transform,shadow ? "PlayerNameShadow" : "PlayerName",
                    0,0,"",TextAnchor.MiddleCenter,shadow ? new Color(.025f,.02f,.01f,.9f) : new Color(.94f,.9f,.76f));
                if (shadow && mesh.GetComponent<Renderer>() is Renderer renderer) renderer.sortingOrder--;
            }
            if(mesh.text!=label)NativeControls.SelectFont(mesh,label,false);
            mesh.text = label;
            float size = 1.23f * scale;
            mesh.scale = new Vector3(size,size,1);
            mesh.ForceBuild();
        }

        static void DrawNames(float scale)
        {
            if (Now < retryNames) return;
            try { PositionNames(scale); }
            catch (Exception e)
            {
                // A bad nickname or unavailable font must never take the rescue HUD down.
                retryNames = Now + 3f;
                foreach (var line in captions.Values) line.Visible(false);
                Warning("Player names",e);
            }
        }

        static void PositionNames(float scale)
        {
            if (namesDirty) RefreshNames();
            int frame = Time.frameCount;
            var player = Player.Instance;
            var controls = Singleton<Controller>.Instance;
            if (ControlGuide.ShowNames.Value && Underway && !InLobby && controls && Singleton<CamMain>.Instance && !Tracking() &&
                !controls.playingCutscene && !player.inMenu() && !player.inShop && !DarkwoodDownedPatch.AllDowned)
            {
                Game.Players.RemotePlayers.CollectPeers(visiblePeers,Game.LocalPeerId,1.2f);
                string area = Hosting && visiblePeers.Count > 0 ? AreaKey() : null;
                bool full = visiblePeers.Count > 0 && FullPlayerView();
                foreach (var peer in visiblePeers)
                {
                    if (!nicknames.TryGetValue(peer.Id,out var label) ||
                        (area != null && !HasReport(peer.Id,area,false))) continue;
                    var point = Core.worldToUIPos(peer.Visual.position,true);
                    if (point.x < 0 || point.x > Screen.width || point.z < 0 || point.z > Screen.height ||
                        (!full && !player.isInSight(peer.Visual,true))) continue;
                    if (!captions.TryGetValue(peer.Id,out var line))
                        captions.Add(peer.Id,line = new Overhead());
                    if (line.Value != label || !line.Text || !line.Shadow)
                    {
                        NameText(ref line.Shadow,label,true,scale);
                        NameText(ref line.Text,label,false,scale);
                        line.HalfWidth = line.Text.GetEstimatedMeshBoundsForString(label).size.x * .5f + 3*scale;
                        line.Value = label;
                    }
                    float w = line.HalfWidth, h = 11*scale;
                    float x = Mathf.Round(Mathf.Clamp(point.x,w,Screen.width-w));
                    float z = point.z + Mathf.Max(28*controls.cameraZoom,34*scale);
                    if (peer.Down) z = point.z - 37*scale; // Reserve the space above for the rescue prompt.
                    z = Mathf.Clamp(z,h,Screen.height-h);
                    float step = z + h*2 < Screen.height-h && !peer.Down ? 2*h : -2*h;
                    for (int i = 0; i < visiblePeers.Count; i++)
                    {
                        line.Bounds = new Rect(x-w,z-h,2*w,2*h);
                        bool overlap = false;
                        foreach (var other in captions.Values)
                            if (other.Frame == frame && line.Bounds.Overlaps(other.Bounds)) { overlap = true; break; }
                        if (!overlap || z+step < h || z+step > Screen.height-h) break;
                        z += step;
                    }
                    z = Mathf.Round(z);
                    float offset = Mathf.Max(1,Mathf.Round(scale));
                    line.Text.transform.localPosition = new Vector3(x,0,z);
                    line.Shadow.transform.localPosition = new Vector3(x+offset,0,z-offset);
                    line.Frame = frame;
                }
            }
            foreach (var label in captions.Values) label.Visible(label.Frame == frame);
        }
    }
}
