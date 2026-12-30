using System;
using BepInEx;
using BepInEx.Configuration;
using KKAPI;
using KKAPI.Maker;
using KKAPI.Maker.UI;
using KKAPI.Maker.UI.Sidebar;
using KKAPI.Studio;
using KKAPI.Studio.UI;
using KKAPI.Utilities;
using UniRx;
using UnityEngine;

namespace UnifiedClipboard
{
    /// <summary>
    /// Everything that plugs the clipboard into the game's UI.
    ///
    /// This is deliberately a separate file: the window class alone does nothing — without a
    /// component instance and an entry point the user has no way to open it. The first build
    /// shipped the UI class but never registered it, so there was no switch anywhere in game.
    ///
    /// Two things are required, and both were missing:
    ///   1. gameObject.AddComponent&lt;UnifiedClipboardUI&gt;() — creates the window instance.
    ///      ImguiWindow&lt;T&gt; exposes a static Instance that stays null until this happens, and the
    ///      hotkey handler guards on it, so even F7 did nothing.
    ///   2. An entry point per mode — Maker sidebar toggle, Studio left toolbar toggle.
    /// </summary>
    internal static class UnifiedUiRegistration
    {
        /// <summary>
        /// Sidebar label. Uses the plugin's display name so the sidebar and the Studio toolbar
        /// tooltip agree (both read "Body Bone Clipboard" / its "BB CLIP" icon).
        /// </summary>
        private const string EntryLabel = UnifiedClipboardPlugin.Name;

        /// <summary>Embedded toolbar icon. Named so it is not a suffix of any sibling plugin's icon.</summary>
        private const string IconResource = "bbclip_icon.png";

        /// <summary>Maker 侧边栏开关 / Studio 左侧工具栏开关。两者都继承 BaseEditableGuiEntry&lt;bool&gt;，
        /// 有公开的 Value（可写）—— 窗口被 X 关掉时用它把图标状态同步回「未按下」。
        /// 开关只在本模式存在，另一个保持 null（SyncToggles 各自判空）。</summary>
        private static BaseEditableGuiEntry<bool> _makerToggle;
        private static BaseEditableGuiEntry<bool> _studioToggle;

        /// <summary>窗口 enabled 变化 → 写回两个图标（值相同就不写，避免和 toggle 的回调互相触发）。
        /// 挂在 UnifiedClipboardUI.EnabledChanged 上，所以 X 关窗口、F7 热键、点图标三条路都会同步。</summary>
        private static void SyncToggles(bool windowEnabled)
        {
            try
            {
                if (!object.ReferenceEquals(_makerToggle, null) && _makerToggle.Value != windowEnabled)
                    _makerToggle.Value = windowEnabled;
                if (!object.ReferenceEquals(_studioToggle, null) && _studioToggle.Value != windowEnabled)
                    _studioToggle.Value = windowEnabled;
            }
            catch (Exception ex)
            {
                // toggle 已随场景销毁（离开 Studio）时写它会抛 ObjectDisposedException —— 不能让它进 IMGUI 循环
                UnifiedClipboardPlugin.LogWarning("[Unified] toggle sync failed: " + ex.Message);
            }
        }

        internal static void Init(BaseUnityPlugin plugin)
        {
            // (1) create the window instance
            try
            {
                plugin.gameObject.AddComponent<UnifiedClipboardUI>();
                UnifiedClipboardUI.EnabledChanged = SyncToggles;
                UnifiedClipboardPlugin.LogInfo("[Unified] window component created");
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] could not create the window component: " + ex.Message);
                return;
            }

            // (2) Maker: a sidebar toggle, exactly like the sibling clipboard plugins use
            try
            {
                MakerAPI.RegisterCustomSubCategories += delegate(object sender, RegisterSubCategoriesEvent e)
                {
                    var category = new MakerCategory("! " + EntryLabel, "btnUnified");
                    SidebarToggle toggle = e.AddSidebarControl(new SidebarToggle(EntryLabel, false, plugin));
                    if (!object.ReferenceEquals(toggle, null))
                    {
                        _makerToggle = toggle;
                        toggle.ValueChanged.Subscribe(delegate(bool value)
                        {
                            UnifiedClipboardUI ui = UnifiedClipboardUI.Instance;
                            if (!object.ReferenceEquals(ui, null)) ui.enabled = value;
                        });
                    }
                    UnifiedClipboardPlugin.LogInfo("[Unified] Maker sidebar entry registered");
                };
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] Maker entry registration failed: " + ex.Message);
            }

            // (3) Studio: a left toolbar toggle with the embedded icon
            try
            {
                StudioAPI.StudioLoadedChanged += delegate(object sender, EventArgs e)
                {
                    try
                    {
                        // 返回值是 KKAPI 的 ToolbarToggle（Value 可写）—— 存下来，X 关窗口时才能把图标弹起
                        ToolbarToggle toggle = CustomToolbarButtons.AddLeftToolbarToggle(LoadToolbarIcon(), false, delegate(bool value)
                        {
                            UnifiedClipboardUI ui = UnifiedClipboardUI.Instance;
                            if (!object.ReferenceEquals(ui, null)) ui.enabled = value;
                        });
                        _studioToggle = toggle;
                        UnifiedClipboardPlugin.LogInfo("[Unified] Studio toolbar entry registered");
                    }
                    catch (Exception ex)
                    {
                        UnifiedClipboardPlugin.LogWarning("[Unified] Studio entry registration failed: " + ex.Message);
                    }
                };
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] Studio hook registration failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Load the embedded toolbar icon, never throwing.
        ///
        /// Two constraints shape this:
        ///  - ResourceUtils.GetEmbeddedResource matches by SUFFIX and throws when two resources
        ///    match, so the icon file name must not be a suffix of a sibling's (the AccClip plugin
        ///    lost a toolbar entry to exactly that). The assembly is passed explicitly to skip the
        ///    calling-assembly auto-detection.
        ///  - AddLeftToolbarToggle throws ArgumentNullException on a null icon, so a failed load must
        ///    degrade to a placeholder instead of propagating: the entry point matters far more than
        ///    the bitmap does (an entry the user cannot find is worse than a grey square).
        /// </summary>
        private static Texture2D LoadToolbarIcon()
        {
            try
            {
                Texture2D tex = TextureUtils.LoadTexture(
                    ResourceUtils.GetEmbeddedResource(IconResource, typeof(UnifiedClipboardPlugin).Assembly));
                UnifiedClipboardPlugin.LogInfo("[Icons] " + IconResource + " loaded (" + tex.width + "x" + tex.height + ")");
                return tex;
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Icons] " + IconResource
                    + " failed to load - the toolbar entry falls back to a placeholder icon: " + ex.Message);
                try
                {
                    Texture2D fb = new Texture2D(32, 32, TextureFormat.RGBA32, false);
                    Color32[] px = new Color32[32 * 32];
                    for (int i = 0; i < px.Length; i++) px[i] = new Color32(150, 150, 150, 255);
                    fb.SetPixels32(px);
                    fb.Apply();
                    fb.name = "placeholder_" + IconResource;
                    return fb;
                }
                catch { return null; }
            }
        }
    }
}
