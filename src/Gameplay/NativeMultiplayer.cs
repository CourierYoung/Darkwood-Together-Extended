// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;
using System.Collections.Generic;
using System.Linq;
using DarkwoodTogether;
using HarmonyLib;
using UnityEngine;
using GameCore = global::Core;

namespace DarkwoodMultiplayerFramework.DarkwoodAdapter;

internal sealed partial class CoopMenu
{
    private sealed class NativeLine
    {
        internal Row row = null!;
        internal tk2dTextMesh mesh = null!;
        internal Button? button;
        internal BoxCollider? hit;
        internal Color normal;
        internal bool headline;
        internal int option = -1;
    }

    private GameObject? sheet;
    private readonly List<NativeLine> rendered = new List<NativeLine>();
    private readonly List<NativeLine> choices = new List<NativeLine>();
    private int enteredFrame = -1, lastMove;
    private static int closedFrame = -1;
    private bool nativeDirty = true, wasPlaying;
    private Vector3 previousMouse;
    private Page renderedPage;
    private string renderedEdit = "";
    private float nextRender;
    private static readonly Color White = new Color(.94f,.94f,.94f);
    private static readonly Color Grey = new Color(.67f,.67f,.67f);
    private static readonly Color Muted = new Color(.58f,.58f,.58f);
    private static readonly Color Accent = new Color(.86f,.75f,.55f);


    private bool InWorld => IsRoomPage && Player.Instance;
    private static bool BlockInput => Time.frameCount == closedFrame ||
        Usable && (instance!.AtTitle || instance.InWorld);

    // A failed room start can also open this page without an active pause menu.
    [HarmonyPatch(typeof(InputScript), "LateUpdate")]
    private static class MenuInput
    {
        private static bool Prefix() => !BlockInput;
    }

    [HarmonyPatch]
    private static class StopWorldInput
    {
        private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Player), "FindInput");
            yield return AccessTools.Method(typeof(Player), "FindInputController");
        }
        private static bool Prefix(Player __instance) =>
            __instance != Player.Instance || (!BlockInput && !LiveEscape.CapturesInput);
    }

    [HarmonyPatch(typeof(InventoryController), "Update")]
    private static class StopInventoryInput
    {
        private static bool Prefix() => !BlockInput && !LiveEscape.CapturesInput && !LiveEscape.GuestPaused;
    }

    private void LateUpdate()
    {
        if (!Game || Game.IsQuitting || page == Page.Root || (!AtTitle && !InWorld))
        {
            if (sheet) ClearNativeMenu();
            return;
        }
        if (Time.realtimeSinceStartup < nextRender) return;
        try
        {
            var menu = Singleton<MainMenu>.Instance;
            if (!menu || !menu.optionsBtn || !GameCore.CamUI) return;
            var parent = InWorld && !pauseMenu ? Singleton<UI>.Instance.transform : menu.transform;
            if (!parent || !parent.gameObject.activeInHierarchy) return;
            if (!sheet || sheet!.transform.parent != parent || wasPlaying != InWorld)
            {
                ClearNativeMenu();
                sheet = new GameObject("MultiplayerMenu");
                sheet.layer = menu.optionsBtn.layer;
                sheet.transform.SetParent(parent,false);
                wasPlaying = InWorld;
                nativeDirty = true;
            }

            // Use the existing menu's camera depth and resolution, including ultrawide displays.
            float s = Mathf.Min(GameCore.ResolutionHeightModifier,GameCore.ResolutionWidthModifier);
            var outer = parent.lossyScale;
            var root = sheet!.transform;
            root.position = new Vector3(Screen.width*.5f,menu.optionsBtn.transform.position.y,Screen.height*.5f);
            root.localScale = new Vector3(s/outer.x,1f/outer.y,s/outer.z);
            if (nativeDirty) Present();

            if (Time.frameCount <= enteredFrame || !Application.isFocused) return;
            UnityEngine.Cursor.visible = true;
            if (editing.Length != 0 && ReadEditor()) return;
            if (Navigate()) return;
            Highlight();
        }
        catch (Exception ex)
        {
            ClearNativeMenu();
            nextRender = Time.realtimeSinceStartup + 1f;
            Fix.Warning("Native multiplayer menu",ex);
            if (Input.GetKeyDown(KeyCode.Escape)) Back();
        }
    }

    private void ClearNativeMenu()
    {
        if (sheet) { sheet!.SetActive(false); Destroy(sheet); }
        sheet = null;
        rendered.Clear();
        choices.Clear();
        nativeDirty = true;
    }

    private void Present()
    {
        var source = editing.Length > 0 ? EditorRows() : lines;
        bool same = page == renderedPage && renderedEdit == editing && rendered.Count == source.Count;
        for (int i=0; same && i<source.Count; i++)
        {
            var a = rendered[i].row;
            var b = source[i];
            same = a.Key == b.Key && a.Size == b.Size && a.Y == b.Y && (a.Click == null) == (b.Click == null);
        }
        if (!same)
        {
            foreach (var part in rendered)
            {
                if (!part.mesh) continue;
                part.mesh.gameObject.SetActive(false);
                Destroy(part.mesh.gameObject);
            }
            rendered.Clear();
            choices.Clear();
            if (renderedPage != page || renderedEdit != editing) selected = 0;
            renderedPage = page;
            renderedEdit = editing;
            previousMouse = Input.mousePosition;
            lastMove = 0;
        }
        for (int i=0; i<source.Count; i++)
        {
            var row = source[i];
            if (same)
            {
                var part = rendered[i];
                if (part.row.Label != row.Label || part.row.Hot != row.Hot)
                {
                    part.row = row;
                    Caption(part);
                }
                else part.row = row;
                continue;
            }
            bool titleStyle = (row.Click == null && row.Size >= 26 && page != Page.Busy)
                || (row.Click != null && page == Page.Choose && row.Size >= 20);
            string id = row.Key.Length == 0 ? "Caption"+i : row.Key;
            var item = new NativeLine { row = row, headline = titleStyle };
            var mesh = NativeControls.Label(sheet!.transform,id,0,row.Y,"",TextAnchor.MiddleCenter,White,titleStyle);
            item.mesh = mesh;

            mesh.transform.localPosition = new Vector3(0,0,row.Y);
            mesh.maxChars = 240;
            mesh.formatting = false;
            if (row.Click != null)
            {
                item.option = choices.Count;
                choices.Add(item);
                var b = NativeControls.Fire(mesh,200,Mathf.Min(35,row.Size+13),0,() => Activate(item));
                item.button = b;
                item.hit = b.GetComponent<BoxCollider>();
                // World buttons use the same collider and getClicked handler without opening
                // a global pause menu. At the title, Button.Update owns the mouse normally.
                if (InWorld) b.enabled = false;
            }
            Caption(item);
            rendered.Add(item);
        }
        selected = Mathf.Clamp(selected,0,Math.Max(0,choices.Count-1));
        nativeDirty = false;
        Highlight();
    }

    private void Caption(NativeLine item)
    {
        var row = item.row;
        var mesh = item.mesh;
        var value = row.Label.Replace('\n',' ').Replace('\r',' ');
        if (value.Length > 230) value = value.Substring(0,227)+"...";
        if (item.headline && English) value = value.ToUpperInvariant();
        bool useChinese=NativeControls.SelectFont(mesh,value,item.headline);
        float size = item.headline ? (row.Size >= 26 ? 1.34f : row.Size >= 24 ? 1.24f : 1.06f) :
            Mathf.Clamp(row.Size / 11.7f,1.22f,2.2f);
        if (useChinese) size = item.headline ? Mathf.Clamp(row.Size/12f,1.72f,2.55f)
            : Mathf.Clamp(row.Size/12.5f,1.19f,2.15f);
        var color =
            row.Warning ? new Color(.96f,.29f,.24f) : row.Hot ? Accent : item.headline || row.Size >= 26 ? White : item.button ? Grey : Muted;
        item.normal = color;
        mesh.color = color;
        mesh.useGradient = item.headline;
        if (item.headline) mesh.color2 = new Color(.53f,.53f,.53f);
        mesh.text = value;
        mesh.scale = new Vector3(size,size,1);
        mesh.ForceBuild();
        var dimensions = mesh.GetEstimatedMeshBoundsForString(value).size;
        float allowed = Mathf.Min(830f,Screen.width / Mathf.Max(.25f,sheet!.transform.lossyScale.x) - 90f);
        float width = Mathf.Max(1,dimensions.x);
        if (width > allowed)
        {
            size *= allowed/width;
            width = allowed;
            mesh.scale = new Vector3(size,size,1);
            mesh.ForceBuild();
        }
        if (item.button && item.hit)
        {
            item.button!.baseColor = color;
            var bounds = item.hit!.size;
            bounds.x = Mathf.Max(133f,width+34);
            item.hit.size = bounds;
        }
    }

    private void Activate(NativeLine item)
    {
        if (page == Page.Root || !Application.isFocused || Time.frameCount <= enteredFrame ||
            !sheet || !item.mesh || !item.mesh.gameObject.activeInHierarchy || item.row.Click == null) return;
        selected = item.option;
        enteredFrame = Time.frameCount;
        item.row.Click();
    }

    private bool Navigate()
    {
        bool pad = Singleton<Globals>.Instance.controllerMode;
        var rewired = Singleton<InputScript>.Instance.rewiredPlayer;
        if (Input.GetKeyDown(KeyCode.Escape) || (editing.Length == 0 && Input.GetKeyDown(ControlGuide.Back)) ||
            pad && (rewired.GetButtonDown("B") || rewired.GetButtonDown("Start")))
        {
            Back();
            return true;
        }
        if (choices.Count == 0) return false;
        int direction = 0;
        if (pad)
        {
            float axis = rewired.GetAxisRaw("Dpad Vertical");
            int now = axis > .55f ? -1 : axis < -.55f ? 1 : 0;
            if (now != lastMove) direction = now;
            lastMove = now;
        }
        if (editing.Length == 0)
        {
            if (Input.GetKeyDown(ControlGuide.Next)) direction = 1;
            if (Input.GetKeyDown(ControlGuide.Previous)) direction = -1;
        }
        if (direction != 0) selected = (selected+choices.Count+direction)%choices.Count;
        if (pad && rewired.GetButtonDown("A") || editing.Length == 0 &&
            (Input.GetKeyDown(ControlGuide.Confirm) || ControlGuide.Confirm == KeyCode.Return && Input.GetKeyDown(KeyCode.KeypadEnter)))
        {
            choices[selected].button!.getClicked(true,false);
            return true;
        }

        var mouse = Input.mousePosition;
        bool moved = (previousMouse-mouse).sqrMagnitude > .1f;
        previousMouse = mouse;
        if (!moved && !Input.GetMouseButtonDown(0)) return false;
        var ray = GameCore.CamUI.GetComponent<Camera>().ScreenPointToRay(mouse);
        foreach (var item in choices)
        {
            if (!item.hit || !item.hit!.Raycast(ray,out _,2000f)) continue;
            selected = item.option;
            if (InWorld && Input.GetMouseButtonDown(0))
            {
                item.button!.getClicked(true,false);
                return true;
            }
            break;
        }
        return false;
    }

    private void Highlight()
    {
        foreach (var item in choices)
        {
            bool chosen = selected == item.option;
            item.mesh.color = chosen ? Color.white : item.normal;
            if (item.headline)
                item.mesh.color2 = chosen ? new Color(.8f,.8f,.8f) : new Color(.45f,.45f,.45f);
        }
    }

    private IMECompositionMode priorIme;
    private Vector2 priorCursor;
    private int caret;
    private bool replaceOnType, ownsIme;
    private string lastComposition = "";

    private void BeginEdit()
    {
        enteredFrame = Time.frameCount;
        caret = input.Length;
        replaceOnType = true;
        lastComposition = "";
        priorIme = Input.imeCompositionMode;
        priorCursor = Input.compositionCursorPos;
        ownsIme = true;
        Input.imeCompositionMode = editing == "IP" ? IMECompositionMode.Off : IMECompositionMode.On;
        Input.compositionCursorPos = new Vector2(Screen.width*.5f,Screen.height*.5f);
        nativeDirty = true;
    }

    private void EndEdit()
    {
        if (ownsIme)
        {
            Input.imeCompositionMode = priorIme;
            Input.compositionCursorPos = priorCursor;
            ownsIme = false;
        }
        editing = "";
    }

    private List<Row> EditorRows()
    {
        var name = editing == "IP" ? Text("Host address") :
            editing == "Name" ? Text("Player name") : Text("Room name");
        string composition = Input.compositionString ?? "";
        string value = replaceOnType && composition.Length == 0 ? "[ "+input+" ]" :
            replaceOnType ? composition+"|" : input.Insert(caret,composition+"|");
        return new List<Row> {
            new Row { Key = "Editing", Label = name, Size = 30, Y = 155 },
            new Row { Key = "Input", Label = value, Size = 26, Y = 66, Hot = true },
            new Row { Key = "Submit", Label = Text("Confirm"), Size = 22, Y = -24, Click = CommitEdit },
            new Row { Key = "Cancel", Label = Text("Cancel"), Size = 19, Y = -84, Click = Back }
        };
    }

    private void InsertText(string text)
    {
        int limit = editing == "Name" ? 14 : 24;
        foreach (var c in text)
        {
            if (char.IsControl(c) || char.IsSurrogate(c) || c == '<' || c == '>' || c == '|') continue;
            if (editing == "IP" && !((c >= '0' && c <= '9') || c == '.' || c == ':')) continue;
            if (replaceOnType) { input = ""; caret = 0; replaceOnType = false; }
            if (input.Length >= limit) break;
            input = input.Insert(caret++,c.ToString());
            nativeDirty = true;
        }
    }

    private bool ReadEditor()
    {
        string pending = Input.compositionString ?? "";
        bool composing = pending.Length > 0 || lastComposition.Length > 0;
        if (lastComposition != pending) { nativeDirty = true; lastComposition = pending; }
        bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        if (ctrl && Input.GetKeyDown(KeyCode.A)) { replaceOnType = true; nativeDirty = true; return true; }
        if (ctrl && Input.GetKeyDown(KeyCode.V)) { InsertText(GUIUtility.systemCopyBuffer ?? ""); return true; }
        if (!composing)
        {
            if (Input.GetKeyDown(KeyCode.Escape) || ControlGuide.TextBack(ControlGuide.Back) && Input.GetKeyDown(ControlGuide.Back))
            { Back(); return true; }
            if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) ||
                ControlGuide.TextConfirm(ControlGuide.Confirm) && Input.GetKeyDown(ControlGuide.Confirm))
            { CommitEdit(); return true; }
            bool left = Input.GetKeyDown(KeyCode.LeftArrow), right = Input.GetKeyDown(KeyCode.RightArrow);
            bool home = Input.GetKeyDown(KeyCode.Home), end = Input.GetKeyDown(KeyCode.End);
            if (left || right || home || end)
            {
                if (home || left && replaceOnType) caret = 0;
                else if (end || right && replaceOnType) caret = input.Length;
                else caret = Mathf.Clamp(caret+(right ? 1 : -1),0,input.Length);
                replaceOnType = false;
                nativeDirty = true;
                return true;
            }
            bool del = Input.GetKeyDown(KeyCode.Delete);
            if (del || Input.GetKeyDown(KeyCode.Backspace))
            {
                if (replaceOnType) { input = ""; caret = 0; }
                else if (del && caret < input.Length) input = input.Remove(caret,1);
                else if (!del && caret > 0) input = input.Remove(--caret,1);
                replaceOnType = false;
                nativeDirty = true;
                return true;
            }
        }
        if (!ctrl && !string.IsNullOrEmpty(Input.inputString)) InsertText(Input.inputString);
        return composing;
    }
}
