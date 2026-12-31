// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        // One open channel. The only private preference is who gets MY
        // transmission. Never consult it to decide what I hear from others.
        static readonly SortedDictionary<int,string> radioNames=new SortedDictionary<int,string>();
        static readonly HashSet<int> radioOff=new HashSet<int>();
        static readonly HashSet<int> announcedNames=new HashSet<int>();
        static float nextRadioHello, nextRadioList;
        static string CallSign(string name,int id)
        {
            if(string.IsNullOrWhiteSpace(name))return id==0?"Host":"Guest";
            return Friendly(name);
        }
        static void ResetRadio()
        {
            namesDirty=true;
            radioOff.Clear();radioNames.Clear();announcedNames.Clear();
            nextRadioHello=nextRadioList=0;
        }
        static void RadioJoin(int id)
        {
            namesDirty=true;
            radioOff.Remove(id);
            radioNames[id]=id==0?CallSign(Game.ConfiguredPlayerName,0):"Guest";
            nextRadioList=0;
        }
        static void RadioLeft(int id)
        {
            namesDirty=true;
            radioOff.Remove(id);radioNames.Remove(id);announcedNames.Remove(id);
            nextRadioList=0;
        }
        static void RadioContacts()
        {
            if(!Playing || InLobby)return;
            if(Hosting)
            {
                if(Now<nextRadioList)return;
                nextRadioList=Now+5;
                namesDirty=true;
                radioNames[0]=CallSign(Game.ConfiguredPlayerName,0);
                foreach(var id in Connected)
                    if(!radioNames.ContainsKey(id))radioNames[id]="Guest";
                if(Connected.Count==0 || radioNames.Count>MaxChannels+1)return;
                Broadcast(Op.RadioNames,w=>{
                    w.Write((byte)radioNames.Count);
                    foreach(var pair in radioNames){w.Write(pair.Key);w.Write(pair.Value);}
                },true);
            }
            else if(Visiting && Now>=nextRadioHello)
            {
                nextRadioHello=Now+(radioNames.ContainsKey(Game.LocalPeerId)?10f:1.4f);
                Send(0,Op.HelloVoice,w=>w.Write(CallSign(Game.ConfiguredPlayerName,Game.LocalPeerId)));
            }
        }
        static void RadioDirectory(int peer,Op op,BinaryReader f)
        {
            if(op==Op.HelloVoice)
            {
                if(!Hosting || peer<=0 || !Connected.Contains(peer) || announcedNames.Contains(peer))return;
                string name=CallSign(Short(f,32),peer);
                announcedNames.Add(peer);radioNames[peer]=name;nextRadioList=0;namesDirty=true;
                return;
            }
            if(!Visiting || peer!=0 || op!=Op.RadioNames)return;
            int count=Range(f.ReadByte(),1,MaxChannels+1);
            var incoming=new Dictionary<int,string>();
            for(int i=0;i<count;i++)
            {
                int id=f.ReadInt32();
                if(id<0 || incoming.ContainsKey(id))return;
                incoming[id]=CallSign(Short(f,32),id);
            }
            if(!incoming.ContainsKey(0) || !incoming.ContainsKey(Game.LocalPeerId))return;
            namesDirty=true;radioNames.Clear();
            foreach(var pair in incoming)radioNames.Add(pair.Key,pair.Value);
            radioOff.RemoveWhere(id=>!radioNames.ContainsKey(id));
        }
        internal static void RadioRows(CoopMenu menu)
        {
            menu.Note(Fix.Translate("Walkie-talkie"),207,26);
            string Toggle(bool value) => Translate(value ? "On" : "Off");
            if(micAgreed && Playing && !LobbyChat && Player.Instance && Player.Instance.alive)
                menu.Option("RadioSend",(Fix.Translate("Transmit"))+"  ["+ControlGuide.Radio+"]    "+Toggle(transmitting),
                    168,()=>{SwitchTransmit();menu.Draw();},18);
            else menu.Note(Fix.Translate("Transmit unavailable"),168,18);
            menu.Option("RadioReceive",(Fix.Translate("Receive"))+"    "+Toggle(ControlGuide.ReceiveRadio.Value),
                136,()=>{SwitchReceive();menu.Draw();},18);
            menu.Note(Fix.Translate("Who can hear my radio"),102,17);
            int index=0;
            foreach(var pair in radioNames)
            {
                int id=pair.Key;
                if(id==Game.LocalPeerId)continue;
                string tag=id==0?(Fix.Translate("Host")):"#"+id;
                string state=radioOff.Contains(id)?(Fix.Translate("Off")):(Fix.Translate("On"));
                menu.Option("Transmit"+id,pair.Value+"  ("+tag+")    "+state,70-30*index++,()=>{
                    if(!radioNames.ContainsKey(id) || id==Game.LocalPeerId)return;
                    if(!radioOff.Remove(id))radioOff.Add(id);
                    menu.Draw();
                },16);
            }
            if(index==0)menu.Note(Fix.Translate("No other players"),49,17);
            menu.Option("RadioAll",Fix.Translate("Send to everyone"),-151,
                ()=>{radioOff.Clear();menu.Draw();},17);
        }
    }
}
