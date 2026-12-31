// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System.Collections.Generic;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

public sealed partial class DarkwoodAdapterRuntime
{
    private Item localDrag;
    private EntityId localDragId;
    private Item releasedFurniture;
    private Item quickPush;
    private float quickPushUntil;
    private float releasedAt, lastTouch, nextDenied;
    private Door touchedLeaf;
    private EntityId leafId;
    private readonly Dictionary<int,(Item Item,float Seen)> guestDrags=new();
    private readonly Dictionary<int,uint> pushSequences=new();
    private readonly Dictionary<int,float> nextPushReply=new();
    private readonly Dictionary<int,float> nextDoorPress=new();
    private readonly Collider[] scenery=new Collider[64];

    internal void ForgetPush(int peer)
    {
        guestDrags.Remove(peer);
        pushSequences.Remove(peer);
        nextPushReply.Remove(peer);
        nextDoorPress.Remove(peer);
    }
    internal void ClearPushes()
    {
        guestDrags.Clear();
        pushSequences.Clear();
        nextPushReply.Clear();
        nextDoorPress.Clear();
        localDrag=releasedFurniture=quickPush=null;
        touchedLeaf=null;
        releasedAt=nextDenied=lastTouch=quickPushUntil=0;
    }
    internal void RememberContact(Item item)
    {
        // A short bump can both start and end inside one network interval.
        if(localDrag || !item || item.destroyed || !item.isActiveAndEnabled || item==releasedFurniture &&
            Time.unscaledTime-releasedAt<.3f)return;
        quickPush=item;
        quickPushUntil=Time.unscaledTime+.16f;
    }
    internal static bool IsFurniture(Item item)
    {
        if(!item)return false;
        if(item.draggable)return true;
        if(item.rigidBodyPresetType==RigidBodyPresetType.frozen)return false;
        if(item.rigidBodyPresetType==RigidBodyPresetType.none && item.gameObject.layer!=14)return false;
        return item.TryGetComponent<Rigidbody>(out var rb) && !rb.isKinematic &&
            rb.constraints!=RigidbodyConstraints.FreezeAll && !item.GetComponent<DoorBody>() &&
            !item.GetComponent<Feeder>() && !item.GetComponent<Door>() && !item.GetComponent<Window>();
    }

    // Player.OnCollisionEnter/Exit maintains these actual contacts, including the
    // leaf of a door. Merely being near an object must not take ownership of it.
    static Item Pushing(Player player,out Door opening)
    {
        opening=null;
        if(player.touchingColliders==null || player.noClipMode)return null;
        var at=player.transform.position;
        foreach(var shape in player.touchingColliders)
        {
            if(!shape || !shape.enabled || shape.isTrigger || !shape.gameObject.activeInHierarchy)continue;
            if(shape.bounds.SqrDistance(at)>52f*52f)continue;
            var rb=shape.attachedRigidbody;
            if(!rb)continue;
            if(rb.TryGetComponent<DoorBody>(out var leaf) && leaf.door && leaf.door.opened)
            {
                if(player.walking || player.running)opening=leaf.door;
                continue;
            }
            if(rb.isKinematic || rb.constraints==RigidbodyConstraints.FreezeAll ||
               !rb.TryGetComponent<Item>(out var item) || !IsFurniture(item) || item.destroyed)continue;
            if(rb.velocity.sqrMagnitude>.0025f || rb.angularVelocity.sqrMagnitude>.0001f ||
               ((player.walking || player.running) && !rb.IsSleeping()))return item;
        }
        return null;
    }
    private DraggedItemPose? CaptureDrag(Player player)
    {
        if(!player || DarkwoodDownedPatch.LocalDowned || DarkwoodTogether.Fix.ChapterConcealed)
        {
            localDrag=null;
            return null;
        }
        float now=Time.unscaledTime;
        Door opening=null;
        var current=player.itemBeingDragged;
        bool held=current && current.beingDragged && current.draggable;
        if(!held)current=now>=nextDenied?Pushing(player,out opening):null;
        if(!current && !opening && !localDrag && quickPush && now<quickPushUntil && now>=nextDenied &&
           (player.transform.position-quickPush.transform.position).sqrMagnitude<=160f*160f)current=quickPush;
        quickPush=null;
        if(current)lastTouch=now;
        else if(localDrag && now-lastTouch<.12f && !opening)current=localDrag;
        if(localDrag && current!=localDrag)
        {
            // Send a final pose even if the next simulation step starts another push.
            var released=localDrag;
            localDrag=null;
            releasedAt=now;
            releasedFurniture=released;
            return PackFurniture(released,true);
        }
        if(!current)
        {
            if(!opening)return null;
            if(touchedLeaf!=opening || !replication.TryGetComponent(leafId,out var old) || old!=opening)
            {
                touchedLeaf=null;
                if(!replication.TryGetId(opening,out leafId))return null;
                touchedLeaf=opening;
            }
            var at=opening.body.position;
            return new DraggedItemPose(leafId.Value,leafId.IsPersistent,at.x,at.z,0,false);
        }
        if(current!=localDrag)
        {
            if(!replication.TryGetId(current,out localDragId))
            {
                log?.LogWarning($"[Furniture] No replicated object for {current.name}");
                nextDenied=now+1f;
                return null;
            }
            localDrag=current;
            log?.LogInfo($"[Furniture] local {(held?"drag":"push")} {current.name} at {current.transform.position}");
        }
        return PackFurniture(current,false);
    }
    private DraggedItemPose? PackFurniture(Item item,bool release)
    {
        if(!item || item.destroyed || !item.gameObject.activeInHierarchy ||
            !replication.TryGetItem(localDragId,out var bound) || bound!=item)
        {localDrag=null;return null;}
        var t=item.transform;
        return new DraggedItemPose(localDragId.Value,localDragId.IsPersistent,t.position.x,t.position.z,
            Mathf.Repeat(t.eulerAngles.y,360f),release);
    }

    // StateB retains the existing convention: 0 free, 1 host, peer+1 guest.
    internal int DragHolder(Item item)
    {
        if(!IsHost || !item)return 0;
        if(item.beingDragged)return 1;
        foreach(var pair in guestDrags)
            if(pair.Value.Item==item && Time.unscaledTime-pair.Value.Seen<=1.5f)return pair.Key+1;
        return 0;
    }
    internal bool AcceptFurniturePose(Item item,int owner,bool immediate)
    {
        if(!immediate && !item.destroyed && owner==LocalPeerId+1 &&
           (item==localDrag || item.beingDragged ||
            (item==releasedFurniture && Time.unscaledTime-releasedAt<1.5f)))return false;
        if(item==localDrag)
        {
            localDrag=null;
            if(item.beingDragged)item.stopDragging(force:true);
            nextDenied=Time.unscaledTime+.15f;
        }
        if(item==releasedFurniture)releasedFurniture=null;
        return !item.beingDragged;
    }
    private void PushDenied(int peer,EntityId id,Item item,string reason)
    {
        if(guestDrags.TryGetValue(peer,out var entry) && entry.Item==item)guestDrags.Remove(peer);
        float now=Time.unscaledTime;
        if(nextPushReply.TryGetValue(peer,out var until) && now<until)return;
        nextPushReply[peer]=now+.15f;
        // A rejected pose may have left the host unchanged. Send it anyway so
        // the guest cannot keep a different collider after dropping the hinge.
        BroadcastStateNow(id);
        log?.LogInfo($"[Furniture] corrected peer={peer} item={item.name} reason={reason} at {item.transform.position}");
    }
    private void ApplyGuestDrag(int peer,PlayerPoseMessage pose,byte flags)
    {
        if(pushSequences.TryGetValue(peer,out uint last) && unchecked((int)(pose.Sequence-last))<=0)return;
        pushSequences[peer]=pose.Sequence;
        if(!pose.Drag.HasValue || (flags&(PlayerPoseFlags.Downed|DarkwoodRemotePlayers.InChapterIntro))!=0)
        {guestDrags.Remove(peer);return;}
        var drag=pose.Drag.Value;
        var id=new EntityId(drag.Entity,drag.Persistent);
        if(!replication.TryGetComponent(id,out var component) || !component)return;
        if(component is Door door)
        {
            guestDrags.Remove(peer);
            if(drag.Released || (nextDoorPress.TryGetValue(peer,out var due) && Time.unscaledTime<due))return;
            nextDoorPress[peer]=Time.unscaledTime+.055f;
            PressDoor(door,pose);
            return;
        }
        if(!(component is Item item) || !IsFurniture(item) || item.destroyed || !item.isActiveAndEnabled)return;
        int owner=DragHolder(item);
        if((owner!=0 && owner!=peer+1) || (drag.Released && owner!=peer+1))
        {PushDenied(peer,id,item,"occupied");return;}
        var t=item.transform;
        var p=t.position;
        if(!drag.InReach(pose.X,pose.Z,p.x,p.z))
        {PushDenied(peer,id,item,"range");return;}
        var target=new Vector3(drag.X,p.y,drag.Z);
        var rotation=Quaternion.AngleAxis(Mathf.DeltaAngle(t.eulerAngles.y,drag.Yaw),Vector3.up)*t.rotation;
        if(!ClearFurniturePath(item,p,t.rotation,target,rotation))
        {PushDenied(peer,id,item,"blocked");return;}
        if(drag.Released)guestDrags.Remove(peer);
        else guestDrags[peer]=(item,Time.unscaledTime);
        DarkwoodEntityStateAdapter.MoveFurniture(item,target,rotation);
        if(owner==0 || drag.Released)
            log?.LogInfo($"[Furniture] peer={peer} {(drag.Released?"released":"moving")} {item.name} at {target}");
    }

    // Check the full width and the rotating ends of a cabinet between samples.
    // Existing shallow contact can get smaller, never deeper. Floor contact is vertical.
    private bool ClearFurniturePath(Item item,Vector3 from,Quaternion start,Vector3 to,Quaternion end)
    {
        var delta=to-from;
        float turn=Quaternion.Angle(start,end);
        if(delta.sqrMagnitude<.0001f && turn<.01f)return true;
        if(!item.TryGetComponent<Rigidbody>(out var rb))return false;
        if(!item.TryGetComponent<BoxCollider>(out var box) || box.isTrigger || !box.enabled)
            return delta.sqrMagnitude<.0001f || !rb.SweepTest(delta.normalized,out _,delta.magnitude,QueryTriggerInteraction.Ignore);
        var scale=box.transform.lossyScale;
        var center=Vector3.Scale(box.center,scale);
        var size=Vector3.Scale(box.size,scale)*.5f;
        var extents=new Vector3(Mathf.Abs(size.x),Mathf.Abs(size.y),Mathf.Abs(size.z));
        float travel=delta.magnitude+(extents.magnitude+center.magnitude)*turn*Mathf.Deg2Rad;
        int steps=Mathf.Clamp(Mathf.CeilToInt(travel/6f),1,64);
        for(int k=1;k<=steps;k++)
        {
            float amount=k/(float)steps;
            var pos=Vector3.Lerp(from,to,amount);
            var rot=Quaternion.Slerp(start,end,amount);
            int count=Physics.OverlapBoxNonAlloc(pos+rot*center,extents,scenery,rot,Physics.DefaultRaycastLayers,QueryTriggerInteraction.Ignore);
            if(count==scenery.Length)return false;
            for(int i=0;i<count;i++)
            {
                var other=scenery[i];
                if(!other || other.attachedRigidbody==rb || other.transform.IsChildOf(item.transform) ||
                   Physics.GetIgnoreLayerCollision(box.gameObject.layer,other.gameObject.layer) ||
                   Physics.GetIgnoreCollision(box,other) || other.GetComponentInParent<CharBase>())continue;
                var o=other.transform;
                if(!Physics.ComputePenetration(box,pos,rot,other,o.position,o.rotation,out var normal,out var depth) ||
                    Mathf.Abs(normal.y)>.85f || depth<.12f)continue;
                if(!Physics.ComputePenetration(box,from,start,other,o.position,o.rotation,out _,out var before) ||
                    depth>before+.12f)return false;
            }
        }
        return true;
    }
}
