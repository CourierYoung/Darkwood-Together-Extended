#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        static DialogueWindow window;
        static NPC deferredTrader;
        static bool closing,settling;
        static bool Trading=>window && Player.Instance && Player.Instance.inShop && window.npc;
        static bool AnyGoods(DialogueWindow t)=>t && (t.exchangePlayer.getAllItems().Count>0 || t.exchangeTrader.getAllItems().Count>0);
        static void InstallTrade()
        {
            InstallMorningTrader();
            Hook(typeof(Player),"getHit",rewrite:nameof(DamageAtCounter),args:new[]{
                typeof(float),typeof(Transform),typeof(bool),typeof(bool),typeof(bool),
                typeof(bool),typeof(bool),typeof(bool),typeof(bool)});
            Hook(typeof(DialogueWindow),"onTweenOpen",nameof(HasSpeaker));
            Hook(typeof(NPC),"randomizeTraderInv",nameof(RestockAfterTrade));
            Hook(typeof(NPC),"get_reputation",nameof(ShopCredit));
            Hook(typeof(NPC),"set_reputation",nameof(ChangeShopCredit));
            Hook(typeof(DialogueWindow),"openTrade",nameof(BeforeOpenShop));
            Hook(typeof(DialogueWindow),"closeTrade",nameof(StartClosing),final:nameof(AfterCloseShop));
            Hook(typeof(DialogueWindow),"acceptTrade",nameof(BeforeDeal),final:nameof(AfterDeal));
            Hook(RT,"TickDirtyReport",nameof(OutsideShop));
            Hook(typeof(Player),"getIntoInventory",nameof(KeepCounter));
            Hook(typeof(Player),"closeInventory",nameof(ReturnGoods));
        }
        // Route reputation through the active personal view even during world saves and joins.
        static bool AtCounter(NPC who,out View view)
        {
            view=null;
            if(views.Count==0 || !who)return false;
            var inv=who.inventory;
            if(!inv)inv=who.GetComponent<Inventory>();
            return inv && views.TryGetValue(inv,out view) && view.Kind==Source.Trader && view.Vendor==who;
        }
        static bool ShopCredit(NPC __instance,ref int __result)
        {
            if(!AtCounter(__instance,out var view))return true;
            __result=view.PersonalRep;return false;
        }
        static bool ChangeShopCredit(NPC __instance,int __0)
        {
            if(!AtCounter(__instance,out var view))return true;
            view.PersonalRep=__0;return false;
        }
        static bool OutsideShop()=>!Visiting || !BenchSending && (!Trading || settling);
        static bool KeepCounter(Player __instance)=>__instance!=Player.Instance || !Trading;
        static void ReturnGoods(Player __instance)
        {
            if(__instance==Player.Instance && window && window.trading.gameObject.activeSelf && window.npc && !settling && !closing)
                window.closeTrade();
        }
        static bool RestockAfterTrade(NPC __instance)
        {
            if(!SuppliesActive || !__instance.trader || !__instance.inventory || !views.ContainsKey(__instance.inventory))return true;
            deferredTrader=__instance;return false;
        }
        static bool BeforeOpenShop(DialogueWindow __instance)
        {
            if(RefusedAtCounter(__instance))return false;
            if(!SuppliesActive || __instance.tweening || !__instance.npc)return true;
            if(Trading || !ReadyForItems())return false;
            Inventory inv=__instance.npc.GetComponent<Inventory>();
            if(!inv || inv.invType!=Inventory.InvType.shop)return true;
            try
            {
                if(OpenView(inv,Source.Trader)==null)return false;
                window=__instance;return true;
            }
            catch(Exception e){Warning("Personal trader",e);Tip("Shop unavailable. Try again shortly.");return false;}
        }
        static void StartClosing(DialogueWindow __instance)
        {
            if(__instance==window)closing=true;
        }
        static void AfterCloseShop(DialogueWindow __instance,Exception __exception)
        {
            if(window!=__instance)return;
            try
            {
                var inv=window.npc?window.npc.GetComponent<Inventory>():null;
                if(inv && views.TryGetValue(inv,out var view))
                {
                    if(__exception==null && !AnyGoods(window))CloseView(view);else UndoView(view);
                }
                window=null;
                if(__exception==null)PushBag();
                if(deferredTrader){var trader=deferredTrader;deferredTrader=null;Invoke(trader,"randomizeTraderInv");}
            }
            finally {closing=settling=false;}
        }
        static bool BeforeDeal(DialogueWindow __instance,out bool __state)
        {
            __state=false;
            if(RefusedAtCounter(__instance))return false;
            __state=__instance==window && Trading && !closing && !settling && AnyGoods(__instance);
            if(!__state)return window!=__instance || !settling && !closing;
            settling=true;return true;
        }
        static void AfterDeal(DialogueWindow __instance,bool __state,Exception __exception)
        {
            if(!__state)return;
            try
            {
                if(__exception!=null || !__instance.npc || AnyGoods(__instance))return;
                var inv=__instance.npc.GetComponent<Inventory>();
                if(inv && views.TryGetValue(inv,out var v))SaveView(v);
                PushBag();
            }
            finally{settling=false;}
        }
        // Vanilla checks for a living, vulnerable player first. Only replace the
        // short input lock in the trade UI, never the global input lock itself.
        static IEnumerable<CodeInstruction> DamageAtCounter(IEnumerable<CodeInstruction> code)
        {
            var locked=AccessTools.PropertyGetter(typeof(Core),nameof(Core.forbidInputs));
            var check=AccessTools.DeclaredMethod(typeof(Fix),nameof(BlockedAtCounter));
            foreach(var op in code)
            {
                yield return op;
                if(!op.Calls(locked))continue;
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Ldarg_1);
                yield return new CodeInstruction(OpCodes.Call,check);
            }
        }
        static bool BlockedAtCounter(bool inputLocked,Player player,float damage)
        {
            if(!player.inShop || player!=Player.Instance || !Underway || !Game.IsPartyLocation ||
               !(damage>0) || !Finite(damage) || Core.Paused || Core.EnteringDream)return inputLocked;
            return !InterruptMarket(player,null) && inputLocked;
        }

        // Use the same return path as Escape before dismissing the portrait.
        // Running close() here would select the goodbye branch, lock combat
        // for 1.2s and auto-save a moment before applying the incoming hit.
        static bool InterruptMarket(Player player,Location departing)
        {
            if(!player || closing || settling)return false;
            var ui=Singleton<UI>.Instance;
            var dialog=ui ? ui.dialogueWindow : null;
            if(!dialog || !dialog.npc)return false;
            bool vendorLeaving=departing && departing.trader==dialog.npc.gameObject;
            if(!player.inShop && !vendorLeaving)return false;
            if(player.inShop)dialog.closeTrade();
            dialog.StopAllCoroutines();
            bool save=dialog.dontSaveOnExit, fade=dialog.dontTweenBlackScreenWhenExiting;
            try
            {
                dialog.dontSaveOnExit=true;
                dialog.dontTweenBlackScreenWhenExiting=true;
                dialog.currentMenu=DialogueWindow.CurrentMenu.main;
                dialog.displayingDialogue=false;
                dialog.currentDialogue=null;
                dialog.currentBoardElements.Clear();
                dialog.npc=null;
                if(dialog.opened || player.inDialogue)Invoke(dialog,"onTweenClose");
                else dialog.gameObject.SetActive(false);
                DialogueWindow.OnDialogueHidden?.Invoke();
                return true;
            }
            finally
            {
                dialog.dontSaveOnExit=save;
                dialog.dontTweenBlackScreenWhenExiting=fade;
            }
        }
        // A vendor can leave between SetDialogue and its delayed portrait callback.
        static bool HasSpeaker(DialogueWindow __instance)=>!Underway || __instance.npc;

        static void ClearTrade(){window=null;deferredTrader=null;closing=settling=false;ForgetMorning();}
        static void TradeFrame(){if(window && !Trading && !window.trading.gameObject.activeSelf)window=null;}
    }
}
