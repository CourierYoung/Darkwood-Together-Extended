// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using DarkwoodMultiplayerFramework.Protocol;
using UnityEngine;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        // Growth lives under the host's stable world ID and the same player ID as
        // the guest inventory. A transport peer number only lasts for a connection.
        sealed class Growth
        {
            public int Day, Experience, Level, Actual, Points, Pack, Belt, Health, Stamina;
            public int LegacyBench; // Read only when importing pre-shared workbenches.
            public bool UseSkills=true;
            public byte Earned, Pending;
            public readonly List<PlayerSkill.SaveState> Skills=new List<PlayerSkill.SaveState>();
            public readonly List<string> Visited=new List<string>();
            public string Stove="";
            public string ReservedDream="";
            public byte ReservedLevel;
            const int Signature=0x31475744;
            public byte[] Encode()
            {
                using var ms=new MemoryStream();
                using var w=new BinaryWriter(ms);
                w.Write(Signature);
                w.Write(Day);w.Write(Experience);w.Write(Level);w.Write(Actual);w.Write(Points);
                w.Write(Pack);w.Write(Belt);w.Write(Health);w.Write(Stamina);w.Write(UseSkills);
                w.Write(Earned);w.Write(Pending);w.Write(Stove);w.Write(ReservedLevel);w.Write(ReservedDream);
                w.Write(Skills.Count);
                foreach(var sk in Skills){w.Write(sk.type);w.Write(sk.timesUsed);}
                w.Write(Visited.Count);
                foreach(var name in Visited)w.Write(name);
                w.Write(~Signature);
                return ms.ToArray();
            }
            public static Growth Decode(byte[] data)
            {
                if(data==null || data.Length<48 || data.Length>16384)throw new InvalidDataException("Invalid character record length.");
                using var r=new BinaryReader(new MemoryStream(data,false));
                if(r.ReadInt32()!=Signature)throw new InvalidDataException("Unsupported character record.");
                int B(int limit)=>Range(r.ReadInt32(),0,limit);
                var g=new Growth { Day=B(10000000), Experience=B(100000000), Level=B(8), Actual=B(64), Points=B(64),
                    Pack=B(3), Belt=B(4), Health=B(4), Stamina=B(4),UseSkills=r.ReadBoolean(),
                    Earned=r.ReadByte(), Pending=r.ReadByte(), Stove=Short(r,80),ReservedLevel=r.ReadByte(),ReservedDream=Short(r,120)};
                if((g.Pending & ~g.Earned)!=0 || (g.Earned & ~236)!=0 ||
                    g.Stove.Length!=0 && !g.Stove.StartsWith("stove:",StringComparison.Ordinal) ||
                    g.ReservedLevel>7 || g.ReservedLevel!=0 && (g.Pending & (1<<g.ReservedLevel))==0)
                    throw new InvalidDataException("Invalid dream progress.");
                int count=B(64);
                var seen=new HashSet<string>(StringComparer.Ordinal);
                for(int i=0;i<count;i++)
                {
                    string name=Short(r,96);
                    if(!seen.Add(name) || name.Length==0)throw new InvalidDataException("Duplicate character skill.");
                    g.Skills.Add(new PlayerSkill.SaveState{type=name,timesUsed=B(1000000)});
                }
                count=B(64);
                for(int i=0;i<count;i++)g.Visited.Add(Short(r,120));
                // Some older releases appended a personal level before the signature.
                if(r.BaseStream.Length-r.BaseStream.Position==8)g.LegacyBench=B(8);
                if(r.ReadInt32()!=~Signature || r.BaseStream.Position!=r.BaseStream.Length)
                    throw new InvalidDataException("Incomplete character record.");
                return g;
            }
            public void ReadPlayer(Player p,Dreams d)
            {
                Day=Today;Experience=p.experience;Level=p.currentLevel;Actual=p.actualLevel;Points=p.skills.SkillPoints;
                Pack=p.inventoryUpgrades;Belt=p.hotbarUpgrades;Health=p.healthUpgrades;Stamina=p.staminaUpgrades;
                UseSkills=p.skills.canActivateSkill;
                Skills.Clear();
                foreach(var sk in p.skills.skills)
                    if(sk && !Skills.Any(x=>x.type==sk.name))Skills.Add(new PlayerSkill.SaveState(sk));
                if(d)Earned=(byte)((d.hadDreamAtLvl2?4:0)|(d.hadDreamAtLvl3?8:0)|(d.hadDreamAtLvl5?32:0)|
                    (d.hadDreamAtLvl6?64:0)|(d.hadDreamAtLvl7?128:0)|Pending);
            }
            public void RestoreDreams(Dreams d)
            {
                if(!d)return;
                d.hadDreamAtLvl2=(Earned&4)!=0;d.hadDreamAtLvl3=(Earned&8)!=0;
                d.hadDreamAtLvl5=(Earned&32)!=0;d.hadDreamAtLvl6=(Earned&64)!=0;d.hadDreamAtLvl7=(Earned&128)!=0;
            }
        }

        static readonly Dictionary<int,Growth> partyGrowth=new Dictionary<int,Growth>();
        static readonly Dictionary<int,int> growthSerial=new Dictionary<int,int>();
        static Growth localGrowth;
        static Player growthPlayer;
        static string growthKey;
        static byte[] lastGrowth;
        static float nextGrowth;
        static bool applyingGrowth, choosingTrait;
        static int initialPack, initialBelt;
        static int campaignScene;
        static void InstallGrowth()
        {
            Hook(typeof(Player.SaveState),"loadValues",nameof(GuestLoad));
            Hook(typeof(Player),"gainExp",after:nameof(GrowthChanged));
            Hook(typeof(Player),"upgradeInventory",after:nameof(GrowthChanged));
            Hook(typeof(Player),"upgradeHotbar",after:nameof(GrowthChanged));
            Hook(typeof(Player),"upgradeHealth",after:nameof(GrowthChanged));
            Hook(typeof(Player),"upgradeStamina",after:nameof(GrowthChanged));
            Hook(typeof(SkillsMenu),"showHideTiers",nameof(PickingSkill));
            Hook(typeof(SkillsMenu),"confirmSkills",after:nameof(ChosenSkills));
            Hook(typeof(PlayerSkill),"activate",after:nameof(GrowthChanged));
            Hook(typeof(Dreams),"endDreaming",after:nameof(GrowthWake));
        }

        static string RecordPath(int peer)
        {
            if(!CoopSaves.IsHost || string.IsNullOrEmpty(CoopSaves.WorldId))throw new InvalidOperationException("Character has no host world.");
            string account="host";
            if(peer>0)
            {
                if(!Game.Players.TryGetGuestKey(peer,out var key))throw new InvalidOperationException("Guest identity is unavailable.");
                foreach(var linked in Connected)
                    if(linked!=peer && Game.Players.TryGetGuestKey(linked,out var other) && other==key)
                        throw new InvalidOperationException("A player with this identity is already connected.");
                account=SupplyBook.Account(key);
            }
            var path=Path.Combine(CoopSavePaths.Root,"Characters",SupplyBook.Account(CoopSaves.WorldId),account+".dat");
            CoopSavePaths.Validate(path);
            return path;
        }
        static Growth ReadRecord(int peer)
        {
            string path=RecordPath(peer);
            if(!File.Exists(path))return null;
            if(new FileInfo(path).Length>16384)throw new InvalidDataException("Oversized character record.");
            return Growth.Decode(File.ReadAllBytes(path));
        }
        static void WriteRecord(int peer,byte[] data)
        {
            string path=RecordPath(peer);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp=path+".new";
            CoopSavePaths.Validate(tmp);
            using(var file=new FileStream(tmp,FileMode.Create,FileAccess.Write,FileShare.None))
            { file.Write(data,0,data.Length);file.Flush(true); }
            CoopSavePaths.Commit(tmp,path);
        }

        static void PickingSkill(SkillsMenu __instance,bool __0)
        {
            if(!__0 && !__instance.opened && CoopSaves.Active)choosingTrait=true;
        }
        static void ChosenSkills(SkillsMenu __instance)
        {
            if(!CoopSaves.Active || !choosingTrait || !__instance.selectedPositive && __instance.opened)return;
            choosingTrait=false;
            CaptureCharacter(true);
        }
        static void GrowthChanged()
        {
            if(!applyingGrowth && CoopSaves.Active && !Core.loadingGame)nextGrowth=0;
        }
        static void GrowthWake(Dreams __instance)
        {
            FinishJointDream(__instance);
            if(localGrowth!=null && Visiting)localGrowth.RestoreDreams(Singleton<Dreams>.Instance);
            nextGrowth=0;
        }
        static void ForgetCharacter(int peer){partyGrowth.Remove(peer);growthSerial.Remove(peer);}
        static void ClearGrowth()
        {
            partyGrowth.Clear();growthSerial.Clear();
            localGrowth=null;growthPlayer=null;lastGrowth=null;growthKey=null;
            choosingTrait=false;applyingGrowth=false;nextGrowth=0;
        }
        static void GuestLoad(Player.SaveState __instance)
        {
            if(!CoopSaves.IsGuest || !Player.Instance || !(Core.loadingGame || !Playing))return;
            // The world file contains the host's character. Block only that copy of
            // progression, before permanent modifiers and extra slots can be applied.
            var p=Player.Instance;
            if(p.Inventory && p.Hotbar)
            {
                initialPack=p.Inventory.slots.Count;
                initialBelt=p.Hotbar.slots.Count;
                campaignScene=p.gameObject.scene.handle;
            }
            __instance.experience=__instance.currentLevel=0;
            __instance.inventoryUpgrades=__instance.hotbarUpgrades=0;
            __instance.healthUpgrades=__instance.staminaUpgrades=0;
            __instance.skillS=new PlayerSkills.SaveState{canActivateSkill=true};
        }

        // Growth is part of the bootstrap itself. Nothing can use the hotbar or
        // report its size to the host between the character and inventory restores.
        internal static byte[] GuestCharacter(int id,byte[] profile)
        {
            var g=ReadRecord(id);
            if(g!=null)partyGrowth[id]=g;
            using var ms=new MemoryStream();
            using var w=new BinaryWriter(ms);
            w.Write(profile.Length);w.Write(profile);
            w.Write((byte)jointLevel);w.Write(jointName);
            if(g!=null)w.Write(g.Encode());
            return ms.ToArray();
        }
        internal static GuestProfileMessage ExtractCharacter(byte[] payload,out byte[] growth)
        {
            using var r=new BinaryReader(new MemoryStream(payload,false));
            int length=Range(r.ReadInt32(),1,payload.Length-4);
            var profile=ReplicationProtocolCodec.DecodeGuestProfile(r.ReadBytes(length));
            jointLevel=Range(r.ReadByte(),0,7);jointName=Short(r,120);earnedHere=false;
            growth=r.ReadBytes(Range((int)(r.BaseStream.Length-r.BaseStream.Position),0,16384));
            return profile;
        }
        static int Occupied(InventorySlotWire[] wire)=>Array.FindLastIndex(wire,s=>!string.IsNullOrEmpty(s.Type))+1;
        static void Resize(Inventory inv,int size)
        {
            while(inv.slots.Count>size)inv.removeSlot();
            while(inv.slots.Count<size)inv.addSlot();
        }
        internal static void SeedCharacter(GuestProfileMessage profile,byte[] data)
        {
            var p=Player.Instance;
            if(!CoopSaves.IsGuest || !p || p.skills==null)throw new InvalidOperationException("Missing client character.");
            var g=data.Length==0?new Growth{Day=Today}:Growth.Decode(data);
            int plainPack=campaignScene==p.gameObject.scene.handle && initialPack>0?initialPack:
                p.Inventory.slots.Count-2*p.inventoryUpgrades-(p.skills.ExtraInv1?2:0)-(p.skills.ExtraInv2?2:0);
            int plainBelt=campaignScene==p.gameObject.scene.handle && initialBelt>0?initialBelt:
                p.Hotbar.slots.Count-p.hotbarUpgrades-(p.skills.ExtraHotbar1?1:0)-(p.skills.ExtraHotbar2?1:0)-(p.skills.ExtraHotbar3?1:0);
            if(plainPack<1 || plainBelt<1)throw new InvalidDataException("Invalid base inventory size.");
            if(data.Length==0 && profile.JoinCount>1)
            {
                // Legacy guests have no experience record. Preserve occupied slots
                // without treating the previous host's spare space as a paid upgrade.
                g.Pack=Mathf.Clamp((Occupied(profile.Inventory.Backpack)-plainPack+1)/2,0,3);
                g.Belt=Mathf.Clamp(Occupied(profile.Inventory.Hotbar)-plainBelt,0,4);
            }
            applyingGrowth=true;
            try
            {
                var skills=p.skills;
                var resolved=new List<(PlayerSkill skill,int uses)>();
                foreach(var s in g.Skills)
                {
                    var entry=skills.progressionSkills.FirstOrDefault(x=>x && x.name==s.type);
                    if(entry==null)throw new InvalidDataException("Unknown character skill "+s.type);
                    resolved.Add((entry,g.Day==Today?s.timesUsed:0));
                }
                foreach(var s in skills.skills.ToArray())if(s && s.chosen)s.initialize(false,false,false);
                skills.skills.Clear();
                skills.automaticActivatedSkills.Clear();
                skills.manuallyActivatedSkills.Clear();
                foreach(var s in skills.progressionSkills)if(s)s.chosen=false;
                p.maxHealth+=25f*(g.Health-p.healthUpgrades);
                p.maxStamina+=25f*(g.Stamina-p.staminaUpgrades);
                p.healthUpgrades=g.Health;p.staminaUpgrades=g.Stamina;
                // The host supplies the workbench level with the current world's storage.
                p.currentLevel=g.Level;p.experience=g.Experience;p.actualLevel=g.Actual;
                p.inventoryUpgrades=g.Pack;p.hotbarUpgrades=g.Belt;
                Resize(p.Inventory,plainPack+2*g.Pack);Resize(p.Hotbar,plainBelt+g.Belt);
                skills.SkillPoints=g.Points;
                skills.canActivateSkill=g.UseSkills;
                skills.initialized=false;
                foreach(var pair in resolved)
                {
                    var s=pair.skill;
                    s.timesUsed=pair.uses;
                    bool activate=s.activatesOnInit;
                    s.activatesOnInit=false;
                    try{s.initialize(true,false,false);}
                    finally{s.activatesOnInit=activate;}
                }
                skills.initialize(false);
                var menu=Singleton<SkillsMenu>.Instance;
                if(menu && menu.chosenSkills!=null)
                {
                    menu.chosenSkills.Clear();menu.chosenSkills.AddRange(skills.skills);
                }
                g.RestoreDreams(Singleton<Dreams>.Instance);
                RestoreDreamDeck(g,Singleton<Dreams>.Instance);
                if(jointLevel>0)earnedHere=g.ReservedLevel==jointLevel && g.ReservedDream==jointName;
                growthPlayer=p;localGrowth=g;lastGrowth=null;nextGrowth=0;choosingTrait=false;
                Log.LogInfo($"[Together] Restored player growth: level {g.Level}, essence {g.Experience}, traits {resolved.Count}, slots {p.Inventory.slots.Count}/{p.Hotbar.slots.Count}.");
            }
            finally{applyingGrowth=false;}
        }
        internal static void ResizedGuest(GuestProfileMessage profile)
        {
            var p=Player.Instance;
            var g=localGrowth;
            if(!p || g==null)return;
            // Trailing empty legacy slots are not a permanent capacity upgrade.
            if(campaignScene==p.gameObject.scene.handle && initialPack>0 && initialBelt>0)
            {
                int pack=initialPack+2*g.Pack+(p.skills.ExtraInv1?2:0)+(p.skills.ExtraInv2?2:0);
                int belt=initialBelt+g.Belt+(p.skills.ExtraHotbar1?1:0)+(p.skills.ExtraHotbar2?1:0)+(p.skills.ExtraHotbar3?1:0);
                Resize(p.Inventory,Math.Max(pack,Occupied(profile.Inventory.Backpack)));
                Resize(p.Hotbar,Math.Max(belt,Occupied(profile.Inventory.Hotbar)));
            }
            p.setHealth(Mathf.Min(p.health,p.maxHealth));
            p.stamina=Mathf.Min(p.stamina,p.maxStamina);
            p.updateHealthBar();Invoke(p,"updateStaminaBar");
        }
        static void EnsureHostGrowth()
        {
            if(!CoopSaves.IsHost || !Player.Instance || !Singleton<Dreams>.Instance)return;
            if(localGrowth!=null && growthPlayer==Player.Instance && growthKey==CoopSaves.WorldId)return;
            var saved=ReadRecord(0);
            var p=Player.Instance;
            bool resume=saved!=null && saved.Level==p.currentLevel && saved.Experience==p.experience;
            localGrowth=resume?saved:new Growth();
            // Native host save remains the source of truth, including after rollback.
            if(resume)p.skills.SkillPoints=saved.Points;
            localGrowth.ReadPlayer(p,Singleton<Dreams>.Instance);
            growthPlayer=p;growthKey=CoopSaves.WorldId;partyGrowth[0]=localGrowth;lastGrowth=null;
        }
        static void CaptureCharacter(bool immediate)
        {
            // The chapter generator creates the new player before it copies skills from the
            // previous scene. Never replace the character on disk with that empty player.
            if(applyingGrowth || choosingTrait || !SuppliesActive || !DarkwoodAdapterRuntime.HostWorldLoaded ||
                Player.Instance.inEpilogue || !Singleton<Dreams>.Instance || Singleton<Dreams>.Instance.dreaming ||
                Singleton<Dreams>.Instance.dreamPrepared || TutorialActive || SecondPart)return;
            if(!immediate && Now<nextGrowth)return;
            nextGrowth=Now+.75f;
            try
            {
                if(CoopSaves.IsHost)EnsureHostGrowth();
                if(localGrowth==null || growthPlayer!=Player.Instance)return;
                localGrowth.ReadPlayer(growthPlayer,Singleton<Dreams>.Instance);
                var data=localGrowth.Encode();
                if(lastGrowth!=null && data.SequenceEqual(lastGrowth))return;
                if(CoopSaves.IsHost)WriteRecord(0,data);
                else
                {
                    if(!Visiting || !Playing)return;
                    int serial=++nextId;
                    if(!Send(0,Op.Growth,w=>{w.Write(serial);w.Write(data.Length);w.Write(data);}))return;
                    PushBag();
                }
                lastGrowth=data;
            }
            catch(Exception ex){Warning("Saving character growth",ex);Tip("Could not save character progress.");}
        }
        static void ReceiveGrowth(int peer,BinaryReader f)
        {
            if(!Hosting || peer<=0 || !Live(Game).Contains(peer) || !Game.Players.IsInventoryBootstrapReady(peer) || Game.Players.InTemporaryInventory(peer))return;
            int serial=f.ReadInt32();
            if(serial<=0 || growthSerial.TryGetValue(peer,out var old) && serial<=old)return;
            var bytes=SupplyBook.Block(f);
            var updated=Growth.Decode(bytes);
            if(updated.Skills.Any(s=>!Player.Instance.skills.progressionSkills.Any(sk=>sk && sk.name==s.type)))
                throw new InvalidDataException("Unregistered player skill.");
            if(updated.Pending!=0 && (!partyGrowth.TryGetValue(peer,out var previous) || previous.Pending!=updated.Pending || previous.Stove!=updated.Stove))earliestDream=Now+1f;
            // Never turn a guest-supplied level into a legacy migration record.
            WriteRecord(peer,updated.Encode());
            partyGrowth[peer]=updated;growthSerial[peer]=serial;
            Log.LogInfo($"[Together] Saved character {peer}: level {updated.Level}, essence {updated.Experience}, traits {updated.Skills.Count}, upgrades {updated.Pack}/{updated.Belt}.");
        }
    }
}
