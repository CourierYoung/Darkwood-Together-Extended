// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System.Collections.Generic;
using DarkwoodMultiplayerFramework.Protocol;
using HarmonyLib;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter
{
    public sealed partial class DarkwoodAdapterRuntime
    {
        // The one-argument native openClose is the normal click. Running into a
        // door calls the two-argument overload, which used to bypass that hook.
        private bool ResolveDoor(int peer,Door door,Vector3 actor,ActionRequestMessage request)
        {
            if(!door.body || door.destroyed || !door.isActiveAndEnabled)return false;
            var delta=actor-door.body.position;
            if(!(delta.x*delta.x+delta.z*delta.z<=180f*180f))return false;
            int intent=ReplicationProtocolCodec.DecodeInteract(request.Payload).ValueA;
            if(intent<0 || intent>3)return false;
            bool wantOpen=intent==0?!door.opened:intent!=2;
            if(door.opened==wantOpen)return true;
            if(door.barricaded || (wantOpen && (door.blocked ||
                (door.TryGetComponent<Locked>(out var key) && key.locked) ||
                (door.TryGetComponent<Padlock>(out var pad) && pad.locked))))return false;
            var opener=Combat.GetAttackAnchor(peer,actor).transform;
            if(intent==3)
            {
                if(!door.canBeOpenedByRunningInto)return false;
                door.openClose(opener,Traverse.Create(door).Field<int>("thumpForce").Value);
            }
            else door.openClose(opener);
            return true;
        }

        // Guest contact is an intent. Compute the lever arm, side, and force at the
        // host's actual leaf. Never accept a client transform for a hinged door.
        static void PressDoor(Door door,PlayerPoseMessage pose)
        {
            if(!door || !door.opened || door.destroyed || door.barricaded || door.blocked ||
               !door.body || !door.body.gameObject.activeInHierarchy || (pose.Flags&3)==0 ||
               !door.body.TryGetComponent<Rigidbody>(out var rb) || rb.isKinematic)return;
            var shape=door.body.GetComponentInChildren<Collider>();
            if(!shape || !shape.enabled || shape.isTrigger || shape.attachedRigidbody!=rb)return;
            var at=new Vector3(pose.X,shape.bounds.center.y,pose.Z);
            var point=shape.ClosestPoint(at);
            var toward=point-at;
            toward.y=0;
            if(!(toward.sqrMagnitude>.01f && toward.sqrMagnitude<=52f*52f))return;
            var n=toward.normalized;
            float limit=(pose.Flags&2)!=0?112f:70f;
            float speed=Vector3.Dot(rb.GetPointVelocity(point),n);
            if(speed>=limit)return;
            rb.AddForceAtPosition(n*(Mathf.Min(limit-speed,limit)*rb.mass*.45f),point,ForceMode.Impulse);
        }
    }
}

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        static void LastFurnitureContact(Player __instance,Collision __0)
        {
            if(!Visiting || !Playing || __instance!=Player.Instance || __0==null ||
               !__0.rigidbody || __0.rigidbody.isKinematic || !__0.rigidbody.TryGetComponent<Item>(out var item) ||
               !DarkwoodMultiplayerFramework.DarkwoodAdapter.DarkwoodAdapterRuntime.IsFurniture(item))return;
            Game.RememberContact(item);
        }
        static bool GuestRunsIntoDoor(Door __instance,Transform __0)
        {
            if(!Visiting || !Playing || !__0 || __0.GetComponent<Player>()!=Player.Instance ||
               World(Game).ApplyingRemote || !Game.TryRequestDoorToggle(__instance,true))return true;
            Singleton<CamMain>.Instance?.shake(.25f,6f);
            Player.Instance.vibrateJoystick(.2f,.4f);
            return false;
        }

        sealed class Leaf
        {
            internal Door Door;
            internal Rigidbody Body;
            internal Vector3 Position;
            internal Quaternion Rotation;
            internal RigidbodyConstraints OpenConstraints;
            internal bool OpenKinematic;
        }
        static readonly Dictionary<Door,Leaf> managedLeaves=new Dictionary<Door,Leaf>();
        static readonly List<Leaf> movingLeaves=new List<Leaf>();
        static void StopLeaf(Rigidbody rb)
        {
            if(rb.isKinematic)return;
            rb.velocity=rb.angularVelocity=Vector3.zero;
            rb.isKinematic=true;
        }
        internal static void ApplyLeaf(Door door,Vector3 p,Quaternion q,byte flags,bool immediate)
        {
            if(!Game || !Game.IsClient || !door.body.TryGetComponent<Rigidbody>(out var rb))
            {
                door.body.SetPositionAndRotation(p,q);
                return;
            }
            bool open=(flags&1)!=0;
            bool intact=(flags&4)==0 && (flags&16)!=0;
            if(!managedLeaves.TryGetValue(door,out var leaf) || leaf.Body!=rb)
            {
                if(leaf!=null)movingLeaves.Remove(leaf);
                managedLeaves[door]=leaf=new Leaf{Door=door,Body=rb,
                    OpenConstraints=door.opened?rb.constraints:(RigidbodyConstraints)52,
                    OpenKinematic=door.opened && rb.isKinematic};
            }
            // The replication layer already rejects older revisions. Never replay
            // openClose here: it uses the observer's position and adds local torque.
            if(!immediate && intact && door.opened!=open && door.gameObject.activeInHierarchy)
            {
                string sound=open?door.openSound:door.closeSound;
                try { if(!string.IsNullOrEmpty(sound))AudioController.Play(sound,door.body); }
                catch(System.Exception e){Warning("Door sound",e);}
            }
            StopLeaf(rb);
            leaf.Position=p;
            leaf.Rotation=q;
            if(immediate || !open || !intact || !rb.gameObject.activeInHierarchy ||
                (p-rb.position).sqrMagnitude>160f*160f || Quaternion.Angle(q,rb.rotation)>120f)
            {
                movingLeaves.Remove(leaf);
                rb.position=p;
                rb.rotation=q;
                door.body.SetPositionAndRotation(p,q);
            }
            else if(!movingLeaves.Contains(leaf))movingLeaves.Add(leaf);
        }

        internal static void MoveLeaves()
        {
            if(movingLeaves.Count==0 || !Visiting || !Playing || Core.Paused)return;
            float fraction=1f-Mathf.Exp(-30f*Time.fixedDeltaTime);
            for(int i=movingLeaves.Count-1;i>=0;--i)
            {
                var leaf=movingLeaves[i];
                var rb=leaf.Body;
                if(!rb || !leaf.Door || !rb.gameObject.activeInHierarchy || leaf.Door.destroyed)
                {movingLeaves.RemoveAt(i);continue;}
                StopLeaf(rb);
                bool done=(rb.position-leaf.Position).sqrMagnitude<.0025f &&
                          Quaternion.Angle(rb.rotation,leaf.Rotation)<.12f;
                var rotation=done?leaf.Rotation:Quaternion.Slerp(rb.rotation,leaf.Rotation,fraction);
                var position=done?leaf.Position:Vector3.Lerp(rb.position,leaf.Position,fraction);
                if(!done && rb.TryGetComponent<HingeJoint>(out var hinge) && !hinge.connectedBody)
                {
                    // Follow the arc around the pivot so the inner edge cannot slide
                    // across the wall when the next pose is a large swing away.
                    var pivot=hinge.connectedAnchor;
                    var oldOffset=Quaternion.Inverse(rb.rotation)*(rb.position-pivot);
                    var newOffset=Quaternion.Inverse(leaf.Rotation)*(leaf.Position-pivot);
                    if((oldOffset-newOffset).sqrMagnitude<4f)
                        position=pivot+rotation*Vector3.Lerp(oldOffset,newOffset,fraction);
                }
                rb.MoveRotation(rotation);
                rb.MovePosition(position);
                if(done)movingLeaves.RemoveAt(i);
            }
        }
        static void ReleaseLeaves()
        {
            movingLeaves.Clear();
            foreach(var leaf in managedLeaves.Values)
                if(leaf.Door && leaf.Body && !leaf.Door.destroyed)
                {
                    leaf.Body.constraints=leaf.Door.opened?leaf.OpenConstraints:RigidbodyConstraints.FreezeAll;
                    leaf.Body.isKinematic=!leaf.Door.opened || leaf.OpenKinematic;
                }
            managedLeaves.Clear();
        }
    }
}
