// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;

namespace DarkwoodTogether;

// Receiver DSP at the speech decoder's fixed sample rate. No extra stream
// and no recording: all state is per listener and per remote speaker.
internal sealed class RadioVoice
{
    private sealed class Filter
    {
        private readonly float b0, b1, b2, a1, a2;
        private float z1, z2;
        internal Filter(double frequency, bool highPass, double q)
        {
            double k = Math.Tan(Math.PI * frequency / Speech.Rate);
            double norm = 1 / (1 + k / q + k * k);
            b0 = (float)((highPass ? 1 : k * k) * norm);
            b1 = (highPass ? -2 : 2) * b0;
            b2 = b0;
            a1 = (float)(2 * (k * k - 1) * norm);
            a2 = (float)((1 - k / q + k * k) * norm);
        }
        internal float Step(float x)
        {
            float y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            return y;
        }
        internal void Clear() => z1 = z2 = 0;
    }

    private readonly Filter bassCut = new Filter(365, true, .73);
    private readonly Filter cabinet = new Filter(465, true, .78);
    private readonly Filter presence = new Filter(1430, true, .77);
    private readonly Filter trebleCut = new Filter(2820, false, .72);
    private readonly Filter speaker = new Filter(2240, false, 1.26);
    private readonly Filter noiseBand = new Filter(3050, false, .82);
    private readonly float[] delay = new float[Speech.Rate * 19 / 1000];
    private int cursor;
    private uint noise = 2391;
    private bool keyed;
    private float level, burst, hiss, previous, opening, click1, click2;
    internal bool Keyed => keyed;

    private float Static()
    {
        noise = unchecked(noise * 1664525u + 1013904223u);
        float white = (noise >> 9) * (1f / 4194304f) - 1f;
        hiss += .45f * (white - previous - hiss);
        previous = white;
        return noiseBand.Step(hiss);
    }

    // Short, decaying loudspeaker transient. No sampled effect, continuous
    // tone or extra audio packet, even if the other player is far away.
    private float Switch(float impulse)
    {
        float next=impulse + 1.823f*click1 - .931f*click2;
        click2=click1;click1=next;
        if(Math.Abs(click1)+Math.Abs(click2)<1e-14f)click1=click2=0;
        return next;
    }

    internal void Clear()
    {
        keyed = false;
        cursor = 0;
        burst = level = hiss = previous = opening = click1 = click2 = 0;
        Array.Clear(delay, 0, delay.Length);
        bassCut.Clear(); cabinet.Clear(); presence.Clear(); trebleCut.Clear(); speaker.Clear(); noiseBand.Clear();
    }

    // A receiver that goes out of range has no subsequent proximity frame.
    // Only the noise tail is synthesized. Clear all delayed voice at the cut.
    internal void Release(float[] destination,int offset)
    {
        Clear();
        float tail=.109f;
        for(int i=0;i<Speech.Count;i++)
        {
            float thump=Switch(i==0 ? -.021f : i==118 ? .009f : 0);
            destination[(offset+i)%destination.Length]=thump+Static()*tail;
            tail*=.994f;
        }
    }

    internal void Render(float[] pcm, bool radio, float[] destination, int offset)
    {
        if (!radio)
        {
            if(keyed)Release(destination,offset);
            else for(int i=0;i<pcm.Length;i++)destination[(offset+i)%destination.Length]=0;
            return;
        }
        bool start=!keyed;
        if (start) { keyed = true; burst = .085f; }
        for (int i = 0; i < pcm.Length; i++)
        {
            float x = bassCut.Step(pcm[i]);
            x = trebleCut.Step(x + .59f * presence.Step(x));
            // Fast attack, slower recovery and a small loudspeaker's soft limit.
            float amplitude = Math.Abs(x);
            level += (amplitude > level ? .018f : .00052f) * (amplitude - level);
            float driven = x * 5.2f / (1 + level * 8.2f);
            float narrow = speaker.Step(cabinet.Step(.68f * driven / (1 + Math.Abs(driven))));
            opening+=.014f*(1-opening);
            float noiseFloor=.0041f/(1+level*14f);
            float received = delay[cursor]*opening + Static()*(noiseFloor+burst);
            if(start)received+=Switch(i==0 ? .018f : 0);
            burst *= .989f;
            delay[cursor] = narrow;
            if (++cursor == delay.Length) cursor = 0;
            destination[(offset + i) % destination.Length] = received;
        }
    }
}
