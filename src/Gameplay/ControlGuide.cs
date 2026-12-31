// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using UnityEngine;

namespace DarkwoodTogether;

// Optional local controls use the owner's live config entries. Nothing here goes on the wire.
public static class ControlGuide
{
    internal sealed class Field
    {
        internal readonly ConfigEntry<KeyCode> Entry;
        internal readonly string En, HelpEn;
        internal readonly string? Zh, HelpZh;
        internal readonly bool Hold;
        internal Field(ConfigEntry<KeyCode> entry, string? zh, string en, string? helpZh, string helpEn, bool hold = false)
        {
            Entry = entry;
            Zh = zh;
            En = en;
            HelpZh = helpZh;
            HelpEn = helpEn;
            Hold = hold;
        }
        internal string Label => Fix.English ? En : Zh ?? Fix.Translate(En);
        internal KeyCode Key => Entry.Value;
        internal string Hint => (Fix.English ? HelpEn : HelpZh ?? Fix.Translate(HelpEn)).Replace("{0}", Display(Key));
    }

    internal static readonly List<Field> Main = new List<Field>();
    internal static readonly List<Field> Extra = new List<Field>();
    internal static Func<bool>? LocalVisible;
    public static bool IsOpen => NativeControls.Editing || InRoomMenu;
    internal static bool InRoomMenu => CoopMenu.instance && CoopMenu.instance!.page != CoopMenu.Page.Root;
    internal static bool InputBlocked => IsOpen || LocalVisible?.Invoke() == true;
    // Compatibility with clients that look up this property at startup.
    public static KeyCode Room => KeyCode.None;
    internal static KeyCode Revive => Main[0].Key;
    internal static KeyCode Previous => Main[1].Key;
    internal static KeyCode Next => Main[2].Key;
    internal static KeyCode Confirm => Main[3].Key;
    internal static KeyCode Radio => Main[5].Key;


    internal static KeyCode Back => Main[4].Key;
    internal static bool IsConfirm(KeyCode k) => k == Confirm || Confirm == KeyCode.Return && k == KeyCode.KeypadEnter;
    // Printable shortcuts must stay typeable in names, addresses and room names.
    private static bool NonText(KeyCode k) => k >= KeyCode.F1 && k <= KeyCode.F15 ||
        k >= KeyCode.UpArrow && k <= KeyCode.PageDown || k == KeyCode.Escape;
    internal static bool TextBack(KeyCode k) => NonText(k) && k == Back;
    internal static bool TextConfirm(KeyCode k) => NonText(k) && k == Confirm;
    internal static string Navigation => Fix.Format(
        $"{Display(Previous)} / {Display(Next)} to select    ·    {Display(Confirm)} to confirm    ·    {Display(Back)} to go back");

    internal static string Display(KeyCode key) => key switch
    {
        KeyCode.Return => "Enter", KeyCode.KeypadEnter => "Num Enter", KeyCode.Escape => "Esc",
        KeyCode.UpArrow => "Up arrow", KeyCode.DownArrow => "Down arrow",
        KeyCode.LeftArrow => "Left arrow", KeyCode.RightArrow => "Right arrow",
        KeyCode.LeftControl => "Left Ctrl", KeyCode.RightControl => "Right Ctrl",
        >= KeyCode.Alpha0 and <= KeyCode.Alpha9 => ((int)key - (int)KeyCode.Alpha0).ToString(),
        _ => key.ToString()
    };

    internal static ConfigEntry<bool> ShowVoice = null!, ShowPing = null!, ShowNames = null!, ReceiveRadio = null!;
    internal static void Init(ConfigFile config)
    {
        ShowVoice=config.Bind("Display","ShowVoice",true,"Show voice and radio status while playing.");
        ReceiveRadio=config.Bind("Voice","ReceiveRadio",true,"Hear incoming radio transmissions. Nearby voices are independent.");
        ShowPing=config.Bind("Display","ShowPing",true,"Show connection latency while playing.");
        ShowNames=config.Bind("Display","ShowPlayerNames",true,"Show the names of other players in sight.");
        Main.Clear();
        void Bind(string name, KeyCode key, string en, string enTip, bool hold = false)
        {
            var entry = config.Bind("Keyboard", name, key, en);
            if (entry.Value == KeyCode.None) entry.Value = key;
            Main.Add(new Field(entry, null, en, null, enTip, hold));
        }
        Bind("Revive", KeyCode.F, "Revive teammate",
            "Close menus and hold {0} beside a downed teammate for 7 seconds.", true);
        Bind("Previous", KeyCode.UpArrow, "Previous option", "Move up in the multiplayer menu.");
        Bind("Next", KeyCode.DownArrow, "Next option", "Move down in the multiplayer menu.");
        Bind("Confirm", KeyCode.Return, "Confirm", "Choose a menu option. At a story checkpoint, gather and hold {0} to continue.");
        Bind("Back", KeyCode.Escape, "Back", "Go back one step. Esc also cancels text entry.");
        Bind("WalkieTalkie", KeyCode.T, "Transmit over radio", "Press to transmit. Press again to stop. Set Receive in the Walkie-talkie menu. Nearby players still hear you.");


    }

    // The owning plugin retains its own settings. Only bindings belong in the controls list.
    public static void RegisterSection(Func<bool> visible)
    {
        ClearSection();
        LocalVisible = visible;
    }

    public static void RegisterField(ConfigEntry<KeyCode> entry, string zh, string en, string helpZh, string helpEn, bool hold)
    {
        if (entry == null) throw new ArgumentNullException(nameof(entry));
        if (!Extra.Exists(f => f.Entry == entry))
            Extra.Add(new Field(entry,zh,en,helpZh,helpEn,hold));
    }

    public static void ClearSection()
    {
        Extra.Clear();
        LocalVisible = null;
    }
}
