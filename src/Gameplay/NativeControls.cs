// SPDX-License-Identifier: LicenseRef-MITNC-1.1
using System;
using System.Collections.Generic;
using System.Linq;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;
using HarmonyLib;
using UnityEngine;
using Field = DarkwoodTogether.ControlGuide.Field;

namespace DarkwoodTogether;

internal sealed class NativeControls : MonoBehaviour
{
    private static MainMenu Menu => Singleton<MainMenu>.Instance;
    private static ControlsMenu Controls => Menu.ControlsMenu;
    private static NativeControls? active;
    private static Button? titleEntry;
    private static int blockThrough = -1;
    private static bool Capturing => active && active!.capture != null;
    internal static bool Editing => Time.frameCount <= blockThrough || active && active!.isActiveAndEnabled;
    private static readonly Color Quiet = Gray(.56f), Normal = Gray(.735f), Bright = Gray(.94f), Warm = new Color(.855f,.687f,.425f);
    private static Color Gray(float value) => new Color(value,value,value);
    private static string L(string en) => Fix.Translate(en);
    private static readonly KeyCode[] Keyboard = Enum.GetValues(typeof(KeyCode)).Cast<KeyCode>()
        .Where(k => k > KeyCode.None && k < KeyCode.Mouse0).Distinct().ToArray();
    private static tk2dFontData BodyFont => Controls.transform.Find("Keyboard").GetComponent<tk2dTextMesh>().font;
    private static tk2dFontData HeadFont => Singleton<FontsDB>.Instance.fonts.First(f => f.fontType == tk2dFontData.FontType.bebas_30px);

    // The stock Chinese Bebas atlas contains only a small selection of glyphs.
    // Use the game's full Chinese body font for native buttons and dialog rows.
    internal static bool SelectFont(tk2dTextMesh mesh,string value,bool title)
    {
        bool chinese = !Fix.English || value.Any(c=>c >= '\u2e80');
        var db = Singleton<FontsDB>.Instance;
        var data = chinese && db && db.tahoma_11px_light_AA_zh
            ? db.tahoma_11px_light_AA_zh : title ? HeadFont : BodyFont;
        mesh.dontChangeForZH=true;
        if(mesh.font!=data)mesh.font=data;
        return chinese;
    }

    private static bool Covers(tk2dFontData font,string label)
    {
        if(!font || !font.inst)return false;
        var data=font.inst;
        data.InitDictionary();
        foreach(char c in label)
        {
            if(char.IsWhiteSpace(c))continue;
            var glyph=data.useDictionary ? data.charDict.TryGetValue(c,out var ch)?ch:null :
                c<data.chars.Length?data.chars[c]:null;
            if(glyph==null || glyph.advance<=0 || glyph.p0==glyph.p1)return false;
        }
        return true;
    }

    private static void SetEntryText(tk2dTextMesh mesh,string label)
    {
        bool zh=SelectFont(mesh,label,true);
        var scale=new Vector3(1.26f,1.32f,1);
        if(zh)
        {
            var stock=Menu.optionsBtn.GetComponent<Button>()?.textMesh;
            // Match Options exactly when its font has the required letters.
            if(stock && Covers(stock!.font,label))
            {
                mesh.font=stock.font;
                scale=stock.scale;
            }
            else scale=new Vector3(2.35f,2.35f,1);
        }
        mesh.text=label;
        mesh.scale=scale;
        mesh.ForceBuild();
    }

    private static void RefreshEntry(Button button,string label)
    {
        if(!button || !button.textMesh || button.textMesh.text==label)return;
        foreach(var layer in button.GetComponentsInChildren<tk2dTextMesh>(true))
            SetEntryText(layer,label);
    }

    internal static tk2dTextMesh Label(Transform parent, string name, float x, float z, string text,
        TextAnchor side, Color color, bool title = false, float scale = 1)
    {
        var g = Core.AddPrefab("UI/MainMenu/controls_name", new Vector3(x,55,z), Quaternion.Euler(90,0,0), parent.gameObject, false);
        g.name = name;
        var scaler = g.GetComponent<ScaleToResolution>();
        if (scaler) { scaler.enabled = false; Destroy(scaler); }
        g.transform.localScale = Vector3.one;
        var loc = g.GetComponent<LocalizedText>();
        if (loc) { loc.enabled = false; Destroy(loc); }
        var m = g.GetComponent<tk2dTextMesh>();
        SelectFont(m,text,title);
        m.formatting = false;
        m.maxChars = 150;
        m.anchor = side;
        m.text = text;
        m.color = color;
        m.scale = new Vector3(scale,scale,1);
        m.ForceBuild();
        return m;
    }

    internal static Button Fire(tk2dTextMesh mesh, float width, float height, float offset, Action action)
    {
        var g = mesh.gameObject;
        var c = g.GetComponent<BoxCollider>() ?? g.AddComponent<BoxCollider>();
        c.size = new Vector3(width,height,1);
        c.center = new Vector3(offset,0,0);
        var b = g.AddComponent<Button>();
        b.textMesh = mesh;
        b.baseColor = mesh.color;
        b.rolloverColor = Color.white;
        b.OnFire = action;
        b.function = "";
        return b;
    }

    // The extra button belongs to Menu0, so normal scene changes and fades also hide it.
    internal static void EnsureTitle(MainMenu menu)
    {
        if (!menu.playBtn || !menu.playBtn.activeInHierarchy || !menu.optionsBtn) return;
        if (titleEntry && titleEntry!.transform.parent == menu.optionsBtn.transform.parent)
        {
            RefreshEntry(titleEntry,L("MULTIPLAYER"));
            if (menu.quitBtn.GetComponent<PositionMe>().offset.y != -150) Arrange(menu);
            return;
        }
        try
        {
            var mesh = Entry(menu,L("MULTIPLAYER"),28.5f);
            titleEntry = Fire(mesh,194,40,0,() => {
                if (CoopMenu.instance && !ControlGuide.InputBlocked && !Core.loadingGame && !Core.forbidInputs)
                    CoopMenu.instance!.Open(CoopMenu.Page.Choose);
            });
            Arrange(menu);
            IncludeTitle.Postfix(menu);
        }
        catch (Exception e) { Fix.Warning("Multiplayer title button",e); }
    }

    private static tk2dTextMesh Entry(MainMenu menu,string label,float offsetY)
    {
        var origin = menu.optionsBtn.transform;
        var mesh = Label(origin.parent,"Multiplayer",0,0,label,TextAnchor.MiddleCenter,Gray(.96f),true);
        var item = mesh.transform;
        item.localScale = origin.localScale;
        item.localPosition = origin.localPosition;
        var pos = mesh.gameObject.AddComponent<PositionMe>();
        pos.screenAnchor = ScreenAnchor.MiddleCenter;
        pos.offset = new Vector2(0,offsetY);
        pos.init();
        mesh.color2 = Gray(.52f);
        mesh.useGradient = true;
        SetEntryText(mesh,label);
        foreach (var edge in new[] { true, false })
        {
            var layer = Label(item,edge ? "TitleRim" : "TitleInset",0,0,mesh.text,TextAnchor.MiddleCenter,Gray(edge ? .88f : .58f),true);
            layer.font=mesh.font;
            layer.scale=mesh.scale;
            layer.color2 = Gray(edge ? .48f : .34f);
            layer.useGradient = true;
            layer.transform.localRotation = Quaternion.identity;
            layer.transform.localPosition = edge ? new Vector3(-1.04f,.3f,.11f) : new Vector3(.73f,-.68f,.24f);
            layer.ForceBuild();
        }
        return mesh;
    }

    private static Button? roomEntry, pauseEntry;
    private static float roomOffset;
    private static string PauseLabel => LiveEscape.PausedByHost
        ? L("UNPAUSE GAME") : L("PAUSE GAME");

    private static void RefreshPauseLabel()
    {
        if(pauseEntry)RefreshEntry(pauseEntry!,PauseLabel);
    }

    internal static void EnsurePause(MainMenu menu)
    {
        if (!menu.ResumeBtn || !menu.ResumeBtn.gameObject.activeInHierarchy || !menu.optionsBtn) return;
        try
        {
            var resume = menu.ResumeBtn.GetComponent<PositionMe>();
            if (!roomEntry || roomEntry!.transform.parent != menu.optionsBtn.transform.parent)
            {
                roomOffset = resume ? resume.offset.y : 120f;
                pauseEntry = null;
                var mesh = Entry(menu,Fix.English ? "MULTIPLAYER" : L("Lobby"),roomOffset);
                roomEntry = Fire(mesh,194,40,0,() => {
                    if (CoopMenu.instance && !ControlGuide.InputBlocked)
                        CoopMenu.instance!.OpenFromPause(menu);
                });
            }
            if (!roomEntry.gameObject.activeSelf) roomEntry.gameObject.SetActive(true);
            RefreshEntry(roomEntry,Fix.English ? "MULTIPLAYER" : L("Lobby"));
            bool show = LiveEscape.CanPause(menu);
            if (show && !pauseEntry)
            {
                var mesh = Entry(menu,PauseLabel,roomOffset+60f);
                mesh.gameObject.name = "PauseGame";
                pauseEntry = Fire(mesh,216,40,0,() => {
                    LiveEscape.Toggle(menu);
                    RefreshPauseLabel();
                });
            }
            if (pauseEntry && pauseEntry!.gameObject.activeSelf != show)
            {
                pauseEntry.gameObject.SetActive(show);
                if (!show && menu.controllerButtons.Remove(pauseEntry) && Singleton<Globals>.Instance.controllerMode)
                    menu.populateMainOptionsButtons();
            }
            if (show) RefreshPauseLabel();
            var y = roomOffset + (show ? 120f : 60f);
            if (resume && resume.offset.y != y)
            {
                resume.offset = new Vector2(resume.offset.x,y);
                resume.init();
            }
            IncludeTitle.Postfix(menu);
        }
        catch (Exception e) { Fix.Warning("Multiplayer pause button",e); }
    }

    private static void Arrange(MainMenu menu)
    {
        void Move(GameObject target, float y)
        {
            var p = target.GetComponent<PositionMe>();
            p.offset = new Vector2(0,y);
            p.init();
        }
        Move(menu.playBtn,90);
        Move(menu.optionsBtn,-30);
        Move(menu.creditsBtn,-90);
        Move(menu.quitBtn,-150);
    }

    [HarmonyPatch(typeof(MainMenu), "populateMainOptionsButtons")]
    private static class IncludeTitle
    {
        internal static void Postfix(MainMenu __instance)
        {
            if (roomEntry && roomEntry!.isActiveAndEnabled && __instance.ResumeBtn &&
                __instance.ResumeBtn.gameObject.activeInHierarchy && !__instance.controllerButtons.Contains(roomEntry))
            {
                var resume = __instance.controllerButtons.IndexOf(__instance.ResumeBtn.GetComponent<Button>());
                if (resume >= 0) __instance.controllerButtons.Insert(resume+1,roomEntry);
            }
            if (pauseEntry && pauseEntry!.isActiveAndEnabled && roomEntry &&
                !__instance.controllerButtons.Contains(pauseEntry))
            {
                var room = __instance.controllerButtons.IndexOf(roomEntry!);
                if (room >= 0) __instance.controllerButtons.Insert(room,pauseEntry);
            }
            if (!titleEntry || !titleEntry!.isActiveAndEnabled || !__instance.playBtn ||
                !__instance.playBtn.activeInHierarchy || __instance.controllerButtons.Contains(titleEntry)) return;
            var index = __instance.controllerButtons.IndexOf(__instance.playBtn.GetComponent<Button>());
            if (index >= 0) __instance.controllerButtons.Insert(index+1,titleEntry);
        }
    }

    // Append to the same scrolling transform, after the last Rewired row (Hotbar9).
    // Never create a Rewired action for a mod or save a mod binding to Darkwood's profile.
    [HarmonyPatch(typeof(ControlsMenu), nameof(ControlsMenu.populate))]
    private static class AppendRows
    {
        private static void Postfix(ControlsMenu __instance, int ___row)
        {
            if (!__instance.isActiveAndEnabled || !__instance.inputs || !__instance.controlsSlider) return;
            var view = __instance.GetComponent<NativeControls>() ?? __instance.gameObject.AddComponent<NativeControls>();
            try { view.Populate(__instance, ___row); }
            catch (Exception ex) { view.ClearRows(); Fix.Warning("Controls list",ex); }
        }
    }

    [HarmonyPatch(typeof(ControlsMenu), nameof(ControlsMenu.revertControls))]
    private static class ResetKeys
    {
        private static void Postfix(ControlsMenu __instance)
        {
            var view = __instance.GetComponent<NativeControls>();
            if (!view) return;
            view.Cancel();
            foreach (var line in view.lines) line.field.Entry.Value = (KeyCode)line.field.Entry.DefaultValue;
            foreach (var line in view.lines) view.Refresh(line);
        }
    }

    // More travel for the thumb, the same number of rows per wheel step as the original menu.
    [HarmonyPatch(typeof(ControlsSlider), nameof(ControlsSlider.positionButtonDirection))]
    private static class Wheel
    {
        private static bool Prefix(ControlsSlider __instance, ref float direction)
        {
            if (!active || __instance != active!.slider) return true;
            if (active.capture != null) return false;
            direction *= active.travelRatio;
            return true;
        }
    }

    [HarmonyPatch(typeof(ControlsSlider), nameof(ControlsSlider.positionButtonController))]
    private static class ControllerScroll
    {
        private static bool Prefix(ControlsSlider __instance, int inputId)
        {
            if (!active || __instance != active!.slider || !__instance.gameObject.activeInHierarchy) return true;
            __instance.positionButton(-inputId * 18f * Core.ResolutionHeightModifier * active.travelRatio);
            return false;
        }
    }

    [HarmonyPatch(typeof(InputScript), "onPressEsc")]
    private static class CancelInput
    {
        private static bool Prefix()
        {
            if (ControlGuide.InRoomMenu || Time.frameCount <= blockThrough) return false;
            if (!Capturing) return true;
            active!.Cancel();
            return false;
        }
    }

    private sealed class Line
    {
        internal Field field = null!;
        internal tk2dTextMesh name = null!, key = null!, mouse = null!, pad = null!;
        internal Button button = null!;
        internal Color normal, quiet;
        internal Vector3 keyScale, helpScale;
        internal int index;
        internal bool visible = true;
        internal string? conflict;
        internal void SetVisible(bool show)
        {
            if (show == visible) return;
            visible = show;
            if (name) name.gameObject.SetActive(show);
            if (key) key.gameObject.SetActive(show);
            if (mouse) mouse.gameObject.SetActive(show);
            if (pad) pad.gameObject.SetActive(show);
        }
    }

    private static readonly System.Reflection.FieldInfo Travel = AccessTools.Field(typeof(ControlsSlider),"float4");
    private static readonly System.Reflection.FieldInfo SliderHeight = AccessTools.Field(typeof(ControlsSlider),"boundsY");
    private readonly List<Line> lines = new List<Line>();
    private ControlsMenu owner = null!;
    private ControlsSlider slider = null!;
    private Line? capture, hover;
    private float baseTravel, travelRatio = 1f;
    private int frame;
    private const float Step = 32f;

    private void Populate(ControlsMenu menu, int row)
    {
        // populate() has already removed old children. It also runs on remap and controller changes.
        active = this;
        if (capture != null) Cancel();
        lines.Clear();
        hover = null;
        owner = menu;
        if (slider != menu.controlsSlider || baseTravel <= 0)
        {
            slider = menu.controlsSlider;
            baseTravel = (float)Travel.GetValue(slider);
        }
        foreach (var field in ControlGuide.Extra.Concat(ControlGuide.Main))
        {
            var line = new Line { field = field, index = row++ };
            lines.Add(line);
            string id = "Mod_" + field.Entry.Definition.Key;
            line.name = Cell(id, -260f, line.index, field.Label, true);
            line.key = Cell(id+"_Keyboard", -230f, line.index, ControlGuide.Display(field.Key), false);
            line.mouse = Cell(id+"_Mouse", -10f, line.index, "---", false);
            line.pad = Cell(id+"_Gamepad", 210f, line.index, "---", false);
            line.normal = line.key.color;
            line.quiet = line.name.color;
            line.keyScale = line.key.scale;
            line.helpScale = line.mouse.scale;
            line.button = line.key.GetComponent<Button>();
            line.button.OnFire = () => Begin(line);
            Fit(line.name,field.Label,line.name.scale,245f);
            Refresh(line);
        }
        float totalTravel = baseTravel + lines.Count * Step;
        travelRatio = baseTravel / totalTravel;
        Travel.SetValue(slider,totalTravel);
        if (slider.isActiveAndEnabled && Core.ResolutionHeightModifier > 0f && (float)SliderHeight.GetValue(slider) > 0f)
            slider.positionButton(slider.currentPos);
        UpdateVisibility();
    }

    private tk2dTextMesh Cell(string id, float x, int index, string text, bool name)
    {
        var obj = Core.AddPrefab(name ? "UI/MainMenu/controls_name" : "UI/MainMenu/controls_input",
            new Vector3(x,0,-index*Step), Quaternion.Euler(90,0,0), owner.inputs, false);
        obj.name = id;
        // Keep the original typography, clipping, layer and scaling. These two scripts assume
        // the row belongs to a native localization key and a Rewired action, respectively.
        var language = obj.GetComponent<LocalizedText>();
        if (language) { language.enabled = false; Destroy(language); }
        var mapping = obj.GetComponent<ControlsInput>();
        if (mapping) { mapping.enabled = false; Destroy(mapping); }
        var mesh = obj.GetComponent<tk2dTextMesh>();
        mesh.formatting = false;
        mesh.maxChars = 160;
        if (!Fix.English) SelectFont(mesh,text,false);
        mesh.text = text;
        mesh.ForceBuild();
        var button = obj.GetComponent<Button>();
        if (button)
        {
            button.function = "";
            button.OnFire = null;
            button.textMesh = mesh;
            if (name || x != -230f)
            {
                button.enabled = false;
                var hit = obj.GetComponent<Collider>();
                if (hit) hit.enabled = false;
            }
        }
        return mesh;
    }

    private static void Fit(tk2dTextMesh mesh, string text, Vector3 normal, float width)
    {
        mesh.scale = normal;
        mesh.text = text;
        mesh.ForceBuild();
        float measured = mesh.GetEstimatedMeshBoundsForString(text).size.x;
        if (measured > width) mesh.scale = normal * (width/measured);
    }

    private void UpdateVisibility()
    {
        // Darkwood masks the stock rows visually. Extra rows outside the list must never
        // steal clicks from the headers, Return, or the settings underneath the scrollbar.
        float z = owner.inputs.transform.localPosition.z;
        foreach (var line in lines)
        {
            float center = z - line.index*Step;
            line.SetVisible(center >= -266 && center <= 145);
        }
    }

    private void ClearRows()
    {
        Cancel();
        foreach (var row in lines) row.SetVisible(false);
        lines.Clear();
        if (slider && baseTravel > 0) Travel.SetValue(slider,baseTravel);
        travelRatio = 1f;
    }

    private void OnDisable()
    {
        Cancel();
        if (active == this) active = null;
    }

    private void Refresh(Line line)
    {
        if (!line.key) return;
        var key = line.field.Key;
        line.conflict = Conflict(line.field,key);
        Fit(line.key,ControlGuide.Display(key),line.keyScale,200f);
        line.key.color = line.button.baseColor = line.conflict == null ? line.normal : Warm;
    }

    private void Begin(Line line)
    {
        if (!line.visible || owner.assigningMapping || capture != null) return;
        capture = line;
        frame = Time.frameCount;
        owner.assigningMapping = true;
        Help(line,L("Esc to cancel."));
        Fit(line.key,L("Press a key"),line.keyScale,200f);
        line.key.color = Warm;
    }

    private void Cancel()
    {
        if (capture != null)
        {
            if (owner) owner.assigningMapping = false;
            if (capture.key) Refresh(capture);
            capture = null;
            blockThrough = Time.frameCount;
        }
        Help(null,"");
    }

    private void Help(Line? line, string info)
    {
        if (hover != null && hover != line && hover.name && hover.mouse && hover.pad)
        {
            hover.mouse.text = "---";
            hover.mouse.scale = hover.helpScale;
            hover.mouse.color = hover.normal;
            hover.name.color = hover.quiet;
            hover.pad.text = "---";
        }
        hover = line;
        if (line == null) return;
        line.name.color = Bright;
        line.pad.text = "";
        line.mouse.color = capture != null || line.conflict != null ? Warm : Normal;
        Fit(line.mouse,info,line.helpScale * .84f,431f);
    }

    private static string? Conflict(Field selected, KeyCode key)
    {
        var match = ControlGuide.Main.Concat(ControlGuide.Extra)
            .FirstOrDefault(f => f != selected && (f.Key == key ||
                key == KeyCode.KeypadEnter && f.Key == KeyCode.Return && f == ControlGuide.Main[3]));
        if (match != null) return match.Label;
        if (key == KeyCode.Escape && selected == ControlGuide.Main[4]) return null;
        if (key == KeyCode.Escape || key == KeyCode.KeypadEnter && selected != ControlGuide.Main[3])
            return L("Menu");
        var map = Controls.keyboardMap?.AllMaps.FirstOrDefault(m => m.keyCode == key);
        if (map == null) return null;
        var action = Rewired.ReInput.mapping.GetAction(map.actionId);
        if (action == null) return L("Darkwood");
        bool positive = map.axisContribution == Rewired.Pole.Positive;
        if (action.name == "Move Horizontal") return positive ? L("Move right") : L("Move left");
        if (action.name == "Move Vertical") return positive ? L("Move up") : L("Move down");
        return action.name;
    }

    private void AcceptBinding(KeyCode key)
    {
        if (capture == null || !capture.visible || !capture.key) return;
        var field = capture.field;
        if (field.Key == key) { Cancel(); return; }
        var conflict = Conflict(field,key);
        if (conflict != null)
        {
            string k = ControlGuide.Display(key);
            Help(capture,Fix.Format($"{k} in use by {conflict}. Esc to cancel."));
            return;
        }
        field.Entry.Value = key;
        Cancel();
        foreach (var line in lines) Refresh(line);
    }

    private void Update()
    {
        if (!owner || lines.Count == 0) return;
        UpdateVisibility();
        if (capture != null)
        {
            if (!Application.isFocused || !capture.visible || !capture.key) { Cancel(); return; }
            if (Time.frameCount <= frame || !Input.anyKeyDown) return;
            if (Input.GetKeyDown(KeyCode.Escape)) { Cancel(); return; }
            foreach (var key in Keyboard)
            {
                if (!Input.GetKeyDown(key)) continue;
                AcceptBinding(key);
                return;
            }
            return;
        }
        Line? over = null;
        foreach (var line in lines)
            if (line.visible && line.button && line.button.rolledOver) { over = line; break; }
        if (over == hover) return;
        if (over == null) { Help(null,""); return; }
        string help = over.field.Hint;
        if (over.conflict != null) help = Fix.Format($"Also bound to {over.conflict}. Click to rebind.");
        Help(over,help);
    }
}
