#nullable disable
using System;
using UnityEngine;
namespace DarkwoodTogether
{
    // Each frame contains its starting sample and step so loss cannot corrupt later frames.
    internal static class Speech
    {
        public const int Rate=16000, Count=640, Size=3+Count/2;
        static readonly int[] Step={
            7,8,9,10,11,12,13,14,16,17,19,21,23,25,28,31,34,37,41,45,50,55,60,66,73,80,
            88,97,107,118,130,143,157,173,190,209,230,253,279,307,337,371,408,449,494,544,
            598,658,724,796,876,963,1060,1166,1282,1411,1552,1707,1878,2066,2272,2499,2749,
            3024,3327,3660,4026,4428,4871,5358,5894,6484,7132,7845,8630,9493,10442,11487,12635,
            13899,15289,16818,18500,20350,22385,24623,27086,29794,32767};
        static readonly int[] Change={-1,-1,-1,-1,2,4,6,8};
        static int Unpack(int value,ref int index,int code)
        {
            int step=Step[index];
            int difference=(step>>3)+((code&1)!=0?step>>2:0)+((code&2)!=0?step>>1:0)+((code&4)!=0?step:0);
            index=Math.Max(0,Math.Min(88,index+Change[code&7]));
            return Math.Max(-32768,Math.Min(32767,value+((code&8)!=0?-difference:difference)));
        }
        public static void Encode(float[] samples,byte[] bytes,ref int index)
        {
            int value=(int)(Math.Max(-1f,Math.Min(1f,samples[0]))*32767f);
            bytes[0]=(byte)value;bytes[1]=(byte)(value>>8);bytes[2]=(byte)index;
            for(int i=1;i<Count;i++)
            {
                int diff=(int)(Math.Max(-1f,Math.Min(1f,samples[i]))*32767f)-value;
                int step=Step[index],code=diff<0?8:0;diff=Math.Abs(diff);
                if(diff>=step){code|=4;diff-=step;}
                if(diff>=(step>>1)){code|=2;diff-=step>>1;}
                if(diff>=(step>>2))code|=1;
                value=Unpack(value,ref index,code);
                int pos=3+((i-1)>>1);
                if((i&1)==1)bytes[pos]=(byte)code;else bytes[pos]|=(byte)(code<<4);
            }
        }
        public static bool Decode(byte[] bytes,float[] samples)
        {
            if(bytes.Length!=Size || bytes[2]>88)return false;
            int value=(short)(bytes[0]|(bytes[1]<<8)),index=bytes[2];
            samples[0]=value/32768f;
            for(int i=1;i<Count;i++)
            {
                int packed=bytes[3+((i-1)>>1)];
                value=Unpack(value,ref index,(i&1)==1?packed&15:packed>>4);
                samples[i]=value/32768f;
            }
            return true;
        }
    }

    // Main thread decodes and queues. The mixer only reads a fixed ring.
    public sealed class ProximitySpeaker:MonoBehaviour
    {
        readonly object sync=new object();
        const int Capacity=Speech.Count*12;
        readonly float[] ring=new float[Capacity];
        // One packet per speaker. Keep the spatial and radio samples aligned.
        readonly float[] radioBand=new float[Capacity];
        readonly RadioVoice receiver=new RadioVoice();
        readonly float[] pcm=new float[Speech.Count];
        int head,length;bool streaming;
        float fraction,rate=1,nowL,nowR;
        int reserve=2,stalls,trimmed;
        float lastPut,stableSince,jitter,firstQueued;
        volatile float goalL,goalR,goalTone=1f;
        float tone=1f,filtered;
        public void Setup(int sampleRate){rate=Speech.Rate/(float)Math.Max(8000,sampleRate);}
        public void Mix(float gain,float pan,float cutoff)
        {
            goalL=gain*(float)Math.Sqrt(.5f*(1-pan));
            goalR=gain*(float)Math.Sqrt(.5f*(1+pan));
            goalTone=1f-(float)Math.Exp(-2*Math.PI*cutoff*rate/Speech.Rate);
        }
        public void Put(byte[] frame,bool radio,int gap,float now)
        {
            if(!Speech.Decode(frame,pcm))return;
            lock(sync)
            {
                // A 160 ms burst used to discard nearly the entire queue.
                // Grow the startup reserve after an underrun or a late burst,
                // and shed it slowly when the route settles.
                float arrival=now-lastPut;
                if(lastPut>0 && gap==0 && arrival<.45f)
                {
                    float variation=Math.Abs(arrival-Speech.Count/(float)Speech.Rate);
                    jitter+=(variation-jitter)*.085f;
                    int need=Math.Min(6,2+(int)(jitter*65));
                    if(arrival>.105f)need=Math.Max(need,Math.Min(6,(int)(arrival*25)+1));
                    if(need>reserve){reserve=need;stableSince=now;}
                    else if(now-stableSince>6f && reserve>need){reserve--;stableSince=now;}
                }
                if(lastPut==0)stableSince=now;
                if(length==0)firstQueued=now;
                lastPut=now;
                int extra=length+Speech.Count-Capacity;
                if(extra>0)
                {
                    trimmed+=extra;
                    head=(head+extra)%Capacity;length-=extra;fraction=0;
                }
                int tail=(head+length)%ring.Length;
                if(gap!=0)
                {
                    // Join the waveforms at a lost packet without playing
                    // someone else's syllable twice. Both layers fade together.
                    int ramp=Math.Min(48,length);
                    for(int i=0;i<ramp;i++)
                    {
                        int end=(tail+Capacity-1-i)%Capacity;
                        ring[end]*=i/(float)ramp;radioBand[end]*=i/(float)ramp;
                    }
                    for(int i=0;i<48;i++)pcm[i]*=i/48f;
                }
                receiver.Render(pcm,radio,radioBand,tail);
                int copy=Math.Min(ring.Length-tail,pcm.Length);
                Array.Copy(pcm,0,ring,tail,copy);
                if(copy<pcm.Length)Array.Copy(pcm,copy,ring,0,pcm.Length-copy);
                length+=pcm.Length;
                if(length>=Speech.Count*reserve)streaming=true;
            }
        }
        internal void PlayTail(float now)
        {
            lock(sync)
            {
                if(length>=3 && now-firstQueued>.16f)streaming=true;
                // Far listeners stop receiving packets entirely on radio off.
                // Allow for jitter before closing the receiver on that path.
                if(!receiver.Keyed || now-lastPut<Math.Max(.28f,.12f+6*jitter) ||
                   length>Capacity-Speech.Count)return;
                int tail=(head+length)%Capacity;
                receiver.Release(radioBand,tail);
                int n=Math.Min(Capacity-tail,Speech.Count);
                Array.Clear(ring,tail,n);
                if(n<Speech.Count)Array.Clear(ring,0,Speech.Count-n);
                length+=Speech.Count;
                streaming=true;
            }
        }
        internal void Report(out int stops,out int skippedMs,out int queuedMs)
        {
            lock(sync)
            {
                stops=stalls;skippedMs=trimmed*1000/Speech.Rate;queuedMs=length*1000/Speech.Rate;
                stalls=trimmed=0;
            }
        }
        static float Limit(float v)=>v>1?1:v< -1?-1:v;
        internal void MuteRadio()
        {
            lock(sync)
            {
                Array.Clear(radioBand,0,radioBand.Length);
                receiver.Clear();
            }
        }
        public void Clear()
        {
            lock(sync)
            {
                length=head=0;streaming=false;fraction=0;
                reserve=2;stableSince=lastPut=firstQueued=jitter=0;
                goalL=goalR=nowL=nowR=0;
                filtered=0;tone=goalTone=1;
                Array.Clear(ring,0,ring.Length);Array.Clear(radioBand,0,radioBand.Length);receiver.Clear();
            }
        }
        void OnAudioFilterRead(float[] data,int channels)
        {
            Array.Clear(data,0,data.Length);
            if(channels<=0)return;
            lock(sync)
            {
                if(!streaming)return;
                float drift=length/(float)Speech.Count-reserve;
                float step=rate*(1f+Math.Max(-.018f,Math.Min(.028f,.008f*drift)));
                for(int i=0;i<data.Length;i+=channels)
                {
                    if(length<3)
                    {
                        if(lastPut>0){stalls++;reserve=Math.Min(6,reserve+1);stableSince=lastPut;}
                        streaming=false;length=0;nowL=nowR=fraction=0;break;
                    }
                    int idx=head+1==ring.Length?0:head+1;
                    float x=ring[head]+fraction*(ring[idx]-ring[head]);
                    tone+=(goalTone-tone)*.004f;
                    filtered+=tone*(x-filtered);
                    x=filtered;
                    nowL+=(goalL-nowL)*.012f;nowR+=(goalR-nowR)*.012f;
                    float r=radioBand[head]+fraction*(radioBand[idx]-radioBand[head]);
                    // A short fade only at an actual buffer edge avoids a click
                    // when speech stalls mid-wave. Never loop a previous word.
                    if(length<64){float fade=length/64f;x*=fade;r*=fade;}
                    if(channels==1)data[i]=Limit((x*(nowL+nowR)+r*2)*.7071f);
                    else{data[i]=Limit(x*nowL+r);data[i+1]=Limit(x*nowR+r);}
                    fraction+=step;
                    while(fraction>=1f){fraction-=1;head=idx;idx=head+1==ring.Length?0:head+1;length--;}
                }
            }
        }
    }
}
