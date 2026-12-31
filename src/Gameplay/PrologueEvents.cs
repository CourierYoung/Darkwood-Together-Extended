#nullable disable
using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        const string CabinKey="key_dream_tutorial", Clue="key_bunker_01_prologue";
        const string Cabinet="Wardrobe_Big_1", Body="dream_tutorial_00_deadPlayer";
        enum StoryAction:byte { State, Key, Unlock, Inspect, Read }
        static Location currentHouse,secondHouse;
        static Collider[] escapeZones;
        static float lastEscape,checkEscape;
        static bool keyTaken,unlocked,examined,reading,sentEvent,keyTriggered,readConfirmed;
        static float retryStory,checkStory;
        static readonly System.Collections.Generic.HashSet<int> owners=new System.Collections.Generic.HashSet<int>();
        static readonly System.Collections.Generic.HashSet<int> readers=new System.Collections.Generic.HashSet<int>();
        static readonly System.Collections.Generic.HashSet<int> finishedReaders=new System.Collections.Generic.HashSet<int>();
        static bool SpecialObject(string type)=>type==CabinKey || type==Clue;
        static void InstallStory()
        {
            Hook(typeof(CharacterMessage),"AssignDeathObjects",after:nameof(WatchCaptiveSpeech),
                args:new[]{typeof(CharBase),typeof(Item),typeof(bool)});
            Hook(typeof(CharacterSounds),"playGetHitByAxe1",nameof(DogStruck),args:Type.EmptyTypes);
            Hook(typeof(CharacterSounds),"playIdleLoop",nameof(LimitDogIdle),args:new[]{typeof(string),typeof(bool)});
            Hook(typeof(CharacterSounds),"play",nameof(DogVoice),args:new[]{typeof(string),typeof(bool)});
            Hook(typeof(CharacterSounds),"playSingleInstance",nameof(DogVoice),args:new[]{typeof(string)});
            Hook(typeof(InputScript),"HandleIconSelectionFromContextMenu",nameof(BeforeKeyAction));
            Hook(typeof(InvSlot),"defaultActivateItem",nameof(TakeStoryItem));
            Hook(typeof(Locked),"tryToOpenWithKey",nameof(OpenHouse));
            Hook(typeof(Dreams),"initiateEndDreaming",nameof(CloseStoryUI));
            Hook(typeof(Core),"sendTriggerInfo",nameof(ProtectStoryTrigger),
                args:new[]{typeof(GameObject),typeof(EventTrigger.Type),typeof(string),typeof(bool)});
            Hook(RT,"RunEntry",nameof(ResetEntryConfirmation));
        }
        static void ResetEntryConfirmation(){ForgetEntrance();EndCheckpoint(Meeting.Oven);}
        static void ClearStory()
        {
            ClearPrologueSound();
            currentHouse=secondHouse=null;escapeZones=null;lastEscape=checkEscape=0;
            keyTaken=unlocked=examined=reading=sentEvent=keyTriggered=readConfirmed=false;
            owners.Clear();readers.Clear();finishedReaders.Clear();
            retryStory=checkStory=0;EndCheckpoint(Meeting.Clue);
        }
        static void ForgetReader(int id){owners.Remove(id);readers.Remove(id);finishedReaders.Remove(id);}
        static Inventory StorySource(string which) => currentHouse
            ? currentHouse.GetComponentsInChildren<Inventory>(true).FirstOrDefault(x=>x && x.name==which)
            : null;
        static Locked StoryDoor() => currentHouse
            ? currentHouse.GetComponentsInChildren<Locked>(true).FirstOrDefault(x=>x && x.keyType==CabinKey)
            : null;
        static bool CheckHouse()
        {
            if(!Underway || !TutorialActive || InLobby)return false;
            var location=Singleton<Dreams>.Instance.dreamLocation;
            if(!location)return false;
            if(currentHouse==location)return true;
            ClearStory();
            currentHouse=location;
            var door=StoryDoor();unlocked=door && !door.locked;
            if(Visiting)Send(0,Op.Story,w=>w.Write((byte)StoryAction.State));
            return true;
        }
        // The original inventory remains intact. A local view holds only this
        // reader's copy, even when the reader happens to be the host.
        static void PrepareStoryView(Inventory inv,ref InvItemClass[] goods)
        {
            if(!inv || (inv.name!=Cabinet && inv.name!=Body) || !CheckHouse() || inv!=StorySource(inv.name))return;
            bool key=inv.name==Cabinet;
            string type=key?CabinKey:Clue;
            bool spent=key?keyTaken:examined;
            int i=Array.FindIndex(goods,x=>!InvItemClass.isNull(x) && x.type==type);
            if(i>=0){if(spent)goods[i]=null;return;}
            if(spent)return;
            // A rejoining reader can investigate again without refreshing unrelated loot.
            var original=inv.slots.FirstOrDefault(s=>!InvItemClass.isNull(s.invItem) && s.invItem.type==type);
            if(original==null)return;
            i=Array.FindIndex(goods,InvItemClass.isNull);
            if(i<0){i=goods.Length;Array.Resize(ref goods,i+1);}
            goods[i]=new InvItemClass(original.invItem);
        }
        static bool ProtectStoryTrigger(GameObject __0,EventTrigger.Type __1,string __2)
        {
            if(__1!=EventTrigger.Type.onTakeInvItem || !SpecialObject(__2) || !__0 || !CheckHouse())return true;
            var source=StorySource(__2==Clue?Body:Cabinet);
            return !source || __0!=source.gameObject || firingStory;
        }
        static bool firingStory;
        static void FireItemEvent(Inventory inv,string type)
        {
            firingStory=true;
            try{Core.sendTriggerInfo(inv.gameObject,EventTrigger.Type.onTakeInvItem,type,false);}
            finally{firingStory=false;}
        }
        static bool TakeStoryItem(InvSlot __instance,ref bool __result)
        {
            var item=__instance.invItem;
            if(InvItemClass.isNull(item) || !SpecialObject(item.type) || !CheckHouse())return true;
            bool key=item.type==CabinKey;
            var src=StorySource(key?Cabinet:Body);
            if(!src || src!=__instance.inventory)return true;
            __result=true;
            if(src.open && Player.Instance.openedItemInventory==src)
                RequestStory(key?StoryAction.Key:StoryAction.Inspect);
            return false;
        }
        static bool BeforeKeyAction()
        {
            if(!Underway || InLobby)return true;
            var menu=Singleton<ItemMenu>.Instance;
            if(!menu || !menu.selectedIcon || !menu.selectedObject)return true;
            var action=menu.selectedIcon.type;
            if(action=="Eye")
            {
                var slot=menu.selectedObject.GetComponent<UIInvSlot>()?.slot;
                if(slot==null || InvItemClass.isNull(slot.invItem) || slot.invItem.type!=Clue ||
                    !CheckHouse() || slot.inventory!=StorySource(Body))return true;
                RequestStory(StoryAction.Inspect);
            }
            else
            {
                if(action!="Key" && action!="Lockpick")return true;
                var door=menu.selectedObject.GetComponent<Locked>();
                if(!KeyedDoor(door))return true;
                door.tryToOpenWithKey();
            }
            menu.close();
            Player.Instance.deselectObject(false);
            if(!Player.Instance.selectedObject)Player.Instance.MouseText.SetActive(false);
            Singleton<InventoryController>.Instance.refreshCurrentUISlot();
            return false;
        }
        static bool OpenHouse(Locked __instance,ref bool __result)
        {
            if(!Underway || InLobby || !KeyedDoor(__instance))return true;
            string type=__instance.keyType;
            if(type==CabinKey && CheckHouse() && __instance==StoryDoor())
            {
                if(!keyTaken)
                {
                    Player.Instance.displayMessage(Language.Get("Playermsg_noKey","UI"),false,false);
                    __result=false;return false;
                }
                RequestStory(StoryAction.Unlock);__result=unlocked;return false;
            }
            if(!Singleton<UI>.Instance.journal.keysDict.ContainsKey(type))return true;
            __result=RequestDoor(__instance);
            return false;
        }
        static void RequestStory(StoryAction action)
        {
            if(Hosting)DecideStory(0,action);
            else if(Now>=retryStory || action==StoryAction.Read)
            {
                retryStory=Now+.17f;
                ReportEntrance();
                Send(0,Op.Story,w=>w.Write((byte)action));
            }
        }
        static bool CloseToStory(int peer,Component target) => target && target.gameObject.activeInHierarchy &&
            (peer==0 ? Dist2(target.transform.position,Player.Instance.transform.position)<320*320 :
                HasReport(peer,AreaKey(),false) && Nearby(peer,target.transform.position,320));
        static bool HasOriginal(Inventory src,string type)=>src &&
            (views.TryGetValue(src,out var v)?v.Original:src.slots).Any(s=>!InvItemClass.isNull(s.invItem) && s.invItem.type==type);

        static void CollectStory(bool key)
        {
            if(key?keyTaken:examined)return;
            var inv=StorySource(key?Cabinet:Body);
            if(!inv || !inv.open || Player.Instance.openedItemInventory!=inv ||
               !CloseToStory(0,inv) || !views.TryGetValue(inv,out var view))return;
            string type=key?CabinKey:Clue;
            var slot=view.Local.FirstOrDefault(s=>!InvItemClass.isNull(s.invItem) && s.invItem.type==type);
            if(slot==null)return;
            var item=slot.invItem;
            bool show=!key && item.baseClass.examinable;
            Player.Instance.Inventory.addJournalItem(type,!key,false);
            var journal=Singleton<UI>.Instance.journal;
            var database=Singleton<JournalDatabase>.Instance;
            if(show && !journal.isNoteShown && database.notesDict.ContainsKey(type))
                journal.showNote(database.getNote(type));
            if(key)keyTaken=true;
            else {examined=true;reading=true;}
            item.removeAmount(item.amount);
            inv.refreshItems();
            SaveView(view);
        }
        static void SetHouseOpen(bool notify)
        {
            var door=StoryDoor();
            if(door && door.locked)door.unlock();
            if(!unlocked && notify)Tip("The cottage door is unlocked.");
            unlocked=true;
        }
        static void StoryReply(int peer,StoryAction action)
        {
            if(peer==0)
            {
                if(action==StoryAction.Read)readConfirmed=true;
                else if(action==StoryAction.Key || action==StoryAction.Inspect)CollectStory(action==StoryAction.Key);
                return;
            }
            Send(peer,Op.StoryState,w=>{w.Write((byte)action);w.Write(unlocked);});
        }
        static void DecideStory(int peer,StoryAction action)
        {
            if(action==StoryAction.State){StoryReply(peer,action);return;}
            if(Game.Combat.IsDown(peer) || peer>0 && !Live(Game).Contains(peer))return;
            if(action==StoryAction.Read)
            {
                if(readers.Contains(peer)){finishedReaders.Add(peer);StoryReply(peer,action);}
                return;
            }
            if(action==StoryAction.Unlock)
            {
                if(unlocked){StoryReply(peer,action);return;}
                var door=StoryDoor();
                if(!owners.Contains(peer) || !CloseToStory(peer,door))return;
                SetHouseOpen(peer!=0);
                Core.sendTriggerInfo(door.gameObject,EventTrigger.Type.onActivate,false);
                Broadcast(Op.StoryState,w=>{w.Write((byte)StoryAction.Unlock);w.Write(true);w.Write(peer);});
                return;
            }
            if(action!=StoryAction.Key && action!=StoryAction.Inspect)return;
            bool key=action==StoryAction.Key;
            var src=StorySource(key?Cabinet:Body);
            if(!CloseToStory(peer,src) || !HasOriginal(src,key?CabinKey:Clue))return;
            if(key)
            {
                owners.Add(peer);
                if(!keyTriggered){keyTriggered=true;FireItemEvent(src,CabinKey);}
            }
            else readers.Add(peer);
            StoryReply(peer,action);
        }
        static void TryFinishReading()
        {
            if(sentEvent || !Hosting || !TutorialActive || !finishedReaders.Contains(0) ||
                !Connected.IsSubsetOf(finishedReaders))return;
            var src=StorySource(Body);
            if(!src || !src.gameObject.activeInHierarchy || !ConfirmAt(Meeting.Clue,src.transform.position,src.GetInstanceID()))return;
            EndCheckpoint(Meeting.Clue);
            sentEvent=true;
            FireItemEvent(src,Clue);
        }
        static void CloseStoryUI()
        {
            if(!Playing || !Hosting && !Visiting || !StoryScene || !Property<bool>(Game,"AllowDreamExit"))return;
            var journal=Singleton<UI>.Instance.journal;
            if(journal.note.activeInHierarchy)journal.hideNote();
            if(journal.opened)journal.close(false);
            if(Player.Instance.openedItemInventory || Player.Instance.Inventory.open)Player.Instance.closeInventory();
            reading=false;
        }
        static bool SecondPart
        {
            get
            {
                var d=Singleton<Dreams>.Instance;
                return d && d.dreaming && d.preset && d.preset.name=="dream_tutorial_01";
            }
        }
        static bool StoryScene=>TutorialActive || SecondPart;

        // Vanilla areas detect the local Player. Remote actors have no trigger body.
        // Cover the second tutorial exit and leave the event conditions to the active map.
        static void SecondExit()
        {
            checkEscape=Now+.09f;
            if(Core.Paused || Core.forbidInputs ||
               Core.loadingGame || Player.Instance.inDialogue || Singleton<Controller>.Instance.playingCutscene ||
               Singleton<OutsideLocations>.Instance.loading || Singleton<SaveManager>.Instance.dontFireTriggers)return;
            var house=Singleton<Dreams>.Instance.dreamLocation;
            if(!house || Now<lastEscape)return;
            if(secondHouse!=house)
            {
                escapeZones=house.GetComponentsInChildren<GameEvents>(true)
                    .Where(x=>x && x.events.Any(e=>e.type==GameEvent.Type.endDream))
                    .Select(x=>x.GetComponent<EventTriggers>())
                    .Where(x=>x && x.reactsToPlayer && x.eventTriggers.Any(t=>t.type==EventTrigger.Type.area))
                    .Select(x=>x.GetComponent<Collider>()).Where(x=>x && x.isTrigger).ToArray();
                secondHouse=house;
            }
            foreach(var id in Live(Game))
            {
                if(!Game.Players.RemotePlayers.TryGetPosition(id,out var pos))continue;
                foreach(var area in escapeZones)
                {
                    if(!area || !area.enabled || !area.gameObject.activeInHierarchy ||
                        (area.ClosestPoint(pos)-pos).sqrMagnitude>21.8f*21.8f)continue;
                    var events=area.GetComponent<GameEvents>();
                    var trigger=area.GetComponent<EventTriggers>();
                    if(!trigger || !trigger.isActiveAndEnabled || !events || events.fired)continue;
                    if(!AllHere(pos,false))continue;
                    trigger.fireEventTrigger(EventTrigger.Type.area,"",false);
                    lastEscape=Now+2;
                    Log.LogInfo($"[Together] Peer {id} reached prologue exit {area.name}");
                    return;
                }
            }
        }
        static void StoryFrame()
        {
            CaptiveFrame();
            if(Now>=checkEscape)
            {
                if(Playing && Hosting && SecondPart)SecondExit();
                else checkEscape=Now+.3f;
            }
            if(Now<checkStory)return;
            checkStory=Now+.25f;
            if(!CheckHouse())
            {
                if(currentHouse && !TutorialActive)ClearStory();
                return;
            }
            CheckDogVoice();
            var journal=Singleton<UI>.Instance.journal;
            if(reading && !journal.isNoteShown && !journal.note.activeInHierarchy)
                reading=false;
            if(examined && !reading && !readConfirmed && Now>=retryStory)
            {
                retryStory=Now+.8f;
                RequestStory(StoryAction.Read);
            }
            if(Hosting)TryFinishReading();
        }
        static void StoryPacket(int peer,Op op,BinaryReader f)
        {
            if(!CheckHouse())return;
            if(Hosting && peer>0 && op==Op.Story)DecideStory(peer,(StoryAction)f.ReadByte());
            if(Visiting && peer==0 && op==Op.StoryState)
            {
                var action=(StoryAction)f.ReadByte();
                if(f.ReadBoolean())SetHouseOpen(action==StoryAction.Unlock &&
                    f.BaseStream.Position+4<=f.BaseStream.Length && f.ReadInt32()!=Game.LocalPeerId);
                if(action==StoryAction.Read)readConfirmed=true;
                if(action==StoryAction.Key || action==StoryAction.Inspect)CollectStory(action==StoryAction.Key);
            }
        }
    }
}
