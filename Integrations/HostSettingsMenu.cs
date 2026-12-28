using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using MelonLoader;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace BiggerLobbies.Integrations;

// "Host settings": a button under Settings in the main menu and the pause menu, opening a
// screen made from the game's own Settings screen. It has lobby type, lobby size, the
// whitelist switch, connected players (ping, kick, ban), the whitelist and banned
// players with a ban length, plus a friends picker for adding to either list.
//
// Everything is cloned from the game's UI so it uses the game's fonts, colours, sounds
// and Escape/back behaviour. Game scripts on the cloned widgets are stripped so nothing
// changes a real game setting; our own listeners do the work.
public static class HostSettingsMenu
{
    private static readonly Color Accent = new(0.281f, 0.527f, 0.755f, 1f);   // the game's blue "Apply" button
    private static readonly Color Grey = new(0.439f, 0.439f, 0.439f, 1f);     // the game's small-button grey
    private static readonly Color Muted = new(0.70f, 0.70f, 0.70f, 1f);

    private static MelonPreferences_Entry<string>? _keyEntry;
    private static Key _key = Key.F6;

    private sealed class Ui
    {
        public bool InGame;
        public MenuScreen Screen = null!;
        public MenuScreen Picker = null!;
        public RectTransform Layout = null!, PickerLayout = null!;
        public TextMeshProUGUI PickerTitle = null!;
        public GameObject LabelT = null!, TextT = null!, ButtonT = null!, SliderT = null!;
        public float RowW;
        public GameObject? MenuButton;
        public RectTransform? Panel;
        public float PanelH0, PanelY0, ButtonStep;
        public bool ButtonShown = true;
        public bool ScreenAwake, PickerAwake;   // MenuScreen.Awake has run (see ActivateOnce)
        public int PlayerCount;
        public string LastStaticKey = "";
        public readonly List<(TextMeshProUGUI t, DateTime utc)> DepartedWhen = new(), TakenWhen = new();
        public readonly Dictionary<ulong, TextMeshProUGUI> BanLeft = new();

        public readonly List<(Button b, LobbyPrivacy.Mode m)> PrivacyButtons = new();
        public Button WlOff = null!, WlOn = null!;
        public Slider Size = null!;
        public TextMeshProUGUI SizeValue = null!, SizeHint = null!, Status = null!;
        public TextMeshProUGUI? PickerStatus, PrivacyHint;
        public TextMeshProUGUI PlayersHeading = null!, WhiteHeading = null!, BlackHeading = null!;
        public RectTransform Players = null!, White = null!, Black = null!;
        public bool PickForWhitelist;
        public string LastPlayersKey = "", LastWhiteKey = "", LastBlackKey = "";
        public ulong ConfirmBlacklist;
        public readonly List<(Button b, TimeSpan? len)> BanLenButtons = new();
        public TextMeshProUGUI CrewsHeading = null!;
        public TextMeshProUGUI DepartedHeading = null!;
        public RectTransform Departed = null!;
        public string LastDepartedKey = "", LastTakenKey = "";
        public TextMeshProUGUI TakenHeading = null!;
        public RectTransform TakenList = null!;
        public readonly List<Toggle> Tabs = new();
        public readonly List<TextMeshProUGUI> TabLabels = new();
        public readonly List<GameObject> Pages = new();
        public int Tab;
        public RectTransform CrewList = null!;
        public TMP_InputField? CrewName, BanReason;
        public string LastCrewKey = "", ConfirmDeleteCrew = "";
        public Button WorldOff = null!, WorldOn = null!, PlayersOff = null!, PlayersOn = null!;
        public readonly List<(Button off, Button on, Func<bool> get)> DiscordToggles = new();
        public TextMeshProUGUI? DiscordHint;
        public Button BranchOff = null!, BranchOn = null!, BranchInvite = null!;
        public TextMeshProUGUI BranchHint = null!;
        public readonly List<(TextMeshProUGUI t, RectTransform row, string last)> Hints = new();
        public Button LargeOff = null!, LargeOn = null!;
        public Slider LargeSize = null!;
        public TextMeshProUGUI LargeValue = null!, LargeHint = null!;
        public Slider WorldEvery = null!, PlayersEvery = null!;
        public TextMeshProUGUI WorldValue = null!, PlayersValue = null!, LastSave = null!;
        public readonly Dictionary<int, TextMeshProUGUI> PingTexts = new();
        public readonly List<(GameObject row, string name)> PickerRows = new();
        public TMP_InputField? Search;
        public TextMeshProUGUI? PickerCount, NoMatch;
        public int FriendCount, OnlineCount;
    }

    private static Ui? _menu, _pause;
    private static int _pendingSize = -1;
    private static float _applySizeAt;
    private static float _nextRefresh;

    public static void Init(MelonPreferences_Category cat)
    {
        _keyEntry = cat.CreateEntry("HostPanelKey", "F6", "Host settings key",
            "Key that opens Host settings while you host a save. The same screen is in the pause menu and the main menu.");
        if (!Enum.TryParse(_keyEntry.Value?.Trim(), true, out _key) || _key == Key.None || !Enum.IsDefined(typeof(Key), _key))
        {
            MelonLogger.Warning($"HostPanelKey '{_keyEntry.Value}' isn't a key name; using F6");
            _key = Key.F6;
        }
    }

    // --- Injection ---------------------------------------------------------------------------

    public static void OnSceneLoaded(string scene)
    {
        // The game can report the same scene more than once; run one injection per menu at a time.
        if (scene == "Menu" && !_injecting[0]) { _menu = null; _injecting[0] = true; MelonCoroutines.Start(InjectWhenReady(false)); }
        else if (IsGameScene(scene) && !_injecting[1]) { _pause = null; Whitelist.WarnIfEmpty(); _injecting[1] = true; MelonCoroutines.Start(InjectWhenReady(true)); }
    }

    private static readonly bool[] _injecting = new bool[2];

    // A save plays in "Main"; the tutorial is its own scene, and can be hosted for others too.
    // (Autosave and the other save features stay "Main"-only: the tutorial isn't saved.)
    private static bool IsGameScene(string scene) => scene == "Main" || scene == "Tutorial";

    private static IEnumerator InjectWhenReady(bool inGame)
    {
        try { foreach (var x in InjectLoop(inGame)) yield return x; }
        finally { _injecting[inGame ? 1 : 0] = false; }
    }

    private static IEnumerable<object?> InjectLoop(bool inGame)
    {
        for (int i = 0; i < 120; i++)
        {
            yield return new WaitForSecondsRealtime(0.5f);
            Ui? ui = null;
            try { ui = inGame ? InjectPause() : InjectMainMenu(); }
            catch (Exception e)
            {
                MelonLogger.Error($"Couldn't add Host settings to the {(inGame ? "pause" : "main")} menu: {e}");
                yield break;
            }
            if (ui == null) continue;
            if (inGame) _pause = ui; else _menu = ui;
            Utils.Log.Info($"Host settings added to the {(inGame ? "pause" : "main")} menu");
            yield break;
        }
    }

    private static Ui? InjectMainMenu()
    {
        MenuScreen? home = null; GameObject? settings = null;
        foreach (var s in UnityEngine.Object.FindObjectsOfType<MenuScreen>(true))
        {
            if (s.name == "Home" && s.transform.Find("Bank/Panel") != null) home = s;
            if (s.name == "Settings" && s.GetComponent<SettingsScreen>() != null) settings = s.gameObject;
        }
        if (home == null || settings == null) return null;
        return Build(home, settings, home.transform.Find("Bank/Panel"), false);
    }

    private static Ui? InjectPause()
    {
        var pm = Singleton<PauseMenu>.Instance;
        if (pm == null || pm.Container == null) return null;
        var home = pm.Container.Find("Menu")?.GetComponent<MenuScreen>();
        var settings = pm.Container.Find("SettingsScreen_Ingame")?.gameObject;
        var panel = pm.Container.Find("Menu/Bank/Panel");
        if (home == null || settings == null || panel == null) return null;
        return Build(home, settings, panel, true);
    }

    private static Ui Build(MenuScreen home, GameObject settings, Transform panel, bool inGame)
    {
        RemoveOld(settings.transform.parent, panel);
        var ui = new Ui { InGame = inGame };
        ui.Screen = CloneScreen(settings, home, "Host settings", ui, true);
        ui.Picker = CloneScreen(settings, ui.Screen, "Add from friends", ui, false);
        ui.PickerTitle = ui.Picker.transform.Find("Title").GetComponent<TextMeshProUGUI>();
        BuildMain(ui);
        SetupTabs(ui);
        Header(ui, ui.Screen, () => ui.Screen.Close(), true);
        Header(ui, ui.Picker, () => ui.Picker.Close(), false);
        ActivateOnce(ui, false);
        ActivateOnce(ui, true);
        AddMenuButton(ui, panel);
        return ui;
    }

    // A MenuScreen hides itself in Awake, and Awake only runs once its parents are active.
    // The pause menu is inactive until the game is paused, so a screen opened there for the
    // first time would hide itself straight away. Run Awake first, whenever we can.
    private static void ActivateOnce(Ui ui, bool picker)
    {
        if (picker ? ui.PickerAwake : ui.ScreenAwake) return;
        var s = picker ? ui.Picker : ui.Screen;
        var parent = s.transform.parent;
        if (parent != null && !parent.gameObject.activeInHierarchy) return;
        s.gameObject.SetActive(true);
        if (!s.IsOpen) s.gameObject.SetActive(false);
        if (picker) ui.PickerAwake = true; else ui.ScreenAwake = true;
    }

    // --- Cloning the game's Settings screen ------------------------------------------------

    private static readonly HashSet<string> KeepScripts = new() { "MenuScreen", "MonoState", "ButtonSound", "AudioSourceController", "CanvasGroupFader" };

    private static MenuScreen CloneScreen(GameObject settings, MenuScreen previous, string title, Ui ui, bool keepTemplates)
    {
        bool was = settings.activeSelf;
        settings.SetActive(false);
        var go = UnityEngine.Object.Instantiate(settings, settings.transform.parent);
        settings.SetActive(was);
        go.name = "BiggerLobbies " + title;

        var old = go.GetComponent<SettingsScreen>();
        int prio = old != null ? old.ExitInputPriority : 0;

        // The game's category tabs are toggles; keep their bar on the main screen.
        var tabToggles = new List<Toggle>();
        if (keepTemplates && old != null && old.Categories != null)
            for (int i = 0; i < old.Categories.Length; i++)
            {
                var t = old.Categories[i]?.Toggle;
                if (t != null) tabToggles.Add(t);
            }
        Transform? tabBar = tabToggles.Count >= 4 ? tabToggles[0].transform.parent : null;
        if (old != null) UnityEngine.Object.DestroyImmediate(old);

        var rt = go.GetComponent<RectTransform>();
        rt.sizeDelta = new Vector2(760, 580);

        // Keep the background, title and one content panel (Controls has the section-label style).
        for (int i = go.transform.childCount - 1; i >= 0; i--)
        {
            var c = go.transform.GetChild(i);
            if (c.name == "Background" || c.name == "Title" || c.name == "Content") continue;
            if (tabBar != null && tabBar.IsChildOf(c)) continue;   // the tab bar or its holder
            UnityEngine.Object.DestroyImmediate(c.gameObject);
        }
        go.transform.Find("Title").GetComponent<TextMeshProUGUI>().text = title;

        var content = go.transform.Find("Content");
        for (int i = content.childCount - 1; i >= 0; i--)
        {
            var c = content.GetChild(i);
            if (c.name != "Controls") UnityEngine.Object.DestroyImmediate(c.gameObject);
        }
        if (keepTemplates)
        {
            // Footer strip for the status line and credit: raise the content's bottom edge.
            var cnt = content.GetComponent<RectTransform>();
            cnt.offsetMin = new Vector2(cnt.offsetMin.x, cnt.offsetMin.y + FooterH);
        }
        var controls = content.Find("Controls");
        controls.gameObject.SetActive(true);
        var layout = controls.Find("ControlsPanel/Scroll View/Viewport/Vertical Layout").GetComponent<RectTransform>();
        var lvlg = layout.GetComponent<VerticalLayoutGroup>();
        if (lvlg != null) { lvlg.spacing = 4; lvlg.padding = new RectOffset(20, 20, 16, 40); lvlg.childAlignment = TextAnchor.UpperLeft; }

        if (tabBar != null)
        {
            for (int i = tabToggles.Count - 1; i >= TabCount; i--) UnityEngine.Object.DestroyImmediate(tabToggles[i].gameObject);
            for (int i = 0; i < Math.Min(TabCount, tabToggles.Count); i++) ui.Tabs.Add(tabToggles[i]);
            // The game's settings screen may have fewer tabs than Host settings: copy the last one.
            while (ui.Tabs.Count < TabCount)
            {
                var src = ui.Tabs[ui.Tabs.Count - 1];
                var copy = UnityEngine.Object.Instantiate(src.gameObject, src.transform.parent);
                copy.transform.SetAsLastSibling();
                ui.Tabs.Add(copy.GetComponent<Toggle>());
            }
        }

        if (keepTemplates)
        {
            var holder = new GameObject("Templates");
            holder.SetActive(false);
            holder.transform.SetParent(go.transform, false);
            ui.LabelT = Keep(layout, "SettingsLabel", holder);
            ui.TextT = Keep(layout, "Mouse Sensitivity/Label", holder);
            ui.ButtonT = Keep(layout, "Keyboard and mouse bindings/Layout/Button", holder);
            PlainButton(ui.ButtonT);
            ui.SliderT = Keep(layout, "Mouse Sensitivity", holder);
        }
        for (int i = layout.childCount - 1; i >= 0; i--) UnityEngine.Object.DestroyImmediate(layout.GetChild(i).gameObject);

        Strip(go);

        var ms = go.AddComponent<MenuScreen>();
        ms.Group = go.GetComponent<CanvasGroup>();
        ms.State = go.GetComponent<S1.State.MonoState>();
        ms.PreviousScreen = previous;
        ms.ExitInputPriority = prio;

        if (keepTemplates) ui.Layout = layout; else ui.PickerLayout = layout;
        float vw = layout.parent.GetComponent<RectTransform>().rect.width - 40f;
        ui.RowW = float.IsNaN(vw) || vw < 400f ? 680f : vw;
        return ms;
    }

    private static GameObject Keep(Transform layout, string path, GameObject holder)
    {
        var t = layout.Find(path);
        if (t == null) throw new Exception($"settings screen layout changed; '{path}' is missing");
        var copy = UnityEngine.Object.Instantiate(t.gameObject, holder.transform);
        copy.SetActive(true);
        return copy;
    }

    // The game's button is a layout of a background and a text that sizes itself to its label.
    // Rows place and size their own buttons, so flatten it: one image, one text filling it.
    private static void PlainButton(GameObject go)
    {
        foreach (var g in go.GetComponents<LayoutGroup>()) UnityEngine.Object.DestroyImmediate(g);
        var img = go.GetComponent<Image>();
        var bg = go.transform.Find("Background")?.GetComponent<Image>();
        if (bg != null && bg.sprite != null)
        {
            img.sprite = bg.sprite;
            img.type = bg.type;
            img.pixelsPerUnitMultiplier = bg.pixelsPerUnitMultiplier;
        }
        // The game's image is see-through until hovered; ours shows its state by colour (Highlight).
        img.enabled = true;
        img.color = Color.white;
        img.maskable = true;      // or it would show past the ends of a scrolled list
        img.material = null;
        var b = go.GetComponent<Button>();
        b.targetGraphic = img;
        b.transition = Selectable.Transition.ColorTint;
        var colors = b.colors;
        colors.normalColor = colors.selectedColor = Grey;
        colors.highlightedColor = new Color(0.55f, 0.55f, 0.55f, 1f);
        colors.pressedColor = new Color(0.33f, 0.33f, 0.33f, 1f);
        colors.disabledColor = new Color(0.439f, 0.439f, 0.439f, 0.4f);
        colors.colorMultiplier = 1f;
        b.colors = colors;
        var text = go.GetComponentInChildren<TextMeshProUGUI>(true);
        for (int i = go.transform.childCount - 1; i >= 0; i--)
        {
            var c = go.transform.GetChild(i);
            if (text == null || c != text.transform) UnityEngine.Object.DestroyImmediate(c.gameObject);
        }
        if (text == null) return;
        var rt = text.rectTransform;
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = rt.offsetMax = Vector2.zero;
        text.alignment = TextAlignmentOptions.Center;
        text.fontStyle = FontStyles.Normal;
    }

    // The game's labels fill in their own translated text whenever they're enabled; without
    // this they'd overwrite ours.
    private static bool Unlocalize(GameObject go)
    {
        bool any = false;
        foreach (var c in go.GetComponents<MonoBehaviour>())
        {
            if (c == null || !Shim.TypeOf(c).Name.EndsWith("LocalizeStringEvent")) continue;
            UnityEngine.Object.DestroyImmediate(c);
            any = true;
        }
        return any;
    }

    // Remove the game's scripts from the clone (settings logic, gamepad navigation), keeping
    // only the screen plumbing, sounds and fades.
    private static void Strip(GameObject go)
    {
        var all = go.GetComponentsInChildren<MonoBehaviour>(true);
        for (int i = all.Length - 1; i >= 0; i--)
        {
            var c = all[i];
            if (c == null) continue;
            var (ns, name) = Shim.TypeOf(c);
            if (!ns.StartsWith("ScheduleOne") && !ns.StartsWith("Il2CppScheduleOne")) continue;
            if (KeepScripts.Contains(name)) continue;
            UnityEngine.Object.DestroyImmediate(c);
        }
        foreach (var t in go.GetComponentsInChildren<TextMeshProUGUI>(true)) Unlocalize(t.gameObject);
        // Gamepad selection frames: the scripts that toggled them are gone, so hide them.
        foreach (var t in go.GetComponentsInChildren<Transform>(true))
            if (t.name == "Selected Frame" || t.name == "SelectedFrame") t.gameObject.SetActive(false);
        foreach (var b in go.GetComponentsInChildren<Button>(true)) b.onClick = new Button.ButtonClickedEvent();
        foreach (var s in go.GetComponentsInChildren<Slider>(true)) s.onValueChanged = new Slider.SliderEvent();
    }

    // --- Menu button ---------------------------------------------------------------------------

    // The main menu survives a trip into the game and back, so a second injection would add a
    // second button and screen. Remove anything left from before and give the panel its height back.
    private static void RemoveOld(Transform screens, Transform panel)
    {
        int removed = 0;
        float step = 0;
        var settingsBtn = panel.Find("Settings");
        if (settingsBtn != null)
        {
            var vlg = panel.GetComponent<VerticalLayoutGroup>();
            step = settingsBtn.GetComponent<RectTransform>().rect.height + (vlg != null ? vlg.spacing : 2f);
        }
        for (int i = panel.childCount - 1; i >= 0; i--)
        {
            var c = panel.GetChild(i);
            if (c.name != "HostSettings") continue;
            if (c.gameObject.activeSelf) removed++;
            UnityEngine.Object.DestroyImmediate(c.gameObject);
        }
        for (int i = screens.childCount - 1; i >= 0; i--)
        {
            var c = screens.GetChild(i);
            if (c.name.StartsWith("BiggerLobbies ")) UnityEngine.Object.DestroyImmediate(c.gameObject);
        }
        if (removed > 0 && step > 0)
        {
            var rt = panel.GetComponent<RectTransform>();
            float extra = step * removed;
            rt.sizeDelta = new Vector2(rt.sizeDelta.x, rt.sizeDelta.y - extra);
            rt.anchoredPosition = new Vector2(rt.anchoredPosition.x, rt.anchoredPosition.y + (1f - rt.pivot.y) * extra);
            Utils.Log.Info($"Removed {removed} leftover Host settings button(s) from an earlier visit to this menu");
        }
    }

    private static void AddMenuButton(Ui ui, Transform panel)
    {
        var settingsBtn = panel.Find("Settings");
        if (settingsBtn == null) { MelonLogger.Warning("No Settings button to copy; Host settings is only on the F6 key"); return; }
        var go = UnityEngine.Object.Instantiate(settingsBtn.gameObject, panel);
        go.name = "HostSettings";
        go.transform.SetSiblingIndex(settingsBtn.GetSiblingIndex() + 1);
        foreach (var t in go.GetComponentsInChildren<TextMeshProUGUI>(true))
        {
            bool english = t.text == "Settings";
            if (Unlocalize(t.gameObject) || english) t.text = "Host settings";
        }
        var btn = go.GetComponent<Button>();
        btn.onClick = new Button.ButtonClickedEvent();
        btn.onClick.AddListener((UnityAction)(() => Open(ui)));
        var trig = go.GetComponent<EventTrigger>();
        if (trig != null)
            for (int i = trig.triggers.Count - 1; i >= 0; i--)
            {
                var id = trig.triggers[i].eventID;
                if (id == EventTriggerType.PointerClick || id == EventTriggerType.Submit) trig.triggers.RemoveAt(i);
            }

        // The panel is a fixed-height vertical layout; grow it by one button, keeping the top in place.
        ui.Panel = panel.GetComponent<RectTransform>();
        var srt = settingsBtn.GetComponent<RectTransform>();
        var vlg = panel.GetComponent<VerticalLayoutGroup>();
        ui.ButtonStep = srt.rect.height + (vlg != null ? vlg.spacing : 2f);
        ui.PanelH0 = ui.Panel.sizeDelta.y;
        ui.PanelY0 = ui.Panel.anchoredPosition.y;
        ui.MenuButton = go;
        ui.ButtonShown = false;
        ShowMenuButton(ui, true);
    }

    private static void ShowMenuButton(Ui ui, bool show)
    {
        if (ui.MenuButton == null || ui.Panel == null || ui.ButtonShown == show) return;
        ui.ButtonShown = show;
        ui.MenuButton.SetActive(show);
        float extra = show ? ui.ButtonStep : 0f;
        ui.Panel.sizeDelta = new Vector2(ui.Panel.sizeDelta.x, ui.PanelH0 + extra);
        ui.Panel.anchoredPosition = new Vector2(ui.Panel.anchoredPosition.x, ui.PanelY0 - (1f - ui.Panel.pivot.y) * extra);
    }

    // --- Building blocks -----------------------------------------------------------------------

    private static RectTransform Row(Ui ui, Transform parent, float h)
    {
        var go = new GameObject("Row");
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(parent, false);
        rt.anchorMin = rt.anchorMax = new Vector2(0, 1);
        rt.pivot = new Vector2(0, 1);
        rt.sizeDelta = new Vector2(ui.RowW, h);
        return rt;
    }

    private static RectTransform Box(Ui ui, Transform parent, bool card = false)
    {
        var go = new GameObject(card ? "Card" : "Box");
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(parent, false);
        rt.anchorMin = rt.anchorMax = new Vector2(0, 1);
        rt.pivot = new Vector2(0, 1);
        rt.sizeDelta = new Vector2(ui.RowW, 0);
        if (card)
        {
            // The panel lives on its own child that the layout ignores; an Image on the card
            // itself would report the sprite's size as the card's preferred height.
            var bgo = new GameObject("Bg");
            var brt = bgo.AddComponent<RectTransform>();
            brt.SetParent(rt, false);
            brt.anchorMin = Vector2.zero; brt.anchorMax = Vector2.one;
            brt.offsetMin = Vector2.zero; brt.offsetMax = Vector2.zero;
            bgo.AddComponent<LayoutElement>().ignoreLayout = true;
            var bg = bgo.AddComponent<Image>();
            var src = ui.ButtonT.GetComponent<Image>();
            if (src != null) { bg.sprite = src.sprite; bg.type = src.type; bg.pixelsPerUnitMultiplier = src.pixelsPerUnitMultiplier; }
            bg.color = new Color(1f, 1f, 1f, 0.035f);
            bg.raycastTarget = false;
        }
        var v = go.AddComponent<VerticalLayoutGroup>();
        v.spacing = card ? 0 : 4; v.childControlWidth = false; v.childControlHeight = false;
        if (card) v.padding = new RectOffset(0, 0, 4, 4);
        v.childForceExpandWidth = false; v.childForceExpandHeight = false;
        var f = go.AddComponent<ContentSizeFitter>();
        f.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
        return rt;
    }

    private static void Place(RectTransform rt, float x, float w, float h)
    {
        rt.anchorMin = rt.anchorMax = new Vector2(0, 0.5f);
        rt.pivot = new Vector2(0, 0.5f);
        rt.anchoredPosition = new Vector2(x, 0);
        rt.sizeDelta = new Vector2(w, h);
    }

    private static TextMeshProUGUI Text(Ui ui, Transform row, string s, float x, float w, Color? color = null, float size = 14, bool plain = false)
    {
        var go = UnityEngine.Object.Instantiate(ui.TextT, row);
        go.name = "Text";
        var t = go.GetComponent<TextMeshProUGUI>();
        Place(go.GetComponent<RectTransform>(), x, w, 30);
        t.richText = !plain;
        t.text = s; t.fontSize = size;
        t.alignment = TextAlignmentOptions.MidlineLeft;
        t.enableWordWrapping = false;
        t.overflowMode = TextOverflowModes.Ellipsis;
        if (color.HasValue) t.color = color.Value;
        return t;
    }

    // --- Layout grid ------------------------------------------------------------------------------
    // One label column and one control column; rows 36 tall, 4 apart; 24 above a section, 8 below.
    private const float LabelX = 12, ControlX = 200, RowH = 36, AvatarS = 28, NameX = LabelX + AvatarS + 12;
    private static readonly Color Playing = new(0.44f, 0.84f, 0.38f, 1f);   // the game's own green (version label)
    private static readonly Color OnlineDot = new(0.44f, 0.84f, 0.38f, 1f);   // online is green too; playing Schedule I adds a green name and label
    private static readonly Color Blocked = new(0.86f, 0.36f, 0.32f, 1f);
    private static readonly Color Danger = new(0.70f, 0.22f, 0.20f, 1f);     // button red: white text stays readable
    private static TimeSpan? _banLength;                                      // null = permanent
    private static bool _prefsDirty;                                          // autosave sliders: write the file once dragging stops
    private static Sprite? _circle, _fade;
    private static float _nextSpriteSearch;

    private static bool Gone(Sprite? s) => s == null || s.WasCollected;

    // Sprites are found by name among everything loaded. Look again when one is missing or was
    // unloaded with a scene, but not more than every few seconds: the search walks all sprites.
    private static void FindSprites()
    {
        if (!Gone(_circle) && !Gone(_fade)) return;
        if (Time.realtimeSinceStartup < _nextSpriteSearch) return;
        _nextSpriteSearch = Time.realtimeSinceStartup + 5f;
        if (Gone(_circle)) _circle = null;
        if (Gone(_fade)) _fade = null;
        foreach (var s in Resources.FindObjectsOfTypeAll<Sprite>())
        {
            if (s == null) continue;
            if (_circle == null && s.name == "Circle") _circle = s;
            if (_fade == null && s.name == "Vertical gradient") _fade = s;
            if (_circle != null && _fade != null) break;
        }
    }

    private static TextMeshProUGUI Section(Ui ui, Transform parent, string s, out RectTransform row, bool first = false)
    {
        if (!first) Spacer(ui, parent, 16);   // + 4 + 4 layout spacing = 24 above
        row = Row(ui, parent, 28);
        row.name = "Section " + s;
        var go = UnityEngine.Object.Instantiate(ui.LabelT, row);
        go.name = "Heading";
        Place(go.GetComponent<RectTransform>(), LabelX - 2, 360, 28);
        var t = go.GetComponent<TextMeshProUGUI>();
        t.text = s;
        t.alignment = TextAlignmentOptions.MidlineLeft;
        return t;
    }

    private static string Heading(string name, int count) => count > 0 ? $"{name}  <color=#8C8C8C>{count}</color>" : name;

    private static Button Btn(Ui ui, Transform row, string label, float x, float w, Action onClick)
    {
        var go = UnityEngine.Object.Instantiate(ui.ButtonT, row);
        go.name = "Button " + label;
        Place(go.GetComponent<RectTransform>(), x, w, 28);
        var t = go.GetComponentInChildren<TextMeshProUGUI>(true);
        if (t != null) { t.text = label; t.enableWordWrapping = false; t.fontSize = 14; }
        var b = go.GetComponent<Button>();
        b.onClick = new Button.ButtonClickedEvent();
        b.onClick.AddListener((UnityAction)(() =>
        {
            try { onClick(); } catch (Exception e) { MelonLogger.Error($"Host settings button '{label}' failed: {e}"); }
        }));
        return b;
    }

    private static Button RightBtn(Ui ui, Transform row, string label, float fromRight, float w, Action onClick)
        => Btn(ui, row, label, ui.RowW - fromRight - w, w, onClick);

    private static void SetLabel(Button b, string s)
    {
        var t = b.GetComponentInChildren<TextMeshProUGUI>(true);
        if (t != null) t.text = s;
    }

    private static void Highlight(Button b, bool on)
    {
        var c = b.colors;
        c.normalColor = on ? Accent : Grey;
        c.selectedColor = c.normalColor;
        b.colors = c;
    }

    // An "Added" state: blue and not clickable.
    private static void Done(Button b, string label)
    {
        SetLabel(b, label);
        var c = b.colors;
        c.disabledColor = Accent;
        b.colors = c;
        b.interactable = false;
    }

    private static void Spacer(Ui ui, Transform parent, float h) => Row(ui, parent, h).name = "Spacer";

    // Hints wrap onto as many lines as they need; their row grows to fit (and again whenever
    // their text changes: see FitHints).
    private const float HintRowH = 20, HintPad = 4;

    private static TextMeshProUGUI Hint(Ui ui, Transform parent, string s, float x = ControlX)
    {
        var r = Row(ui, parent, HintRowH);
        r.name = "Hint";
        var t = Text(ui, r, s, x, ui.RowW - x, Muted, 12);
        WrapFit(t, r, HintRowH, HintPad);
        ui.Hints.Add((t, r, s));
        return t;
    }

    /// <summary>Lets a text wrap, sizes it to its lines and grows its row to fit (never below minRowH).
    /// Returns true when the row's height changed.</summary>
    private static bool WrapFit(TextMeshProUGUI t, RectTransform row, float minRowH, float pad)
    {
        t.enableWordWrapping = true;
        t.overflowMode = TextOverflowModes.Overflow;
        var trt = t.rectTransform;
        float w = trt.sizeDelta.x;
        float h = string.IsNullOrEmpty(t.text) ? 0 : t.GetPreferredValues(t.text, w, 0).y;
        trt.sizeDelta = new Vector2(w, Mathf.Max(h, 18));
        float rowH = Mathf.Max(minRowH, Mathf.Ceil(h) + pad);
        if (Mathf.Approximately(row.sizeDelta.y, rowH)) return false;
        row.sizeDelta = new Vector2(row.sizeDelta.x, rowH);
        return true;
    }

    // The comparison line under a departed player wraps; the row grows by the extra lines, and
    // everything else in it (centred on the row) moves up by half that, so it stays where it was.
    private static void WrapCompareLine(RectTransform row, TextMeshProUGUI cl)
    {
        try
        {
            var crt = cl.rectTransform;
            float w = crt.sizeDelta.x;
            float oneLine = cl.GetPreferredValues("A", w, 0).y;
            cl.enableWordWrapping = true;
            cl.overflowMode = TextOverflowModes.Overflow;
            float h = cl.GetPreferredValues(cl.text, w, 0).y;
            float extra = Mathf.Ceil(Mathf.Max(0, h - oneLine));
            if (extra <= 0) return;
            float oldH = row.sizeDelta.y;
            row.sizeDelta = new Vector2(row.sizeDelta.x, oldH + extra);
            for (int i = 0; i < row.childCount; i++)
            {
                var c = row.GetChild(i).GetComponent<RectTransform>();
                if (c == null || c == crt) continue;
                if (Mathf.Approximately(c.anchorMin.y, 0.5f) && Mathf.Approximately(c.anchorMax.y, 0.5f))
                    c.anchoredPosition += new Vector2(0, extra / 2f);
            }
            // Keep the line's first row where it was, growing downwards.
            float top = crt.anchoredPosition.y + oneLine / 2f + extra / 2f;
            crt.sizeDelta = new Vector2(w, h);
            crt.anchoredPosition = new Vector2(crt.anchoredPosition.x, top - h / 2f);
        }
        catch (Exception e) { MelonLogger.Warning($"Couldn't wrap the save comparison line: {e.Message}"); }
    }

    // Re-fits hints whose text changed since they were last sized, and relays the open page if any grew or shrank.
    private static void FitHints(Ui ui)
    {
        bool changed = false;
        for (int i = 0; i < ui.Hints.Count; i++)
        {
            var (t, r, last) = ui.Hints[i];
            if (t == null || t.WasCollected || t.text == last) continue;
            changed |= WrapFit(t, r, HintRowH, HintPad);
            ui.Hints[i] = (t, r, t.text);
        }
        if (changed) RelayoutPage(ui, ui.Tab);
    }

    private static readonly string[] TabNames = { "Players", "Access", "Lobby", "Saving", "Experimental" };
    private const float FooterH = 30f;   // strip under the content for the status line and credit
    private static int TabCount => TabNames.Length;

    private static void SetupTabs(Ui ui)
    {
        if (ui.Tabs.Count < TabCount)
        {
            // No tab bar found: show every page, one under the other, as before.
            foreach (var pg in ui.Pages) pg.SetActive(true);
            MelonLogger.Warning("Host settings: the game's tab bar wasn't found; showing one long page");
            return;
        }
        for (int i = 0; i < TabCount; i++)
        {
            int idx = i;
            var t = ui.Tabs[i];
            t.gameObject.name = "Tab " + TabNames[i];
            // The game's settings screen disables its selected tab (SettingsScreen.ShowCategory),
            // and tabs are copied in whatever state it left them, so turn every one back on.
            t.gameObject.SetActive(true);
            t.interactable = true;
            var lab = t.GetComponentInChildren<TextMeshProUGUI>(true);
            if (lab != null) { lab.text = TabNames[i]; lab.enableWordWrapping = false; lab.overflowMode = TextOverflowModes.Overflow; }
            ui.TabLabels.Add(lab!);
            t.onValueChanged = new Toggle.ToggleEvent();
            t.onValueChanged.AddListener((UnityAction<bool>)(on => { if (on) ShowTab(ui, idx); }));
            if (Utils.Log.Verbose)
            {
                var trt = t.GetComponent<RectTransform>();
                Utils.Log.Info($"[diag] tab {i} '{TabNames[i]}': active={t.gameObject.activeInHierarchy} interactable={t.interactable} group={(t.group != null)} pos={trt.anchoredPosition} size={trt.rect.size} parent={t.transform.parent?.name}");
            }
        }
        ShowTab(ui, 0);
    }

    private static void ShowTab(Ui ui, int i)
    {
        ui.Tab = i;
        for (int j = 0; j < ui.Pages.Count; j++) ui.Pages[j].SetActive(ui.Tabs.Count < TabCount || j == i);
        for (int j = 0; j < ui.Tabs.Count; j++) ui.Tabs[j].SetIsOnWithoutNotify(j == i);
        RelayoutPage(ui, i);
        MelonCoroutines.Start(RelayoutNextFrame(ui, i));
        var sr = ui.Layout.GetComponentInParent<ScrollRect>();
        if (sr != null) sr.verticalNormalizedPosition = 1f;
    }

    // A page that was inactive hasn't been laid out since its lists last changed, and nested
    // layout groups only settle one level per pass, so rebuild it bottom-up when it's shown
    // (and once more next frame, after the ContentSizeFitters have run).
    private static void RelayoutPage(Ui ui, int i)
    {
        try
        {
            if (i < 0 || i >= ui.Pages.Count) return;
            var page = ui.Pages[i].GetComponent<RectTransform>();
            var groups = page.GetComponentsInChildren<LayoutGroup>(true);
            for (int g = groups.Length - 1; g >= 0; g--)
            {
                var rt = groups[g].GetComponent<RectTransform>();
                if (rt != null && rt != page) LayoutRebuilder.ForceRebuildLayoutImmediate(rt);
            }
            LayoutRebuilder.ForceRebuildLayoutImmediate(page);
            LayoutRebuilder.ForceRebuildLayoutImmediate(ui.Layout);
        }
        catch { }
    }

    private static IEnumerator RelayoutNextFrame(Ui ui, int i)
    {
        yield return null;
        if (ui.Tab == i) RelayoutPage(ui, i);
    }

    private static void RefreshTabLabels(Ui ui)
    {
        if (ui.TabLabels.Count < 4) return;
        int players = ui.PlayerCount;
        if (ui.TabLabels[0] != null) ui.TabLabels[0].text = players > 0 ? $"Players {players}" : "Players";
    }

    // Small overlapping avatar for a crew's member preview.
    private static void MiniAvatar(Transform row, ulong steamId, float x)
    {
        var go = new GameObject("Mini");
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(row, false);
        Place(rt, x, 24, 24);
        var img = go.AddComponent<RawImage>();
        img.raycastTarget = false;
        Avatars.Show(img, steamId);
    }

    // Steam profile picture with the presence dot on its corner (the screen's signature).
    private static void Avatar(Transform row, ulong steamId, Color? dot)
    {
        var go = new GameObject("Avatar");
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(row, false);
        Place(rt, LabelX, AvatarS, AvatarS);
        var img = go.AddComponent<RawImage>();
        img.raycastTarget = false;
        Avatars.Show(img, steamId);
        FindSprites();
        if (dot == null || Gone(_circle)) return;

        // Ring in the panel colour, then the dot, so it reads on any avatar.
        foreach (var (size, col) in new[] { (16f, new Color(0.10f, 0.10f, 0.10f, 1f)), (11f, dot.Value) })
        {
            var d = new GameObject("Dot");
            var drt = d.AddComponent<RectTransform>();
            drt.SetParent(rt, false);
            drt.anchorMin = drt.anchorMax = new Vector2(1, 0);
            drt.pivot = new Vector2(0.5f, 0.5f);
            drt.anchoredPosition = new Vector2(-3, 3);
            drt.sizeDelta = new Vector2(size, size);
            var di = d.AddComponent<Image>();
            di.sprite = _circle;
            di.color = col;
            di.raycastTarget = false;
        }
    }

    private static Color? DotFor(ulong id)
    {
        if (BanList.IsBanned(id)) return Blocked;
        var s = Friends.StateOf(id);
        return s == Friends.Presence.Playing ? Playing : s == Friends.Presence.Online ? OnlineDot : null;
    }

    // Title bar: Back on the left, the title with a status line under it, a close cross on the right.
    private static void Header(Ui ui, MenuScreen screen, Action back, bool main)
    {
        var bb = Btn(ui, screen.transform, "Back", 0, 88, back);
        var rt = bb.GetComponent<RectTransform>();
        rt.anchorMin = rt.anchorMax = new Vector2(0, 1);
        rt.pivot = new Vector2(0, 0.5f);
        rt.anchoredPosition = new Vector2(20, -32);
        rt.sizeDelta = new Vector2(88, 28);

        var cb = Btn(ui, screen.transform, "×", 0, 36, () => CloseAll(ui));
        var crt = cb.GetComponent<RectTransform>();
        crt.anchorMin = crt.anchorMax = new Vector2(1, 1);
        crt.pivot = new Vector2(1, 0.5f);
        crt.anchoredPosition = new Vector2(-20, -32);
        crt.sizeDelta = new Vector2(36, 28);
        var ct = cb.GetComponentInChildren<TextMeshProUGUI>(true);
        if (ct != null) { ct.fontSize = 22; ct.fontStyle = FontStyles.Normal; }

        var title = screen.transform.Find("Title").GetComponent<RectTransform>();
        title.anchoredPosition = new Vector2(title.anchoredPosition.x, -28);

        var sgo = UnityEngine.Object.Instantiate(ui.TextT, screen.transform);
        sgo.name = "Status";
        var srt = sgo.GetComponent<RectTransform>();
        if (main && ui.Tabs.Count >= 4)
        {
            // Main screen: the tab bar fills the row under the title, so the status goes in the
            // footer strip at the bottom right (CloneScreen leaves room), the credit at the bottom left.
            srt.anchorMin = srt.anchorMax = new Vector2(1, 0);
            srt.pivot = new Vector2(1, 0.5f);
            srt.anchoredPosition = new Vector2(-24, FooterH / 2f);
            srt.sizeDelta = new Vector2(400, 20);

            var cgo = UnityEngine.Object.Instantiate(ui.TextT, screen.transform);
            cgo.name = "Credit";
            var cr = cgo.GetComponent<RectTransform>();
            cr.anchorMin = cr.anchorMax = new Vector2(0, 0);
            cr.pivot = new Vector2(0, 0.5f);
            cr.anchoredPosition = new Vector2(24, FooterH / 2f);
            cr.sizeDelta = new Vector2(280, 20);
            var credit = cgo.GetComponent<TextMeshProUGUI>();
            credit.text = Utils.Constants.CREDIT; credit.fontSize = 12; credit.color = Muted; credit.richText = false;
            credit.alignment = TextAlignmentOptions.MidlineLeft;
            credit.enableWordWrapping = false; credit.raycastTarget = false;
        }
        else
        {
            srt.anchorMin = new Vector2(0, 1); srt.anchorMax = new Vector2(1, 1);
            srt.pivot = new Vector2(0.5f, 0.5f);
            srt.anchoredPosition = new Vector2(0, -56);
            srt.sizeDelta = new Vector2(-280, 18);
        }
        var st = sgo.GetComponent<TextMeshProUGUI>();
        st.text = ""; st.fontSize = 12; st.color = Muted; st.richText = false;
        st.alignment = main && ui.Tabs.Count >= 4 ? TextAlignmentOptions.MidlineRight : TextAlignmentOptions.Center;
        st.enableWordWrapping = false; st.overflowMode = TextOverflowModes.Ellipsis;
        st.raycastTarget = false;   // never block clicks on what's under it
        if (main) ui.Status = st; else ui.PickerStatus = st;
    }

    // A soft fade at the bottom of the scroll area, so it's clear the page goes on.
    private static void BottomFade(Transform layout)
    {
        if (Gone(_fade)) return;
        var scroll = layout.parent?.parent;   // Viewport -> Scroll View
        if (scroll == null) return;
        var go = new GameObject("Fade");
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(scroll, false);
        rt.anchorMin = new Vector2(0, 0); rt.anchorMax = new Vector2(1, 0);
        rt.pivot = new Vector2(0.5f, 0);
        rt.anchoredPosition = new Vector2(-6, 0);
        rt.sizeDelta = new Vector2(-12, 40);
        var img = go.AddComponent<Image>();
        img.sprite = _fade;
        img.color = new Color(0.08f, 0.08f, 0.08f, 0.9f);
        img.raycastTarget = false;
    }

    private static void CloseAll(Ui ui)
    {
        try { if (ui.Picker.IsOpen) ui.Picker.Close(); } catch { }
        try { if (ui.Screen.IsOpen) ui.Screen.Close(); } catch { }
        if (ui.InGame)
        {
            try { var pm = Singleton<PauseMenu>.Instance; if (pm != null && pm.IsPaused) pm.Resume(); } catch { }
        }
    }

    // --- Main screen ---------------------------------------------------------------------------

    private static string PrivacyHint(LobbyPrivacy.Mode m) => m switch
    {
        LobbyPrivacy.Mode.Private => "Only people you invite can join",
        LobbyPrivacy.Mode.Open => "Listed in Steam's lobby search for anyone to find",
        _ => "Steam friends can use Join Game, and anyone you invite can join",
    };

    private static void BuildMain(Ui ui)
    {
        FindSprites();
        var root = ui.Layout;
        // One page per tab, in tab order; only the selected one is active.
        for (int i = 0; i < TabCount; i++) { var pg = Box(ui, root); pg.name = "Page " + TabNames[i]; ui.Pages.Add(pg.gameObject); }
        Transform L = ui.Pages[2].transform;

        // Lobby
        Section(ui, L, "Lobby", out _, first: true);
        Spacer(ui, L, 0);
        var r = Row(ui, L, RowH);
        Text(ui, r, "Who can join", LabelX, ControlX - LabelX - 8);
        float x = ControlX;
        foreach (LobbyPrivacy.Mode m in Enum.GetValues(typeof(LobbyPrivacy.Mode)))
        {
            var mode = m;
            var b = Btn(ui, r, LobbyPrivacy.Label(m), x, 120, () => { SetStatus(ui, LobbyPrivacy.Set(mode)); RefreshStatic(ui); });
            ui.PrivacyButtons.Add((b, m));
            x += 128;
        }
        ui.PrivacyHint = Hint(ui, L, "");

        // Lobby size: the game's slider, re-laid on the control column. Up to 250 here; the
        // Experimental tab's slider goes further with large lobbies on.
        ui.Size = SizeSlider(ui, L, "Lobby size", LobbySize.Min, LobbySize.NormalMax, out ui.SizeValue);
        ui.SizeHint = Hint(ui, L, "");

        // Discord
        Section(ui, L, "Discord", out _);
        Hint(ui, L, "Shown under 'Playing Schedule I' on your Discord profile while the game runs", LabelX);
        Spacer(ui, L, 4);
        DiscordRow(ui, L, "Rich presence", () => DiscordPresence.Enabled, v => DiscordPresence.Enabled = v);
        ui.DiscordHint = Hint(ui, L, "");   // connection state, right under the switch it's about
        DiscordRow(ui, L, "Player count", () => DiscordPresence.ShowPlayers, v => DiscordPresence.ShowPlayers = v);
        DiscordRow(ui, L, "Lobby type", () => DiscordPresence.ShowLobbyType, v => DiscordPresence.ShowLobbyType = v);
        DiscordRow(ui, L, "Save name", () => DiscordPresence.ShowSaveName, v => DiscordPresence.ShowSaveName = v);

        // Whitelist
        L = ui.Pages[1].transform;
        ui.WhiteHeading = Section(ui, L, "Whitelist", out var wrow, first: true);
        RightBtn(ui, wrow, "Add friends", 0, 140, () => OpenPicker(ui, true));
        Spacer(ui, L, 0);
        var w = Row(ui, L, RowH);
        Text(ui, w, "Only listed players", LabelX, ControlX - LabelX - 8);
        ui.WlOff = Btn(ui, w, "Off", ControlX, 120, () => { Whitelist.SetEnabled(false); SetStatus(ui, "Whitelist off"); RefreshStatic(ui); _nextRefresh = 0; });
        ui.WlOn = Btn(ui, w, "On", ControlX + 128, 120, () => { Whitelist.SetEnabled(true); SetStatus(ui, Whitelist.Players.Count == 0 ? "Whitelist on. Add players, or nobody else can join" : "Whitelist on. Players not on the list were removed"); RefreshStatic(ui); _nextRefresh = 0; });
        Hint(ui, L, "Starts empty each game. Bans always win");
        Spacer(ui, L, 4);
        ui.White = Box(ui, L, card: true);

        // Saved crews
        ui.CrewsHeading = Section(ui, L, "Saved crews", out _);
        Spacer(ui, L, 0);
        var cr = Row(ui, L, RowH);
        Text(ui, cr, "Save whitelist as", LabelX, ControlX - LabelX - 8);
        ui.CrewName = InputBox(ui, cr, ControlX, ui.RowW - ControlX - 152, "Crew name", 24);
        RightBtn(ui, cr, "Save crew", 0, 140, () =>
        {
            SetStatus(ui, Crews.SaveCurrent(ui.CrewName?.text ?? ""));
            if (ui.CrewName != null) ui.CrewName.text = "";
            _nextRefresh = 0;
        });
        Hint(ui, L, "Loading a crew replaces the whitelist with it and turns the whitelist on");
        Spacer(ui, L, 4);
        ui.CrewList = Box(ui, L, card: true);

        // Players
        L = ui.Pages[0].transform;
        ui.PlayersHeading = Section(ui, L, "In the game", out _, first: true);
        Hint(ui, L, "Kick lets them rejoin. Ban keeps them out for the ban length set on Access. Players with BiggerLobbies are told why", LabelX);
        Spacer(ui, L, 4);
        ui.Players = Box(ui, L, card: true);

        ui.DepartedHeading = Section(ui, L, "Left the game", out _);
        Hint(ui, L, "Saved players who aren't here and still carry items. Take items moves their items and cash to you", LabelX);
        Spacer(ui, L, 4);
        ui.Departed = Box(ui, L, card: true);

        ui.TakenHeading = Section(ui, L, "Taken items", out _);
        Hint(ui, L, "What you took in this save. Give back returns what you still carry to their empty slots. Originals are backed up in UserData/BiggerLobbies/Taken", LabelX);
        Spacer(ui, L, 4);
        ui.TakenList = Box(ui, L, card: true);

        // Banned players
        L = ui.Pages[1].transform;
        ui.BlackHeading = Section(ui, L, "Banned", out var brow);
        RightBtn(ui, brow, "Ban friends", 0, 140, () => OpenPicker(ui, false));
        Spacer(ui, L, 0);
        var lenRow = Row(ui, L, RowH);
        Text(ui, lenRow, "Ban length", LabelX, ControlX - LabelX - 8);
        float bx = ControlX;
        foreach (var (lenLabel, len) in BanLength.Options)
        {
            var l = len; var lab = lenLabel;
            var b = Btn(ui, lenRow, lenLabel, bx, 100, () => { _banLength = l; SetStatus(ui, $"New bans: {lab.ToLowerInvariant()}"); RefreshStatic(ui); });
            ui.BanLenButtons.Add((b, len));
            bx += 108;
        }
        var reasonRow = Row(ui, L, RowH);
        Text(ui, reasonRow, "Ban reason", LabelX, ControlX - LabelX - 8);
        ui.BanReason = InputBox(ui, reasonRow, ControlX, ui.RowW - ControlX, "Reason (optional)", 40);
        Hint(ui, L, "Used for the next ban, then the reason clears. Players with BiggerLobbies see it. Bans are saved between games and end on their own");
        Spacer(ui, L, 4);
        ui.Black = Box(ui, L, card: true);

        // Autosave
        L = ui.Pages[3].transform;
        Section(ui, L, "Autosave", out _, first: true);
        Spacer(ui, L, 0);
        var wr = Row(ui, L, RowH);
        Text(ui, wr, "World saves", LabelX, ControlX - LabelX - 8);
        ui.WorldOff = Btn(ui, wr, "Off", ControlX, 120, () => { AutoSave.WorldEnabled = false; MelonPreferences.Save(); SetStatus(ui, "World autosave off"); RefreshStatic(ui); });
        ui.WorldOn = Btn(ui, wr, "On", ControlX + 128, 120, () => { AutoSave.WorldEnabled = true; MelonPreferences.Save(); SetStatus(ui, "World autosave on"); RefreshStatic(ui); });
        ui.WorldEvery = SliderRow(ui, L, "Every", 1, 60, AutoSave.WorldMinutes, out ui.WorldValue, v => { AutoSave.WorldMinutes = v; ui.WorldValue.text = $"{v} min"; _prefsDirty = true; });
        var pr = Row(ui, L, RowH);
        Text(ui, pr, "Player saves", LabelX, ControlX - LabelX - 8);
        ui.PlayersOff = Btn(ui, pr, "Off", ControlX, 120, () => { AutoSave.PlayersEnabled = false; MelonPreferences.Save(); SetStatus(ui, "Player saves off"); RefreshStatic(ui); });
        ui.PlayersOn = Btn(ui, pr, "On", ControlX + 128, 120, () => { AutoSave.PlayersEnabled = true; MelonPreferences.Save(); SetStatus(ui, "Player saves on"); RefreshStatic(ui); });
        ui.PlayersEvery = SliderRow(ui, L, "Every", 10, 300, AutoSave.PlayerSeconds, out ui.PlayersValue, v => { AutoSave.PlayerSeconds = v; ui.PlayersValue.text = $"{v} s"; _prefsDirty = true; });
        var sr = Row(ui, L, RowH);
        Text(ui, sr, "Save everything", LabelX, ControlX - LabelX - 8);
        Btn(ui, sr, "Save now", ControlX, 248, () => { SetStatus(ui, AutoSave.SaveNow()); _nextRefresh = 0; });
        ui.LastSave = Hint(ui, L, "");

        // Experimental: large lobbies, then playing across Steam branches.
        L = ui.Pages[4].transform;
        Section(ui, L, "Large lobbies", out _, first: true);
        Hint(ui, L, $"Host more than {LobbySize.NormalMax} players, up to {LobbySize.LargeMax}. Once your lobby is full, the invite button sends new players to an extra lobby that leads into the same game. Untested at this size: your connection and PC set the real limit. Turns off Other branches", LabelX);
        Spacer(ui, L, 0);
        var lr = Row(ui, L, RowH);
        Text(ui, lr, "Enable large lobbies", LabelX, ControlX - LabelX - 8);
        ui.LargeOff = Btn(ui, lr, "Off", ControlX, 120, () => { SetStatus(ui, LobbySize.SetLarge(false)); RefreshStatic(ui); });
        ui.LargeOn = Btn(ui, lr, "On", ControlX + 128, 120, () => { SetStatus(ui, LobbySize.SetLarge(true)); RefreshStatic(ui); });
        ui.LargeSize = SizeSlider(ui, L, "Large lobby size", LobbySize.NormalMax, LobbySize.LargeMax, out ui.LargeValue);
        ui.LargeHint = Hint(ui, L, "");

        Section(ui, L, "Other branches", out var xrow);
        ui.BranchInvite = RightBtn(ui, xrow, "Invite (other branch)", 0, 220, () => SetStatus(ui, CrossBranchLobby.OpenInvite()));
        Hint(ui, L, $"Let friends on {CrossBranchLobby.OtherBranchName()} join your game, without the mod. Invite them with the button, or they use Join Game twice: the first try shows Version mismatch, the second within 15 s gets in. Back up your save first", LabelX);
        Spacer(ui, L, 0);
        var xr = Row(ui, L, RowH);
        Text(ui, xr, "Accept other branches", LabelX, ControlX - LabelX - 8);
        ui.BranchOff = Btn(ui, xr, "Off", ControlX, 120, () => { SetStatus(ui, CrossBranchLobby.SetEnabled(false)); RefreshStatic(ui); });
        ui.BranchOn = Btn(ui, xr, "On", ControlX + 128, 120, () => { SetStatus(ui, CrossBranchLobby.SetEnabled(true)); RefreshStatic(ui); });
        ui.BranchHint = Hint(ui, L, "");

        BottomFade(root);
        RefreshStatic(ui);
    }

    // A lobby size slider: the game's slider, re-laid on the control column. Both size sliders
    // feed the same pending size, applied shortly after the drag ends (see Update).
    private static Slider SizeSlider(Ui ui, Transform parent, string text, int min, int max, out TextMeshProUGUI value)
    {
        var sliderGo = UnityEngine.Object.Instantiate(ui.SliderT, parent);
        sliderGo.name = text.Replace(" ", "");
        var srt = sliderGo.GetComponent<RectTransform>();
        srt.anchorMin = srt.anchorMax = new Vector2(0, 1); srt.pivot = new Vector2(0, 1);
        srt.sizeDelta = new Vector2(ui.RowW, RowH);
        var label = sliderGo.transform.Find("Label").GetComponent<TextMeshProUGUI>();
        label.text = text;
        Place(label.GetComponent<RectTransform>(), LabelX, ControlX - LabelX - 8, 30);
        var slider = sliderGo.GetComponentInChildren<Slider>(true);
        Place(slider.GetComponent<RectTransform>(), ControlX, 376, 20);
        var v = slider.transform.Find("Value").GetComponent<TextMeshProUGUI>();
        var vrt = v.GetComponent<RectTransform>();
        vrt.anchorMin = vrt.anchorMax = new Vector2(1, 0.5f);
        vrt.pivot = new Vector2(0, 0.5f);
        vrt.anchoredPosition = new Vector2(16, 0);
        vrt.sizeDelta = new Vector2(48, 30);
        v.alignment = TextAlignmentOptions.MidlineLeft;
        slider.onValueChanged = new Slider.SliderEvent();
        slider.wholeNumbers = true;
        slider.minValue = min;
        slider.maxValue = max;
        slider.SetValueWithoutNotify(Math.Clamp(LobbySize.MaxPlayers, min, max));
        var valueText = v;
        slider.onValueChanged.AddListener((UnityAction<float>)(f =>
        {
            _pendingSize = Mathf.RoundToInt(f);
            _applySizeAt = Time.unscaledTime + 0.6f;
            valueText.text = _pendingSize.ToString();
        }));
        value = v;
        return slider;
    }

    // An Off/On pair like the autosave rows, bound to one Discord setting.
    private static void DiscordRow(Ui ui, Transform parent, string label, Func<bool> get, Action<bool> set)
    {
        var r = Row(ui, parent, RowH);
        Text(ui, r, label, LabelX, ControlX - LabelX - 8);
        var off = Btn(ui, r, "Off", ControlX, 120, () => { set(false); SetStatus(ui, $"Discord: {label.ToLowerInvariant()} off"); RefreshStatic(ui); });
        var on = Btn(ui, r, "On", ControlX + 128, 120, () => { set(true); SetStatus(ui, $"Discord: {label.ToLowerInvariant()} on"); RefreshStatic(ui); });
        ui.DiscordToggles.Add((off, on, get));
    }

    // Status messages answer the last click, so they clear after a few seconds instead of
    // lingering on every tab.
    private const float StatusSeconds = 6f;
    private static float _statusAt;

    private static void SetStatus(Ui ui, string s)
    {
        if (ui.Status != null) ui.Status.text = s ?? "";
        _statusAt = Time.unscaledTime;
    }

    // A risky choice that's selected shows amber instead of the usual blue.
    private static readonly Color Warn = new(0.85f, 0.58f, 0.18f, 1f);

    private static void HighlightRisky(Button b, bool on)
    {
        var c = b.colors;
        c.normalColor = on ? Warn : Grey;
        c.selectedColor = c.normalColor;
        b.colors = c;
    }

    private static void RefreshStatic(Ui ui)
    {
        // Button colours and hints only change when a setting does, so read each setting once and
        // touch the widgets only when that snapshot differs from the last one.
        var privacy = LobbyPrivacy.Current;
        bool wl = Whitelist.Enabled, worldOn = AutoSave.WorldEnabled, playersOn = AutoSave.PlayersEnabled;
        bool dEnabled = DiscordPresence.Enabled, dConnected = DiscordPresence.Status == "Connected", dSave = DiscordPresence.ShowSaveName;
        var dVals = new bool[ui.DiscordToggles.Count];
        for (int i = 0; i < dVals.Length; i++) dVals[i] = ui.DiscordToggles[i].get();
        bool branch = CrossBranchLobby.Enabled, large = LobbySize.LargeLobbies;
        string key = $"{privacy}|{_banLength?.Ticks}|{wl}|{worldOn}|{playersOn}|{dEnabled}|{dConnected}|{dSave}|{string.Join(",", dVals)}|{branch}|{large}";
        if (key != ui.LastStaticKey)
        {
            ui.LastStaticKey = key;
            // Open lets strangers in: amber when it's the one selected.
            foreach (var (b, m) in ui.PrivacyButtons) { if (m == LobbyPrivacy.Mode.Open) HighlightRisky(b, privacy == m); else Highlight(b, privacy == m); }
            foreach (var (b, len) in ui.BanLenButtons)
            {
                bool on = len == _banLength;
                var c = b.colors;
                c.normalColor = on ? (len == null ? Danger : Accent) : Grey;   // Permanent selected shows red
                c.selectedColor = c.normalColor;
                b.colors = c;
            }
            if (ui.PrivacyHint != null) ui.PrivacyHint.text = PrivacyHint(privacy);
            Highlight(ui.WlOff, !wl);
            Highlight(ui.WlOn, wl);
            Highlight(ui.WorldOff, !worldOn);
            Highlight(ui.WorldOn, worldOn);
            for (int i = 0; i < dVals.Length; i++)
            {
                var (off, on, _) = ui.DiscordToggles[i];
                Highlight(off, !dVals[i]); Highlight(on, dVals[i]);
                bool usable = dEnabled || i == 0;
                off.interactable = usable; on.interactable = usable;
            }
            if (ui.DiscordHint != null)
                ui.DiscordHint.text = !dEnabled ? "Nothing is sent to Discord"
                    : dConnected ? (dSave ? "Connected. Your organisation's name is visible to anyone who can see your profile" : "Connected")
                    : "Discord isn't running on this PC. It connects when it starts";
            Highlight(ui.PlayersOff, !playersOn);
            Highlight(ui.PlayersOn, playersOn);
            Highlight(ui.BranchOff, !branch || large);
            HighlightRisky(ui.BranchOn, branch && !large);
            ui.BranchOn.interactable = !large;      // large lobbies turn other branches off
            ui.BranchInvite.interactable = branch && !large;
            Highlight(ui.LargeOff, !large);
            HighlightRisky(ui.LargeOn, large);
            ui.LargeSize.interactable = large;
        }
        ui.BranchHint.text = CrossBranchLobby.StatusLine();
        ui.LargeHint.text = CrossBranchLobby.LargeStatusLine();
        if (!_prefsDirty)
        {
            ui.WorldEvery.SetValueWithoutNotify(AutoSave.WorldMinutes);
            ui.PlayersEvery.SetValueWithoutNotify(AutoSave.PlayerSeconds);
        }
        ui.WorldValue.text = $"{AutoSave.WorldMinutes} min";
        ui.PlayersValue.text = $"{AutoSave.PlayerSeconds} s";
        var since = AutoSave.SecondsSinceLastSave();
        ui.LastSave.text = since == null ? "Saves run while you host a save"
            : since.Value < 60 ? "Last save under a minute ago"
            : $"Last save {Mathf.FloorToInt(since.Value / 60f)} min ago";
        if (_pendingSize < 0)
        {
            ui.Size.SetValueWithoutNotify(LobbySize.MaxPlayers);
            ui.Size.interactable = LobbySize.MaxPlayers <= LobbySize.NormalMax;   // past 250 it's set on Experimental
            ui.SizeValue.text = LobbySize.MaxPlayers.ToString();
            ui.LargeSize.SetValueWithoutNotify(Math.Max(LobbySize.NormalMax, LobbySize.MaxPlayers));
            ui.LargeValue.text = LobbySize.MaxPlayers > LobbySize.NormalMax ? LobbySize.MaxPlayers.ToString() : LobbySize.NormalMax.ToString();
        }
        int n = HostLobby.MemberCount();
        ui.SizeHint.text = LobbySize.MaxPlayers > LobbySize.NormalMax
            ? $"Lobby size is {LobbySize.MaxPlayers}, set on the Experimental tab. This slider goes up to {LobbySize.NormalMax}"
            : HostLobby.TryGet(out _)
            ? $"Applies now. Lowest is {LobbySize.LiveMin} with {n} in the lobby"
            : "Applies to the next lobby you host";
        FitHints(ui);
    }

    // --- Lists -----------------------------------------------------------------------------------

    private static void Clear(Transform box)
    {
        for (int i = box.childCount - 1; i >= 0; i--)
        {
            var g = box.GetChild(i).gameObject;
            if (g.name == "Bg") continue;
            g.SetActive(false);
            UnityEngine.Object.Destroy(g);
        }
    }

    private static void Empty(Ui ui, Transform box, string s)
    {
        var r = Row(ui, box, 36);
        Text(ui, r, s, LabelX, ui.RowW - LabelX, Muted, 13);
    }

    // Nested size-to-content layouts settle one level per pass, so a list that changes while
    // the screen is open would keep its old height and overlap the section below. Rebuild
    // the list, then its page, then the scroll content, in that order.
    private static void Relayout(Ui ui, RectTransform box)
    {
        try
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(box);
            if (box.parent is RectTransform page) LayoutRebuilder.ForceRebuildLayoutImmediate(page);
            LayoutRebuilder.ForceRebuildLayoutImmediate(ui.Layout);
        }
        catch { }
    }

    // Every other row in a card gets a faint stripe, so long lists stay easy to follow.
    private static void Stripe(Transform box)
    {
        int n = 0;
        for (int i = 0; i < box.childCount; i++)
        {
            var c = box.GetChild(i);
            if (!c.gameObject.activeSelf || c.name == "Bg") continue;
            if (n++ % 2 == 0) continue;
            if (c.GetComponent<Image>() != null) continue;
            var img = c.gameObject.AddComponent<Image>();
            img.color = new Color(1f, 1f, 1f, 0.025f);
            img.raycastTarget = false;
        }
    }

    private static string TakenAgo(DateTime utc)
    {
        var d = DateTime.UtcNow - utc;
        if (d.TotalMinutes < 1) return "Just now";
        if (d.TotalMinutes < 60) return $"{Math.Floor(d.TotalMinutes)} min ago";
        if (d.TotalHours < 48) return $"{Math.Floor(d.TotalHours)} h ago";
        return $"{Math.Floor(d.TotalDays)} days ago";
    }

    private static string Ago(DateTime utc)
    {
        var d = DateTime.UtcNow - utc;
        if (d.TotalMinutes < 1) return "Left just now";
        if (d.TotalMinutes < 60) return $"Left {Math.Floor(d.TotalMinutes)} min ago";
        if (d.TotalHours < 48) return $"Left {Math.Floor(d.TotalHours)} h ago";
        return $"Left {Math.Floor(d.TotalDays)} days ago";
    }

    // An item icon with its count in the corner, like the game's own inventory slots.
    private static void ItemChip(Ui ui, Transform row, DepartedPlayers.Slot slot, float x)
    {
        var go = new GameObject("Item");
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(row, false);
        Place(rt, x, 30, 30);
        var bg = go.AddComponent<Image>();
        var src = ui.ButtonT.GetComponent<Image>();
        if (src != null) { bg.sprite = src.sprite; bg.type = src.type; bg.pixelsPerUnitMultiplier = src.pixelsPerUnitMultiplier; }
        bg.color = new Color(0f, 0f, 0f, 0.35f);
        bg.raycastTarget = false;

        var icon = DepartedPlayers.Icon(slot.Item);
        if (icon != null)
        {
            var ig = new GameObject("Icon");
            var irt = ig.AddComponent<RectTransform>();
            irt.SetParent(rt, false);
            irt.anchorMin = Vector2.zero; irt.anchorMax = Vector2.one;
            irt.offsetMin = new Vector2(3, 3); irt.offsetMax = new Vector2(-3, -3);
            var img = ig.AddComponent<Image>();
            img.sprite = icon; img.preserveAspect = true; img.raycastTarget = false;
        }
        var qgo = UnityEngine.Object.Instantiate(ui.TextT, rt);
        qgo.name = "Qty";
        var qrt = qgo.GetComponent<RectTransform>();
        qrt.anchorMin = qrt.anchorMax = new Vector2(1, 0);
        qrt.pivot = new Vector2(1, 0);
        qrt.anchoredPosition = new Vector2(-1, -1);
        qrt.sizeDelta = new Vector2(30, 14);
        var q = qgo.GetComponent<TextMeshProUGUI>();
        q.text = icon == null ? DepartedPlayers.SafeName(slot.Item, slot.Id) : (slot.Quantity > 1 ? slot.Quantity.ToString() : "");
        q.fontSize = icon == null ? 8 : 11; q.richText = false;
        q.alignment = icon == null ? TextAlignmentOptions.Center : TextAlignmentOptions.BottomRight;
        q.enableWordWrapping = false;
        q.overflowMode = TextOverflowModes.Ellipsis;
    }

    private static void RefreshLists(Ui ui, bool force)
    {
        // Saved crews
        // Showcase lists only made-up players, so screenshots never show your real friends or logs.
        var crews = Showcase.On ? new List<Crews.Crew>() : new List<Crews.Crew>(Crews.All);
        Showcase.AddCrews(crews);
        ui.CrewsHeading.text = Heading("Saved crews", crews.Count);
        var ck = string.Join("|", crews.Select(c => c.Name + ":" + c.Members.Count)) + "|" + ui.ConfirmDeleteCrew;
        if (force || ck != ui.LastCrewKey)
        {
            ui.LastCrewKey = ck;
            Clear(ui.CrewList);
            if (crews.Count == 0) Empty(ui, ui.CrewList, "No crews yet. Fill the whitelist, then save it here");
            foreach (var c in crews)
            {
                var crew = c;
                bool showcase = crew.Members.Count > 0 && Showcase.IsFake(crew.Members[0].SteamId);
                var r = Row(ui, ui.CrewList, RowH);
                Text(ui, r, crew.Name, LabelX, ControlX - LabelX - 8, plain: true);
                int shown = Math.Min(4, crew.Members.Count);
                for (int i = 0; i < shown; i++) MiniAvatar(r, crew.Members[i].SteamId, ControlX + i * 20);
                string names = string.Join(", ", crew.Members.Take(2).Select(m => m.Name.Length > 0 ? m.Name : m.SteamId.ToString()));
                if (crew.Members.Count > 2) names += $" +{crew.Members.Count - 2}";
                float tx = ControlX + shown * 20 + 12;
                Text(ui, r, names, tx, ui.RowW - tx - 220, Muted, 13, plain: true);
                RightBtn(ui, r, "Load", 108, 100, () => { if (showcase) { SetStatus(ui, Showcase.Inert(crew.Name)); return; } SetStatus(ui, Crews.Load(crew.Name)); ui.ConfirmDeleteCrew = ""; RefreshStatic(ui); _nextRefresh = 0; });
                bool confirming = ui.ConfirmDeleteCrew == crew.Name;
                var del = RightBtn(ui, r, confirming ? "Confirm" : "Delete", 0, 100, () =>
                {
                    if (showcase) { SetStatus(ui, Showcase.Inert(crew.Name)); return; }
                    if (ui.ConfirmDeleteCrew == crew.Name) { Crews.Delete(crew.Name); ui.ConfirmDeleteCrew = ""; SetStatus(ui, $"Deleted {crew.Name}"); }
                    else { ui.ConfirmDeleteCrew = crew.Name; SetStatus(ui, $"Click Confirm to delete {crew.Name}"); }
                    _nextRefresh = 0;
                });
                if (confirming) { var cc = del.colors; cc.normalColor = Danger; cc.selectedColor = Danger; del.colors = cc; }
            }
            Stripe(ui.CrewList); Relayout(ui, ui.CrewList);
        }

        // Players
        var players = HostPlayers.List();
        ui.PlayerCount = players.Count;
        ui.PlayersHeading.text = Heading("In the game", players.Count);
        var pk = string.Join("|", players.ConvertAll(p => $"{p.ClientId}:{p.SteamId}:{p.Name}:{HelloKey(p.SteamId)}")) + "|" + ui.ConfirmBlacklist + InstanceFinder.IsServer;
        if (force || pk != ui.LastPlayersKey)
        {
            ui.LastPlayersKey = pk;
            Clear(ui.Players);
            ui.PingTexts.Clear();
            if (players.Count == 0)
                Empty(ui, ui.Players, InstanceFinder.IsServer ? "Nobody else is here yet" : "Players appear here while you host");
            foreach (var p in players)
            {
                var row = p;
                // Players with BiggerLobbies said hello: their version, and any mods that differ from yours.
                ModHandshake.Hello? hello = null;
                if (row.SteamId != 0 && (Showcase.TryHello(row.SteamId, out var h) || ModHandshake.TryGet(row.SteamId, out h))) hello = h;
                string diff = hello == null ? "" : ModsLine(hello);
                var r = Row(ui, ui.Players, diff.Length > 0 ? 48 : RowH);
                Avatar(r, row.SteamId, Playing);
                var nm = Text(ui, r, row.Name, NameX, ui.RowW - NameX - 324 - (hello != null ? 72 : 0), plain: true);
                if (diff.Length > 0)
                {
                    nm.GetComponent<RectTransform>().anchoredPosition = new Vector2(NameX, 8);
                    var dl = Text(ui, r, diff, NameX, ui.RowW - NameX - 324, Muted, 11, plain: true);
                    dl.GetComponent<RectTransform>().anchoredPosition = new Vector2(NameX, -10);
                }
                if (hello != null)
                {
                    bool older = ModHandshake.CompareToMine(hello.Version) < 0;
                    var vt = Text(ui, r, "v" + hello.Version, ui.RowW - 308 - 72, 64, older ? Blocked : Muted, 12, plain: true);
                    vt.alignment = TextAlignmentOptions.MidlineRight;
                }
                var ping = Text(ui, r, "", ui.RowW - 308, 72, Muted, 13);
                ping.alignment = TextAlignmentOptions.MidlineRight;
                ui.PingTexts[row.ClientId] = ping;
                RightBtn(ui, r, "Kick", 128, 100, () => { SetStatus(ui, HostPlayers.Kick(row, false)); _nextRefresh = 0; });
                bool confirming = ui.ConfirmBlacklist != 0 && ui.ConfirmBlacklist == row.SteamId;
                var bb = RightBtn(ui, r, confirming ? "Confirm" : "Ban", 0, 120, () =>
                {
                    if (ui.ConfirmBlacklist == row.SteamId) { ui.ConfirmBlacklist = 0; SetStatus(ui, HostPlayers.Kick(row, true, _banLength, PeekReason(ui))); if (BanList.IsBanned(row.SteamId)) ClearReason(ui); }
                    else { ui.ConfirmBlacklist = row.SteamId; SetStatus(ui, $"Click Confirm to ban {row.Name} ({BanLength.Label(_banLength).ToLowerInvariant()}{ReasonNote(ui)})"); }
                    _nextRefresh = 0;
                });
                if (confirming) { var cc = bb.colors; cc.normalColor = Danger; cc.selectedColor = Danger; bb.colors = cc; }
                bb.interactable = row.SteamId != 0;
            }
            Stripe(ui.Players); Relayout(ui, ui.Players);
        }

        // Left the game
        var gone = Showcase.On ? new List<DepartedPlayers.Info>() : new List<DepartedPlayers.Info>(DepartedPlayers.List());
        Showcase.AddDeparted(gone);
        ui.DepartedHeading.text = Heading("Left the game", gone.Count);
        var dk = string.Join("|", gone.Select(g => $"{g.SteamId}:{g.Cash:0}:{string.Join(",", g.Items.Select(i => i.Id + i.Quantity))}:{(g.Compare == null ? "" : DepartedPlayers.CompareLine(g.Compare))}")) + InstanceFinder.IsServer;
        if (force || dk != ui.LastDepartedKey)
        {
            ui.LastDepartedKey = dk;
            Clear(ui.Departed);
            ui.DepartedWhen.Clear();
            if (gone.Count == 0)
                Empty(ui, ui.Departed, InstanceFinder.IsServer ? "Nobody has left with anything, and every save matches what they left with" : "Players who leave with items appear here while you host");
            foreach (var g in gone)
            {
                var who = g;
                // With a record of what they left with, a third line compares it with their save.
                bool cmp = who.Compare != null;
                TextMeshProUGUI? compareLine = null;
                var r = Row(ui, ui.Departed, cmp ? 70 : 48);
                Avatar(r, who.SteamId, null);
                var nm = Text(ui, r, who.Name, NameX, 150, plain: true);
                nm.GetComponent<RectTransform>().anchoredPosition = new Vector2(NameX, cmp ? 16 : 8);
                var meta = Text(ui, r, Ago(who.SavedUtc), NameX, 150, Muted, 11);
                ui.DepartedWhen.Add((meta, who.SavedUtc));
                meta.GetComponent<RectTransform>().anchoredPosition = new Vector2(NameX, cmp ? -2 : -10);
                if (cmp)
                {
                    var cl = Text(ui, r, DepartedPlayers.CompareLine(who.Compare!), NameX, ui.RowW - NameX - 12, who.Compare!.Matches ? Muted : Blocked, 11, plain: true);
                    cl.GetComponent<RectTransform>().anchoredPosition = new Vector2(NameX, -24);
                    compareLine = cl;
                }
                float x = NameX + 158;
                int shown = Math.Min(6, who.Items.Count);
                for (int i = 0; i < shown; i++) { ItemChip(ui, r, who.Items[i], x); x += 34; }
                if (who.Items.Count > shown) { Text(ui, r, $"+{who.Items.Count - shown}", x + 2, 36, Muted, 12); x += 40; }
                if (who.Cash >= 0.01f) Text(ui, r, $"${who.Cash:N0}", x + 4, ui.RowW - x - 150, Playing, 13);
                RightBtn(ui, r, "Take items", 0, 130, () =>
                {
                    if (Showcase.IsFake(who.SteamId)) { SetStatus(ui, Showcase.Inert(who.Name)); return; }
                    SetStatus(ui, DepartedPlayers.Take(who.SteamId)); DepartedPlayers.Invalidate(); _nextRefresh = 0;
                });
                if (compareLine != null) WrapCompareLine(r, compareLine);
            }
            Stripe(ui.Departed); Relayout(ui, ui.Departed);
        }

        // Taken items
        var log = Showcase.On ? new List<DepartedPlayers.Taken>() : new List<DepartedPlayers.Taken>(DepartedPlayers.History());
        Showcase.AddTaken(log);
        ui.TakenHeading.text = Heading("Taken items", log.Count);
        var tk = string.Join("|", log.Select(t => $"{t.Utc.Ticks}:{t.Record?.AllReturned}"));
        if (force || tk != ui.LastTakenKey)
        {
            ui.LastTakenKey = tk;
            Clear(ui.TakenList);
            ui.TakenWhen.Clear();
            if (log.Count == 0) Empty(ui, ui.TakenList, "Nothing taken in this save");
            foreach (var t in log)
            {
                var entry = t;
                var r = Row(ui, ui.TakenList, RowH);
                MiniAvatar(r, t.SteamId, LabelX);
                string who = t.Name.Length > 0 && !t.Name.All(char.IsDigit) ? t.Name : DepartedPlayers.NameOf(t.SteamId);
                Text(ui, r, who, LabelX + 28, 150, plain: true);
                // Takes with a record get Give back; give backs and older takes are just listed.
                float btn = t.Record != null ? 120 : 0;
                var summary = Text(ui, r, t.Summary, LabelX + 186, ui.RowW - LabelX - 186 - 112 - btn, Muted, 13, plain: true);
                WrapFit(summary, r, RowH, 12);   // every item, over as many lines as it takes
                var when = Text(ui, r, TakenAgo(t.Utc), ui.RowW - 104 - btn, 96, Muted, 12);
                when.alignment = TextAlignmentOptions.MidlineRight;
                ui.TakenWhen.Add((when, t.Utc));
                if (t.Record == null) continue;
                var gb = RightBtn(ui, r, "Give back", 0, 112, () =>
                {
                    if (Showcase.IsFake(entry.SteamId)) { SetStatus(ui, Showcase.Inert(entry.Name)); return; }
                    SetStatus(ui, DepartedPlayers.GiveBack(entry, msg => { SetStatus(ui, msg); DepartedPlayers.Invalidate(); _nextRefresh = 0; }));
                    _nextRefresh = 0;
                });
                if (t.Record.AllReturned) { SetLabel(gb, "Returned"); gb.interactable = false; }
            }
            Stripe(ui.TakenList); Relayout(ui, ui.TakenList);
        }
        foreach (var p in players)
            if (ui.PingTexts.TryGetValue(p.ClientId, out var pt) && pt != null)
                pt.text = p.Ping >= 0 ? $"{p.Ping} ms" : "";
        // "x min ago" is kept out of the list keys, so a minute ticking over doesn't rebuild rows.
        foreach (var (t, utc) in ui.DepartedWhen) SetAgo(t, Ago(utc));
        foreach (var (t, utc) in ui.TakenWhen) SetAgo(t, TakenAgo(utc));

        // Whitelist
        var wlPlayers = Showcase.On ? new List<BanList.Entry>() : new List<BanList.Entry>(Whitelist.Players);
        Showcase.AddWhitelist(wlPlayers);
        bool wlOn = Whitelist.Enabled;
        ui.WhiteHeading.text = Heading("Whitelist", wlPlayers.Count);
        var wk = string.Join("|", ListKey(wlPlayers)) + wlOn + "|" + string.Join(",", PresenceKey(wlPlayers));
        if (force || wk != ui.LastWhiteKey)
        {
            ui.LastWhiteKey = wk;
            Clear(ui.White);
            if (wlPlayers.Count == 0)
                Empty(ui, ui.White, wlOn ? "Nobody else can join until you add someone" : "Nobody added");
            foreach (var e in wlPlayers)
            {
                var id = e.SteamId; var name = e.Name.Length > 0 ? e.Name : e.SteamId.ToString();
                var r = Row(ui, ui.White, RowH);
                Avatar(r, id, DotFor(id));
                var nt = Text(ui, r, name, NameX, ui.RowW - NameX - 120, plain: true);
                var st = Friends.StateOf(id);
                if (st == Friends.Presence.Playing) nt.color = Playing;
                else if (st == Friends.Presence.Offline) nt.color = Muted;
                RightBtn(ui, r, "Remove", 0, 100, () =>
                {
                    if (Showcase.IsFake(id)) { SetStatus(ui, Showcase.Inert(name)); return; }
                    Whitelist.Remove(id); SetStatus(ui, $"Removed {name} from the whitelist"); _nextRefresh = 0;
                });
            }
            Stripe(ui.White); Relayout(ui, ui.White);
        }

        // Banned players (the time left is updated in place, so the countdown isn't part of the key)
        var bans = Showcase.On ? new List<BanList.Entry>() : new List<BanList.Entry>(BanList.Bans);
        Showcase.AddBans(bans);
        ui.BlackHeading.text = Heading("Banned", bans.Count);
        var bk = string.Join("|", BanKey(bans));
        if (force || bk != ui.LastBlackKey)
        {
            ui.LastBlackKey = bk;
            Clear(ui.Black);
            ui.BanLeft.Clear();
            if (bans.Count == 0) Empty(ui, ui.Black, "Nobody banned");
            foreach (var e in bans)
            {
                var id = e.SteamId; var name = e.Name.Length > 0 ? e.Name : DepartedPlayers.NameOf(e.SteamId);
                var r = Row(ui, ui.Black, RowH);
                Avatar(r, id, Blocked);
                bool hasReason = e.Reason.Length > 0;
                Text(ui, r, name, NameX, hasReason ? 170 : 312, plain: true);
                if (hasReason) Text(ui, r, e.Reason, NameX + 176, 190, Muted, 12, plain: true);
                ui.BanLeft[id] = Text(ui, r, BanList.Remaining(e), NameX + 372, 150, e.Permanent ? Blocked : Muted, 13);
                RightBtn(ui, r, "Unban", 0, 100, () =>
                {
                    if (Showcase.IsFake(id)) { SetStatus(ui, Showcase.Inert(name)); return; }
                    BanList.Unban(id); SetStatus(ui, $"Unbanned {name}"); _nextRefresh = 0;
                });
            }
            Stripe(ui.Black); Relayout(ui, ui.Black);
        }
        foreach (var e in bans)
            if (ui.BanLeft.TryGetValue(e.SteamId, out var left)) SetAgo(left, BanList.Remaining(e));
    }

    private static void SetAgo(TextMeshProUGUI? t, string s)
    {
        if (t != null && !t.WasCollected && t.text != s) t.text = s;
    }

    private static IEnumerable<string> PresenceKey(IReadOnlyList<BanList.Entry> list)
    {
        foreach (var e in list) yield return ((int)Friends.StateOf(e.SteamId)).ToString();
    }

    private static IEnumerable<string> BanKey(IReadOnlyList<BanList.Entry> list)
    {
        foreach (var e in list) yield return e.SteamId + ":" + e.Permanent + ":" + e.Reason;
    }

    private static string HelloKey(ulong id) =>
        id != 0 && ModHandshake.TryGet(id, out var h) ? $"{h.Version}/{string.Join(",", h.Missing)}/{string.Join(",", h.Extra)}" : "";

    private static string ModsLine(ModHandshake.Hello h)
    {
        var parts = new List<string>();
        if (h.Missing.Count > 0) parts.Add("missing: " + string.Join(", ", h.Missing));
        if (h.Extra.Count > 0) parts.Add("extra: " + string.Join(", ", h.Extra));
        return string.Join("; ", parts);
    }

    // The reason typed on the Access tab, for the ban being made now.
    private static string PeekReason(Ui ui) => BanList.CleanReason(ui.BanReason?.text);

    // Cleared only once a ban went through, so a failed ban doesn't lose what was typed.
    private static void ClearReason(Ui ui)
    {
        if (ui.BanReason != null) ui.BanReason.text = "";
    }

    private static string ReasonNote(Ui ui)
    {
        string r = BanList.CleanReason(ui.BanReason?.text);
        return r.Length > 0 ? ": " + r : "";
    }

    private static IEnumerable<string> ListKey(IReadOnlyList<BanList.Entry> list)
    {
        foreach (var e in list) yield return e.SteamId.ToString();
    }

    // --- Friends picker ----------------------------------------------------------------------------

    private static void OpenPicker(Ui ui, bool whitelist)
    {
        ui.PickForWhitelist = whitelist;
        ui.PickerTitle.text = whitelist ? "Add to whitelist" : "Ban friends";
        FillPicker(ui);
        FilterPicker(ui, "");
        ActivateOnce(ui, true);
        ui.Picker.Open();
        try { ui.Search?.ActivateInputField(); } catch { }
    }

    private static void FillPicker(Ui ui)
    {
        FindSprites();
        var L = ui.PickerLayout;
        Clear(L);
        var friends = Friends.List();
        int online = friends.FindAll(f => f.Online).Count;
        if (ui.PickerStatus != null)
            ui.PickerStatus.text = ui.PickForWhitelist ? "Who can join this session" : $"Ban length: {BanLength.Label(_banLength).ToLowerInvariant()}{(ReasonNote(ui).Length > 0 ? ". Reason" + ReasonNote(ui) : "")}";
        ui.PickerRows.Clear();
        ui.FriendCount = friends.Count; ui.OnlineCount = online;

        var sr = Row(ui, L, 40);
        sr.name = "Search";
        ui.Search = SearchBox(ui, sr);
        var hint = Row(ui, L, 24);
        ui.PickerCount = Text(ui, hint, "", LabelX, ui.RowW - LabelX, Muted, 12);
        var nm = Row(ui, L, 28);
        ui.NoMatch = Text(ui, nm, "", LabelX, ui.RowW - LabelX, Muted, 13);
        nm.gameObject.SetActive(false);

        foreach (var f in friends)
        {
            var fr = f;
            var r = Row(ui, L, RowH);
            ui.PickerRows.Add((r.gameObject, fr.Name ?? ""));
            bool inWhite = Whitelist.Contains(fr.SteamId), inBlack = BanList.IsBanned(fr.SteamId);
            Avatar(r, fr.SteamId, inBlack ? Blocked : fr.InThisGame ? Playing : fr.Online ? OnlineDot : (Color?)null);
            var name = Text(ui, r, fr.Name ?? "", NameX, 300, plain: true);
            if (fr.InThisGame) name.color = Playing;
            else if (!fr.Online && !inBlack) name.color = Muted;
            if (fr.InThisGame) Text(ui, r, "Playing Schedule I", NameX + 308, 180, Playing, 12);

            Button? b = null;
            b = RightBtn(ui, r, ui.PickForWhitelist ? "Add" : "Ban", 0, 100, () =>
            {
                bool ok = ui.PickForWhitelist ? Whitelist.Add(fr.SteamId, fr.Name ?? "") : AddBlack(ui, fr);
                if (ok) Done(b!, ui.PickForWhitelist ? "Added" : "Banned");
                _nextRefresh = 0;
            });
            if (ui.PickForWhitelist)
            {
                if (inBlack) { SetLabel(b, "Banned"); b.interactable = false; }
                else if (inWhite) Done(b, "Added");
            }
            else if (inBlack) Done(b, "Banned");
        }
    }

    private static void FilterPicker(Ui ui, string q)
    {
        q = (q ?? "").Trim();
        int shown = 0;
        foreach (var (row, name) in ui.PickerRows)
        {
            bool match = q.Length == 0 || name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
            if (row != null && row.activeSelf != match) row.SetActive(match);
            if (match) shown++;
        }
        if (ui.PickerCount != null)
            ui.PickerCount.text = ui.FriendCount == 0 ? "No Steam friends found"
                : q.Length == 0 ? $"{ui.OnlineCount} of {ui.FriendCount} friends online"
                : shown == 0 ? "" : $"{shown} of {ui.FriendCount} friends match";
        if (ui.NoMatch != null)
        {
            ui.NoMatch.text = $"No friends called \"{q}\"";
            ui.NoMatch.transform.parent.gameObject.SetActive(q.Length > 0 && shown == 0);
        }
    }

    // The game's slider row, laid on the control column. The value label sits after the bar.
    private static Slider SliderRow(Ui ui, Transform parent, string label, int min, int max, int value, out TextMeshProUGUI valueText, Action<int> onChange)
    {
        var go = UnityEngine.Object.Instantiate(ui.SliderT, parent);
        go.name = "Slider " + label;
        var rt = go.GetComponent<RectTransform>();
        rt.anchorMin = rt.anchorMax = new Vector2(0, 1); rt.pivot = new Vector2(0, 1);
        rt.sizeDelta = new Vector2(ui.RowW, RowH);
        var lab = go.transform.Find("Label").GetComponent<TextMeshProUGUI>();
        lab.text = label;
        Place(lab.GetComponent<RectTransform>(), LabelX, ControlX - LabelX - 8, 30);
        var slider = go.GetComponentInChildren<Slider>(true);
        Place(slider.GetComponent<RectTransform>(), ControlX, 376, 20);
        var vt = slider.transform.Find("Value").GetComponent<TextMeshProUGUI>();
        var vrt = vt.GetComponent<RectTransform>();
        vrt.anchorMin = vrt.anchorMax = new Vector2(1, 0.5f);
        vrt.pivot = new Vector2(0, 0.5f);
        vrt.anchoredPosition = new Vector2(16, 0);
        vrt.sizeDelta = new Vector2(72, 30);
        vt.alignment = TextAlignmentOptions.MidlineLeft;
        slider.onValueChanged = new Slider.SliderEvent();
        slider.wholeNumbers = true;
        slider.minValue = min; slider.maxValue = max;
        slider.SetValueWithoutNotify(value);
        slider.onValueChanged.AddListener((UnityAction<float>)(v => { try { onChange(Mathf.RoundToInt(v)); } catch { } }));
        valueText = vt;
        return slider;
    }

    // A search field in the game's style: rounded dark box, the game's font, a muted placeholder.
    private static TMP_InputField SearchBox(Ui ui, Transform row)
    {
        var input = InputBox(ui, row, LabelX, ui.RowW - LabelX, "Search friends", 32);
        input.onValueChanged.AddListener((UnityAction<string>)(q => FilterPicker(ui, q)));
        return input;
    }

    private static TMP_InputField InputBox(Ui ui, Transform row, float x, float w, string hint, int limit)
    {
        var box = new GameObject("InputBox");
        var brt = box.AddComponent<RectTransform>();
        brt.SetParent(row, false);
        Place(brt, x, w, 32);
        var bg = box.AddComponent<Image>();
        var btnImg = ui.ButtonT.GetComponent<Image>();
        if (btnImg != null) { bg.sprite = btnImg.sprite; bg.type = btnImg.type; bg.pixelsPerUnitMultiplier = btnImg.pixelsPerUnitMultiplier; }
        bg.color = new Color(0.07f, 0.07f, 0.07f, 0.85f);

        var area = new GameObject("Text Area");
        var art = area.AddComponent<RectTransform>();
        art.SetParent(brt, false);
        art.anchorMin = Vector2.zero; art.anchorMax = Vector2.one;
        art.offsetMin = new Vector2(12, 4); art.offsetMax = new Vector2(-12, -4);
        area.AddComponent<RectMask2D>();

        TextMeshProUGUI MakeText(string name, string text, Color col)
        {
            var go = UnityEngine.Object.Instantiate(ui.TextT, art);
            go.name = name;
            var rt = go.GetComponent<RectTransform>();
            rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero; rt.offsetMax = Vector2.zero;
            rt.pivot = new Vector2(0.5f, 0.5f);
            var t = go.GetComponent<TextMeshProUGUI>();
            t.text = text; t.fontSize = 14; t.color = col; t.richText = false;
            t.alignment = TextAlignmentOptions.MidlineLeft;
            t.enableWordWrapping = false;
            t.overflowMode = TextOverflowModes.Overflow;
            return t;
        }

        var placeholder = MakeText("Placeholder", hint, Muted);
        var text = MakeText("Text", "", Color.white);

        var input = box.AddComponent<TMP_InputField>();
        input.textViewport = art;
        input.textComponent = text;
        input.placeholder = placeholder;
        input.fontAsset = text.font;
        input.pointSize = 14;
        input.caretColor = Color.white;
        input.customCaretColor = true;
        input.selectionColor = new Color(Accent.r, Accent.g, Accent.b, 0.45f);
        input.characterLimit = limit;
        input.richText = false;
        return input;
    }

    private static bool AddBlack(Ui ui, Friends.Friend f)
    {
        if (!BanList.Ban(f.SteamId, f.Name, _banLength, PeekReason(ui)))
        {
            SetStatus(ui, $"Couldn't ban {f.Name}: no valid Steam ID, or it's your own");
            return false;
        }
        ClearReason(ui);
        return true;
    }

    // --- Open / update -------------------------------------------------------------------------------

    // --- DebugTour hooks: open Host settings, show a tab, close, without the keyboard ---
    internal static int TourTabCount => TabNames.Length;
    internal static string TourTabName(int i) => TabNames[i];

    /// <summary>Opens Host settings on the pause menu (in a save) or the main menu. False if it isn't ready.</summary>
    internal static bool TourOpen(bool inGame)
    {
        var ui = inGame ? _pause : _menu;
        if (ui == null) return false;
        if (inGame) { var pm = Singleton<PauseMenu>.Instance; if (pm != null && !pm.IsPaused) pm.Pause(); }
        Open(ui);
        return true;
    }

    internal static void TourTab(bool inGame, int i)
    {
        var ui = inGame ? _pause : _menu;
        if (ui != null) { ShowTab(ui, i); RefreshStatic(ui); RefreshLists(ui, true); }
    }

    /// <summary>Scrolls the open tab to the bottom; false when it all fits without scrolling.</summary>
    internal static bool TourScrollBottom(bool inGame)
    {
        var ui = inGame ? _pause : _menu;
        var sr = ui?.Layout.GetComponentInParent<ScrollRect>();
        if (sr == null || sr.content == null || sr.viewport == null) return false;
        if (sr.content.rect.height <= sr.viewport.rect.height + 4) return false;
        sr.verticalNormalizedPosition = 0f;
        return true;
    }

    internal static void TourClose(bool inGame)
    {
        var ui = inGame ? _pause : _menu;
        if (ui != null) CloseAll(ui);
    }

    private static void Open(Ui ui)
    {
        ui.ConfirmBlacklist = 0;
        ui.ConfirmDeleteCrew = "";
        ShowTab(ui, ui.InGame ? 0 : 2);
        RefreshStatic(ui);
        RefreshLists(ui, true);
        SetStatus(ui, ui.InGame || HostLobby.TryGet(out _) ? "" : "These apply when you host a save");
        ActivateOnce(ui, false);
        ActivateOnce(ui, true);
        ui.Screen.Open();
    }

    public static void Update()
    {
        Avatars.Update();
        DropStale();
        // F6: open from the pause menu while hosting.
        try
        {
            var kb = Keyboard.current;
            if (kb != null && kb[_key].wasPressedThisFrame && _pause != null && InstanceFinder.IsServer && Visible() == null)
            {
                var pm = Singleton<PauseMenu>.Instance;
                if (pm != null && !pm.IsPaused) pm.Pause();
                Open(_pause);
            }
        }
        catch { }

        if (_pause != null) ShowMenuButton(_pause, SafeIsServer());
        if (_menu != null) ShowMenuButton(_menu, !InOthersLobby());

        var ui = Visible();
        HideBigLobbyGrid(ui != null);
        bool dragging = false;
        try { dragging = ui != null && Mouse.current != null && Mouse.current.leftButton.isPressed; } catch { }
        if (_pendingSize >= 0 && (ui == null || (!dragging && Time.unscaledTime >= _applySizeAt)))
        {
            string msg = LobbySize.SetLive(_pendingSize);
            _pendingSize = -1;
            foreach (var u in new[] { _pause, _menu })
                if (u != null) { try { SetStatus(u, msg); RefreshStatic(u); } catch { } }
        }
        if (_prefsDirty && !dragging) { _prefsDirty = false; MelonPreferences.Save(); }
        if (Time.unscaledTime - _statusAt > StatusSeconds)
            foreach (var u in new[] { _pause, _menu })
                if (u?.Status != null && u.Status.text.Length > 0) u.Status.text = "";
        if (ui == null) return;
        if (_pendingSize >= 0) { ui.SizeValue.text = _pendingSize.ToString(); ui.LargeValue.text = _pendingSize.ToString(); }

        if (Time.unscaledTime >= _nextRefresh)
        {
            _nextRefresh = Time.unscaledTime + 1f;
            if (ui.Screen.IsOpen) { RefreshStatic(ui); RefreshLists(ui, false); RefreshTabLabels(ui); }
        }
    }

    private static float _nextStaleCheck;
    private static int _reinjects;   // gives up after a few tries so a broken layout doesn't retry forever

    // A scene change destroys the screens we cloned; the old Ui would then fail silently on every
    // use. Forget a destroyed one, and inject again if its scene is the active one and it's gone.
    private static void DropStale()
    {
        if (_pause != null && IsGone(_pause)) { _pause = null; _reinjects = 0; }
        if (_menu != null && IsGone(_menu)) { _menu = null; _reinjects = 0; }
        if ((_pause != null && _menu != null) || Time.unscaledTime < _nextStaleCheck || _reinjects >= 5) return;
        _nextStaleCheck = Time.unscaledTime + 10f;
        try
        {
            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            bool inGame = IsGameScene(scene);
            if ((inGame ? _pause : _menu) != null || (!inGame && scene != "Menu") || _injecting[inGame ? 1 : 0]) return;
            _reinjects++;
            _injecting[inGame ? 1 : 0] = true;
            MelonCoroutines.Start(InjectWhenReady(inGame));
        }
        catch { }
    }

    private static bool IsGone(Ui ui)
    {
        try { return ui.Screen == null || ui.Screen.WasCollected || ui.Picker == null || ui.Picker.WasCollected; }
        catch { return true; }
    }

    private static Ui? Visible()
    {
        foreach (var ui in new[] { _pause, _menu })
        {
            if (ui == null) continue;
            try { if (ui.Screen != null && (ui.Screen.IsOpen || ui.Picker.IsOpen)) return ui; }
            catch { }
        }
        return null;
    }

    // The game's lobby avatar grid (top right) draws over Host settings once it's more than two
    // rows tall (40+ players). Hide it while the screen is open; the Players tab lists everyone.
    private static GameObject? _hiddenGrid;
    private static float _nextGridCheck;

    private static void HideBigLobbyGrid(bool screenOpen)
    {
        try
        {
            if (!screenOpen)
            {
                if (_hiddenGrid != null) { if (!_hiddenGrid.WasCollected) _hiddenGrid.SetActive(true); _hiddenGrid = null; }
                _nextGridCheck = 0;
                return;
            }
            if (_hiddenGrid != null || Time.unscaledTime < _nextGridCheck) return;
            _nextGridCheck = Time.unscaledTime + 1f;
            var grid = LobbySize.Grid;
            if (grid == null || grid.WasCollected || !grid.gameObject.activeInHierarchy) return;
            int shown = 0;
            var t = grid.transform;
            for (int i = 0; i < t.childCount; i++) if (t.GetChild(i).gameObject.activeSelf) shown++;
            if (shown <= 41) return;   // invite button + two rows of 20
            _hiddenGrid = grid.gameObject;
            _hiddenGrid.SetActive(false);
        }
        catch { }
    }

    private static bool InOthersLobby()
    {
        try
        {
            var svc = HostLobby.Service();
            return svc != null && svc.IsInLobby && !HostLobby.TryGet(out _);
        }
        catch { return false; }
    }

    private static bool SafeIsServer()
    {
        try { return InstanceFinder.IsServer; } catch { return false; }
    }
}
