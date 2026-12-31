// SPDX-License-Identifier: LicenseRef-MITNC-1.1
#nullable disable
using UnityEngine;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;

namespace DarkwoodTogether
{
    internal static partial class Fix
    {
        internal static bool ChapterConcealed { get; private set; }

        static void StartingChapterMovie(DreamTransition __instance)
        {
            if(CoopSaves.Active && __instance.isChapter1Transition)ChapterConcealed=true;
        }
        static void StartingChapterLoad(WorldGenerator __instance)
        {
            // A new game with the prologue skipped starts behind a black screen
            // well before the chapter text is activated. A normal load skips it.
            if(CoopSaves.Active && __instance.chapterID==1 && Player.Instance && !Player.Instance.firstPlay &&
               !Core.loadedGame && !Core.loadingGame && !Core.debugMode)ChapterConcealed=true;
        }
        static void RefreshChapterVisibility()
        {
            if(!ChapterConcealed)return;
            if(!CoopSaves.Active){ChapterConcealed=false;return;}
            var ui=Singleton<UI>.Instance;
            var dreams=Singleton<Dreams>.Instance;
            var world=Singleton<WorldGenerator>.Instance;
            var controller=Singleton<Controller>.Instance;
            var p=Player.Instance;
            if(Playing && world && world.finished && !world.playingIntro && controller && !controller.playingCutscene &&
               !Core.EnteringDream && !Core.forbidInputs && !Core.Paused && Time.timeScale>0 &&
               !p.endingSleep && !p.gettingUpFromBed && !p.immobilised &&
               (!dreams || (!dreams.dreaming && (!dreams.currentTransition || !dreams.currentTransition.isPlaying))) &&
               ui && (!ui.videoOverlay || !ui.videoOverlay.activeInHierarchy) &&
               (!ui.chapterText || !ui.chapterText.gameObject.activeInHierarchy) &&
               (!ui.blackScreen || !ui.blackScreen.activeInHierarchy ||
                !ui.blackScreen.TryGetComponent<tk2dSprite>(out var cover) || cover.color.a<=.01f))
            {
                // Wait for the next received pose to reveal each model at its actual location.
                ChapterConcealed=false;
                return;
            }
            if(Game)Game.Players?.RemotePlayers?.ConcealForChapter();
        }
    }
}

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter
{
    public sealed partial class DarkwoodRemotePlayers
    {
        internal const byte InChapterIntro=32;
        internal void ConcealForChapter()
        {
            foreach(var a in avatars.Values)
                if(a.Root && a.Root.activeSelf)a.Root.SetActive(false);
        }
        internal bool HiddenByChapter(int peer) => DarkwoodTogether.Fix.ChapterConcealed ||
            (avatars.TryGetValue(peer,out var a) && ((a.Flags&InChapterIntro)!=0 || !a.Root || !a.Root.activeSelf));
        static bool ShowPeer(Avatar avatar)
        {
            if(DarkwoodTogether.Fix.ChapterConcealed || (avatar.Flags&InChapterIntro)!=0)
            {
                if(avatar.Root.activeSelf)avatar.Root.SetActive(false);
                return false;
            }
            if(!avatar.Root.activeSelf)
            {
                avatar.Root.transform.SetPositionAndRotation(avatar.Target,avatar.Rotation);
                avatar.Root.SetActive(true);
            }
            return true;
        }
    }
}
