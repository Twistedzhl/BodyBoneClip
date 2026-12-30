using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Xml;
using BepInEx;
using ClipRules;
using KKAPI;
using KKAPI.Maker;
using KKAPI.Studio;
using KKAPI.Utilities;
using Studio;
using UnityEngine;

namespace UnifiedClipboard
{
    /// <summary>
    /// The clipboard window: five group checkboxes, a snapshot list, and import/export.
    ///
    /// The checkboxes mean different things per operation, which the UI states plainly:
    ///   备份 — capture only the ticked groups.
    ///   应用 — FULLY REPLACE the ticked groups (reset to default, then write); unticked groups
    ///          are not touched at all.
    /// </summary>
    public class UnifiedClipboardUI : ImguiWindow<UnifiedClipboardUI>
    {
        private static readonly GUILayoutOption[] noOpt = new GUILayoutOption[0];

        private Vector2 _scroll;
        private string _feedback = "";
        private int _pendingDelete = -1;
        /// <summary>2026-12-29: 「覆盖保存」也走两步确认（它会盖掉一条已有快照，不可撤销）。</summary>
        private int _pendingOverwrite = -1;
        private bool _pendingClearAll;

        /// <summary>Name typed into the capture box. Empty = use the automatic
        /// "character + time" label, which is what the box's hint text says.</summary>
        private string _captureName = "";

        /// <summary>Inline rename state: which row is being edited and with what text.
        /// -1 = no row is being renamed. Only one row at a time.</summary>
        private int _renameIndex = -1;
        private string _renameText = "";

        /// <summary>导出勾选集合（A1）。一旦用户在列表里勾过任何一条，导出就只写这些条目；
        /// 全空时导出按钮走"全部导出"并明确提示条数，避免"点了没反应"。
        /// 索引会随删除漂移，所以不存 index 而存快照的 (Label, CapturedAt) 身份。</summary>
        private readonly HashSet<string> _exportPicked = new HashSet<string>();

        /// <summary>「全选」区是否跟随列表（A1）。勾上后新条目默认也被选中。</summary>
        private bool _exportAllPicked;

        /// <summary>导出/导入用的身份键。Label + CapturedAt 是快照自带的两个字符串，
        /// 不额外占空间，且对"同一次捕获"唯一。</summary>
        private static string SnapKey(UnifiedSnapshot s)
        {
            if (ReferenceEquals(s, null)) return "";
            return (s.Label ?? "") + "\u0001" + (s.CapturedAt ?? "");
        }

        /// <summary>Name a snapshot is created with, or null for the automatic label.
        /// Cleared by the capture so the next capture does not inherit a stale name.</summary>
        private string PendingCaptureName()
        {
            return SnapshotLabels.Normalize(_captureName);
        }

        // ---- live scalar sliders (身高 / 头部大小) ----
        // One shared state pair per slider: the value we last wrote and the character it belongs
        // to.  Reading the character every frame would fight the drag (the game rounds the float
        // and the slider would jump back); re-reading is only right when the target changes,
        // which is exactly what "Studio: read the current value when a character is selected"
        // asks for.
        private ChaControl _sliderTarget;
        private int _sliderRevision = -1;
        private readonly float[] _sliderValue = new float[2];
        private readonly bool[] _sliderValid = new bool[2];
        private readonly bool[] _sliderReading = new bool[2];

        /// <summary>Slider positions are hundredths of a slider unit: -100..200 maps to
        /// -1.00..2.00, so one step is 0.01 and 50 is the game default 0.5.</summary>
        private const int SliderMin = -100;
        private const int SliderMax = 200;
        private const int SliderDefault = 50;

        private int _sliderWroteFrame = -1;

        private void DrawScalarSlider(ChaControl target, string label, int bodyIndex)
        {
            int slot = bodyIndex == UnifiedEngine.HeightIndex ? 0 : 1;

            // No character selected: still draw the row (disabled), otherwise the control simply
            // does not exist as far as the user can tell.  Only Studio/ Maker show a target at all.
            bool hasTarget = !ReferenceEquals(target, null);

            // Re-read when the target changes, and ALSO when the same character was re-read by the
            // game: Studio replaces a character's data IN PLACE (OCIChar.ChangeChara loads the card
            // into the same ChaControl), so an identity check alone never notices and both sliders
            // keep showing the previous character's values (2026-11-30 bug report).
            int rev = hasTarget ? ScalarBaseline.Revision(target) : 0;
            if (!ReferenceEquals(target, _sliderTarget) || rev != _sliderRevision)
            {
                _sliderTarget = target;
                _sliderRevision = rev;
                _sliderValid[0] = _sliderValid[1] = false;
            }

            // Safety net for paths that change the value without any event (a mod writing
            // shapeValueBody, a replacement we did not see): adopt a value that moved by more than
            // one slider step. Skipped right after our own write so a drag cannot fight itself, and
            // throttled because this is a reflection read.
            if (hasTarget && _sliderValid[slot] && !_sliderReading[slot]
                && Time.frameCount - _sliderWroteFrame > 5 && Time.frameCount % 6 == 0)
            {
                float cur;
                if (UnifiedEngine.ReadLiveBodySlider(target, bodyIndex, out cur)
                    && Mathf.Abs(cur - _sliderValue[slot]) > 0.01f)
                {
                    _sliderValue[slot] = Mathf.Clamp(cur, -1f, 2f);
                }
            }

            // Re-read only when the cached value is invalid AND we are not mid-drag: dragging
            // changes the value ourselves, and an immediate read-back would fight the drag.
            if (hasTarget && !_sliderValid[slot] && !_sliderReading[slot] && Time.frameCount != _sliderWroteFrame)
            {
                float cur;
                if (UnifiedEngine.ReadLiveBodySlider(target, bodyIndex, out cur))
                {
                    _sliderValue[slot] = Mathf.Clamp(cur, -1f, 2f);
                    _sliderValid[slot] = true;
                }
            }

            GUI.enabled = hasTarget;
            GUILayout.BeginHorizontal(noOpt);
            GUILayout.Label(label, GUILayout.Width(64));
            int pos = _sliderValid[slot] ? Mathf.RoundToInt(_sliderValue[slot] * 100f) : SliderDefault;
            int newPos = Mathf.RoundToInt(GUILayout.HorizontalSlider(pos, SliderMin, SliderMax, noOpt));
            if (hasTarget) _sliderValid[slot] = true;
            if (hasTarget && newPos != pos)
            {
                float v = newPos / 100f;
                _sliderValue[slot] = v;
                _sliderReading[slot] = true;
                try { UnifiedEngine.SetLiveBodySlider(target, bodyIndex, v); }
                finally { _sliderReading[slot] = false; }
                _sliderWroteFrame = Time.frameCount;
            }
            float shown = _sliderValid[slot] ? _sliderValue[slot] : SliderDefault / 100f;
            GUILayout.Label((shown * 100f).ToString("F0"), GUILayout.Width(42));
            // 「默认」= the value this character's CARD was read with (2026-11-30), not the game's
            // 0.5. After applying another character's snapshot, 0.5 is somebody else's proportions;
            // the card default is the only meaningful way back.
            float baseline = 0.5f;
            bool haveBaseline = hasTarget && ScalarBaseline.TryGet(target, bodyIndex, out baseline);
            var defContent = new GUIContent(Loc.T("默认", "Default"),
                Loc.T("恢复读卡时的值", "Restore the value the card was read with")
                + (hasTarget ? Loc.T("（", " (") + ScalarBaseline.Describe(target) + Loc.T("）", ")") : "")
                + (haveBaseline ? "" : Loc.T("；该角色没有记录，将写游戏默认 0.5",
                                             "; nothing recorded for this character, the game default 0.5 is written")));
            if (GUILayout.Button(defContent, GUILayout.Width(54)) && hasTarget)
            {
                float v = haveBaseline ? Mathf.Clamp(baseline, -1f, 2f) : 0.5f;
                _sliderValue[slot] = v;
                _sliderReading[slot] = true;
                try { UnifiedEngine.SetLiveBodySlider(target, bodyIndex, v); }
                finally { _sliderReading[slot] = false; }
                _sliderWroteFrame = Time.frameCount;
                _feedback = (haveBaseline
                    ? Loc.T("已恢复读卡时的默认值 ", "restored the card default ")
                    : Loc.T("无记录，已写游戏默认 0.5，实际写入 ", "nothing recorded; wrote the game default 0.5, actual "))
                    + v.ToString("F3");
            }
            GUILayout.EndHorizontal();
            GUI.enabled = true;
        }

        /// <summary>Small grey caption between control blocks (形状 / 颜色 / 材质). A plain label
        /// instead of a nested box: at 520 px a second nested box squeezes the toggles.</summary>
        private static void SectionHeader(string text)
        {
            Color old = GUI.contentColor;
            GUI.contentColor = new Color(0.7f, 0.7f, 0.7f);
            GUILayout.Label("── " + text + " ──", noOpt);
            GUI.contentColor = old;
        }

        /// <summary>Local mirror of the group selection, kept in sync with the engine options.
        /// NOT readonly on purpose: Mono folds static readonly references at JIT time, so a
        /// reference written through reflection (the MCP test tools do) would be invisible to
        /// this class and the two sides would silently disagree.</summary>
        internal static ClipOptions Options = new ClipOptions
        {
            BodyParts = ClipOptions.BodyPartAll,
            ColorParts = ClipOptions.ColorPartAll,
            MaterialParts = MaterialGroups.PartAll,
            DataTypes = ClipOptions.DataTypeAll
        };

        /// <summary>Whether the rule reference is expanded. Collapsed by default: the text is
        /// ~120 lines and would bury the actual controls.</summary>
        private bool _showRules;
        private Vector2 _ruleScroll;
        private string _ruleText;

        // ---- 2026-12-29: 着色器映射（类 MEBS 的「更换着色器」）----
        // 两侧都是 ME 自己的 shader 下拉（同一个列表 + 筛选框），一行 = 一条 from → to。
        private sealed class ShaderMapRow
        {
            internal string From = "";
            internal string To = "";
        }

        private bool _showShaderMap;
        private readonly List<ShaderMapRow> _shaderMapRows = new List<ShaderMapRow>();
        private string _shaderRowsSyncedText;
        private int _shaderPickRow = -1;
        private bool _shaderPickTo;
        private string _shaderPickFilter = "";
        private Vector2 _shaderPickScroll;
        private List<string> _shaderNames;
        private List<string> _shaderFiltered;
        private string _shaderFilterKey;

        // ---- 2026-12-29: UncensorSelector 身体（勾选框 + 下拉列表）----
        private bool _uncensorListOpen;
        private Vector2 _uncensorScroll;
        private List<UncensorBodySupport.Entry> _uncensorBodies;

        /// <summary>窗口 enabled 变化时通知注册层（true=打开 / false=关闭）。注册层用它把 Maker 侧边栏 /
        /// Studio 左侧工具栏的图标同步过来：用窗口右上角 X 关掉时（ImguiWindow 里只是 enabled=false）
        /// 图标必须跟着弹起，否则「图标亮着但窗口没了，要点两下才能再开」。
        /// 与 KK_PerspectiveX 的 SetPanelVisible 同一套做法（写 toggle.Value，值相同就不写，避免回调互触发）。</summary>
        internal static Action<bool> EnabledChanged;

        protected override void OnEnable()
        {
            base.OnEnable();
            Action<bool> cb = EnabledChanged;
            if (!object.ReferenceEquals(cb, null)) cb(true);
        }

        private void OnDisable()
        {
            Action<bool> cb = EnabledChanged;
            if (!object.ReferenceEquals(cb, null)) cb(false);
        }

        public override string Title { get { return "BB Clip v" + UnifiedClipboardPlugin.Version; } }

        protected override Rect GetDefaultWindowRect(Rect screenRect)
        {
            // 520 wide, not 440: each snapshot row now carries 应用 / 改名 / 覆盖 / 删除 four
            // buttons plus a payload summary. At 440 the 删除 button was pushed outside the
            // window (measured on the live UI, 2026-10-25) — the row needs ~470 px of content width.
            // 2026-12-30: 拉长 —— 材质映射几行 + 应用/覆盖按钮 + UncensorSelector 行之后内容更长了，
            // 高 660 → 900，宽 520 → 560（映射行多一个 ↔ 按钮）；按屏幕高度夹一下，小屏也不会顶出屏幕。
            float width = 560f;
            float height = Mathf.Min(900f, screenRect.height - 80f);
            if (height < 480f) height = 480f;
            return new Rect(screenRect.width - width - 20f, 60f, width, height);
        }

        protected override void DrawContents()
        {
            UnifiedStore.EnsureLoaded();   // the list is only authoritative once the file has been read

            ChaControl target = GetTarget();
            string targetName = Loc.T("(无)", "(none)");
            if (!object.ReferenceEquals(target, null) && !object.ReferenceEquals(target.chaFile, null)
                && !object.ReferenceEquals(target.chaFile.parameter, null))
                targetName = target.chaFile.parameter.fullname;

            // ---- language switch: ZH is the default, the choice is written back to the cfg ----
            // 按钮文字 = 点下去会切到的语言（zh 模式下显示 "English"），比"显示当前语言"更没有歧义。
            GUILayout.BeginHorizontal(noOpt);
            if (GUILayout.Button(Loc.IsEn ? "中文" : "English", GUILayout.Width(70)))
                Loc.Set(Loc.IsEn ? UiLang.Zh : UiLang.En);
            GUILayout.Label(Loc.F("模式: {0}   目标: {1}", "Mode: {0}   Target: {1}",
                KoikatuAPI.GetCurrentGameMode(), targetName), noOpt);
            GUILayout.EndHorizontal();

            // ---- content groups ----
            //  头部  上半身（躯干、手臂）  腰臀  腿部
            //  嘴巴  胸部
            //  身高  头部大小
            //  头部颜色  身体颜色
            //  主要材质  脸部材质  其他材质
            //
            // The body follows the game's own panels (身体对应关系参考V3.txt), so a waist-only
            // or height-only edit can be expressed.  Head size (body slider 1) is its own option
            // since 2026-10-27 and sits next to 身高 because both are single global scalars with
            // their own live sliders below.  The neck sliders (2,3) moved to 头部 so the slider
            // grouping now matches the bone grouping (cf_j_neck is a HEAD bone).
            GUILayout.BeginVertical(GUI.skin.box, noOpt);
            GUILayout.Label(Loc.T("内容（勾选=备份/恢复这些内容；未勾选=完全不动）:",
                                  "Content (ticked = capture / restore these; unticked = left alone):"), noOpt);

            int parts = Options.EffectiveBodyParts();
            int colors = Options.EffectiveColorParts();
            int mats = Options.EffectiveMaterialParts();
            int dataTypes = Options.DataTypes;

            // Slightly smaller font for the grid: "同一类一行" needs 头部+上半身+腰臀+腿部
            // and 主要/脸部/其他材质 to fit a 520 px window.  0 means "skin default", so saving
            // and restoring the field is enough; the try/finally keeps every other window drawn
            // later in the same frame out of it.
            int oldLabelFont = GUI.skin.label.fontSize;
            int oldToggleFont = GUI.skin.toggle.fontSize;
            try
            {
                GUI.skin.label.fontSize = 11;
                GUI.skin.toggle.fontSize = 11;

                // ---- 数据类型（需求 1）----
                // 与下面的「范围」是两个正交维度：范围说动哪个部位，这里说动哪种数据。
                // 都不勾 = 什么都不做（DataTypeNone 让 Options.Any 为 false，Apply 直接拒绝）。
                GUILayout.BeginHorizontal(noOpt);
                GUILayout.Label(Loc.T("数据类型:", "Data type:"), GUILayout.Width(60));
                bool wantSliders = GUILayout.Toggle((dataTypes & ClipOptions.DataTypeSliders) != 0,
                    Loc.T(" 滑块参数 body", " sliders (body)"), noOpt);
                bool wantBones = GUILayout.Toggle((dataTypes & ClipOptions.DataTypeBones) != 0,
                    Loc.T(" 骨骼 bone", " bones"), noOpt);
                if (wantSliders != ((dataTypes & ClipOptions.DataTypeSliders) != 0)
                    || wantBones != ((dataTypes & ClipOptions.DataTypeBones) != 0))
                {
                    int t = (wantSliders ? ClipOptions.DataTypeSliders : 0)
                          | (wantBones ? ClipOptions.DataTypeBones : 0);
                    // 0 would be re-derived as "everything" by EffectiveDataTypes; DataTypeNone
                    // is the only way to say "the user wants neither".
                    Options.DataTypes = t != 0 ? t : ClipOptions.DataTypeNone;
                }
                GUILayout.EndHorizontal();

                // ---- 全量应用数据（2026-11-29）----
                // 默认（决策 D1）= 快照没提到的骨骼一律保留；勾上 = 选区内完全对齐快照，
                // 快照外的骨骼/坐标回默认。独占一行，旁边写明当前语义——这类"看不见的差别"
                // 必须能从界面读出来，而不是去翻日志。
                GUILayout.BeginHorizontal(noOpt);
                bool fullApply = GUILayout.Toggle(UnifiedClipboardPlugin.FullApplyData,
                    Loc.T(" 全量应用数据", " Full apply"), noOpt);
                GUI.contentColor = new Color(0.7f, 0.7f, 0.7f);
                GUILayout.Label(UnifiedClipboardPlugin.FullApplyData
                    ? Loc.T("当前: 选区内完全对齐快照（快照外的骨骼/坐标重置为默认）",
                            "now: selection fully matches the snapshot (bones it lacks are reset)")
                    : Loc.T("当前: 只替换快照有的（快照外的骨骼保留）",
                            "now: only what the snapshot holds is replaced (other bones kept)"), noOpt);
                GUI.contentColor = Color.white;
                if (fullApply != UnifiedClipboardPlugin.FullApplyData)
                {
                    UnifiedClipboardPlugin.FullApplyData = fullApply;
                    if (!ReferenceEquals(UnifiedClipboardPlugin.FullApplyDataConfig, null))
                        UnifiedClipboardPlugin.FullApplyDataConfig.Value = fullApply;
                }
                GUILayout.EndHorizontal();

                SectionHeader(Loc.T("形状（分区决定部位；数据类型决定动哪种数据）",
                                    "Shape (the parts below pick the region; data type picks what is moved)"));

                GUILayout.BeginHorizontal(noOpt);
                Options.Head = GUILayout.Toggle(Options.Head, Loc.T(" 头部", " Head"), noOpt);
                bool newTorso = GUILayout.Toggle((parts & ClipOptions.BodyPartUpperTorso) != 0,
                    Loc.T(" 上半身（躯干、手臂）", " Upper body (torso, arms)"), noOpt);
                bool newWaistHip = GUILayout.Toggle((parts & ClipOptions.BodyPartWaistHip) != 0,
                    Loc.T(" 腰臀", " Waist/hips"), noOpt);
                bool newLegs = GUILayout.Toggle((parts & ClipOptions.BodyPartLegs) != 0,
                    Loc.T(" 腿部", " Legs"), noOpt);
                GUILayout.EndHorizontal();

                bool newHeight = false, newHeadSize = false, newOther = false;
                if (newTorso != ((parts & ClipOptions.BodyPartUpperTorso) != 0)
                    || newWaistHip != ((parts & ClipOptions.BodyPartWaistHip) != 0)
                    || newLegs != ((parts & ClipOptions.BodyPartLegs) != 0))
                {
                    Options.BodyParts = (newTorso ? ClipOptions.BodyPartUpperTorso : 0)
                                      | (newWaistHip ? ClipOptions.BodyPartWaistHip : 0)
                                      | (newLegs ? ClipOptions.BodyPartLegs : 0)
                                      | (parts & (ClipOptions.BodyPartHeight | ClipOptions.BodyPartHeadSize
                                                  | ClipOptions.BodyPartOther));
                    Options.Body = Options.BodyParts != 0;
                    // Keep the legacy field in step so an older plugin reading this snapshot still
                    // applies roughly the right region (it has no idea what "腰臀" alone means).
                    Options.BodySplit = ClipOptions.LegacyBodySplit(Options.BodyParts);
                }

                GUILayout.BeginHorizontal(noOpt);
                Options.Mouth = GUILayout.Toggle(Options.Mouth, Loc.T(" 嘴巴", " Mouth"), noOpt);
                Options.Bust = GUILayout.Toggle(Options.Bust, Loc.T(" 胸部", " Bust"), noOpt);
                newHeight = GUILayout.Toggle((parts & ClipOptions.BodyPartHeight) != 0,
                    Loc.T(" 身高", " Height"), noOpt);
                newHeadSize = GUILayout.Toggle((parts & ClipOptions.BodyPartHeadSize) != 0,
                    Loc.T(" 头部大小", " Head size"), noOpt);
                // 其他 = bones no keyword matched (modded/renamed). Verified empty for the base
                // game's 455 cf_* bones, so this is a visible safety net rather than a normal case.
                newOther = GUILayout.Toggle((parts & ClipOptions.BodyPartOther) != 0,
                    Loc.T(" 其他", " Other"), noOpt);
                GUILayout.EndHorizontal();

                if (newHeight != ((parts & ClipOptions.BodyPartHeight) != 0)
                    || newHeadSize != ((parts & ClipOptions.BodyPartHeadSize) != 0)
                    || newOther != ((parts & ClipOptions.BodyPartOther) != 0))
                {
                    int keep = parts & ~(ClipOptions.BodyPartHeight | ClipOptions.BodyPartHeadSize
                                         | ClipOptions.BodyPartOther);
                    Options.BodyParts = keep
                                      | (newHeight ? ClipOptions.BodyPartHeight : 0)
                                      | (newHeadSize ? ClipOptions.BodyPartHeadSize : 0)
                                      | (newOther ? ClipOptions.BodyPartOther : 0);
                    Options.Body = Options.BodyParts != 0;
                    Options.BodySplit = ClipOptions.LegacyBodySplit(Options.BodyParts);
                }

                SectionHeader(Loc.T("颜色", "Colors"));

                GUILayout.BeginHorizontal(noOpt);
                bool newHeadColor = GUILayout.Toggle((colors & ClipOptions.ColorPartHead) != 0,
                    Loc.T(" 头部颜色", " Head colors"), noOpt);
                bool newBodyColor = GUILayout.Toggle((colors & ClipOptions.ColorPartBody) != 0,
                    Loc.T(" 身体颜色", " Body colors"), noOpt);
                // 妆容 (2026-12-27): ホクロ + 化粧, with its own colours — 头部颜色/身体颜色 no
                // longer touch them.  On its own row so the "makeup is separate" rule is visible.
                bool newMakeup = GUILayout.Toggle(Options.Makeup, Loc.T(" 妆容（含ホクロ+化妆，颜色独立）",
                    " Makeup (mole + 化粧, own colors)"), noOpt);
                GUILayout.EndHorizontal();
                Options.Makeup = newMakeup;

                if (newHeadColor != ((colors & ClipOptions.ColorPartHead) != 0)
                    || newBodyColor != ((colors & ClipOptions.ColorPartBody) != 0))
                {
                    Options.ColorParts = (newHeadColor ? ClipOptions.ColorPartHead : 0)
                                       | (newBodyColor ? ClipOptions.ColorPartBody : 0);
                    Options.Colors = Options.ColorParts != 0;
                }

                SectionHeader(Loc.T("材质", "Materials"));

                GUILayout.BeginHorizontal(noOpt);
                bool newMatMain = GUILayout.Toggle((mats & MaterialGroups.PartMain) != 0,
                    Loc.T(" 主要材质", " Main"), noOpt);
                bool newMatEye = GUILayout.Toggle((mats & MaterialGroups.PartEye) != 0,
                    Loc.T(" 眼睛材质", " Eyes"), noOpt);
                bool newMatFace = GUILayout.Toggle((mats & MaterialGroups.PartFaceDetail) != 0,
                    Loc.T(" 脸部材质", " Face"), noOpt);
                bool newMatOther = GUILayout.Toggle((mats & MaterialGroups.PartOther) != 0,
                    Loc.T(" 其他材质", " Other"), noOpt);
                GUILayout.EndHorizontal();

                if (newMatMain != ((mats & MaterialGroups.PartMain) != 0)
                    || newMatEye != ((mats & MaterialGroups.PartEye) != 0)
                    || newMatFace != ((mats & MaterialGroups.PartFaceDetail) != 0)
                    || newMatOther != ((mats & MaterialGroups.PartOther) != 0))
                {
                    Options.MaterialParts = (newMatMain ? MaterialGroups.PartMain : 0)
                                          | (newMatEye ? MaterialGroups.PartEye : 0)
                                          | (newMatFace ? MaterialGroups.PartFaceDetail : 0)
                                          | (newMatOther ? MaterialGroups.PartOther : 0);
                    Options.Material = Options.MaterialParts != 0;
                }

                // ---- 贴图包含策略（2026-10-31，2026-11-14 改名并加眼部层）----
                // 三个开关都只决定「应用时写不写」；备份永远包含全部贴图。
                // 眼睛材质（hitomi/sirome）不归前两个开关管，由第三个单独控制。
                GUILayout.BeginHorizontal(noOpt);
                bool copyMain = GUILayout.Toggle(!MaterialSupport.SkipMainTex,
                    Loc.T(" 包含MainTex", " MainTex"), noOpt);
                bool copyOver = GUILayout.Toggle(!MaterialSupport.SkipOvertex,
                    Loc.T(" 包含overtex", " overtex"), noOpt);
                bool eyeTextures = GUILayout.Toggle(MaterialSupport.IncludeEyeSelfTextures,
                    Loc.T(" 眼部mainovertex", " eye mainovertex"), noOpt);
                if (copyMain != !MaterialSupport.SkipMainTex)
                {
                    MaterialSupport.SkipMainTex = !copyMain;
                    if (!ReferenceEquals(UnifiedClipboardPlugin.SkipMainTexConfig, null))
                        UnifiedClipboardPlugin.SkipMainTexConfig.Value = !copyMain;
                }
                if (copyOver != !MaterialSupport.SkipOvertex)
                {
                    MaterialSupport.SkipOvertex = !copyOver;
                    if (!ReferenceEquals(UnifiedClipboardPlugin.SkipOvertexConfig, null))
                        UnifiedClipboardPlugin.SkipOvertexConfig.Value = !copyOver;
                }
                if (eyeTextures != MaterialSupport.IncludeEyeSelfTextures)
                {
                    MaterialSupport.IncludeEyeSelfTextures = eyeTextures;
                    if (!ReferenceEquals(UnifiedClipboardPlugin.IncludeEyeSelfTexturesConfig, null))
                        UnifiedClipboardPlugin.IncludeEyeSelfTexturesConfig.Value = eyeTextures;
                }
                GUILayout.EndHorizontal();

                // ---- 材质应用模式（2026-11-29）----
                // 独占一行：这一行原来挤在贴图开关后面，520 px 窗口里第四个勾选框会被挤出可视区，
                // 用户根本没机会取消勾选 → 表现为"全量模式没了"。现在用正向措辞（勾选 = 全量），
                // 并且把当前生效模式直接写在旁边，不用猜。
                GUILayout.BeginHorizontal(noOpt);
                bool fullReplace = GUILayout.Toggle(!MaterialSupport.IncrementalMaterials,
                    Loc.T(" 全量替换材质", " Full replace materials"), noOpt);
                GUI.contentColor = new Color(0.7f, 0.7f, 0.7f);
                GUILayout.Label(MaterialSupport.IncrementalMaterials
                    ? Loc.T("当前: 增量（保留目标已有贴图/编辑，只补缺口）",
                            "now: incremental (keep the target's own textures/edits, only fill gaps)")
                    : Loc.T("当前: 全量（先清空所选材质的全部 ME 编辑再写回）",
                            "now: full (clear every ME edit of the selected materials, then write)"), noOpt);
                GUI.contentColor = Color.white;
                if (fullReplace != !MaterialSupport.IncrementalMaterials)
                {
                    MaterialSupport.IncrementalMaterials = !fullReplace;
                    if (!ReferenceEquals(UnifiedClipboardPlugin.IncrementalMaterialsConfig, null))
                        UnifiedClipboardPlugin.IncrementalMaterialsConfig.Value = !fullReplace;
                }
                GUILayout.EndHorizontal();

                // 「只套参数」名单已退役（2026-11-14）：它的默认行为（瞳孔贴图不搬）被上面的
                // 眼部mainovertex 覆盖且更强（含眼白）。配置键仍会被读取，见 MaterialSupport。

                // ---- 着色器映射（2026-12-29，类 MEBS「更换着色器」）----
                // 应用材质时把快照里记的 shader 换成映射目标（例如把全部 Shader Forge/main_hair
                // 换成 xukmi/HairStandard）。两侧都是 ME 自己的 shader 下拉（同一个列表 + 筛选框），
                // 一行 = 一条 from → to；改完立即写回 cfg 的 General/ShaderMap。
                GUILayout.BeginHorizontal(noOpt);
                _showShaderMap = GUILayout.Toggle(_showShaderMap,
                    Loc.T(" 着色器映射（展开：from → to 都用 ME 的 shader 下拉）",
                          " Shader map (expand: both sides are ME's shader dropdown)"), noOpt);
                GUI.contentColor = new Color(0.7f, 0.7f, 0.7f);
                GUILayout.Label(MaterialSupport.ShaderMapCount == 0
                    ? Loc.T("当前: 不映射", "now: no mapping")
                    : Loc.F("当前: {0} 条映射生效", "now: {0} mapping(s) active", MaterialSupport.ShaderMapCount),
                    noOpt);
                GUI.contentColor = Color.white;
                GUILayout.EndHorizontal();
                if (_showShaderMap)
                {
                    string cfgText = ReferenceEquals(UnifiedClipboardPlugin.ShaderMapConfig, null)
                        ? "" : (UnifiedClipboardPlugin.ShaderMapConfig.Value ?? "");
                    // 外部改过 cfg（手改 / bbclip_prefs）就重读；否则保留用户正在编辑的行。
                    if (_shaderRowsSyncedText == null || cfgText != _shaderRowsSyncedText)
                        ReloadShaderRowsFromConfig();

                    bool removedRow = false;
                    for (int i = 0; i < _shaderMapRows.Count; i++)
                    {
                        ShaderMapRow row = _shaderMapRows[i];
                        GUILayout.BeginHorizontal(noOpt);
                        string fromLabel = row.From.Length == 0 ? Loc.T("(选源 shader)", "(pick shader)") : row.From;
                        if (GUILayout.Button(fromLabel, GUILayout.Width(186)))
                        {
                            _shaderPickRow = i; _shaderPickTo = false;
                            _shaderPickFilter = ""; _shaderFilterKey = null;
                        }
                        GUILayout.Label("→", GUILayout.Width(14));
                        string toLabel = row.To.Length == 0 ? Loc.T("(选目标 shader)", "(pick target)") : row.To;
                        if (GUILayout.Button(toLabel, GUILayout.Width(186)))
                        {
                            _shaderPickRow = i; _shaderPickTo = true;
                            _shaderPickFilter = ""; _shaderFilterKey = null;
                        }
                        // 2026-12-30: 一键换位 —— 把选好的源/目标对调（快捷按钮）。
                        if (GUILayout.Button(new GUIContent("↔", Loc.T("交换这一行的源/目标", "swap this row's from / to")),
                                GUILayout.Width(26)))
                            SwapShaderRow(i);
                        if (GUILayout.Button("×", GUILayout.Width(22)))
                        {
                            _shaderMapRows.RemoveAt(i);
                            if (_shaderPickRow == i) _shaderPickRow = -1;
                            removedRow = true;
                        }
                        GUILayout.EndHorizontal();
                        if (removedRow) break;   // 行表变了，本帧不再往下画
                    }
                    if (removedRow) CommitShaderRows();

                    GUILayout.BeginHorizontal(noOpt);
                    if (GUILayout.Button(Loc.T("+ 添加映射", "+ Add pair"), GUILayout.Width(90)))
                    {
                        _shaderMapRows.Add(new ShaderMapRow());
                        _shaderPickRow = _shaderMapRows.Count - 1;
                        _shaderPickTo = false;
                        _shaderPickFilter = ""; _shaderFilterKey = null;
                    }
                    if (GUILayout.Button(Loc.T("清空映射", "Clear map"), GUILayout.Width(70)))
                    {
                        _shaderMapRows.Clear();
                        _shaderMapRows.Add(new ShaderMapRow());
                        _shaderPickRow = -1;
                        CommitShaderRows();
                    }
                    // 2026-12-29: 单独应用 —— 只把当前角色的 shader 按映射换掉，不套快照、不碰
                    // 贴图/参数/滑块/骨骼。改的是 ME 的持久编辑，所以重读也还在。
                    if (GUILayout.Button(Loc.T("应用映射(只改 shader)", "Apply map (shaders only)"), GUILayout.Width(148)))
                        DoApplyShaderMap(target, targetName);
                    GUILayout.EndHorizontal();

                    if (_shaderPickRow >= 0 && _shaderPickRow < _shaderMapRows.Count)
                        DrawShaderPicker();
                }
            }
            finally
            {
                GUI.skin.label.fontSize = oldLabelFont;
                GUI.skin.toggle.fontSize = oldToggleFont;
            }

            GUILayout.BeginHorizontal(noOpt);
            if (GUILayout.Button(Loc.T("全选", "All"), GUILayout.Width(60))) SetAll(true);
            if (GUILayout.Button(Loc.T("全不选", "None"), GUILayout.Width(60))) SetAll(false);
            // 2026-11-29: 应用后重读人物（存临时卡 → 读回 → 删卡），恋活原生需要一次完整读取，
            // 材质/贴图/骨骼/派生贴图才真正生效。默认开；耗时不满意可以在这里关掉。
            // 「重读人物」按钮放同一行：关掉自动重读后仍能手动强制一次，而且不必去底部工具行挤位置。
            bool reloadAfter = GUILayout.Toggle(UnifiedClipboardPlugin.ReloadAfterApply,
                Loc.T(" 自动重读", " auto reload"), noOpt);
            if (reloadAfter != UnifiedClipboardPlugin.ReloadAfterApply)
            {
                UnifiedClipboardPlugin.ReloadAfterApply = reloadAfter;
                if (!ReferenceEquals(UnifiedClipboardPlugin.ReloadAfterApplyConfig, null))
                    UnifiedClipboardPlugin.ReloadAfterApplyConfig.Value = reloadAfter;
            }
            if (GUILayout.Button(Loc.T("重读人物", "Reload"), GUILayout.Width(76))) DoReloadCharacter(target);
            GUILayout.EndHorizontal();

            // ---- UncensorSelector 身体（2026-12-29）----
            // 勾选框在前（决定「应用数据时是否替换」），后面是当前选中的身体按钮，点开是全部可选身体。
            // 只有装了 UncensorSelector 才显示这一行。
            if (UncensorBodySupport.Available)
            {
                GUILayout.BeginHorizontal(noOpt);
                bool replaceUncensor = GUILayout.Toggle(UnifiedClipboardPlugin.ReplaceUncensorBody,
                    Loc.T(" 应用时替换 UncensorSelector 身体", " replace UncensorSelector body"), noOpt);
                if (replaceUncensor != UnifiedClipboardPlugin.ReplaceUncensorBody)
                {
                    UnifiedClipboardPlugin.ReplaceUncensorBody = replaceUncensor;
                    if (!ReferenceEquals(UnifiedClipboardPlugin.ReplaceUncensorBodyConfig, null))
                        UnifiedClipboardPlugin.ReplaceUncensorBodyConfig.Value = replaceUncensor;
                }
                string chosenBody = UnifiedClipboardPlugin.UncensorBodyGuid ?? "";
                string chosenName = chosenBody.Length == 0
                    ? Loc.T("（未选择）", "(none)") : UncensorBodySupport.DisplayNameOf(chosenBody);
                if (GUILayout.Button(Loc.T("身体: ", "Body: ") + chosenName + " ▾", GUILayout.Width(190)))
                    _uncensorListOpen = !_uncensorListOpen;
                GUILayout.EndHorizontal();
                if (_uncensorListOpen)
                {
                    if (ReferenceEquals(_uncensorBodies, null) || _uncensorBodies.Count == 0)
                        _uncensorBodies = UncensorBodySupport.List();
                    _uncensorScroll = GUILayout.BeginScrollView(_uncensorScroll, GUI.skin.box,
                        GUILayout.Height(120), GUILayout.ExpandWidth(true));
                    for (int i = 0; i < _uncensorBodies.Count; i++)
                    {
                        UncensorBodySupport.Entry e = _uncensorBodies[i];
                        string label = e.DisplayName + Loc.T(e.Sex == 0 ? "（男）" : "（女）",
                            e.Sex == 0 ? " (male)" : " (female)");
                        if (string.Equals(e.Guid, chosenBody, StringComparison.Ordinal)) label = "● " + label;
                        if (GUILayout.Button(label))
                        {
                            UnifiedClipboardPlugin.UncensorBodyGuid = e.Guid;
                            if (!ReferenceEquals(UnifiedClipboardPlugin.UncensorBodyGuidConfig, null))
                                UnifiedClipboardPlugin.UncensorBodyGuidConfig.Value = e.Guid;
                            _uncensorListOpen = false;
                            _feedback = Loc.F("应用时将替换 UncensorSelector 身体: {0}",
                                "UncensorSelector body on apply: {0}", e.DisplayName);
                        }
                    }
                    GUILayout.EndScrollView();
                }
            }

            // ---- live scalars: 身高 / 头部大小 ----
            // These two are single global numbers (body sliders 0 and 1), so they get a slider
            // instead of only a checkbox.  The slider reads the character's current value when a
            // new target is selected (Studio) and writes through immediately, the same way the
            // Maker's own slider does (write the array + SetShapeBodyValue).
            //
            // RANGE: displayed in hundredths so one slider step is 0.01 slider units. -100..200
            // covers everything a real card can hold (height has been observed at -0.67, hip_size
            // goes to 2.0), while 50 = the game's 0.5 default.
            DrawScalarSlider(target, Loc.T("身高", "Height"), UnifiedEngine.HeightIndex);
            DrawScalarSlider(target, Loc.T("头部大小", "Head size"), UnifiedEngine.HeadSizeIndexPublic);

            // ---- rule reference: hidden by default ----
            // The full list is ~120 lines (every slider index, every bone keyword, every
            // material name), so it cannot live on the panel permanently.  A toggle button
            // keeps the panel compact and the list is scrollable when open.
            // The text is generated from the real tables (ContentHelp), so it cannot describe
            // a grouping the code does not implement.
            _showRules = GUILayout.Toggle(_showRules,
                Loc.T(" 规则说明（展开查看选项包含的全部滑块/骨骼/材质）",
                      " Rule reference (expand to list every slider / bone / material an option covers)"), noOpt);
            if (_showRules)
            {
                if (_ruleText == null) _ruleText = ContentHelp.Text(Loc.IsEn);
                _ruleScroll = GUILayout.BeginScrollView(_ruleScroll, GUI.skin.box,
                    GUILayout.Height(240), GUILayout.ExpandWidth(true));
                GUILayout.TextArea(_ruleText, GUILayout.ExpandHeight(true));
                GUILayout.EndScrollView();
            }
            GUILayout.EndVertical();

            GUILayout.Space(4);

            // ---- capture row: optional name + Backup ----
            // The name box is optional on purpose: an unnamed snapshot still gets the automatic
            // "character + time" label, so a quick capture never requires typing.
            GUILayout.BeginHorizontal(noOpt);
            GUILayout.Label(Loc.T("名字(可空):", "Name (optional):"), GUILayout.Width(104));
            _captureName = GUILayout.TextField(_captureName ?? "", SnapshotLabels.MaxLength, GUILayout.Width(204));
            if (_captureName.Length > SnapshotLabels.MaxLength)
                _captureName = _captureName.Substring(0, SnapshotLabels.MaxLength);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal(noOpt);
            if (GUILayout.Button(Loc.T("备份当前 (Backup)", "Backup current"), GUILayout.Height(26)))
            {
                DoCapture(target, targetName);
            }
            if (_pendingClearAll)
            {
                // 二次确认（V6 §二：删除和清空必须增加操作确认）
                if (GUILayout.Button(Loc.T("确认清空?", "Confirm clear?"), GUILayout.Height(26), GUILayout.Width(90)))
                {
                    _pendingClearAll = false;
                    if (UnifiedStore.ClearAndSave()) _feedback = Loc.T("已清空", "cleared");
                    else _feedback = Loc.T("清空失败/被拒绝（", "clear failed / rejected (")
                        + UnifiedStore.StatusLine() + Loc.T("，见日志）—— 数据未改动",
                                                                  ", see log) — nothing was changed");
                    _renameIndex = -1;
                }
                if (GUILayout.Button(Loc.T("取消", "Cancel"), GUILayout.Height(26), GUILayout.Width(60))) _pendingClearAll = false;
            }
            else
            {
                if (GUILayout.Button(Loc.T("清空全部", "Clear all"), GUILayout.Height(26), GUILayout.Width(80)))
                {
                    _pendingClearAll = true;
                    _feedback = Loc.T("再点一次确认清空（不可撤销）",
                                      "click again to confirm clearing (this cannot be undone)");
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4);
            GUILayout.Label(Loc.T("快照（选中条目 → 应用到当前角色）:",
                                  "Snapshots (pick a row → apply it to the current character):"), noOpt);
            string status = UnifiedStore.StatusLine();
            if (status != "ok" && !status.StartsWith("ok("))
            {
                // 只读/恢复状态必须可见（V6 §二：输出明确日志和可见状态）
                GUILayout.Label(Loc.T("⚠ 存档状态: ", "⚠ store state: ") + status
                    + Loc.T("（本会话保存被拒绝，磁盘数据未被覆盖）",
                            " (saving is refused this session; the file on disk was not overwritten)"), noOpt);
            }

            _scroll = GUILayout.BeginScrollView(_scroll, GUI.skin.box, noOpt);
            int deleteIndex = -1;
            int renameIndex = -1;
            int overwriteIndex = -1;
            string renameLabel = null;
            for (int i = 0; i < UnifiedStore.Snapshots.Count; i++)
            {
                UnifiedSnapshot snap = UnifiedStore.Snapshots[i];
                if (ReferenceEquals(snap, null)) continue;

                if (_renameIndex == i)
                {
                    // ---- inline rename: the row's label becomes an editable field ----
                    GUILayout.BeginHorizontal(noOpt);
                    GUILayout.Label(string.Format("{0}.", i + 1), GUILayout.Width(26));
                    _renameText = GUILayout.TextField(_renameText ?? "", SnapshotLabels.MaxLength, GUILayout.Width(168));
                    if (_renameText.Length > SnapshotLabels.MaxLength)
                        _renameText = _renameText.Substring(0, SnapshotLabels.MaxLength);
                    if (GUILayout.Button(Loc.T("确定", "OK"), GUILayout.Width(56))) { renameIndex = i; renameLabel = _renameText; }
                    if (GUILayout.Button(Loc.T("取消", "Cancel"), GUILayout.Width(60))) { _renameIndex = -1; _renameText = ""; }
                    GUILayout.EndHorizontal();
                    continue;
                }

                GUILayout.BeginHorizontal(noOpt);
                // A1: 导出勾选。勾中的条目才会被"导出 XML"写出去。
                string rowKey = SnapKey(snap);
                bool picked = _exportAllPicked || _exportPicked.Contains(rowKey);
                bool pickedNow = GUILayout.Toggle(picked, "", GUILayout.Width(18));
                if (pickedNow != picked)
                {
                    if (pickedNow) { _exportPicked.Add(rowKey); if (_exportAllPicked) _exportAllPicked = false; }
                    else { _exportPicked.Remove(rowKey); _exportAllPicked = false; }
                }
                GUILayout.Label(string.Format("{0}. {1}", i + 1, snap.Label ?? "?"), GUILayout.Width(190));

                // Apply is a single click (2026-10-27): the list is the picker, and a second
                // confirmation on every apply made the common action twice as slow.  删除 and
                // 覆盖 ask first, because neither can be undone (2026-12-29: 覆盖 added).
                // 宽度按英文串量：Apply / Rename / Confirm? / Delete / Update —— 520 px 窗口里中文
                // 更短，按英文取宽才能两种语言都不挤压标题（2026-12-13）。
                if (GUILayout.Button(Loc.T("应用", "Apply"), GUILayout.Width(54)))
                {
                    DoApply(snap, target, targetName);
                    _pendingDelete = -1;
                    _pendingOverwrite = -1;
                }
                if (GUILayout.Button(Loc.T("改名", "Rename"), GUILayout.Width(60)))
                {
                    // Start editing this row with the current label pre-filled, so a small fix
                    // does not mean retyping the whole name.
                    _renameIndex = i;
                    _renameText = snap.Label ?? "";
                    _pendingDelete = -1;
                    _pendingOverwrite = -1;
                    _feedback = "";
                }
                if (_pendingOverwrite == i)
                {
                    if (GUILayout.Button(Loc.T("确认覆盖?", "Confirm?"), GUILayout.Width(70)))
                    {
                        overwriteIndex = i;
                        _pendingOverwrite = -1;
                        _pendingDelete = -1;
                    }
                }
                else
                {
                    if (GUILayout.Button(Loc.T("覆盖", "Update"), GUILayout.Width(60)))
                    {
                        _pendingOverwrite = i;
                        _pendingDelete = -1;
                        _feedback = Loc.T("再点一次确认覆盖保存：用当前角色状态替换这条快照（保持名字与位置）",
                                          "click again to confirm: overwrite this snapshot with the current character (keeps its name and slot)");
                    }
                }
                if (_pendingDelete == i)
                {
                    if (GUILayout.Button(Loc.T("确认删?", "Confirm?"), GUILayout.Width(70)))
                    {
                        deleteIndex = i;
                        _pendingDelete = -1;
                        _pendingOverwrite = -1;
                    }
                }
                else
                {
                    if (GUILayout.Button(Loc.T("删除", "Delete"), GUILayout.Width(60)))
                    {
                        _pendingDelete = i;
                        _pendingOverwrite = -1;
                        _feedback = Loc.T("再点一次确认删除", "click again to confirm deleting");
                    }
                }
                GUILayout.EndHorizontal();
            }
            GUILayout.EndScrollView();

            if (renameIndex >= 0)
            {
                // 身份回带：列表里当时看到的标签一起传下去，索引过期就拒绝，绝不改错行
                string seenLabel = UnifiedStore.Snapshots[renameIndex].Label ?? "";
                if (UnifiedStore.RenameAndSave(renameIndex, renameLabel, seenLabel))
                {
                    _feedback = Loc.T("已改名: ", "renamed: ") + SnapshotLabels.Normalize(renameLabel);
                    _renameIndex = -1;
                    _renameText = "";
                }
                else
                {
                    // Keep the editor open so the text is not lost; say why.
                    _feedback = string.IsNullOrEmpty(SnapshotLabels.Normalize(renameLabel))
                        ? Loc.T("名字不能为空（取消可保留原名）", "the name cannot be empty (Cancel keeps the old one)")
                        : Loc.T("改名失败/被拒绝（", "rename failed / rejected (") + UnifiedStore.StatusLine()
                          + Loc.T("，见日志）—— 名字未改动", ", see log) — the name was not changed");
                }
            }

            if (deleteIndex >= 0)
            {
                // 身份回带：把列表里当时看到的标签一起传给 store，索引过期/错位时会被拒绝
                string seenLabel = UnifiedStore.Snapshots[deleteIndex].Label ?? "";
                if (UnifiedStore.DeleteAtAndSave(deleteIndex, seenLabel)) _feedback = Loc.T("已删除", "deleted");
                else _feedback = Loc.T("删除失败/被拒绝（", "delete failed / rejected (") + UnifiedStore.StatusLine()
                    + Loc.T("，见日志）—— 数据未改动", ", see log) — nothing was changed");
                if (_renameIndex == deleteIndex) { _renameIndex = -1; _renameText = ""; }
            }

            if (overwriteIndex >= 0 && overwriteIndex < UnifiedStore.Snapshots.Count)
                DoOverwrite(overwriteIndex, target, targetName);

            GUILayout.Space(4);
            GUILayout.BeginHorizontal(noOpt);
            if (GUILayout.Button(Loc.T("导出 XML", "Export XML"), GUILayout.Width(84))) DoExport();
            if (GUILayout.Button(Loc.T("导入 XML", "Import XML"), GUILayout.Width(84))) DoImport();
            // A1: 全选/全不选（作用于导出勾选，不影响捕获选项）
            if (GUILayout.Button(_exportAllPicked ? Loc.T("全不选", "Select none") : Loc.T("全选", "Select all"),
                    GUILayout.Width(76)))
            {
                _exportAllPicked = !_exportAllPicked;
                if (!_exportAllPicked) _exportPicked.Clear();
            }
            if (GUILayout.Button(Loc.T("打开目录", "Open folder"), GUILayout.Width(90)))
            {
                try { System.Diagnostics.Process.Start(UnifiedClipboardPlugin.LibraryPath); }
                catch (Exception ex) { _feedback = Loc.T("打开失败: ", "open failed: ") + ex.Message; }
            }
            // 清单 Dump（2026-11-14）：把所选（或最后一条）快照的滑块/骨骼/材质逐项打到
            // BepInEx 日志。合并了旧 ABMX "Dump Bones" 与 BodyData "Dump" 的用途。
            if (GUILayout.Button(Loc.T("清单Dump", "Dump"), GUILayout.Width(84))) DoDumpLast();
            GUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(_feedback))
            {
                GUILayout.Space(4);
                GUILayout.Label(_feedback, noOpt);
            }
        }

        private static void SetAll(bool value)
        {
            // 全选/全不选 drives the CONTENT groups only.
            //
            // 数据类型 (滑块参数 / 骨骼) is deliberately NOT touched: it is a filter over what a
            // group means, not a thing being selected, and users set it once. Flipping it here made
            // "全不选" also clear the filter, so the next tick started from "nothing" instead of
            // the user's usual choice.
            //
            // "Nothing selected" is still handled correctly without touching DataTypes:
            // ClipOptions.Any already returns false when every content group is empty, so
            // 全不选 + 内容区全空 still refuses to apply (see ClipGroups.cs Any).
            Options.Head = Options.Mouth = Options.Bust = value;
            Options.Makeup = value;
            Options.BodyParts = value ? ClipOptions.BodyPartAll : 0;
            Options.Body = value;
            Options.BodySplit = ClipOptions.LegacyBodySplit(Options.BodyParts);
            Options.ColorParts = value ? ClipOptions.ColorPartAll : 0;
            Options.Colors = value;
            Options.MaterialParts = value ? MaterialGroups.PartAll : 0;
            Options.Material = value;
        }

        // ---- 着色器映射的一行行编辑（2026-12-29）----

        /// <summary>ME 自己的 shader 下拉列表（<c>XMLShaderProperties</c> 去掉 "default"）。列表为空时
        /// 每帧重试，ME 还没加载完也能等到它。</summary>
        private List<string> ShaderNames()
        {
            if (ReferenceEquals(_shaderNames, null) || _shaderNames.Count == 0)
                _shaderNames = MaterialSupport.MaterialEditorShaderNames();
            return _shaderNames;
        }

        /// <summary>筛选用「空格分隔的多个词，每个词都要出现」，大小写不敏感（"xukmi hair" 这种）。</summary>
        private static bool ShaderNameMatches(string name, string filter)
        {
            if (string.IsNullOrEmpty(filter)) return true;
            string lower = name.ToLowerInvariant();
            string[] tokens = filter.ToLowerInvariant().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
                if (lower.IndexOf(tokens[i], StringComparison.Ordinal) < 0) return false;
            return true;
        }

        /// <summary>cfg 的 ShaderMap 文本 → 行表（空表就留一行空行，方便直接点）。</summary>
        private void ReloadShaderRowsFromConfig()
        {
            _shaderMapRows.Clear();
            string text = ReferenceEquals(UnifiedClipboardPlugin.ShaderMapConfig, null)
                ? "" : (UnifiedClipboardPlugin.ShaderMapConfig.Value ?? "");
            _shaderRowsSyncedText = text;
            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int sep = line.IndexOf("->", StringComparison.Ordinal);
                int sepLen = 2;
                if (sep < 0) { sep = line.IndexOf('='); sepLen = 1; }
                if (sep <= 0 || sep >= line.Length - sepLen) continue;
                string from = line.Substring(0, sep).Trim();
                string to = line.Substring(sep + sepLen).Trim();
                if (from.Length == 0 && to.Length == 0) continue;
                _shaderMapRows.Add(new ShaderMapRow { From = from, To = to });
            }
            if (_shaderMapRows.Count == 0) _shaderMapRows.Add(new ShaderMapRow());
        }

        /// <summary>行表 → cfg 文本 → MaterialSupport（写后立即回读，半截行不落库）。</summary>
        private void CommitShaderRows()
        {
            var sb = new StringBuilder();
            for (int i = 0; i < _shaderMapRows.Count; i++)
            {
                ShaderMapRow row = _shaderMapRows[i];
                if (string.IsNullOrEmpty(row.From) || string.IsNullOrEmpty(row.To)) continue;
                sb.Append(row.From).Append('=').Append(row.To).Append('\n');
            }
            string text = sb.Length == 0 ? "" : sb.ToString().TrimEnd('\n');
            _shaderRowsSyncedText = text;
            MaterialSupport.SetShaderMapText(text);
            if (!ReferenceEquals(UnifiedClipboardPlugin.ShaderMapConfig, null))
                UnifiedClipboardPlugin.ShaderMapConfig.Value = text;
            _feedback = Loc.F("着色器映射：{0} 条生效", "shader map: {0} mapping(s) active",
                MaterialSupport.ShaderMapCount);
        }

        /// <summary>
        /// 「↔」一键换位（2026-12-30）：把这一行的源/目标对调（from ⇄ to）并立即落库。
        /// 只填了一边的半截行照旧不写进 cfg（行本身留在界面上）。
        /// </summary>
        internal void SwapShaderRow(int index)
        {
            if (index < 0 || index >= _shaderMapRows.Count) return;
            ShaderMapRow row = _shaderMapRows[index];
            string t = row.From;
            row.From = row.To;
            row.To = t;
            _shaderPickRow = -1;
            CommitShaderRows();
            _feedback = Loc.F("已换位: {0} → {1}（{2} 条映射生效）", "swapped: {0} → {1} ({2} mapping(s) active)",
                row.From, row.To, MaterialSupport.ShaderMapCount);
        }

        /// <summary>
        /// 「覆盖保存」（2026-12-29）：用当前角色的一份完整捕获替换第 index 条快照 —— 名字与行位置
        /// 不变，内容 / CapturedAt 换成新的。和改名/删除一样做身份回带，索引错位就拒绝。
        /// </summary>
        private void DoOverwrite(int index, ChaControl target, string targetName)
        {
            if (index < 0 || index >= UnifiedStore.Snapshots.Count) return;
            if (ReferenceEquals(target, null))
            {
                _feedback = Loc.T("没有选中角色，无法覆盖保存", "no character is selected — nothing to overwrite with");
                return;
            }
            UnifiedSnapshot old = UnifiedStore.Snapshots[index];
            string seenLabel = old.Label ?? "";
            string oldKey = SnapKey(old);
            UnifiedSnapshot fresh = null;
            try { fresh = UnifiedEngine.Capture(target, ClipOptions.AllContent()); }
            catch (Exception ex) { _feedback = Loc.T("覆盖保存失败: ", "overwrite failed: ") + ex.Message; return; }
            if (ReferenceEquals(fresh, null)) return;

            if (UnifiedStore.OverwriteAtAndSave(index, fresh, seenLabel))
            {
                // 导出勾选认的是 (Label + CapturedAt)：key 换了要跟着换，否则勾会丢
                if (_exportPicked.Remove(oldKey)) _exportPicked.Add(SnapKey(fresh));
                _feedback = Loc.F("已覆盖保存: {0}（{1}）", "overwritten: {0} ({1})", fresh.Label, targetName);
            }
            else
            {
                _feedback = Loc.T("覆盖保存失败/被拒绝（", "overwrite failed / rejected (") + UnifiedStore.StatusLine()
                    + Loc.T("，见日志）—— 快照未改动", ", see log) — the snapshot was not changed");
            }
        }

        /// <summary>「应用映射(只改 shader)」：不套快照，只把当前角色的 shader 按映射换掉。</summary>
        private void DoApplyShaderMap(ChaControl target, string targetName)
        {
            if (ReferenceEquals(target, null)) { _feedback = Loc.T("没有选中角色", "no character is selected"); return; }
            try
            {
                List<string> notes;
                int changed = MaterialSupport.ApplyShaderMapOnly(target, out notes);
                string extra = notes.Count == 0 ? "" : (Loc.IsEn ? " (" : "（")
                    + string.Join(Loc.IsEn ? "; " : "；", notes.ToArray()) + (Loc.IsEn ? ")" : "）");
                _feedback = Loc.F("已按映射改着色器: {0} 个材质{1}", "shader map applied: {0} material(s){1}",
                    changed, extra);
                UnifiedClipboardPlugin.LogInfo("[Unified] 只改 shader: " + targetName + " → " + changed
                    + " 个材质" + extra);
            }
            catch (Exception ex)
            {
                _feedback = Loc.T("着色器映射应用失败: ", "shader map apply failed: ") + ex.Message;
            }
        }

        /// <summary>把名字填进当前打开的那一行（点列表里的名字 / MCP 调用，同一条代码路径）。</summary>
        private void PickShaderForOpenRow(string name)
        {
            if (_shaderPickRow < 0 || _shaderPickRow >= _shaderMapRows.Count) return;
            if (_shaderPickTo) _shaderMapRows[_shaderPickRow].To = name;
            else _shaderMapRows[_shaderPickRow].From = name;
            _shaderPickRow = -1;
            CommitShaderRows();
        }

        /// <summary>把 ME 的 shader 下拉（列表 + 筛选框）搬过来：点名字就填进当前那一侧的按钮。</summary>
        private void DrawShaderPicker()
        {
            ShaderMapRow row = _shaderMapRows[_shaderPickRow];
            bool pickingTo = _shaderPickTo;

            GUILayout.BeginHorizontal(noOpt);
            GUILayout.Label(pickingTo ? Loc.T("目标 shader:", "To shader:")
                                      : Loc.T("源 shader:", "From shader:"),
                GUILayout.Width(80));
            _shaderPickFilter = GUILayout.TextField(_shaderPickFilter ?? "", GUILayout.Width(150));
            if (GUILayout.Button(Loc.T("清筛选", "Clear"), GUILayout.Width(48)))
            {
                _shaderPickFilter = "";
                _shaderFilterKey = null;
            }
            if (GUILayout.Button(Loc.T("关闭", "Close"), GUILayout.Width(48)))
                _shaderPickRow = -1;
            GUILayout.EndHorizontal();

            List<string> all = ShaderNames();
            if (all.Count == 0)
            {
                GUI.contentColor = new Color(0.7f, 0.7f, 0.7f);
                GUILayout.Label(Loc.T("MaterialEditor 还没加载完 shader 列表（稍后再展开）",
                                      "MaterialEditor has not finished loading its shader list yet"), noOpt);
                GUI.contentColor = Color.white;
                return;
            }

            string key = (_shaderPickFilter ?? "") + "\u0001" + all.Count.ToString();
            if (_shaderFilterKey != key || ReferenceEquals(_shaderFiltered, null))
            {
                _shaderFiltered = new List<string>();
                for (int i = 0; i < all.Count; i++)
                    if (ShaderNameMatches(all[i], _shaderPickFilter)) _shaderFiltered.Add(all[i]);
                _shaderFilterKey = key;
            }

            const int showMax = 200;
            _shaderPickScroll = GUILayout.BeginScrollView(_shaderPickScroll, GUI.skin.box,
                GUILayout.Height(120), GUILayout.ExpandWidth(true));
            int shown = Math.Min(showMax, _shaderFiltered.Count);
            for (int i = 0; i < shown; i++)
            {
                string name = _shaderFiltered[i];
                bool current = pickingTo ? name == row.To : name == row.From;
                if (GUILayout.Button(current ? "● " + name : name))
                {
                    PickShaderForOpenRow(name);
                    break;
                }
            }
            if (_shaderFiltered.Count > shown)
            {
                GUI.contentColor = new Color(0.7f, 0.7f, 0.7f);
                GUILayout.Label(Loc.F("…还有 {0} 项，输入上面的筛选缩小范围",
                                      "…{0} more — narrow it with the filter above",
                                      _shaderFiltered.Count - shown), noOpt);
                GUI.contentColor = Color.white;
            }
            GUILayout.EndScrollView();
        }

        private void DoCapture(ChaControl target, string targetName)
        {
            if (ReferenceEquals(target, null)) { _feedback = Loc.T("没有选中角色", "no character is selected"); return; }

            try
            {
                // BACKUP IS ALWAYS COMPLETE (2026-10-27). The checkboxes only decide what an
                // APPLY replaces; a snapshot always carries everything, so restoring one can
                // never depend on what happened to be ticked the day it was taken. The user
                // asked for exactly this: "只要备份就备份所有内容".
                ClipOptions opt = ClipOptions.AllContent();
                UnifiedSnapshot snap = UnifiedEngine.Capture(target, opt);
                // A typed name replaces the automatic "character + time" label. An empty box
                // keeps the automatic one — capture must never fail just because the field is blank.
                string typed = PendingCaptureName();
                if (typed != null) snap.Label = typed;
                // AddAndSave：保存失败自动回滚内存加入 —— 不显示"已备份"，也不留下只在内存里的条目
                bool saved = UnifiedStore.AddAndSave(snap);
                if (saved)
                {
                    _captureName = "";   // do not carry the name into the next capture
                    _feedback = Loc.F("已备份 {0}（全部内容）: {1}", "backed up {0} (everything): {1}",
                        targetName, snap.Label);
                }
                else
                {
                    _feedback = Loc.T("备份失败/被拒绝（", "backup failed / rejected (") + UnifiedStore.StatusLine()
                        + Loc.T("，见日志）—— 库未被改动", ", see log) — the library was not changed");
                }
            }
            catch (Exception ex) { _feedback = Loc.T("备份失败: ", "backup failed: ") + ex.Message; }
        }

        private void DoApply(UnifiedSnapshot snap, ChaControl target, string targetName)
        {
            if (ReferenceEquals(target, null)) { _feedback = Loc.T("没有选中角色", "no character is selected"); return; }
            if (ReferenceEquals(snap, null)) { _feedback = Loc.T("快照为空", "the snapshot is empty"); return; }
            if (!Options.Any) { _feedback = Loc.T("至少要勾选一项内容", "tick at least one content group first"); return; }

            try
            {
                UnifiedEngine.ApplyResult r = UnifiedEngine.Apply(snap, target, Options.Clone());
                _feedback = Loc.F("已应用到 {0}: {1}", "applied to {0}: {1}", targetName, r.Summary());
                // The apply just rewrote shapeValueBody (height / head size included), so the two
                // live sliders must re-read instead of showing the value from before the apply.
                // (Matters for the 默认 button too: it writes whatever the user then sees.)
                _sliderValid[0] = _sliderValid[1] = false;
            }
            catch (Exception ex) { _feedback = Loc.T("应用失败: ", "apply failed: ") + ex.Message; }
        }

        /// <summary>Dump the last snapshot's inventory to the log (see BridgeFacade.DumpSnapshot).</summary>
        private void DoDumpLast()
        {
            int n = UnifiedStore.Snapshots.Count;
            if (n == 0) { _feedback = Loc.T("库里还没有快照", "the library has no snapshots yet"); return; }
            _feedback = BridgeFacade.DumpSnapshot(n - 1);
        }

        /// <summary>
        /// Manual 「重读人物」: save the character to a throwaway card, read it straight back, delete
        /// it. Same path the post-apply reload uses, but driven by a click so it can be used
        /// whenever the screen still shows stale state — and so a user who turned the automatic
        /// reload off can still force it once.
        /// </summary>
        private void DoReloadCharacter(ChaControl target)
        {
            if (ReferenceEquals(target, null)) { _feedback = Loc.T("没有选中角色", "no character is selected"); return; }
            if (UnifiedEngine.ReloadCharacter(target))
                _feedback = Loc.T("已开始重读人物（约 1.5 秒，临时卡用完即删）",
                                  "reloading the character now (~1.5 s, the temp card is deleted afterwards)");
            else
                _feedback = Loc.T("重读失败：角色数据不可用（见日志）",
                                  "reload failed: the character data is not available (see log)");
        }

        private ChaControl GetTarget()
        {
            if (KoikatuAPI.GetCurrentGameMode() == GameMode.Studio)
            {
                try
                {
                    foreach (OCIChar oc in StudioAPI.GetSelectedCharacters())
                    {
                        if (ReferenceEquals(oc, null) || ReferenceEquals(oc.charInfo, null)) continue;
                        return oc.charInfo;
                    }
                }
                catch { }
                return null;
            }
            try { return MakerAPI.GetCharacterControl(); }
            catch { return null; }
        }

        // ==================================================================
        // XML import / export (human-readable mirror of the binary store)
        // ==================================================================

        private void DoExport()
        {
            try
            {
                string dir = UnifiedClipboardPlugin.LibraryPath;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                // A1: 有勾选就只导出勾选的，否则导出全部（并在反馈里写清条数，
                // 避免"点了没反应"和"不小心导了 400 条几百 MB"两种误判）。
                List<UnifiedSnapshot> src = new List<UnifiedSnapshot>();
                int total = 0;
                foreach (UnifiedSnapshot s in UnifiedStore.Snapshots)
                {
                    if (ReferenceEquals(s, null)) continue;
                    total++;
                    if (_exportAllPicked || _exportPicked.Contains(SnapKey(s))) src.Add(s);
                }
                bool subset = src.Count > 0 && src.Count < total;
                if (src.Count == 0)
                {
                    // 用户明确勾过（但都取消了）→ 尊重"没选"，不要偷偷导出全部
                    if (_exportPicked.Count > 0)
                    {
                        _feedback = Loc.T("没有勾选任何条目（导出已取消）。勾选要导出的条目，或点「全选」导出全部。",
                                          "nothing is ticked (export cancelled). Tick the rows to export, "
                                          + "or press \"Select all\" to export everything.");
                        return;
                    }
                    // 一条都没勾过 → 默认全部，这是历史上唯一的行为，保持兼容
                    foreach (UnifiedSnapshot s in UnifiedStore.Snapshots)
                        if (!ReferenceEquals(s, null)) src.Add(s);
                }
                if (src.Count == 0) { _feedback = Loc.T("库里没有条目可导出。", "the library has nothing to export."); return; }

                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
                string suffix = subset ? ("_partial" + src.Count) : "_all" + src.Count;
                string defaultName = "UnifiedClipboard_" + stamp + suffix + ".xml";

                // 另存为对话框：用户自己命名/选位置。取消就什么都不做（不要静默写到默认路径）。
                string path = null;
                try
                {
                    path = NativeFileDialog.SaveFile(Loc.T("导出 UnifiedClipboard XML", "Export UnifiedClipboard XML"), dir, defaultName);
                }
                catch (Exception exDlg)
                {
                    _feedback = Loc.T("打开另存为对话框失败: ", "could not open the save dialog: ") + exDlg.Message;
                    return;
                }
                if (string.IsNullOrEmpty(path)) { _feedback = Loc.T("已取消导出。", "export cancelled."); return; }

                // 对话框自带"文件已存在，是否替换"，这里只需确保目录存在
                string outDir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
                    Directory.CreateDirectory(outDir);

                using (XmlWriter w = XmlWriter.Create(path, new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) }))
                {
                    w.WriteStartDocument();
                    w.WriteStartElement("UnifiedClipboard");
                    w.WriteElementString("Version", UnifiedClipboardPlugin.Version);
                    foreach (UnifiedSnapshot snap in src)
                    {
                        w.WriteStartElement("Entry");
                        w.WriteElementString("Label", snap.Label ?? "");
                        w.WriteElementString("CapturedAt", snap.CapturedAt ?? "");
                        w.WriteElementString("Groups", GroupMask(snap));
                        // full payload, so an import can rebuild the snapshot exactly
                        w.WriteStartElement("Data");
                        w.WriteCData(EncodeSnapshot(snap));
                        w.WriteEndElement();
                        w.WriteEndElement();
                    }
                    w.WriteEndElement();
                    w.WriteEndDocument();
                }
                _feedback = Loc.F("已导出 {0}/{1} 条: {2}", "exported {0}/{1}: {2}",
                    src.Count, total, Path.GetFileName(path));
            }
            catch (Exception ex) { _feedback = Loc.T("导出失败: ", "export failed: ") + ex.Message; }
        }

        private static string GroupMask(UnifiedSnapshot s)
        {
            if (ReferenceEquals(s, null) || ReferenceEquals(s.Captured, null)) return "";
            var sb = new StringBuilder();
            if (s.Captured.Head) sb.Append("H");
            if (s.Captured.Mouth) sb.Append("O");   // O for mOuth; M is taken by material
            int body = s.Captured.EffectiveBodyParts();
            if ((body & ClipOptions.BodyPartUpperTorso) != 0) sb.Append("U");
            if ((body & ClipOptions.BodyPartWaistHip) != 0) sb.Append("W");
            if ((body & ClipOptions.BodyPartHeight) != 0) sb.Append("S");
            if ((body & ClipOptions.BodyPartLegs) != 0) sb.Append("B");
            if (s.Captured.Bust) sb.Append("T");
            int colors = s.Captured.EffectiveColorParts();
            if ((colors & ClipOptions.ColorPartHead) != 0) sb.Append("C");
            if ((colors & ClipOptions.ColorPartBody) != 0) sb.Append("D");
            if (s.Captured.Material) sb.Append("M");
            return sb.ToString();
        }

        private void DoImport()
        {
            try
            {
                string dir = UnifiedClipboardPlugin.LibraryPath;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                // A2: 用文件对话框让用户选文件（原来永远取目录里排序最后一个 —— 既不能选，
                // 也容易导错）。取消选择就什么都不做。
                string path = null;
                try
                {
                    path = NativeFileDialog.OpenFile(Loc.T("导入 UnifiedClipboard XML", "Import UnifiedClipboard XML"), dir, "*.xml");
                }
                catch (Exception exDlg)
                {
                    _feedback = Loc.T("打开文件对话框失败: ", "could not open the file dialog: ") + exDlg.Message;
                    return;
                }
                if (string.IsNullOrEmpty(path)) { _feedback = Loc.T("已取消导入。", "import cancelled."); return; }
                if (!File.Exists(path)) { _feedback = Loc.T("文件不存在: ", "file not found: ") + path; return; }

                // 去重键 = Label + CapturedAt。这两个字段是快照自带的，零额外成本，
                // 且对"同一次捕获"唯一 —— 重复导入同一个文件不会再翻倍。
                HashSet<string> existing = new HashSet<string>();
                foreach (UnifiedSnapshot s in UnifiedStore.Snapshots)
                    if (!ReferenceEquals(s, null)) existing.Add(SnapKey(s));

                int added = 0, dup = 0, bad = 0;
                int countBefore = UnifiedStore.Snapshots.Count;   // 回滚点
                using (XmlReader r = XmlReader.Create(path))
                {
                    string label = null, capturedAt = null, data = null;
                    while (r.Read())
                    {
                        if (r.NodeType == XmlNodeType.Element && r.Name == "Entry")
                        {
                            label = null; capturedAt = null; data = null;
                        }
                        else if (r.NodeType == XmlNodeType.Element && r.Name == "Label") label = r.ReadElementContentAsString();
                        else if (r.NodeType == XmlNodeType.Element && r.Name == "CapturedAt") capturedAt = r.ReadElementContentAsString();
                        else if (r.NodeType == XmlNodeType.Element && r.Name == "Data") data = r.ReadElementContentAsString();
                        else if (r.NodeType == XmlNodeType.EndElement && r.Name == "Entry")
                        {
                            UnifiedSnapshot snap = DecodeSnapshot(data);
                            if (ReferenceEquals(snap, null)) { bad++; continue; }
                            if (string.IsNullOrEmpty(snap.Label)) snap.Label = label ?? "Imported";
                            if (string.IsNullOrEmpty(snap.CapturedAt)) snap.CapturedAt = capturedAt ?? "";

                            string key = SnapKey(snap);
                            if (existing.Contains(key)) { dup++; continue; }
                            existing.Add(key);
                            UnifiedStore.Snapshots.Add(snap);
                            added++;
                        }
                    }
                }

                if (added == 0)
                {
                    // 没有新增就不要触发保存（避免无意义地重写 300 MB 文件）
                    _feedback = Loc.F("没有新增条目（{0} 条已存在{1}）", "nothing new to add ({0} already present{1})",
                        dup, bad > 0
                            ? Loc.F("，{0} 条解析失败", ", {0} could not be parsed", bad)
                            : "");
                    return;
                }

                bool saved = UnifiedStore.Save();
                if (!saved)
                {
                    // 保存失败：回滚本次导入到导入前条数（内存/磁盘保持一致），如实反馈
                    while (UnifiedStore.Snapshots.Count > countBefore)
                    {
                        try { UnifiedStore.Snapshots.RemoveAt(UnifiedStore.Snapshots.Count - 1); } catch { break; }
                    }
                    _feedback = Loc.T("导入失败/被拒绝（", "import failed / rejected (") + UnifiedStore.StatusLine()
                        + Loc.T("，见日志）—— 库未被改动", ", see log) — the library was not changed");
                    return;
                }
                _feedback = Loc.F("已导入 {0} 条{1}{2}（{3}）", "imported {0} entr(ies){1}{2} ({3})",
                    added,
                    dup > 0 ? Loc.F("，跳过重复 {0} 条", ", {0} duplicate(s) skipped", dup) : "",
                    bad > 0 ? Loc.F("，失败 {0} 条", ", {0} failed", bad) : "",
                    Path.GetFileName(path));
            }
            catch (Exception ex) { _feedback = Loc.T("导入失败: ", "import failed: ") + ex.Message; }
        }

        /// <summary>Snapshot -> base64(MessagePack). ContractlessStandardResolver, or it throws for game types.</summary>
        private static string EncodeSnapshot(UnifiedSnapshot snap)
        {
            try
            {
                byte[] bytes = MessagePack.MessagePackSerializer.Serialize<UnifiedSnapshot>(
                    snap, MessagePack.Resolvers.ContractlessStandardResolver.Instance);
                return Convert.ToBase64String(bytes);
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] export encode failed for " + (snap == null ? "?" : snap.Label) + ": " + ex.Message);
                return "";
            }
        }

        private static UnifiedSnapshot DecodeSnapshot(string base64)
        {
            if (string.IsNullOrEmpty(base64)) return null;
            try
            {
                byte[] bytes = Convert.FromBase64String(base64);
                UnifiedSnapshot snap = MessagePack.MessagePackSerializer.Deserialize<UnifiedSnapshot>(
                    bytes, MessagePack.Resolvers.ContractlessStandardResolver.Instance);
                if (!object.ReferenceEquals(snap, null)) snap.EnsureCollections();
                return snap;
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] import decode failed: " + ex.Message);
                return null;
            }
        }
    }
}
