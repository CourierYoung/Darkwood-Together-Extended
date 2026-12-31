// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.Collections.Generic;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using UnityEngine;

namespace DarkwoodTogether;

internal static partial class Fix
{
    // Keep measuring the actual ordered gameplay path. A short out-of-band
    // echo would hide stalls affecting hits, doors and inventory actions.
    sealed class PingWindow
    {
        public int Count, Worst, Frame, RemoteFrame, Backlog;
        public long Total;
        public float Until=Now+15f;
    }
    static readonly Dictionary<int,PingWindow> pingWindows=new();
    static float lastFrameAt;
    static int probeFramePeak;

    static PingWindow Window(int peer)
    {
        if(!pingWindows.TryGetValue(peer,out var w))pingWindows[peer]=w=new PingWindow();
        return w;
    }

    static void SampleTrip(int peer,int ms,int remoteFrame)
    {
        if(ms<0 || ms>60000)return;
        var w=Window(peer);
        w.Count++;w.Total+=ms;
        w.Worst=Math.Max(w.Worst,ms);
        w.RemoteFrame=Math.Max(w.RemoteFrame,Math.Min(60000,remoteFrame));
    }

    internal static void FinishNetworkFrame()
    {
        if(!Hosting && !Visiting){lastFrameAt=0;return;}
        float now=Now;
        int dt=lastFrameAt==0 ? 0 : Mathf.RoundToInt((now-lastFrameAt)*1000f);
        lastFrameAt=now;
        if(Visiting)
        {
            probeFramePeak=Math.Max(probeFramePeak,dt);
            FinishLink(0,dt,now);
        }
        else foreach(int id in Connected)FinishLink(id,dt,now);
    }

    static void FinishLink(int id,int dt,float now)
    {
        var link=CoopRooms.QueueFor(id);
        if(link==null)return;
        var w=Window(id);
        w.Frame=Math.Max(w.Frame,dt);
        w.Backlog=Math.Max(w.Backlog,link.Bytes);
        // Tick reads incoming messages early. Send newly generated traffic
        // now, including the host's answer to any guest's probe this frame.
        if(link.Frames>0)link.FinishFrame();
        if(now<w.Until)return;
        long mean=w.Count==0 ? -1 : w.Total/w.Count;
        Log.LogInfo($"[Net] {(CoopRooms.IsSteam?"Steam":"LAN")} peer={id} samples={w.Count} gameAvgMs={mean} gamePeakMs={w.Worst} localFramePeakMs={w.Frame} guestFramePeakMs={(id==0?w.Frame:w.RemoteFrame)} peakBytes={w.Backlog}");
        w.Until=now+15f;
        w.Count=w.Worst=w.Frame=w.RemoteFrame=w.Backlog=0;
        w.Total=0;
    }
}
