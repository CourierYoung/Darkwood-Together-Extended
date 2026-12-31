// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using DarkwoodMultiplayerFramework.Core;
using DarkwoodTogether;
using HarmonyLib;
using UnityEngine;
using GameCore = global::Core;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

internal sealed partial class CoopMenu : MonoBehaviour
{
    internal enum Page { Root, Choose, Host, Join, Busy, Room, Radio, Difficulty, EnemyTypes, EnemyValues, Morning }
    internal sealed class Row
    {
        internal string Key = "", Label = "";
        internal Action? Click;
        internal float Y, Size;
        internal bool Hot, Warning;
    }

    internal static CoopMenu? instance;
    internal Page page;
    internal readonly List<Row> lines = new List<Row>();
    internal string nickname = "", roomName = "", ip = "", message = "";
    internal bool steam;
    internal int slot = 1, capacity = 2;
    private int revision, listOffset, selected;
    private float nextRefresh, confirmUntil;
    private bool waitingHost, playing, returning, chosenNetwork, cursor;
    internal bool LoadingHostWorld => waitingHost;
    private MainMenu? title;
    private MainMenu? pauseMenu;
    internal void OpenFromPause(MainMenu owner)
    {
        if (!owner || !owner.Menu0.activeInHierarchy || !GameCore.mainMenu || !CoopSaves.Active ||
            GameCore.loadingGame || !Player.Instance || Fix.InLobby || page != Page.Root) return;
        pauseMenu = owner;
        owner.Menu0.SetActive(false);
        try { Open(Page.Room); }
        catch { Hide(); throw; }
    }
    private RoomInfo? invite;
    private string editing = "", input = "";
    private static DarkwoodAdapterRuntime Game => DarkwoodAdapterRuntime.Instance!;
    private bool AtTitle => Game.CurrentScene == "Darkwood" && !Player.Instance && title && title!.Menu0;
    private bool RootVisible => AtTitle && title!.Menu0.activeInHierarchy && !GameCore.loadingGame && !GameCore.forbidInputs;
    private static bool English => Fix.English;
    private static string Text(string en) => Fix.Translate(en);
    private bool IsDifficulty => page == Page.Difficulty || page == Page.EnemyTypes || page == Page.EnemyValues;
    private bool IsHostSetting => IsDifficulty || page == Page.Morning;
    private bool IsRoomPage => page == Page.Room || page == Page.Radio || (IsHostSetting && !hostSettingsFromSetup);

    private static bool Usable => instance && instance!.page != Page.Root;

    private void Awake()
    {
        instance = this;
        nickname = Game.ConfiguredPlayerName;
        capacity = Mathf.Clamp(Game.ConfiguredPlayerCount, 2, 8);
        ip = Game.ConfiguredAddress;
        CoopRooms.Invitation += Invited;
        Draw();
    }

    private void OnDestroy()
    {
        EndEdit();
        ClearNativeMenu();
        CoopRooms.Invitation -= Invited;
        if (instance == this) instance = null;
    }

    private void Invited(RoomInfo room)
    {
        if (!AtTitle || CoopSaves.IsHost || CoopRooms.Active || CoopRooms.Busy) return;
        invite = room;
        steam = chosenNetwork = true;
        Open(Page.Join);
    }

    private void Update()
    {
        if (!Game || Game.IsQuitting) return;
        if (Game.CurrentScene == "Darkwood" && !title) title = Singleton<MainMenu>.Instance;
        if (RootVisible) NativeControls.EnsureTitle(title!);
        if (AtTitle && Game.CoopChangingChapter && page != Page.Busy) Open(Page.Busy);
        if (AtTitle && page != Page.Root && title!.Menu0.activeSelf) title.Menu0.SetActive(false);
        if (!AtTitle && !IsRoomPage && page != Page.Root && Game.CurrentScene != "Darkwood") Hide();
        if (!AtTitle && DarkwoodAdapterRuntime.HostWorldLoaded && Player.Instance)
        {
            if (waitingHost)
            {
                waitingHost = false;
                StartRoom();
                if (!CoopRooms.Active && !CoopRooms.Busy) Open(Page.Room);
            }
            if (Game.State == ConnectionState.Ready) playing = true;
            if (CoopSaves.IsGuest && Game.State == ConnectionState.Failed && !Game.CoopChangingChapter &&
                !Fix.EndingActive && !returning && !GameCore.loadingGame)
            {
                returning = true;
                CoopRooms.Close();
                GameCore.returnToMainMenu();
            }
        }
        // A join can fail before Ready. Clear the return guard on that path too
        // so a second failed attempt cannot strand the guest in a half-loaded world.
        if (AtTitle && (playing || returning) && !Game.CoopChangingChapter && !GameCore.loadingGame)
        {
            playing = false;
            returning = false;
            CoopRooms.Close();
            Open(Page.Choose);
        }
        if (page == Page.Root && CoopSaves.Active && RootVisible && !Game.CoopChangingChapter && !waitingHost)
            Open(Page.Choose);

        if (page == Page.Root && Player.Instance && CoopSaves.Active && GameCore.mainMenu &&
            !GameCore.loadingGame && !Fix.InLobby)
        {
            var pause = Singleton<MainMenu>.Instance;
            if (pause && pause.Menu0 && pause.Menu0.activeInHierarchy) NativeControls.EnsurePause(pause);
        }
        if (IsHostSetting && !CanEditHostSettings)
        {
            if (!hostSettingsFromSetup) Open(Page.Room);
            else if (AtTitle && !GameCore.loadingGame) Open(Page.Choose);
            else Hide();
        }
        if (page == Page.Radio && !CoopRooms.Active) Open(Page.Room);
        if (IsRoomPage && (!Player.Instance || GameCore.loadingGame ||
            pauseMenu && (!GameCore.mainMenu || !pauseMenu!.gameObject.activeInHierarchy))) Hide();
        if (page == Page.Root || editing.Length > 0) return;
        if (Time.realtimeSinceStartup > nextRefresh && (page == Page.Busy && !Fix.InLobby || page == Page.Room || page == Page.Radio ||
            page == Page.Join && revision != CoopRooms.Revision))
        {
            nextRefresh = Time.realtimeSinceStartup + .4f;
            Draw();
        }
    }

    internal void Switch()
    {
        chosenNetwork = true;
        steam = !steam;
        invite = null;
        message = "";
        if (page == Page.Join) Refresh();
        else Draw();
    }

    private void Refresh()
    {
        listOffset = 0;
        CoopRooms.Refresh(steam);
        Draw();
    }

    internal void Open(Page next)
    {
        if (next == Page.Root) { Restore(); return; }
        EndEdit();
        if (page == Page.Root) cursor = UnityEngine.Cursor.visible;
        enteredFrame = Time.frameCount;
        page = next;
        if (!chosenNetwork && (page == Page.Host || page == Page.Join))
        { steam = CoopRooms.SteamAvailable; chosenNetwork = true; }
        if (roomName.Length == 0) roomName = Text("Woodland Cabin");
        editing = message = "";
        selected = 0;
        confirmUntil = 0;
        if (AtTitle) title!.Menu0.SetActive(false);
        if (next == Page.Join) Refresh();
        else Draw();
    }

    private void Hide()
    {
        EndEdit();
        ClearNativeMenu();
        page = Page.Root;
        closedFrame = Time.frameCount;
        var owner = pauseMenu;
        pauseMenu = null;
        if (owner && owner!.Menu0 && !GameCore.loadingGame && Player.Instance && GameCore.mainMenu)
            owner.goToMenu0();
        UnityEngine.Cursor.visible = cursor;
        Draw();
    }

    internal void Restore()
    {
        if (AtTitle && CoopSaves.Active) { Open(Page.Choose); return; }
        Hide();
        if (AtTitle) title!.Menu0.SetActive(true);
    }

    private void Back()
    {
        if (editing.Length > 0) { EndEdit(); Draw(); return; }
        if (page == Page.Busy)
        {
            if (Fix.InLobby) { Fix.LeaveRoom(this); return; }
            if (Game.CoopChangingChapter || GameCore.loadingGame || waitingHost || Game.ClientSaveLoadPending) return;
            CoopRooms.Close();
            Open(Page.Choose);
            return;
        }
        if (IsHostSetting) { ReturnFromHostSettings(); return; }
        if (page == Page.Radio) { Open(Page.Room); return; }
        if (page == Page.Room || page == Page.Choose) Restore();
        else Open(Page.Choose);
    }

    private void Edit(string key, string value)
    {
        editing = key;
        input = value;
        BeginEdit();
    }

    private void CommitEdit()
    {
        var value = CoopRooms.Clean(input, editing == "Name" ? 14 : 24);
        if (value.Length > 0)
        {
            if (editing == "Name") nickname = value;
            if (editing == "RoomName") roomName = value;
            if (editing == "IP") ip = value;
        }
        EndEdit();
        message = "";
        Draw();
    }

    internal bool Valid()
    {
        message = "";
        if (steam && !CoopRooms.SteamAvailable) message = "Steam offline. LAN is available.";
        if (message.Length == 0) Game.ApplyPlayerName(CoopRooms.Clean(nickname, 14), out message);
        if (message.Length == 0) return true;
        Draw();
        return false;
    }

    private void Host()
    {
        if (!Valid()) return;
        if (!CoopSaves.TryHost(slot, out message)) { Draw(); return; }
        waitingHost = true;
        Open(Page.Busy);
    }

    private void StartRoom() => CoopRooms.Host(steam, roomName, capacity, 17777);

    private void Join(RoomInfo info)
    {
        if (!Valid()) return;
        invite = null;
        Open(Page.Busy);
        CoopRooms.Join(info);
        Draw();
    }

    private void Direct()
    {
        var fields = ip.Split(':');
        ushort port = 17777;
        if (fields.Length > 2 || !IPAddress.TryParse(fields[0], out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            (fields.Length > 1 && (!ushort.TryParse(fields[1], out port) || port == 0)))
        { message = "Enter an IPv4 address and optional port."; Draw(); return; }
        Join(new RoomInfo { Name = Text("LAN Room"), Address = address.ToString(), Port = port });
    }

    internal void Note(string caption, float y, float size = 19, bool hot = false, bool literal = false)
    {
        if (string.IsNullOrEmpty(caption)) return;
        if (!literal)
        {
            Fix.ExplainConnection(ref caption);
            caption = Fix.Translate(caption);
        }
        lines.Add(new Row { Label = caption, Y = y, Size = size, Hot = hot });
    }
    internal void Option(string key, string text, float y, Action click, float size = 20)
    {
        Fix.VoiceAction(key, ref text, ref size, ref click);
        lines.Add(new Row { Key = key, Label = text, Y = y, Click = click, Size = size });
    }

    private void DisplayRows(float top)
    {
        void Toggle(string id,string name,BepInEx.Configuration.ConfigEntry<bool> setting,float y)
        {
            Option(id,name+"    "+(setting.Value?Text("On"):Text("Off")),y,
                () => { setting.Value=!setting.Value;Draw(); },17);
        }
        Toggle("VoiceDisplay",Text("Show voice status"),ControlGuide.ShowVoice,top);
        Toggle("PingDisplay",Text("Show ping"),ControlGuide.ShowPing,top-37);
        Toggle("NameDisplay",Text("Show player names"),ControlGuide.ShowNames,top-74);
    }

    internal void Draw()
    {
        nativeDirty = true;
        lines.Clear();
        revision = CoopRooms.Revision;
        string network = Text(steam ? "Steam Friends" : "LAN");
        switch (page)
        {
            case Page.Root:
                Option("Multiplayer", "Multiplayer", 0, () => Open(Page.Choose));
                break;
            case Page.Choose:
                Note("Multiplayer", 187, 32);
                if (!CoopSaves.Active && !Game.SaveGuardActive) Option("Host", "Host", 117, () => Open(Page.Host), 25);
                if (!CoopSaves.IsHost) Option("Join", "Join", 61, () => Open(Page.Join), 25);
                DisplayRows(8);
                if (CoopSaves.Active || Game.SaveGuardActive)
                {
                    Note("Restart to change saves.", -105, 19, true);
                    Option("Quit", Text("Exit game"), -160, Application.Quit);
                }
                else Option("Back", "Back", -158, Back);
                break;
            case Page.Host:
                Note("Host Game", 207, 29);
                Option("HostNet", Text("Network") + "    " + network, 157, Switch);
                Option("Name", Text("Player") + "    " + nickname, 119, () => Edit("Name", nickname));
                Option("RoomName", Text("Room") + "    " + roomName, 81, () => Edit("RoomName", roomName));
                Option("Capacity", Text("Players") + "    " + capacity, 43, () => { capacity = capacity == 8 ? 2 : capacity + 1; Draw(); });
                bool used = CoopSaves.HasWorld(slot);
                Option("World", Text("Co-op save") + "    " + slot + " · " + Text(used ? "Continue" : "New world"), 5,
                    () => { slot = slot % 5 + 1; message = ""; Draw(); });
                Option("EnemyDifficulty", Text("Combat settings"), -33, ()=>OpenHostSettings(Page.Difficulty));
                MorningOption(-71);
                if (used)
                {
                    Option("Launch", Text("Continue"), -122, Host, 20);
                }
                else
                {
                    Option("Lobby", "Host the prologue", -119, () => Fix.CreateLobby(this), 22);
                    Option("Launch", "Host without prologue", -157, Host, 18);
                }
                Option("Back", "Back", -204, Back, 17);
                break;
            case Page.Join:
                Note("Join Game", 192, 29);
                Option("JoinNet", Text("Network") + "    " + network, 138, Switch);
                Option("Name", Text("Player") + "    " + nickname, 95, () => Edit("Name", nickname));
                var choices = CoopRooms.Rooms.ToList();
                if (invite != null) { choices.RemoveAll(r => r.Lobby == invite.Lobby); choices.Insert(0, invite); }
                int index = 0;
                foreach (var choice in choices.Skip(listOffset).Take(3))
                    Option("Room" + index, choice.Label, 47 - 34 * index++, () => Join(choice), 16);
                if (index == 0) Note(steam ? "No friend lobbies." : "No rooms found yet.", 26, 18);
                if (choices.Count > listOffset + 3) Option("Refresh", "Next page", -64, () => { listOffset += 3; Draw(); }, 17);
                else Option("Refresh", "Refresh", -64, Refresh, 17);
                if (!steam)
                {
                    Option("IP", Text("Address") + "    " + ip, -110, () => Edit("IP", ip), 18);
                    Option("Direct", "Connect", -151, Direct, 19);
                }
                Option("Back", "Back", -201, Back, 17);
                break;
            case Page.Busy:
                if (Fix.InLobby) { Fix.DrawRoom(this); break; }
                Note(waitingHost ? "Preparing your world" : Game.CoopChangingChapter ? "Changing chapter" : "Lobby", 134, 29);
                Note(!string.IsNullOrEmpty(Game.SessionError) ? Game.SessionError : CoopRooms.Status, 42, 19, true);
                Note(Game.TransferProgress.Length == 0 ? Game.StateDisplay : Game.TransferProgress, -15, 17);
                if (!Game.CoopChangingChapter && !GameCore.loadingGame && !waitingHost && !Game.ClientSaveLoadPending)
                    Option("Back", "Back", -161, Back);
                break;
            case Page.Morning:
                DrawMorning();
                break;
            case Page.Difficulty:
            case Page.EnemyTypes:
            case Page.EnemyValues:
                DrawDifficulty();
                break;
            case Page.Radio:
                Fix.RadioRows(this);
                Option("Back", "Back", -198, Back);
                break;
            case Page.Room:
                Note("Lobby", 201, 30);
                Note(CoopRooms.Active ? CoopRooms.RoomName : "Local world   ·   Room closed", 158, literal: CoopRooms.Active);
                if (CoopRooms.Active && Game.IsHost && CoopRooms.IsSteam) Option("Invite", "Invite friends", 117, CoopRooms.Invite);
                if (CoopRooms.Active) Option("Radio",Text("Walkie-talkie"),Game.IsHost ? 79 : 45,()=>Open(Page.Radio));
                if (CoopRooms.Active && Game.IsHost)
                {
                    Option("EnemyDifficulty",Text("Combat settings"),41,()=>OpenHostSettings(Page.Difficulty));
                    MorningOption(3);
                }
                if (CoopRooms.Active || CoopRooms.Busy)
                {
                    Option("EndRoom", Game.IsHost ? (Time.realtimeSinceStartup < confirmUntil ? "Click again to disconnect everyone" : "Close room") : "Leave room", -35, () => {
                        if (Game.IsHost && Time.realtimeSinceStartup >= confirmUntil) { confirmUntil = Time.realtimeSinceStartup + 4; Draw(); return; }
                        bool guest = Game.IsClient;
                        if (guest) Fix.FlushOwnedItems();
                        CoopRooms.Close(); Hide();
                        if (guest) { returning = true; GameCore.returnToMainMenu(); }
                    });
                }
                else if (CoopSaves.IsHost)
                {
                    Option("ReopenNet", Text("Network") + "    " + network, 32, Switch);
                    Option("Reopen", "Reopen room", -33, StartRoom);
                    Note(CoopRooms.Status, -93, 17, true);
                }
                if(CoopRooms.Active) DisplayRows(-75);
                Option("Back", "Back", -196, Back);
                break;
        }
        if(page==Page.Host || page==Page.Join || page==Page.Room && !CoopRooms.Active ||
           page==Page.Busy && Fix.InLobby && !CoopRooms.Active)
            lines.Add(new Row { Key="MicWarning", Label=Text("WARNING: Mic always on in multiplayer. No in-game mute."),
                Y=-244, Size=18, Warning=true });
        if (!string.IsNullOrEmpty(message)) Note(message, -278, 15, true);

    }

    [HarmonyPatch(typeof(MainMenu), "Update")]
    private static class SuspendTitle
    {
        private static bool Prefix() => !Usable;
    }
}
