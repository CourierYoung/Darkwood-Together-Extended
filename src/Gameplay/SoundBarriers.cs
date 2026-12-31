// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using UnityEngine;

namespace DarkwoodTogether;

internal static partial class Fix
{
    // Run on the Unity thread at the listener, never in the audio callback.
    // Stock AudioController tests Default and Static. Some window panes are
    // Furniture, so include that layer only for actual doors and windows.
    const int SoundLayers = (1<<0) | (1<<15) | (1<<14);
    static readonly RaycastHit[] soundHits = new RaycastHit[32];
    static readonly float[] soundDepth = new float[soundHits.Length];
    static readonly float[] soundStrength = new float[soundHits.Length];

    static float MaterialLoss(Collider c)
    {
        if(!c)return 0;
        var door=c.GetComponentInParent<Door>();
        if(door)
        {
            if(door.barricaded)return 1f;
            return door.destroyed || door.opened ? 0f : .72f;
        }
        var window=c.GetComponentInParent<Window>();
        if(window)return window.barricaded ? .87f : .22f;
        if(c.gameObject.layer==14 || c.GetComponentInParent<CharBase>())return 0;
        return 1f;
    }

    static float SoundRay(Vector3 origin, Vector3 direction, float length)
    {
        int count=Physics.RaycastNonAlloc(origin,direction,soundHits,length,SoundLayers,QueryTriggerInteraction.Ignore);
        int n=0;
        for(int i=0;i<count;++i)
        {
            var hit=soundHits[i];
            float strength=MaterialLoss(hit.collider);
            if(strength<=0)continue;
            // Hits arrive unsorted. Wall panels, frames and their overlapping
            // colliders at the same depth are a single physical obstruction.
            int j=n;
            while(j>0 && soundDepth[j-1]>hit.distance)
            {
                soundDepth[j]=soundDepth[j-1];
                soundStrength[j]=soundStrength[j-1];
                --j;
            }
            soundDepth[j]=hit.distance;
            soundStrength[j]=strength;
            ++n;
        }
        float total=0, last=-100, group=0;
        for(int i=0;i<n;++i)
        {
            if(soundDepth[i]-last>42f){total+=group;group=0;}
            group=Mathf.Max(group,soundStrength[i]);
            last=soundDepth[i];
        }
        return Mathf.Min(3f,total+group);
    }

    static float Obstacles(Vector3 listener,Vector3 source)
    {
        // Both positions can carry different sprite rendering heights. Use
        // the same physical plane as the game's character line of sight.
        listener.y=source.y=Core.getYpos(PosType.character,false);
        var dir=source-listener;
        float length=dir.magnitude;
        if(!(length>1f))return 0;
        dir/=length;
        float center=SoundRay(listener,dir,length);
        if(center<=0)return 0;
        // A nearby opening can pass some sound even just off the direct line.
        Vector3 side=new Vector3(-dir.z,0,dir.x)*Mathf.Min(28f,.09f*length);
        float edge=Mathf.Min(SoundRay(listener+side,dir,length),SoundRay(listener-side,dir,length));
        return Mathf.Lerp(center,Mathf.Min(center,edge),.38f);
    }

    static void Muffle(float depth, bool shot, ref float gain, ref float cutoff)
    {
        if(depth<=0)return;
        gain*=Mathf.Exp(-(shot?.55f:.88f)*depth);
        float oneWall=Mathf.Min(cutoff,shot?2000f:1450f);
        cutoff=depth<1f ? cutoff*Mathf.Pow(oneWall/cutoff,depth)
                       : Mathf.Max(460f,oneWall*Mathf.Exp(-.72f*(depth-1f)));
    }
}
