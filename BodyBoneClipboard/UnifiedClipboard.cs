using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Xml;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using ClipRules;
using KKAPI;
using KKAPI.Maker;
using KKAPI.Studio;
using KKABMX.Core;
using KK_Plugins.MaterialEditor;
using MessagePack;
using MessagePack.Resolvers;
using UnityEngine;

namespace UnifiedClipboard
{
    /// <summary>
    /// Unified character clipboard: one snapshot carrying five independently selectable groups.
    ///
    ///   头部    face sliders (52)            + head/face bone group
    ///   身体    body sliders (44 minus bust) + torso/limb bone group
    ///   胸部    bust sliders (4..13) + physics + bust bone group
    ///   颜色    all body/face colours + skin detail (ids, gloss, paint, areola, add-line)
    ///   材质    the five body materials' MaterialEditor data
    ///
    /// RESTORE RULE (per the agreed design): a selected group is FULLY REPLACED — it is reset to
    /// the game's defaults (or cleared, for bones and materials) before the snapshot is written.
    /// An unselected group is not read, not cleared and not written. Anything the snapshot cannot
    /// find a home for is skipped and counted, never raised as an error.
    ///
    /// Defaults are NOT uniform: body sliders default to 0.5, but face sliders default to
    /// ChaFileDefine.cf_faceInitValue, nine entries of which are 0. Writing 0.5 into those would
    /// be a wrong default, so the reset reads a freshly constructed ChaFile* as its template.
    /// </summary>
    [BepInPlugin(GUID, Name, Version)]
    [BepInDependency(KoikatuAPI.GUID, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("KKABMX.Core", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("com.deathweasel.bepinex.materialeditor", BepInDependency.DependencyFlags.SoftDependency)]
    public class UnifiedClipboardPlugin : BaseUnityPlugin
    {
        public const string GUID = "com.kk.unified.clipboard";
        /// <summary>1.3.1 (2026-12-13): bust apply now also syncs Pushup's "advanced" per-outfit
        /// cloth data, which otherwise overwrites shapeValueBody[4..13] with the outfit's own
        /// BodyData and makes a bust apply look like a no-op. 1.3.0 was the bilingual UI.</summary>
        public const string Version = "1.4.3";

        /// <summary>
        /// Display name, used everywhere the plugin identifies itself to the user (BepInEx log,
        /// window title, Maker sidebar label).
        ///
        /// The GUID is deliberately NOT renamed alongside it: the GUID is the plugin's identity
        /// (config file name, dependency declarations), while this is only the visible label.
        /// Renamed from "Unified Character Clipboard" on 2026-10-04, when the Studio toolbar icon
        /// became its own "BB CLIP" bitmap.
        /// </summary>
        public const string Name = "Body Bone Clipboard";

        internal static ManualLogSource Log;
        internal static UnifiedClipboardPlugin Instance;

        private ConfigEntry<KeyboardShortcut> _hotkey;
        private ConfigEntry<string> _libraryPath;
        private ConfigEntry<bool> _logDetails;

        internal static ConfigEntry<bool> LogDetails;

        /// <summary>Persisted form of the texture-copy checkboxes (2026-10-31).</summary>
        internal static ConfigEntry<bool> SkipMainTexConfig;
        internal static ConfigEntry<bool> SkipOvertexConfig;
        internal static ConfigEntry<string> ParameterOnlyMaterialsConfig;

        /// <summary>2026-11-14: whether the eye materials' own textures travel with an apply.
        /// Stored as the positive "include" form because the UI shows a tick box.</summary>
        internal static ConfigEntry<bool> IncludeEyeSelfTexturesConfig;

        /// <summary>2026-11-29: 材质应用模式。true = 增量合并（默认，目标已有的贴图/编辑保留），
        /// false = 全量替换（先清空所选材质的全部 ME 编辑再写回）。</summary>
        internal static ConfigEntry<bool> IncrementalMaterialsConfig;

        /// <summary>2026-11-29: 应用后是否保存临时卡并重读人物（恋活原生要一次完整读取，
        /// 派生贴图/材质副本/骨骼才会真正生效）。</summary>
        internal static ConfigEntry<bool> ReloadAfterApplyConfig;
        internal static bool ReloadAfterApply;

        /// <summary>2026-11-29: 「全量应用数据」——选区内的骨骼/滑块完全对齐快照：
        /// 快照没有的骨骼重置为默认（默认行为是保留，决策 D1）。默认关。</summary>
        internal static ConfigEntry<bool> FullApplyDataConfig;
        internal static bool FullApplyData;

        /// <summary>2026-12-13: 应用胸部时是否同步 Pushup 的「高级」衣物推挤数据。
        /// 衣物开了 Advanced 会把衣服里存的整具 BodyData 覆盖到滑块上，不同步就等于"应用胸部没生效"。</summary>
        internal static ConfigEntry<bool> SyncPushupClothConfig;

        /// <summary>2026-12-13: UI language, "zh" (default) or "en". Switched from the window and
        /// persisted here; read by <see cref="Loc"/>.</summary>
        internal static ConfigEntry<string> LanguageConfig;

        /// <summary>2026-12-29: 着色器映射。每行 "from=to"（也认 "-&gt;"），# 注释。应用材质时把快照里
        /// 记的 shader 换成映射目标（类 MEBS 的「更换着色器」）。空 = 不映射。</summary>
        internal static ConfigEntry<string> ShaderMapConfig;

        /// <summary>2026-12-29: 应用数据时是否同时把角色换成 UncensorSelector 的指定身体。</summary>
        internal static ConfigEntry<bool> ReplaceUncensorBodyConfig;
        /// <summary>2026-12-29: 选中的 UncensorSelector 身体 GUID（BodyDictionary 的 key）。</summary>
        internal static ConfigEntry<string> UncensorBodyGuidConfig;
        internal static bool ReplaceUncensorBody;
        internal static string UncensorBodyGuid = "";

        private void Awake()
        {
            Log = Logger;
            Instance = this;
            LogDetails = _logDetails = Config.Bind("General", "LogDetails", true,
                "Log a per-group summary after every capture/apply (how many items, how many skipped).");

            // 贴图复制策略：默认全勾 = 备份即完整恢复。
            // 只影响应用；捕获永远全量。
            SkipMainTexConfig = Config.Bind("General", "SkipMainTex", false,
                "应用时不复制 MainTex（皮肤/脸/瞳孔主贴图），目标角色保留自己的。"
                + "默认 false = 复制（备份恢复完整）。只影响应用。");
            SkipOvertexConfig = Config.Bind("General", "SkipOvertex", false,
                "应用时不复制 overtex1-3（妆容/涂装叠加层），目标角色保留自己的。"
                + "默认 false = 复制。只影响应用。");
            ParameterOnlyMaterialsConfig = Config.Bind("General", "ParameterOnlyMaterials",
                MaterialSupport.DefaultParameterOnly,
                "「只套参数」的材质名（逗号分隔）：这些材质只应用 shader/float/color/keyword，"
                + "贴图一律不写也不清。默认 cf_m_hitomi_00（瞳孔，虹膜图是角色自己的）。"
                + "留空 = 没有这类材质。"
                + "【2026-11-14 起 UI 不再展示此项：眼睛材质改由 IncludeEyeSelfTextures 管；本键保留读取。】");

            // 2026-11-14: 眼部贴图独立开关。默认 false = 不搬 hitomi/sirome 的 MainTex/overtex，
            // 与旧「只套参数」名单的意图一致并扩展到眼白；想换眼贴图时勾上。
            IncludeEyeSelfTexturesConfig = Config.Bind("General", "IncludeEyeSelfTextures", false,
                "应用时是否复制眼睛材质（cf_m_hitomi_00 瞳孔 / cf_m_sirome_00 眼白）的 MainTex 与 overtex1-3。"
                + "默认 false = 保留目标角色自己的瞳孔/眼白贴图（贴图是角色身份的一部分）。"
                + "只影响应用；捕获永远全量。");

            // 2026-11-29: 材质应用模式。默认增量：全量替换会连带删掉快照里没有的目标侧编辑
            // （例如目标自己的 _AlphaMask 贴图），而 ME 无法靠"移除编辑"把贴图还原。
            IncrementalMaterialsConfig = Config.Bind("General", "IncrementalMaterials", true,
                "材质应用模式：true = 增量合并（默认）——只替换快照真正携带的条目，"
                + "目标自己已有的贴图/参数编辑保留，快照只补缺口；"
                + "false = 全量替换——先清空所选材质的全部 ME 编辑再写回，"
                + "快照没有的贴图/参数会被删掉（旧行为）。只影响应用；捕获永远全量。");

            // 2026-11-29: 应用后重读人物。恋活原生的问题：只改数据/材质后画面与"重新读卡"的结果
            // 不一致（派生贴图、材质副本、Pushup 基准等都要一次完整读取才对齐）。
            // 实现：存一张不含 PNG 的临时卡 → 立刻读回 → 删除，全程在协程里，正常路径不留文件。
            ReloadAfterApplyConfig = Config.Bind("General", "ReloadAfterApply", true,
                "应用后重读人物：把角色存成临时卡（不含 PNG 预览）→ 立即读回 → 删除临时卡。"
                + "恋活原生需要一次完整读取，材质/贴图/骨骼/派生贴图才会真正生效（否则画面与数据不一致）。"
                + "默认 true；耗时约 1.5 秒。只影响应用。");

            // 2026-11-29: 全量应用数据。默认行为（决策 D1，2026-11-14）是"快照没提到的骨骼一律保留"，
            // 因为旧快照/部分快照并不知道目标后来加了哪些骨骼。这个开关把语义翻过来：
            // 选区内完全对齐快照 —— 快照没有的骨骼 = 用户想让它回默认。
            FullApplyDataConfig = Config.Bind("General", "FullApplyData", false,
                "全量应用数据：选区（勾选的分区 + 数据类型）内的骨骼完全对齐快照 —— "
                + "快照没有的骨骼会被移除（重置为默认），快照只覆盖部分坐标的骨骼也按全量处理。"
                + "默认 false = 保留快照未包含的骨骼（决策 D1：\"我不知道\" 不等于 \"清掉它\"）。"
                + "滑块本来就按勾选范围整体重置，颜色按既有约定不做前置重置。只影响应用。");

            // F7, not F8: Body Clipboard Pro already owns F8 by default and the two would toggle together.
            _hotkey = Config.Bind("General", "Hotkey", new KeyboardShortcut(KeyCode.F7),
                "Toggle the clipboard window in game. Set to None to disable. (F7 by default; "
                + "Body Clipboard Pro uses F8, so they do not collide.)");

            // 2026-12-13: 界面语言。默认中文，窗口左上角可切换（写回本键）。
            LanguageConfig = Config.Bind("General", "Language", "zh",
                "UI language: zh (default) or en. Can be switched in the window.\n"
                + "界面语言：zh（默认中文）或 en（英文），窗口左上角可切换。");

            // 2026-12-13: Pushup 衣物推挤数据同步。默认开 —— 不同步时"应用胸部"会被衣服里的
            // Advanced 数据整具覆盖，表现为胸部没生效（真机复现：写 0.73 读回 0.76）。
            SyncPushupClothConfig = Config.Bind("General", "SyncPushupClothData", true,
                "应用胸部时，同时把快照的胸部数值写进 Pushup 里开了「高级(Advanced)」的服装数据。\n"
                + "不开的话，这类服装会把衣服里存的胸型覆盖回滑块上，看上去就是\"应用胸部没生效\"。\n"
                + "只影响开了 Advanced 的那几套服装；其它服装的推挤设置不动。");

            // 2026-12-29: 着色器映射。勾在界面上「着色器映射」里编辑，也可以直接改 cfg 的这一项。
            ShaderMapConfig = Config.Bind("General", "ShaderMap", "",
                "应用材质时把快照里记的 shader 换成另一个（类似 MEBS 的「更换着色器」）。一行一条 from=to，例如：\n"
                + "Shader Forge/main_hair=xukmi/HairStandard\n"
                + "也接受 \"from -> to\"；# 开头是注释。留空 = 不映射。");

            // 2026-12-29: 应用数据的同时替换 UncensorSelector 身体（勾选框 + 身体下拉）。
            ReplaceUncensorBodyConfig = Config.Bind("General", "ReplaceUncensorBody", false,
                "应用数据时同时把角色换成下面 UncensorBodyGuid 指定的 UncensorSelector 身体。默认关。");
            UncensorBodyGuidConfig = Config.Bind("General", "UncensorBodyGuid", "",
                "要替换成的 UncensorSelector 身体（mod GUID 或内置 Default.Body.Female 等）。界面里用下拉选择。");

            string def = Path.Combine(Paths.GameRootPath, "UserData\\UnifiedClipboard");
            _libraryPath = Config.Bind("General", "LibraryPath", def,
                "Folder used by Import/Export.");


            // 配置 <-> 运行时开关：UI 勾选写回配置，配置变更（含外部编辑 cfg）同步回 MaterialSupport。
            MaterialSupport.SkipMainTex = SkipMainTexConfig.Value;
            MaterialSupport.SkipOvertex = SkipOvertexConfig.Value;
            MaterialSupport.IncludeEyeSelfTextures = IncludeEyeSelfTexturesConfig.Value;
            MaterialSupport.IncrementalMaterials = IncrementalMaterialsConfig.Value;
            ReloadAfterApply = ReloadAfterApplyConfig.Value;
            FullApplyData = FullApplyDataConfig.Value;
            MaterialSupport.SetShaderMapText(ShaderMapConfig.Value);
            ReplaceUncensorBody = ReplaceUncensorBodyConfig.Value;
            UncensorBodyGuid = UncensorBodyGuidConfig.Value ?? "";
            if (!ReferenceEquals(SyncPushupClothConfig, null))
                UnifiedEngine.SyncPushupClothData = SyncPushupClothConfig.Value;
            MaterialSupport.SetParameterOnlyText(ParameterOnlyMaterialsConfig.Value);
            // 旧「只套参数」名单仍在生效（UI 已不展示）：非默认值时必须可见，否则"为什么贴图没搬"
            // 只能靠翻 cfg 才能查出来。
            if (!string.IsNullOrEmpty(MaterialSupport.ParameterOnlyText)
                && MaterialSupport.ParameterOnlyText != MaterialSupport.DefaultParameterOnly)
            {
                Log.LogWarning("[Unified] 旧「只套参数」名单仍生效: " + MaterialSupport.ParameterOnlyText
                    + " —— 这些材质的贴图不会被应用；眼睛材质请改用 IncludeEyeSelfTextures 开关");
            }
            IncludeEyeSelfTexturesConfig.SettingChanged += delegate
            {
                MaterialSupport.IncludeEyeSelfTextures = IncludeEyeSelfTexturesConfig.Value;
                Log.LogInfo("[Unified] IncludeEyeSelfTextures = " + IncludeEyeSelfTexturesConfig.Value);
            };
            SkipMainTexConfig.SettingChanged += delegate
            {
                MaterialSupport.SkipMainTex = SkipMainTexConfig.Value;
                Log.LogInfo("[Unified] SkipMainTex = " + SkipMainTexConfig.Value);
            };
            SkipOvertexConfig.SettingChanged += delegate
            {
                MaterialSupport.SkipOvertex = SkipOvertexConfig.Value;
                Log.LogInfo("[Unified] SkipOvertex = " + SkipOvertexConfig.Value);
            };
            IncrementalMaterialsConfig.SettingChanged += delegate
            {
                MaterialSupport.IncrementalMaterials = IncrementalMaterialsConfig.Value;
                Log.LogInfo("[Unified] IncrementalMaterials = " + IncrementalMaterialsConfig.Value);
            };
            ReloadAfterApplyConfig.SettingChanged += delegate
            {
                ReloadAfterApply = ReloadAfterApplyConfig.Value;
                Log.LogInfo("[Unified] ReloadAfterApply = " + ReloadAfterApplyConfig.Value);
            };
            FullApplyDataConfig.SettingChanged += delegate
            {
                FullApplyData = FullApplyDataConfig.Value;
                Log.LogInfo("[Unified] FullApplyData = " + FullApplyDataConfig.Value);
            };
            ShaderMapConfig.SettingChanged += delegate
            {
                MaterialSupport.SetShaderMapText(ShaderMapConfig.Value);
                Log.LogInfo("[Unified] ShaderMap = " + MaterialSupport.ShaderMapCount + " 条");
            };
            ReplaceUncensorBodyConfig.SettingChanged += delegate
            {
                ReplaceUncensorBody = ReplaceUncensorBodyConfig.Value;
                Log.LogInfo("[Unified] ReplaceUncensorBody = " + ReplaceUncensorBody);
            };
            UncensorBodyGuidConfig.SettingChanged += delegate
            {
                UncensorBodyGuid = UncensorBodyGuidConfig.Value ?? "";
                Log.LogInfo("[Unified] UncensorBodyGuid = " + UncensorBodyGuid);
            };
            SyncPushupClothConfig.SettingChanged += delegate
            {
                UnifiedEngine.SyncPushupClothData = SyncPushupClothConfig.Value;
                Log.LogInfo("[Unified] SyncPushupClothData = " + SyncPushupClothConfig.Value);
            };
            ParameterOnlyMaterialsConfig.SettingChanged += delegate
            {
                MaterialSupport.SetParameterOnlyText(ParameterOnlyMaterialsConfig.Value);
                Log.LogInfo("[Unified] ParameterOnlyMaterials = " + MaterialSupport.ParameterOnlyText);
            };

            Log.LogInfo(string.Format("{0} {1} loaded - hotkey {2}", Name, Version, _hotkey.Value));
            Loc.Load();
            Log.LogInfo("[Unified] UI language = " + (Loc.IsEn ? "en" : "zh"));
            UnifiedStore.EnsureLoaded();
            // 2026-11-30: 记录「读卡时的默认值」，供身高/头部大小的「默认」按钮恢复。
            ScalarBaseline.Initialize();

            // Without this the window lives nowhere and has no entry point (the first build shipped
            // the UI class but never registered it, so no switch appeared in game).
            UnifiedUiRegistration.Init(this);
        }

        private void Update()
        {
            try
            {
                if (ReferenceEquals(_hotkey, null)) return;
                if (_hotkey.Value.MainKey == KeyCode.None) return;
                if (!_hotkey.Value.IsDown()) return;

                UnifiedClipboardUI ui = UnifiedClipboardUI.Instance;
                if (!ReferenceEquals(ui, null)) ui.enabled = !ui.enabled;
            }
            catch { }
        }

        internal static void LogInfo(string msg) { if (!ReferenceEquals(Log, null)) Log.LogInfo(msg); }
        internal static void LogWarning(string msg) { if (!ReferenceEquals(Log, null)) Log.LogWarning(msg); }
        internal static void Detail(string msg) { if (LogDetails != null && LogDetails.Value) LogInfo(msg); }

        internal static string LibraryPath { get { return Instance._libraryPath.Value; } }
    }

    // ==================================================================
    // options
    // ==================================================================

    // ==================================================================
    // data model
    // ==================================================================

    /// <summary>One ABMX bone modifier, reduced to plain data so it can be stored and re-applied.</summary>
    public class BoneEntry
    {
        public string Name;
        public int Location;          // BoneLocation enum value

        /// <summary>
        /// Per-outfit-coordinate values (2026-10-30). ABMX stores one BoneModifierData per outfit
        /// slot; the game defines seven (School01, School02, Gym, Swim, Club, Plain, Pajamas).
        ///
        ///   null        = a snapshot written before this field existed. Only the flat fields
        ///                 below are meaningful, and they describe COORDINATE 0 ONLY. Applying
        ///                 such an entry touches slot 0 and nothing else (never a reset of the
        ///                 other slots — "I don't know" must not mean "clear").
        ///   length == 1 = the modifier was NOT coordinate-specific: one value used by every
        ///                 outfit. Applying writes the single shared value, so the target keeps
        ///                 that shape for all coordinates, exactly as ABMX itself behaves.
        ///   length >  1 = one value per outfit slot, in the game's coordinate order.
        ///                 Elements may be null (that slot had no data) -> skip it on apply.
        ///
        /// The old single-value fields are still written (mirroring slot 0) so that an older
        /// build of this plugin, or any reader that only knows the old shape, still gets a sane
        /// value instead of zeros.
        /// </summary>
        public BoneCoordValue[] PerCoordinate;

        // ---- legacy / coordinate-0 mirror ----
        public float ScaleX, ScaleY, ScaleZ;
        public float PosX, PosY, PosZ;
        public float RotX, RotY, RotZ;
        public float Length;
        public bool HasScale, HasPosition, HasRotation, HasLength;
    }

    /// <summary>One outfit slot's values. The storage shape lives in ClipRules so the net35
    /// plugin, the net48 plugins and the offline tools all serialize the same fields.</summary>
    // (BoneCoordValue is defined in Shared/ClipRules/BoneCoordCopy.cs)

    /// <summary>BoneEntry helpers shared by capture / apply / clear / compare. Thin wrappers over
    /// <see cref="BoneSlotPlan"/> so the legacy/new mapping has exactly one implementation, and
    /// that implementation is the one the offline tests exercise.</summary>
    public static class BoneEntryOps
    {
        internal static BoneCoordCopy.Slot[] SlotsOf(BoneEntry e)
        {
            if (object.ReferenceEquals(e, null)) return new BoneCoordCopy.Slot[0];
            return BoneSlotPlan.SlotsOf(e.PerCoordinate,
                BoneSlotPlan.LegacySlot(e.ScaleX, e.ScaleY, e.ScaleZ,
                                        e.PosX, e.PosY, e.PosZ,
                                        e.RotX, e.RotY, e.RotZ, e.Length));
        }

        /// <summary>Mirror the first slot into the flat fields. Called after capture so the
        /// old-format readers (and this plugin's own summary code) keep seeing a value.</summary>
        internal static void MirrorFirstSlot(BoneEntry e)
        {
            if (object.ReferenceEquals(e, null) || object.ReferenceEquals(e.PerCoordinate, null)) return;
            BoneCoordValue v = null;
            for (int i = 0; i < e.PerCoordinate.Length; i++)
                if (!object.ReferenceEquals(e.PerCoordinate[i], null)) { v = e.PerCoordinate[i]; break; }
            if (object.ReferenceEquals(v, null)) return;
            e.ScaleX = v.ScaleX; e.ScaleY = v.ScaleY; e.ScaleZ = v.ScaleZ;
            e.PosX = v.PosX; e.PosY = v.PosY; e.PosZ = v.PosZ;
            e.RotX = v.RotX; e.RotY = v.RotY; e.RotZ = v.RotZ;
            e.Length = v.Length;
            e.HasScale = v.ScaleX != 1f || v.ScaleY != 1f || v.ScaleZ != 1f;
            e.HasPosition = v.PosX != 0f || v.PosY != 0f || v.PosZ != 0f;
            e.HasRotation = v.RotX != 0f || v.RotY != 0f || v.RotZ != 0f;
            e.HasLength = v.Length != 1f;
        }

        /// <summary>How many outfit slots this entry covers. 0 = carries no usable data.</summary>
        internal static int Coverage(BoneEntry e)
        {
            if (object.ReferenceEquals(e, null)) return 0;
            if (!object.ReferenceEquals(e.PerCoordinate, null)) return BoneSlotPlan.Coverage(e.PerCoordinate);
            // Legacy: the flat fields describe coordinate 0 only. Report 0 when they are all
            // default, because such an entry restores nothing.
            bool any = e.ScaleX != 1f || e.ScaleY != 1f || e.ScaleZ != 1f
                    || e.PosX != 0f || e.PosY != 0f || e.PosZ != 0f
                    || e.RotX != 0f || e.RotY != 0f || e.RotZ != 0f
                    || e.Length != 1f;
            return any ? 1 : 0;
        }

        /// <summary>Which slots this entry may clear on the target. Only the slots it actually
        /// holds data for — see decision D1 ("unknown coordinates are not touched").</summary>
        internal static bool[] CoveredSlots(BoneEntry e, int slotCount)
        {
            if (object.ReferenceEquals(e, null)) return new bool[slotCount < 0 ? 0 : slotCount];
            return BoneSlotPlan.CoveredSlots(e.PerCoordinate, slotCount);
        }
    }

    /// <summary>A named snapshot of the selected groups.</summary>
    public class UnifiedSnapshot
    {
        /// <summary>Capture-format version.
        ///
        ///   0 (or missing) = legacy: the head group owned the whole face array (mouth included) and
        ///                    the body group owned head_size (body slider 1).
        ///   2             = current (2026-10-08): the mouth is its own group (face 41..46 + mouth
        ///                    bones) and head_size belongs to the HEAD group, stored separately in
        ///                    HeadSize/HasHeadSize instead of riding along with the body sliders.
        ///
        /// Defaults to 0 when the field is absent from an older file, which is exactly what the
        /// version gate needs. Never rely on a field initializer here: MessagePack's contractless
        /// resolver constructs the object (running initializers) and then fills the members it
        /// finds, so an initializer would mislabel every legacy snapshot as current.
        /// </summary>
        public int CaptureVersion;

        public string Label;
        public string CapturedAt;
        public ClipOptions Captured;   // which groups this snapshot actually holds

        // --- 头部 ---
        public float[] FaceSliders;    // 52
        public bool HasFaceSliders;
        /// <summary>Body slider index 1 (头大小) — belongs to the HEAD group since 2026-10-08.
        /// It used to sit in the body group, so applying a body snapshot silently resized the head.</summary>
        public float HeadSize;
        public bool HasHeadSize;

        // --- 身体 / 胸部 ---
        public float[] BodySliders;    // 44
        public bool HasBodySliders;
        public float BustSoftness, BustWeight;
        public bool HasBustPhysics;

        // --- 颜色 ---
        public Dictionary<string, float[]> BodyColors = new Dictionary<string, float[]>();   // name -> rgba
        public Dictionary<string, float[]> FaceColors = new Dictionary<string, float[]>();
        public Dictionary<string, int> Ints = new Dictionary<string, int>();
        public Dictionary<string, float> Floats = new Dictionary<string, float>();
        public Dictionary<string, int[]> IntArrays = new Dictionary<string, int[]>();
        public Dictionary<string, float[][]> ColorArrays = new Dictionary<string, float[][]>();
        public Dictionary<string, bool> Bools = new Dictionary<string, bool>();

        /// <summary>
        /// ChaFileBody.paintLayout — Vector4[] (one per paint layer). Stored as float[] of 4
        /// components each, like FaceLayout, because MessagePack writes it more compactly and the
        /// reader never needs UnityEngine types. 2026-10-30: this field was missing entirely, so a
        /// body restore kept the target's own paint layer OFFSETS while copying its colours and
        /// ids — the tattoo was in the right slot but in the wrong place.
        /// </summary>
        public Dictionary<string, float[][]> Vector4Arrays = new Dictionary<string, float[][]>();

        // --- 头部颜色 附加（ChaFileFace 的贴图选择与位置，2026-10-27 审计补）---
        // Separate dictionaries rather than reusing Ints/Floats/Bools: those are written through
        // Set(body, ...) and these live on ChaFileFace.  A shared dictionary would need a
        // per-key holder lookup and would silently write face ids onto the body.
        public Dictionary<string, int> FaceInts = new Dictionary<string, int>();

        /// <summary>
        /// Mod-range ChaList ids (skin / nipple / eyebrow / ... texture picks) are re-numbered on
        /// every game launch by whatever mod injects those list entries, so the number alone is not
        /// portable.  These two maps remember the entry NAME and the category it was found in;
        /// ChaListIds re-resolves the current id on apply.  Key format: "body:nipId" / "face:eyebrowId".
        /// </summary>
        public Dictionary<string, string> ListNames = new Dictionary<string, string>();
        public Dictionary<string, int> ListCats = new Dictionary<string, int>();

        /// <summary>
        /// Position of the id among the entries that share its name in that category (id ascending).
        ///
        /// Names are NOT unique: the mole list (mt_mole 415) holds FIVE entries called 「タイプＮ」
        /// (ids 100083159 / 173 / 200 / 214 / 229 in one session).  Looking a name up and taking
        /// the first hit therefore restored a *different* mole — the 2026-12-27 bug ("applied my
        /// own backup and the mole changed").  Every mod id shifts by the SAME delta between
        /// sessions (measured: all face ids -321, all 7249 co_top ids -830), so the rank inside
        /// the same-name group survives a restart while the numbers do not.
        /// </summary>
        public Dictionary<string, int> ListRanks = new Dictionary<string, int>();

        /// <summary>
        /// Sideloader identity of the same mod-range ids (2026-12-28, skill.md §106): the mod's
        /// manifest GUID and the entry's original slot inside that mod's own list file.
        /// (GUID, Slot, CategoryNo) is unique AND stable across launches — the model every
        /// backup/restore plugin is expected to store.  Absent on snapshots written before this
        /// (null after deserialization) = the name+rank path decides, exactly as before.
        /// </summary>
        public Dictionary<string, string> ListGuids = new Dictionary<string, string>();
        public Dictionary<string, int> ListSlots = new Dictionary<string, int>();
        public Dictionary<string, float> FaceFloats = new Dictionary<string, float>();
        public Dictionary<string, bool> FaceBools = new Dictionary<string, bool>();
        public Dictionary<string, float[]> FaceLayout = new Dictionary<string, float[]>();   // Vector4 as 4 floats

        /// <summary>
        /// ChaFileFace.isPupilSameSetting — whether the left/right pupils share one setting.
        /// Without it a restored face can come back with the two eyes using different pupil
        /// textures than the snapshot had. Stored on its own because it is a true/false flag that
        /// changes how the other pupil fields are interpreted, not a value among them.
        /// </summary>
        public Dictionary<string, bool> FaceFlags = new Dictionary<string, bool>();

        // --- 妆容 (2026-12-27) ---
        // ChaFileFace.baseMakeup = ChaFileMakeup: 化粧 tab (eyeshadow / cheek / lip + two paint
        // layers).  The ホクロ half (moleId / moleColor / moleLayout) is NOT duplicated here — it
        // stays in FaceInts / FaceColors / FaceLayout exactly as before (so old readers still see
        // it), and the engine routes it to this group instead of 头部颜色.
        public Dictionary<string, int> MakeupInts = new Dictionary<string, int>();
        public Dictionary<string, float[]> MakeupColors = new Dictionary<string, float[]>();
        public Dictionary<string, int[]> MakeupIntArrays = new Dictionary<string, int[]>();
        public Dictionary<string, float[][]> MakeupColorArrays = new Dictionary<string, float[][]>();
        public Dictionary<string, float[][]> MakeupLayouts = new Dictionary<string, float[][]>();

        // --- 骨骼 ---
        public List<BoneEntry> Bones = new List<BoneEntry>();

        // --- 材质 ---
        public Dictionary<string, MaterialPayload> Materials = new Dictionary<string, MaterialPayload>();

        public int CoordCount { get { return FaceSliders != null ? FaceSliders.Length : 0; } }

        /// <summary>
        /// Fill in every collection that a snapshot written by an OLDER plugin version does not
        /// have, and that this version dereferences unconditionally.
        ///
        /// WHY THIS IS NECESSARY (learned the hard way, 2026-10-27):
        /// MessagePack's contractless resolver does **not** run field initializers when a member
        /// is absent from the payload — the field simply stays at its CLR default, i.e. NULL.
        /// Adding `public Dictionary<string,int> FaceInts = new Dictionary<...>();` therefore does
        /// NOT protect old snapshots: reading one gives FaceInts == null, and the first
        /// `foreach (var kv in snap.FaceInts)` throws NullReferenceException.
        ///
        /// Observed symptom: applying any of the 23 pre-2026-10-27 snapshots logged
        /// "apply failed: Object reference not set to an instance of an object" and wrote 0 items
        /// (the exception fired in the colour block of Apply, before anything was counted).
        ///
        /// Call this on EVERY snapshot that comes off disk. It also makes the next save write
        /// empty maps instead of nil, so the file becomes self-healing.
        /// </summary>
        internal void EnsureCollections()
        {
            if (object.ReferenceEquals(BodyColors, null)) BodyColors = new Dictionary<string, float[]>();
            if (object.ReferenceEquals(FaceColors, null)) FaceColors = new Dictionary<string, float[]>();
            if (object.ReferenceEquals(Ints, null)) Ints = new Dictionary<string, int>();
            if (object.ReferenceEquals(Floats, null)) Floats = new Dictionary<string, float>();
            if (object.ReferenceEquals(IntArrays, null)) IntArrays = new Dictionary<string, int[]>();
            if (object.ReferenceEquals(ColorArrays, null)) ColorArrays = new Dictionary<string, float[][]>();
            if (object.ReferenceEquals(Bools, null)) Bools = new Dictionary<string, bool>();
            if (object.ReferenceEquals(FaceInts, null)) FaceInts = new Dictionary<string, int>();
            if (object.ReferenceEquals(ListNames, null)) ListNames = new Dictionary<string, string>();
            if (object.ReferenceEquals(ListCats, null)) ListCats = new Dictionary<string, int>();
            if (object.ReferenceEquals(ListRanks, null)) ListRanks = new Dictionary<string, int>();
            if (object.ReferenceEquals(ListGuids, null)) ListGuids = new Dictionary<string, string>();
            if (object.ReferenceEquals(ListSlots, null)) ListSlots = new Dictionary<string, int>();
            if (object.ReferenceEquals(FaceFloats, null)) FaceFloats = new Dictionary<string, float>();
            if (object.ReferenceEquals(FaceBools, null)) FaceBools = new Dictionary<string, bool>();
            if (object.ReferenceEquals(FaceLayout, null)) FaceLayout = new Dictionary<string, float[]>();
            if (object.ReferenceEquals(FaceFlags, null)) FaceFlags = new Dictionary<string, bool>();
            if (object.ReferenceEquals(MakeupInts, null)) MakeupInts = new Dictionary<string, int>();
            if (object.ReferenceEquals(MakeupColors, null)) MakeupColors = new Dictionary<string, float[]>();
            if (object.ReferenceEquals(MakeupIntArrays, null)) MakeupIntArrays = new Dictionary<string, int[]>();
            if (object.ReferenceEquals(MakeupColorArrays, null)) MakeupColorArrays = new Dictionary<string, float[][]>();
            if (object.ReferenceEquals(MakeupLayouts, null)) MakeupLayouts = new Dictionary<string, float[][]>();            if (object.ReferenceEquals(Vector4Arrays, null)) Vector4Arrays = new Dictionary<string, float[][]>();
            if (object.ReferenceEquals(Materials, null)) Materials = new Dictionary<string, MaterialPayload>();
            if (object.ReferenceEquals(Bones, null)) Bones = new List<BoneEntry>();

            // Values inside the dictionaries can be null too (a half-written entry from an
            // interrupted save). Drop them rather than dereference them in the apply loops.
            DropNullValues(BodyColors);
            DropNullValues(FaceColors);
            DropNullValues(IntArrays);
            DropNullValues(ColorArrays);
            DropNullValues(FaceLayout);
            DropNullValues(Vector4Arrays);
            DropNullValues(MakeupColors);
            DropNullValues(MakeupIntArrays);
            DropNullValues(MakeupColorArrays);
            DropNullValues(MakeupLayouts);
            DropNullValues(Materials);
            for (int i = Bones.Count - 1; i >= 0; i--)
                if (object.ReferenceEquals(Bones[i], null)) Bones.RemoveAt(i);

            // BoneEntry.PerCoordinate (2026-10-30): absent on every snapshot written before this
            // version, which MessagePack reports as null — exactly the legacy marker the apply path
            // keys on. Do NOT synthesize slots here: a synthesized 7-slot array would claim the
            // snapshot knows all seven outfits when it only ever read coordinate 0. Trim a null
            // tail instead so a half-written array cannot make Coverage() over-report.
            for (int i = 0; i < Bones.Count; i++)
            {
                BoneEntry b = Bones[i];
                if (ReferenceEquals(b.PerCoordinate, null) || b.PerCoordinate.Length == 0) { b.PerCoordinate = null; continue; }
                int last = -1;
                for (int s = 0; s < b.PerCoordinate.Length; s++)
                    if (!ReferenceEquals(b.PerCoordinate[s], null)) last = s;
                if (last < 0) { b.PerCoordinate = null; continue; }
                if (last != b.PerCoordinate.Length - 1)
                {
                    var trimmed = new BoneCoordValue[last + 1];
                    Array.Copy(b.PerCoordinate, trimmed, trimmed.Length);
                    b.PerCoordinate = trimmed;
                }
                // The flat mirror fields must agree with slot 0 even for a file written by a
                // version that only filled PerCoordinate.
                if (ReferenceEquals(b.PerCoordinate[0], null)) BoneEntryOps.MirrorFirstSlot(b);
            }
        }

        private static void DropNullValues<TV>(Dictionary<string, TV> d) where TV : class
        {
            if (object.ReferenceEquals(d, null) || d.Count == 0) return;
            List<string> dead = null;
            foreach (KeyValuePair<string, TV> kv in d)
                if (object.ReferenceEquals(kv.Value, null))
                {
                    if (ReferenceEquals(dead, null)) dead = new List<string>();
                    dead.Add(kv.Key);
                }
            if (ReferenceEquals(dead, null)) return;
            for (int i = 0; i < dead.Count; i++) d.Remove(dead[i]);
        }
    }

    // ==================================================================
    // apply scope (ported from Body Data Clipboard Pro's per-category toggles)
    // ==================================================================

    /// <summary>
    /// Per-category filter for the colour group, the capability Body Data Clipboard Pro exposed
    /// to MCP (`body/apply`'s `categories` argument: body / face / skin / body_colors /
    /// face_colors). All three buckets default to ON, so a plain apply is unchanged.
    ///
    /// The MCP bridge sets this before calling Apply() and clears it afterwards; it is process
    /// state, not snapshot state, deliberately — a snapshot must not remember how it was applied.
    /// </summary>
    public static class ApplyScope
    {
        /// <summary>Shape sliders (face / body / bust) and bust physics. The legacy Body Data
        /// plugin only ever touched these; the legacy ABMX plugin only ever touched bones —
        /// these two switches let a bridge reproduce either scope exactly.</summary>
        public static bool Sliders = true;

        /// <summary>ABMX bone modifiers (clear + apply).</summary>
        public static bool Bones = true;

        /// <summary>Skin detail: ids (skin/detail/nip/underhair/sunburn/typeBone/paint), gloss
        /// powers, areola size, draw-add-line and the paint colour array.</summary>
        public static bool SkinDetail = true;

        /// <summary>The six body colours on ChaFileBody.</summary>
        public static bool BodyColors = true;

        /// <summary>The seven face colours on ChaFileFace.</summary>
        public static bool FaceColors = true;

        /// <summary>妆容 (2026-12-27): ホクロ + 化粧 (baseMakeup). Separate from the colour buckets
        /// because makeup colours are their own group now.</summary>
        public static bool Makeup = true;

        /// <summary>Set the three colour buckets from MCP-style category names. Recognised names:
        /// "skin", "body_colors", "face_colors" (and "makeup" for the 妆容 group). A null/empty
        /// list means "all" (the default), matching the old plugin's behaviour of leaving every
        /// toggle at its default.</summary>
        public static void SetCategories(System.Collections.Generic.List<string> categories)
        {
            if (object.ReferenceEquals(categories, null) || categories.Count == 0)
            {
                SkinDetail = BodyColors = FaceColors = Makeup = true;
                return;
            }
            SkinDetail = categories.Contains("skin");
            BodyColors = categories.Contains("body_colors");
            FaceColors = categories.Contains("face_colors");
            Makeup = categories.Contains("makeup");
        }

        /// <summary>Restore the default (everything on).</summary>
        public static void Reset()
        {
            Sliders = Bones = SkinDetail = BodyColors = FaceColors = Makeup = true;
        }
    }

    /// <summary>
    /// Per-category filter for bone APPLY/CLEAR, the capability KKABMX Bone Clipboard Pro
    /// exposed to MCP (`bones/apply`'s `categories` argument: head / mouth / arms / breast /
    /// spine / waist / legs / acc / global / genital, plus its four attribute switches).
    ///
    /// All categories default to ON, so a plain apply is unchanged. Capture is deliberately NOT
    /// filtered: a snapshot must describe the character, not how the caller happened to apply it
    /// (a partially-captured snapshot is the data-loss shape this file already fought once).
    /// </summary>
    public static class BoneScope
    {
        /// <summary>Category name -> enabled. Keys mirror the MCP enum so the bridge can pass
        /// its `categories` argument straight through. Missing key means ON.</summary>
        private static readonly Dictionary<string, bool> Off = new Dictionary<string, bool>();

        /// <summary>Attribute switches (ported from the plugin's _fScale/_fPos/_fRot/_fLen/_fFullApply).</summary>
        public static bool Scale = true;
        public static bool Position = true;
        public static bool Rotation = true;
        public static bool Length = true;

        /// <summary>Set from MCP-style category names. Null/empty = everything on (the default,
        /// matching the old plugin's "leave every toggle at its default").</summary>
        public static void SetCategories(List<string> categories)
        {
            Off.Clear();
            if (object.ReferenceEquals(categories, null) || categories.Count == 0) return;
            // Record what was asked for; anything not listed is off.
            string[] all = { "head", "mouth", "arms", "breast", "spine", "waist", "legs", "acc", "global", "genital" };
            for (int i = 0; i < all.Length; i++)
                if (!categories.Contains(all[i])) Off[all[i]] = true;
        }

        /// <summary>Restore the default (everything on).</summary>
        public static void Reset()
        {
            Off.Clear();
            Scale = Position = Rotation = Length = true;
        }

        private static bool On(string category)
        {
            return !Off.ContainsKey(category);
        }

        /// <summary>
        /// Fine-grained bone admission, ported predicate-for-predicate from the old plugin's
        /// CheckMapping so the two agree on every bone name (that table was the whole reason the
        /// old plugin's filtering was worth keeping — this is its machine-checked copy).
        /// </summary>
        internal static bool Accepts(string name, int location)
        {
            if (Off.Count == 0) return true;   // fast path: nothing filtered

            string low = (name ?? "").ToLower();

            // ---- mouth: must be tested BEFORE the head family, which also matches some of these ----
            // Kept byte-for-byte compatible with the ported CheckMapping table plus the 2026-10-08
            // split: "tang" moved here (it is the tongue bone), "tooth"/"canine" stayed with head.
            if (On("mouth")
                && (low.Contains("mouth") || low.Contains("lip") || low.Contains("gag_") || low.Contains("tang")))
                return true;

            // ---- head family ----
            if (On("head"))
            {
                if (low.Contains("neck")) return true;
                if (low == "cf_j_head" || low == "cf_s_head" || low.Contains("faceup")
                    || low.Contains("facelow") || low.Contains("faceroot")) return true;
                if (low.Contains("facebase") || low.Contains("mayu")
                    || low.Contains("megane") || low.Contains("hitomi") || low.Contains("eyeline")
                    || low.Contains("mayuge") || low.Contains("noseline")) return true;
                if ((low.Contains("eye") && !low.Contains("eyeline") && !low.Contains("noseline"))
                    || low.Contains("ohitomi")) return true;
                if (low.Contains("nose")) return true;
                if (low.Contains("ear")) return true;
                if (low.Contains("chin") || low.Contains("cheek") || low.Contains("ago")) return true;
                // The old head group also owned these; they were never part of the MCP "head"
                // category, so keeping them here preserves that contract.
                if (low.Contains("canine") || low.Contains("tooth") || low.Contains("namida") || low.Contains("pv_")) return true;
            }

            // ---- arms (elbow/shoulder/wrist/fingers) ----
            if (On("arms"))
            {
                if (low.Contains("elbo") || low.Contains("forearm")) return true;
                if (low.Contains("shoulder") && !low.Contains("kk_shoulder")) return true;
                if (low.Contains("arm") && !low.Contains("forearm")) return true;
                if (low.Contains("wrist")) return true;
                if (low.Contains("hand") || low.Contains("thumb") || low.Contains("index")) return true;
                if (low.Contains("middle") || low.Contains("ring") || low.Contains("little")) return true;
            }

            // ---- breast ----
            if (On("breast") && (low.Contains("bust") || low.Contains("bnip"))) return true;

            // ---- spine / waist ----
            if (On("spine") && (low.Contains("spine") || low.Contains("back"))) return true;
            if (On("waist"))
            {
                if (low.Contains("waist")) return true;
                if (low.Contains("hip") || low.Contains("kokan")) return true;
                if (low.Contains("siri")) return true;
            }

            // ---- legs ----
            if (On("legs"))
            {
                if (low.Contains("thigh")) return true;
                if (low.Contains("knee")) return true;
                if (low.Contains("leg") && !low.Contains("thigh")) return true;
                if (low.Contains("foot") || low.Contains("heel") || low.Contains("ankle")) return true;
                if (low.Contains("toe")) return true;
            }

            // ---- accessory-mounted / skin / hair ----
            if (On("acc"))
            {
                if (low.Contains("hair")) return true;
                if (low.Contains("_sk_") || low.Contains("ca_") || low.Contains("ao_") || location >= 10) return true;
                if (low.Contains("canine") || low.Contains("tooth") || low.Contains("namida") || low.Contains("pv_")) return true;
                if (low.Contains("kk_shoulder")) return true;
            }

            // ---- global ----
            if (On("global"))
            {
                if (low.Contains("root") || low.Contains("bodytop") || low.Contains("body_bone") || low.Contains("ik_hip")) return true;
                if (low.Contains("height")) return true;
            }

            // ---- genital ----
            if (On("genital") && (low.Contains("vagina") || low.Contains("ana") || low.Contains("dan") || low.Contains("pee")))
                return true;

            return false;
        }
    }

    // ==================================================================
    // persistence
    // ==================================================================

    /// <summary>
    /// Snapshot list stored as MessagePack.
    ///
    /// The game's default resolver is StandardResolver, which cannot build formatters for
    /// Assembly-CSharp types and throws FormatterNotRegisteredException; the exception would be
    /// swallowed by our try/catch and the data silently never saved. Everything therefore goes
    /// through ContractlessStandardResolver explicitly (the same fix ExtensibleSaveFormat uses).
    ///
    /// Save() REFUSES to write before the store has been loaded: the in-memory list is only
    /// authoritative after a read, and writing an empty list over the file would destroy every
    /// saved snapshot. That failure mode was hit for real in the sibling plugin.
    /// </summary>
    internal static class UnifiedStore
    {
        private const int FormatVersion = 1;

        internal static readonly List<UnifiedSnapshot> Snapshots = new List<UnifiedSnapshot>();

        /// <summary>
        /// **尝试标记**：EnsureLoaded 已跑过（无论成败）。重置为 false 可强制重读（SelfTest
        /// 用反射重置它来模拟"新进程"—— V6 自测验收发现我一度把它改名为私有字段，
        /// 导致重置失效、重读被挡；这里恢复原名与语义）。**可写性看 ReadOk，不看本字段。**
        /// </summary>
        internal static bool Loaded;

        /// <summary>
        /// 文件处于"可安全整体重写"的状态。损坏 / 未来版本 / 读失败 → false → Save() 一律拒绝
        /// （V5 审计 S2：旧实现先置 Loaded=true 再读，任何读失败都会让下一次保存用空列表覆盖原文件）。
        /// </summary>
        internal static bool ReadOk;

        /// <summary>会话内是否隔离过损坏文件 —— 隔离后即使主文件"消失"也不得以空库重新开写。</summary>
        private static bool _corruptSeenThisSession;

        /// <summary>解析失败的条目数（&gt;0 → 本会话只读。V6 §二 保守策略）。</summary>
        internal static int BrokenEntries;

        /// <summary>给 UI / 桥显示的状态短语。</summary>
        internal static string StatusNote = "ok";

        internal static bool RecoveredFromBackup;


        internal static string FilePath
        {
            get { return Path.Combine(Path.Combine(Paths.GameRootPath, "UserData"), Path.Combine("UnifiedClipboard", "clipboard.bin")); }
        }

        internal static string BackupPath { get { return FilePath + ".bak"; } }
        internal static string TempPath { get { return FilePath + ".tmp"; } }
        private static string Stamp() { return DateTime.Now.ToString("yyyyMMdd-HHmmss"); }

        internal static string StatusLine()
        {
            return StatusNote + (RecoveredFromBackup ? " [recovered]" : "");
        }

        /// <summary>
        /// 加载快照库。V6 §二 存档安全协议：
        ///   * 只有**读成功**后才置 Loaded/ReadOk；读失败 → 只读会话（拒绝一切 Save），绝不覆盖。
        ///   * 整文件不可读 → 把原文件**隔离**（重命名 .corrupt-时间戳，保留原始字节），
        ///     再尝试 .bak：**必须通过完整解析验证**才允许恢复；无有效备份则停止自动恢复。
        ///   * 部分条目损坏 → 隔离原文件 + 本会话只读（保存会丢弃损坏条目，保守拒绝）。
        ///   * 未来版本格式 → 不隔离（文件本身有效，只是本版不认识）、只读、拒绝写入。
        /// </summary>
        internal static void EnsureLoaded()
        {
            if (Loaded) return;
            Loaded = true;
            Snapshots.Clear();
            string path = FilePath;
            try
            {
                TryDelete(TempPath);   // 上次中断留下的临时文件：未完成写入的残留，主文件才是权威

                if (!File.Exists(path))
                {
                    // 主文件缺失。**若本会话隔离过损坏文件**，绝不能把"缺失"当"新库"（那是
                    // 隔离后重试的假象）；此时只允许从验证过的 .bak 恢复，否则保持只读。
                    List<UnifiedSnapshot> bak; int badBak;
                    if (File.Exists(BackupPath) && TryReadStoreFile(BackupPath, out bak, out badBak)
                        && badBak == 0 && bak.Count > 0)
                    {
                        Snapshots.AddRange(bak);
                        RecoveredFromBackup = true;
                        StatusNote = "recovered-from-backup(" + Snapshots.Count + ")";
                        UnifiedClipboardPlugin.LogWarning("[Unified] clipboard.bin missing; recovered "
                            + Snapshots.Count + " snapshot(s) from verified .bak (written to main on next save)");
                        ReadOk = true;
                    }
                    else if (_corruptSeenThisSession)
                    {
                        StatusNote = "readonly(corrupt isolated earlier, no valid backup)";
                        ReadOk = false;
                        UnifiedClipboardPlugin.LogWarning("[Unified] main file was isolated as corrupt this session "
                            + "and no valid .bak exists — staying READ-ONLY (will not start an empty library over it)");
                    }
                    else
                    {
                        StatusNote = "ok(new)";
                        ReadOk = true;
                    }
                    return;
                }

                List<UnifiedSnapshot> loaded; int broken;
                if (!TryReadStoreFile(path, out loaded, out broken))
                {
                    // 整个文件不可读（截断 / 帧结构坏 / IO 错 / 未来版本）→ 禁止覆盖 → 隔离，再试 .bak。
                    string corrupt = path + ".corrupt-" + Stamp();
                    bool isolated = TryMove(path, corrupt);
                    if (isolated) _corruptSeenThisSession = true;
                    UnifiedClipboardPlugin.LogWarning("[Unified] clipboard.bin unreadable; isolated to "
                        + corrupt + (isolated ? "" : " (ISOLATION FAILED — file left in place)"));
                    List<UnifiedSnapshot> bak; int badBak;
                    if (isolated && File.Exists(BackupPath) && TryReadStoreFile(BackupPath, out bak, out badBak)
                        && badBak == 0 && bak.Count > 0)
                    {
                        Snapshots.AddRange(bak);
                        RecoveredFromBackup = true;
                        StatusNote = "recovered-from-backup(" + Snapshots.Count + ")";
                        UnifiedClipboardPlugin.LogWarning("[Unified] recovered " + Snapshots.Count
                            + " snapshot(s) from verified .bak; next save rewrites main");
                        ReadOk = true;
                    }
                    else
                    {
                        StatusNote = isolated ? "readonly(corrupt, no valid backup)"
                                              : "readonly(corrupt, isolation failed)";
                        ReadOk = false;
                        UnifiedClipboardPlugin.LogWarning("[Unified] store is READ-ONLY this session; nothing will be overwritten");
                    }
                    return;
                }

                if (broken > 0)
                {
                    // 部分损坏：隔离原文件（保留原始字节）+ 本会话只读。
                    // V6 §二：检测到损坏条目后，拒绝可能丢弃该条目的全量保存。
                    string corrupt = path + ".corrupt-" + Stamp();
                    bool isolated = TryMove(path, corrupt);
                    if (isolated) _corruptSeenThisSession = true;
                    Snapshots.AddRange(loaded);
                    BrokenEntries = broken;
                    ReadOk = false;
                    StatusNote = "readonly(" + broken + " broken, " + Snapshots.Count + " ok"
                        + (isolated ? ", isolated" : ", ISOLATION FAILED") + ")";
                    UnifiedClipboardPlugin.LogWarning("[Unified] " + broken + " snapshot(s) unreadable; original isolated to "
                        + corrupt + "; this session is READ-ONLY (saves refused) — nothing was overwritten");
                    return;
                }

                Snapshots.AddRange(loaded);
                ReadOk = true;
                StatusNote = "ok(" + Snapshots.Count + ")";
                UnifiedClipboardPlugin.LogInfo("[Unified] loaded " + Snapshots.Count + " snapshot(s)");
            }
            catch (Exception ex)
            {
                // 读异常：不覆盖、不隔离（无法确定文件当前状态）→ 只读会话。
                ReadOk = false;
                StatusNote = "readonly(load failed)";
                UnifiedClipboardPlugin.LogWarning("[Unified] clipboard load failed (store READ-ONLY this session, nothing overwritten): " + ex.Message);
            }
        }

        /// <summary>
        /// 读文件到内存列表。false = 文件级失败（不可读/未来版本/帧截断）；
        /// broken &gt; 0 = 文件可读但有 N 条解析失败（部分损坏）。
        /// </summary>
        internal static bool TryReadStoreFile(string path, out List<UnifiedSnapshot> snaps, out int broken)
        {
            snaps = new List<UnifiedSnapshot>();
            broken = 0;
            try
            {
                if (!File.Exists(path)) return false;
                byte[] bytes = File.ReadAllBytes(path);
                using (MemoryStream ms = new MemoryStream(bytes))
                using (BinaryReader r = new BinaryReader(ms))
                {
                    if (ms.Length < 8) { UnifiedClipboardPlugin.LogWarning("[Unified] file too short: " + path); return false; }
                    int ver = r.ReadInt32();
                    if (ver > FormatVersion)
                    {
                        UnifiedClipboardPlugin.LogWarning("[Unified] newer clipboard format v" + ver + " in " + path + " — refusing to touch it");
                        return false;
                    }
                    int count = r.ReadInt32();
                    for (int i = 0; i < count; i++)
                    {
                        if (ms.Position + 4 > ms.Length) { UnifiedClipboardPlugin.LogWarning("[Unified] frame " + i + " truncated (header): " + path); return false; }
                        int len = r.ReadInt32();
                        if (len < 0 || ms.Position + len > ms.Length)
                        {
                            UnifiedClipboardPlugin.LogWarning("[Unified] frame " + i + " truncated (payload): " + path);
                            return false;
                        }
                        byte[] payload = r.ReadBytes(len);
                        try
                        {
                            UnifiedSnapshot snap = MessagePackSerializer.Deserialize<UnifiedSnapshot>(payload, ContractlessStandardResolver.Instance);
                            // Older files lack fields this version iterates (see EnsureCollections).
                            if (!object.ReferenceEquals(snap, null)) { snap.EnsureCollections(); snaps.Add(snap); }
                            else broken++;
                        }
                        catch (Exception ex)
                        {
                            broken++;
                            UnifiedClipboardPlugin.LogWarning("[Unified] snapshot " + i + " could not be read: " + ex.Message);
                        }
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] read store file failed: " + path + " — " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 原子保存（V6 §二）：写 .tmp（Flush 落盘）→ 校验帧结构 → File.Replace 原子替换
        /// （旧主文件轮转为 .bak）。任何一步失败都保留原主文件与旧 .bak 不动。
        /// 只读状态（损坏/未来版本/读失败）下**拒绝写入**并返回 false。
        /// </summary>
        internal static bool Save()
        {
            if (!Loaded)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] Save() refused: store not loaded yet (call EnsureLoaded first)");
                return false;
            }
            if (!ReadOk)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] Save() refused: store state = " + StatusNote
                    + " — refusing to overwrite (corrupt/newer/unreadable content is preserved on disk)");
                return false;
            }
            string path = FilePath;
            string tmp = TempPath;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

                // 1) 全量写临时文件
                using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (BinaryWriter w = new BinaryWriter(fs))
                {
                    w.Write(FormatVersion);
                    w.Write(Snapshots.Count);
                    foreach (UnifiedSnapshot snap in Snapshots)
                    {
                        byte[] payload = MessagePackSerializer.Serialize<UnifiedSnapshot>(snap, ContractlessStandardResolver.Instance);
                        w.Write(payload.Length);
                        w.Write(payload);
                    }
                    w.Flush();
                    // 尽力把数据刷到物理磁盘（Mono 3.5 的 FileStream 没有 Flush(bool) 重载）
                    try
                    {
                        System.Reflection.MethodInfo flushToDisk = typeof(FileStream).GetMethod(
                            "Flush", new Type[] { typeof(bool) });
                        if (flushToDisk != null) flushToDisk.Invoke(fs, new object[] { true });
                    }
                    catch { }
                }

                // 2) 校验临时文件（帧结构 + 条数）——写坏/截断立即中止，原文件不动
                List<UnifiedSnapshot> verify; int badVerify;
                bool verifyOk = TryReadStoreFile(tmp, out verify, out badVerify);
                if (!verifyOk || badVerify != 0 || verify.Count != Snapshots.Count)
                {
                    UnifiedClipboardPlugin.LogWarning("[Unified] save ABORTED: temp verification failed (expected "
                        + Snapshots.Count + ", read " + verify.Count + ", broken " + badVerify + "); original file untouched");
                    TryDelete(tmp);
                    return false;
                }

                // 3) 原子替换；旧主文件进 .bak（File.Replace 同卷原子）。不支持时降级为"先备份再替换"。
                if (File.Exists(path))
                {
                    try
                    {
                        File.Replace(tmp, path, BackupPath);
                    }
                    catch (Exception exReplace)
                    {
                        UnifiedClipboardPlugin.LogWarning("[Unified] File.Replace unavailable (" + exReplace.Message + "), falling back to backup+move");
                        try { File.Copy(path, BackupPath, true); }
                        catch (Exception exBak) { UnifiedClipboardPlugin.LogWarning("[Unified] backup copy failed: " + exBak.Message); }
                        File.Delete(path);
                        File.Move(tmp, path);
                    }
                }
                else
                {
                    File.Move(tmp, path);
                }
                StatusNote = "ok(" + Snapshots.Count + ")";
                return true;
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] clipboard save failed (original file left intact): " + ex.Message);
                TryDelete(tmp);
                return false;
            }
        }

        // ── 带回滚的变更助手：保存失败时把内存列表恢复为磁盘状态，保证两者一致（V6 §二"保存失败必须向调用方返回失败"）──

        internal static bool AddAndSave(UnifiedSnapshot snap)
        {
            Snapshots.Add(snap);
            if (Save()) return true;
            try { Snapshots.RemoveAt(Snapshots.Count - 1); } catch { }
            return false;
        }

        internal static bool DeleteAtAndSave(int index, string expectedLabel = null)
        {
            if (index < 0 || index >= Snapshots.Count) return false;
            string actual = Snapshots[index].Label ?? "";
            if (expectedLabel != null && !string.Equals(actual, expectedLabel, StringComparison.Ordinal))
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] delete REFUSED: index " + index
                    + " label mismatch (expected '" + expectedLabel + "', found '" + actual + "')");
                return false;
            }
            UnifiedSnapshot removed = Snapshots[index];
            Snapshots.RemoveAt(index);
            if (Save())
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] snapshot DELETED: index " + index + " label '" + actual + "'");
                return true;
            }
            Snapshots.Insert(index, removed);
            return false;
        }

        internal static bool ClearAndSave()
        {
            List<UnifiedSnapshot> copy = new List<UnifiedSnapshot>(Snapshots);
            Snapshots.Clear();
            if (Save()) return true;
            Snapshots.AddRange(copy);
            return false;
        }

        /// <summary>
        /// Rename one snapshot and persist it.  Returns true only when the new label is on disk.
        ///
        /// The label doubles as this store's identity check (delete and the MCP bridge both use
        /// it), so a rename must be able to name the row it thinks it is renaming —
        /// `expectedLabel` is compared against what is in memory *now*.  A stale index is
        /// refused instead of silently renaming whatever moved into that slot.
        ///
        /// Failure restores the old label in memory, so memory and disk never disagree (same
        /// rule as AddAndSave/DeleteAtAndSave).
        /// </summary>
        internal static bool RenameAndSave(int index, string newLabel, string expectedLabel = null)
        {
            if (index < 0 || index >= Snapshots.Count) return false;
            UnifiedSnapshot snap = Snapshots[index];
            if (object.ReferenceEquals(snap, null)) return false;

            string oldLabel = snap.Label ?? "";
            if (expectedLabel != null && !string.Equals(oldLabel, expectedLabel, StringComparison.Ordinal))
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] rename REFUSED: index " + index
                    + " label mismatch (expected '" + expectedLabel + "', found '" + oldLabel + "')");
                return false;
            }

            string clean = SnapshotLabels.Normalize(newLabel);
            if (clean == null)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] rename REFUSED: empty label");
                return false;
            }
            if (string.Equals(clean, oldLabel, StringComparison.Ordinal)) return true;   // nothing to do

            snap.Label = clean;
            if (Save())
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] snapshot RENAMED: index " + index
                    + " '" + oldLabel + "' -> '" + clean + "'");
                return true;
            }
            snap.Label = oldLabel;
            return false;
        }

        /// <summary>
        /// 用一份新捕获覆盖第 index 条快照（2026-12-29，「覆盖保存」按钮）：行位置与名字保留，
        /// 内容（含 CapturedAt）换成新的。和改名/删除一样做身份回带 —— 标签不符（索引错位）就拒绝，
        /// 保存失败则把旧快照放回内存，保证内存与磁盘一致。
        /// </summary>
        internal static bool OverwriteAtAndSave(int index, UnifiedSnapshot fresh, string expectedLabel = null)
        {
            if (index < 0 || index >= Snapshots.Count || object.ReferenceEquals(fresh, null)) return false;
            UnifiedSnapshot old = Snapshots[index];
            if (object.ReferenceEquals(old, null)) return false;

            string oldLabel = old.Label ?? "";
            if (expectedLabel != null && !string.Equals(oldLabel, expectedLabel, StringComparison.Ordinal))
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] overwrite REFUSED: index " + index
                    + " label mismatch (expected '" + expectedLabel + "', found '" + oldLabel + "')");
                return false;
            }

            fresh.Label = oldLabel;   // 名字跟着这一行走
            Snapshots[index] = fresh;
            if (Save())
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] snapshot OVERWRITTEN: index " + index
                    + " label '" + oldLabel + "'");
                return true;
            }
            Snapshots[index] = old;
            return false;
        }

        private static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
        private static bool TryMove(string from, string to) { try { File.Move(from, to); return true; } catch { return false; } }
    }

    // ==================================================================
    // engine
    // ==================================================================

    /// <summary>Capture and apply. All game access happens through reflection-safe helpers.</summary>
    internal static class UnifiedEngine
    {
        // ---- index groups (verified against ChaFileDefine) ----
        internal static readonly int[] BustIndices = { 4, 5, 6, 7, 8, 9, 10, 11, 12, 13 };

        /// <summary>Body slider index 1 = 头大小 (head size). Its own option (头部大小) since
        /// 2026-10-27; it used to belong to the HEAD group, and before that to the body group —
        /// both of which made a head-shape or body-only apply resize the skull.</summary>
        internal const int HeadSizeIndex = 1;

        /// <summary>Body slider index 0 = 身高. Exposed for the window's live slider.</summary>
        internal const int HeightIndex = 0;

        /// <summary>Head size index for callers outside the engine (the live slider).</summary>
        internal const int HeadSizeIndexPublic = HeadSizeIndex;

        /// <summary>
        /// Write one body slider straight onto the character (the window's 身高 / 头部大小
        /// sliders).  Mirrors what the game's own slider does: store the value in
        /// <c>shapeValueBody</c>, then call <c>SetShapeBodyValue</c> so the body mesh rebuilds.
        /// No coordinate reload — this runs on every drag frame.
        /// </summary>
        internal static bool SetLiveBodySlider(ChaControl cha, int index, float value)
        {
            if (object.ReferenceEquals(cha, null) || object.ReferenceEquals(cha.chaFile, null)) return false;
            try
            {
                object body = Get(Get(cha.chaFile, "custom"), "body");
                float[] arr = Get(body, "shapeValueBody") as float[];
                if (!object.ReferenceEquals(arr, null) && index >= 0 && index < arr.Length)
                    arr[index] = value;
                return Call(cha, "SetShapeBodyValue", new object[] { index, value });
            }
            catch { return false; }
        }

        /// <summary>Read one body slider from the character. False when the field is missing.</summary>
        internal static bool ReadLiveBodySlider(ChaControl cha, int index, out float value)
        {
            value = 0.5f;
            if (object.ReferenceEquals(cha, null) || object.ReferenceEquals(cha.chaFile, null)) return false;
            try
            {
                object body = Get(Get(cha.chaFile, "custom"), "body");
                float[] arr = Get(body, "shapeValueBody") as float[];
                if (object.ReferenceEquals(arr, null) || index < 0 || index >= arr.Length) return false;
                value = arr[index];
                return true;
            }
            catch { return false; }
        }

        /// <summary>Face sliders 41..46 are the mouth (嘴巴上下/宽度/前后/上形状/下形状/嘴角),
        /// verified against slider_map.json. 47..51 are the ears and belong to 头部.
        /// Kept as aliases of FaceRanges so old call sites stay readable.</summary>
        internal const int MouthIndexLo = FaceRanges.MouthLo;
        internal const int MouthIndexHi = FaceRanges.MouthHi;

        /// <summary>Current capture format (see UnifiedSnapshot.CaptureVersion).</summary>
        internal const int CaptureVersionCurrent = 2;

        /// <summary>Body slider indices that make up the full body selection (everything except
        /// bust). Head size is a body slider (index 1) and has been its own option since
        /// 2026-10-27, so it is included here; <paramref name="includeHeadSize"/> false drops it
        /// for callers that write it separately.</summary>
        internal static int[] BodyIndices(bool includeHeadSize)
        {
            int parts = ClipOptions.BodyPartAll;
            if (!includeHeadSize) parts &= ~ClipOptions.BodyPartHeadSize;
            return SliderGroups.BodyPartsIndices(parts);
        }

        // body colour field names (verified against ChaFileBody)
        private static readonly string[] BodyColorFields =
        {
            "skinMainColor", "skinSubColor", "sunburnColor", "nipColor", "nailColor", "underhairColor"
        };

        // face colour field names (verified against ChaFileFace — skinColor does NOT exist there)
        // 2026-10-27 audit: hlDownColor was missing. ChaFileFace has BOTH hlUpColor and
        // hlDownColor; capturing only the upper highlight meant "restore head colours" changed
        // the eye highlight inconsistently.
        private static readonly string[] FaceColorFields =
        {
            "whiteBaseColor", "whiteSubColor", "eyebrowColor", "hlUpColor", "hlDownColor",
            "eyelineColor", "moleColor", "lipLineColor"
        };

        // skin detail: plain ints, floats and flag fields on ChaFileBody
        // The audit added the *Id fields that select the TEXTURE (eyebrowId / noseId /
        // eyelineUpId / eyelineDownId / moleId / lipLineId / whiteId / hlUpId / hlDownId /
        // headId) plus the scalars that position them: without them a restored character kept
        // the target's eyebrows / pupils / lip shape even though every colour matched.
        private static readonly string[] BodyIntFields =
        {
            "skinId", "detailId", "nipId", "underhairId", "sunburnId", "typeBone"
        };

        private static readonly string[] BodyFloatFields =
        {
            "skinGlossPower", "detailPower", "nipGlossPower", "nailGlossPower", "areolaSize"
        };

        private static readonly string[] BodyIntArrayFields = { "paintId", "paintLayoutId" };
        private static readonly string[] BodyBoolFields = { "drawAddLine" };
        private static readonly string BodyColorArrayField = "paintColor";

        // ---- face detail: captured by the 头部颜色 half (they live on ChaFileFace) ----
        // Ints select a texture id; floats position it.  Verified field-by-field against the
        // game assembly with the audit's FieldDump tool.
        private static readonly string[] FaceIntFields =
        {
            "headId", "skinId", "detailId", "eyebrowId", "noseId", "whiteId",
            "hlUpId", "hlDownId", "eyelineUpId", "eyelineDownId", "moleId", "lipLineId"
        };

        private static readonly string[] FaceFloatFields =
        {
            "detailPower", "cheekGlossPower", "pupilWidth", "pupilHeight",
            "pupilX", "pupilY", "hlUpY", "hlDownY", "eyelineUpWeight", "lipGlossPower"
        };

        private static readonly string[] FaceBoolFields = { "doubleTooth" };
        private static readonly string FaceLayoutField = "moleLayout";
        private static readonly string FacePupilSameField = "isPupilSameSetting";

        // ---- 妆容 (baseMakeup = ChaFileMakeup, 2026-12-27) ----
        // 化粧 tab: eyeshadow / cheek / lip pick an id + colour; the two face-paint layers carry
        // an id, a colour and a Vector4 layout each.  Checked field-by-field against the game's
        // ChaFileMakeup (Assembly-CSharp).
        private static readonly string[] MakeupIntFields = { "eyeshadowId", "cheekId", "lipId" };
        private static readonly string[] MakeupColorFields = { "eyeshadowColor", "cheekColor", "lipColor" };
        private const string MakeupPaintIdField = "paintId";
        private const string MakeupPaintColorField = "paintColor";
        private const string MakeupPaintLayoutField = "paintLayout";

        /// <summary>Face keys that belong to 妆容, not 头部颜色: the ホクロ layer.
        /// moleLayout lives in FaceLayout, the other two in FaceColors / FaceInts.</summary>
        private const string MoleColorField = "moleColor";
        private static readonly string MoleIdField = "moleId";

        /// <summary>ChaFileBody.paintLayout — a Vector4[] carrying each paint layer's offset/scale.
        /// Missing from every snapshot before 2026-10-30.</summary>
        private static readonly string BodyPaintLayoutField = "paintLayout";

        // ==================================================================
        // capture
        // ==================================================================

        internal static UnifiedSnapshot Capture(ChaControl cha, ClipOptions opt)
        {
            UnifiedSnapshot snap = new UnifiedSnapshot();
            if (object.ReferenceEquals(cha, null) || object.ReferenceEquals(cha.chaFile, null)) return snap;

            opt = (opt ?? new ClipOptions()).Normalized();
            snap.Captured = opt.Clone();
            snap.CaptureVersion = CaptureVersionCurrent;

            // 2026-11-14: capture honours the data types as well. A bone-only capture must not
            // drag the slider arrays along (the whole point is a snapshot that carries just bones,
            // the way the old ABMX plugin did); the UI's own Backup button still uses
            // ClipOptions.AllContent(), so a normal backup stays complete.
            bool wantSliders = opt.WantsSliders();
            bool wantBones = opt.WantsBones();

            string name = null;
            try { if (!object.ReferenceEquals(cha.chaFile.parameter, null)) name = cha.chaFile.parameter.fullname; }
            catch { }
            snap.Label = SnapshotLabels.Auto(name, DateTime.Now);
            snap.CapturedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

            int skipped = 0;

            try
            {
                object custom = Get(cha.chaFile, "custom");
                object body = Get(custom, "body");
                object face = Get(custom, "face");

                // --- head: face sliders ---
                // Both Head and Mouth read the same array (the mouth is a sub-range of it); the
                // stored array is always complete and the groups only decide what is reset/written.
                if (wantSliders && (opt.Head || opt.Mouth))
                {
                    float[] faceVals = Get(face, "shapeValueFace") as float[];
                    if (!object.ReferenceEquals(faceVals, null))
                    {
                        snap.FaceSliders = (float[])faceVals.Clone();
                        snap.HasFaceSliders = true;
                    }
                    else skipped++;
                }

                // --- 头部大小 (body slider 1 — a head property that lives in the body array) ---
                // Its own option since 2026-10-27; the head group no longer carries it, so a
                // head-shape restore cannot resize the skull by accident and vice versa.
                if (wantSliders && (opt.BodyParts & ClipOptions.BodyPartHeadSize) != 0)
                {
                    float[] bodyValsForHead = Get(body, "shapeValueBody") as float[];
                    if (!object.ReferenceEquals(bodyValsForHead, null) && bodyValsForHead.Length > HeadSizeIndex)
                    {
                        snap.HeadSize = bodyValsForHead[HeadSizeIndex];
                        snap.HasHeadSize = true;
                    }
                    else skipped++;
                }

                // --- body + bust: body sliders and physics ---
                if (wantSliders && (opt.BodyParts != 0 || opt.Bust))
                {
                    float[] bodyVals = Get(body, "shapeValueBody") as float[];
                    if (!object.ReferenceEquals(bodyVals, null))
                    {
                        // head_size is owned by the head group now: write the neutral default into
                        // this snapshot's copy so a later Apply (which skips that index) and a
                        // Compare (which skips it too) can never disagree with what the head group
                        // actually restored. The real value is in snap.HeadSize.
                        snap.BodySliders = (float[])bodyVals.Clone();
                        if (snap.BodySliders.Length > HeadSizeIndex) snap.BodySliders[HeadSizeIndex] = 0.5f;
                        snap.HasBodySliders = true;
                    }
                    else skipped++;
                }
                if (wantSliders && opt.Bust)
                {
                    object soft = Get(body, "bustSoftness");
                    object weight = Get(body, "bustWeight");
                    if (!object.ReferenceEquals(soft, null) && !object.ReferenceEquals(weight, null))
                    {
                        snap.BustSoftness = ToFloat(soft);
                        snap.BustWeight = ToFloat(weight);
                        snap.HasBustPhysics = true;
                    }
                    else skipped++;
                }

                // --- colours: 头部颜色 (face) / 身体颜色 (body + skin detail) ---
                // The fields a part does not own are simply not read; the apply path only resets
                // what the snapshot holds, so a partial colour snapshot can never blank the rest.
                int colorParts = wantSliders ? opt.ColorParts : 0;
                bool colorHead = (colorParts & ClipOptions.ColorPartHead) != 0;
                bool colorBody = (colorParts & ClipOptions.ColorPartBody) != 0;

                if (colorBody)
                {
                    for (int i = 0; i < BodyColorFields.Length; i++)
                    {
                        float[] rgba = ReadColor(body, BodyColorFields[i]);
                        if (ReferenceEquals(rgba, null)) { skipped++; continue; }
                        snap.BodyColors[BodyColorFields[i]] = rgba;
                    }
                    for (int i = 0; i < BodyIntFields.Length; i++)
                    {
                        object v = Get(body, BodyIntFields[i]);
                        if (object.ReferenceEquals(v, null)) { skipped++; continue; }
                        int iv = ToInt(v);
                        snap.Ints[BodyIntFields[i]] = iv;
                        ChaListIds.Remember(cha, snap, "body", BodyIntFields[i], iv);
                    }
                    for (int i = 0; i < BodyFloatFields.Length; i++)
                    {
                        object v = Get(body, BodyFloatFields[i]);
                        if (object.ReferenceEquals(v, null)) { skipped++; continue; }
                        snap.Floats[BodyFloatFields[i]] = ToFloat(v);
                    }
                    for (int i = 0; i < BodyIntArrayFields.Length; i++)
                    {
                        int[] arr = Get(body, BodyIntArrayFields[i]) as int[];
                        if (ReferenceEquals(arr, null)) { skipped++; continue; }
                        snap.IntArrays[BodyIntArrayFields[i]] = (int[])arr.Clone();
                    }
                    for (int i = 0; i < BodyBoolFields.Length; i++)
                    {
                        object v = Get(body, BodyBoolFields[i]);
                        if (object.ReferenceEquals(v, null)) { skipped++; continue; }
                        snap.Bools[BodyBoolFields[i]] = (bool)v;
                    }
                    float[][] paint = ReadColorArray(body, BodyColorArrayField);
                    if (!ReferenceEquals(paint, null)) snap.ColorArrays[BodyColorArrayField] = paint;
                    else skipped++;
                    // paintLayout (Vector4[]) — the per-layer placement of the paint. Absent from
                    // older snapshots; captured as 4 floats per layer.
                    float[][] paintLayout = ReadVector4Array(body, BodyPaintLayoutField);
                    if (!ReferenceEquals(paintLayout, null)) snap.Vector4Arrays[BodyPaintLayoutField] = paintLayout;
                    else skipped++;
                }

                if (colorHead)
                {
                    for (int i = 0; i < FaceColorFields.Length; i++)
                    {
                        float[] rgba = ReadColor(face, FaceColorFields[i]);
                        if (ReferenceEquals(rgba, null)) { skipped++; continue; }
                        snap.FaceColors[FaceColorFields[i]] = rgba;
                    }
                    // Texture ids / positions / flags that decide WHICH eyebrows, pupils and
                    // lip line are drawn.  Without these a "restore head colours" left the
                    // target's own eyebrow/pupil shapes in place (2026-10-27 audit).
                    for (int i = 0; i < FaceIntFields.Length; i++)
                    {
                        object v = Get(face, FaceIntFields[i]);
                        if (object.ReferenceEquals(v, null)) { skipped++; continue; }
                        int iv = ToInt(v);
                        snap.FaceInts[FaceIntFields[i]] = iv;
                        ChaListIds.Remember(cha, snap, "face", FaceIntFields[i], iv);
                    }
                    for (int i = 0; i < FaceFloatFields.Length; i++)
                    {
                        object v = Get(face, FaceFloatFields[i]);
                        if (object.ReferenceEquals(v, null)) { skipped++; continue; }
                        snap.FaceFloats[FaceFloatFields[i]] = ToFloat(v);
                    }
                    for (int i = 0; i < FaceBoolFields.Length; i++)
                    {
                        object v = Get(face, FaceBoolFields[i]);
                        if (object.ReferenceEquals(v, null)) { skipped++; continue; }
                        snap.FaceBools[FaceBoolFields[i]] = (bool)v;
                    }
                    float[] layout = ReadVector4(face, FaceLayoutField);
                    if (!ReferenceEquals(layout, null)) snap.FaceLayout[FaceLayoutField] = layout;
                    else skipped++;
                    // isPupilSameSetting (2026-10-30): decides whether both pupils use one setting.
                    // Absent from every older snapshot, so capture writes it only when readable.
                    object pupilSame = Get(face, FacePupilSameField);
                    if (!ReferenceEquals(pupilSame, null)) snap.FaceFlags[FacePupilSameField] = (bool)pupilSame;
                    else skipped++;
                }

                // --- 妆容 (2026-12-27): ホクロ (mole) + 化粧 (ChaFileFace.baseMakeup) ---
                // The mole keeps its old home (FaceInts / FaceColors / FaceLayout — what 头部颜色
                // has always written, so an older reader still finds it); the 妆容 group owns it
                // now instead of 头部颜色.  baseMakeup is new: ChaFileMakeup is the 化粧 tab.
                if (wantSliders && opt.Makeup)
                {
                    // 头部颜色 unticked → the mole was not read above, so read it here: "only
                    // 妆容" captures must still carry it.
                    if (!colorHead)
                    {
                        int moleId = ToInt(Get(face, MoleIdField));
                        snap.FaceInts[MoleIdField] = moleId;
                        ChaListIds.Remember(cha, snap, "face", MoleIdField, moleId);
                        float[] moleColor = ReadColor(face, MoleColorField);
                        if (!ReferenceEquals(moleColor, null)) snap.FaceColors[MoleColorField] = moleColor; else skipped++;
                        float[] moleLayout = ReadVector4(face, FaceLayoutField);
                        if (!ReferenceEquals(moleLayout, null)) snap.FaceLayout[FaceLayoutField] = moleLayout; else skipped++;
                    }

                    object makeup = Get(face, "baseMakeup");
                    if (object.ReferenceEquals(makeup, null)) skipped++;
                    else
                    {
                        for (int i = 0; i < MakeupIntFields.Length; i++)
                        {
                            object v = Get(makeup, MakeupIntFields[i]);
                            if (object.ReferenceEquals(v, null)) { skipped++; continue; }
                            int iv = ToInt(v);
                            snap.MakeupInts[MakeupIntFields[i]] = iv;
                            ChaListIds.Remember(cha, snap, "makeup", MakeupIntFields[i], iv);
                        }
                        for (int i = 0; i < MakeupColorFields.Length; i++)
                        {
                            float[] rgba = ReadColor(makeup, MakeupColorFields[i]);
                            if (ReferenceEquals(rgba, null)) { skipped++; continue; }
                            snap.MakeupColors[MakeupColorFields[i]] = rgba;
                        }
                        int[] paintId = Get(makeup, MakeupPaintIdField) as int[];
                        if (ReferenceEquals(paintId, null)) skipped++;
                        else
                        {
                            int[] copy = (int[])paintId.Clone();
                            snap.MakeupIntArrays[MakeupPaintIdField] = copy;
                            for (int k = 0; k < copy.Length; k++)
                                ChaListIds.Remember(cha, snap, "makeup", MakeupPaintIdField + k, copy[k]);
                        }
                        float[][] paintColor = ReadColorArray(makeup, MakeupPaintColorField);
                        if (ReferenceEquals(paintColor, null)) skipped++;
                        else snap.MakeupColorArrays[MakeupPaintColorField] = paintColor;
                        float[][] paintLayout = ReadVector4Array(makeup, MakeupPaintLayoutField);
                        if (ReferenceEquals(paintLayout, null)) skipped++;
                        else snap.MakeupLayouts[MakeupPaintLayoutField] = paintLayout;
                    }
                }

                // --- bones ---
                // Any shape group may carry bones; GroupAcceptsBone decides which ones.
                if (wantBones && (opt.Head || opt.BodyParts != 0 || opt.Bust || opt.Mouth))
                {
                    BoneController bc = GetBoneController(cha);
                    if (!object.ReferenceEquals(bc, null))
                    {
                        int boneSkipped;
                        snap.Bones = CaptureBones(bc, opt, out boneSkipped);
                        skipped += boneSkipped;
                    }
                    else
                    {
                        // KKABMX not installed: head/body/bust sliders still work, bones are skipped
                        skipped += 3;
                    }
                }

                // --- materials: 主要材质 / 脸部材质 / 其他材质 ---
                int materialParts = opt.MaterialParts;
                if (materialParts != 0)
                {
                    if (MaterialSupport.Available)
                    {
                        List<string> missing;
                        snap.Materials = MaterialSupport.CaptureMaterials(cha, materialParts, out missing);
                        skipped += ReferenceEquals(missing, null) ? 0 : missing.Count;
                        if (!ReferenceEquals(missing, null) && missing.Count > 0)
                            UnifiedClipboardPlugin.Detail("[Unified] 材质未找到/无编辑数据，已跳过: " + string.Join(",", missing.ToArray()));
                    }
                    else
                    {
                        skipped += MaterialGroups.ExpectedCount(materialParts);
                    }
                }
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] capture failed: " + ex.Message);
            }

            string allWhite = AllWhiteBodyColorNote(snap);
            if (!ReferenceEquals(allWhite, null))
                UnifiedClipboardPlugin.LogWarning("[Unified] 捕获告警: " + allWhite);

            UnifiedClipboardPlugin.LogInfo(string.Format("[Unified] 捕获完成 [{0}]: {1}，跳过 {2} 项{3}",
                snap.Captured.Describe(), DescribeCapture(snap), skipped,
                ReferenceEquals(allWhite, null) ? "" : " —— " + allWhite));
            return snap;
        }

        /// <summary>
        /// Is this snapshot's body colour group suspiciously all-white?
        ///
        /// Six colours that are ALL exactly (1,1,1,1) is not a skin anyone paints by hand — every
        /// real character in the user's store has at least one non-white channel (measured over
        /// 2479 cards: 1916 non-white, and the only all-white ones were the corrupted exports).
        /// The shape is precisely what the removed colour reset wrote, so seeing it at capture
        /// time means the character itself was already carrying destroyed colours.
        ///
        /// Returns null when fine, else a user-facing sentence. Warning only — never refuses the
        /// capture: a snapshot must record what the character actually has.
        /// </summary>
        private static string AllWhiteBodyColorNote(UnifiedSnapshot s)
        {
            if (ReferenceEquals(s, null) || s.BodyColors.Count < BodyColorFields.Length) return null;
            for (int i = 0; i < BodyColorFields.Length; i++)
            {
                float[] c;
                if (!s.BodyColors.TryGetValue(BodyColorFields[i], out c)) return null;
                if (ReferenceEquals(c, null) || c.Length < 4) return null;
                for (int k = 0; k < 4; k++)
                    if (Math.Abs(c[k] - 1f) > 1e-6f) return null;
            }
            return Loc.T("身体颜色 6 项全部为纯白 (1,1,1,1)，疑似已被破坏。"
                     + "若角色本身不是纯白皮肤，请勿用这条快照恢复（见 AICreator/reviews/颜色丢失BUG分析.md）",
                         "all six body colors are pure white (1,1,1,1) — the snapshot looks damaged. "
                     + "If the character is not actually pure-white skinned, do not restore from this entry "
                     + "(see AICreator/reviews/颜色丢失BUG分析.md)");
        }

        private static string DescribeCapture(UnifiedSnapshot s)
        {
            var parts = new List<string>();
            if (s.HasFaceSliders) parts.Add("脸部滑块" + s.FaceSliders.Length);
            if (s.HasHeadSize) parts.Add("头大小" + s.HeadSize.ToString("F3"));
            if (s.HasBodySliders) parts.Add("身体滑块" + s.BodySliders.Length);
            if (s.HasBustPhysics) parts.Add("胸部物理");
            if (s.FaceColors.Count > 0)
                parts.Add("头部颜色" + s.FaceColors.Count + "+贴图" + (s.FaceInts.Count
                    + s.FaceFloats.Count + s.FaceBools.Count + s.FaceLayout.Count + s.FaceFlags.Count));
            if (s.BodyColors.Count > 0) parts.Add("身体颜色" + s.BodyColors.Count);
            if (s.MakeupInts.Count + s.MakeupColors.Count + s.MakeupIntArrays.Count
                + s.MakeupColorArrays.Count + s.MakeupLayouts.Count > 0)
                parts.Add("妆容" + (s.MakeupInts.Count + s.MakeupColors.Count + s.MakeupIntArrays.Count
                    + s.MakeupColorArrays.Count + s.MakeupLayouts.Count));
            if (s.Ints.Count + s.Floats.Count + s.IntArrays.Count + s.Bools.Count
                + s.ColorArrays.Count + s.Vector4Arrays.Count > 0)
                parts.Add("皮肤细节" + (s.Ints.Count + s.Floats.Count + s.IntArrays.Count
                    + s.Bools.Count + s.ColorArrays.Count + s.Vector4Arrays.Count));
            // 骨骼 N (覆盖 M 套坐标) — the second number is what makes a partial capture visible:
            // a snapshot with bones but coverage 1 is a legacy/pre-fix capture that knows only
            // coordinate 0, and applying it cannot restore the other outfits' bone edits.
            int slots = 0;
            for (int i = 0; i < s.Bones.Count; i++) if (BoneEntryOps.Coverage(s.Bones[i]) > slots) slots = BoneEntryOps.Coverage(s.Bones[i]);
            parts.Add("骨骼" + s.Bones.Count + (slots > 0 ? "(覆盖" + slots + "套服装)" : ""));
            parts.Add("材质" + s.Materials.Count + "(" + MaterialGroups.Describe(
                (ReferenceEquals(s.Captured, null) ? MaterialGroups.PartAll : s.Captured.EffectiveMaterialParts())) + ")");
            return string.Join(" ", parts.ToArray());
        }

        private static List<BoneEntry> CaptureBones(BoneController bc, ClipOptions opt, out int skipped)
        {
            var list = new List<BoneEntry>();
            skipped = 0;
            try
            {
                foreach (BoneModifier mod in bc.GetAllModifiers())
                {
                    if (object.ReferenceEquals(mod, null)) continue;

                    int loc = (int)mod.BoneLocation;
                    if (!GroupAcceptsBone(mod.BoneName, loc, opt)) continue;

                    // ALL outfit coordinates, not just School01 (2026-10-30).
                    // Capture used to read GetModifier(School01) only, so six of seven outfit
                    // slots were dropped; combined with the old RemoveModifier-based clear this
                    // collapsed every outfit to whatever coordinate 0 held. The skip test moved
                    // here because mod.IsEmpty() checks the whole modifier while this must decide
                    // per snapshot: an entry whose every captured slot is default carries nothing.
                    BoneCoordCopy.Slot[] slots = null;
                    try { slots = BoneCoordCopy.Capture(mod); }
                    catch (Exception ex)
                    {
                        UnifiedClipboardPlugin.Detail("[Unified] bone capture skipped " + mod.BoneName + ": " + ex.Message);
                    }
                    if (object.ReferenceEquals(slots, null) || slots.Length == 0) { skipped++; continue; }
                    if (!BoneCoordCopy.HasAnyData(slots)) { skipped++; continue; }

                    var e = new BoneEntry();
                    e.Name = mod.BoneName;
                    e.Location = loc;
                    e.PerCoordinate = new BoneCoordValue[slots.Length];
                    for (int i = 0; i < slots.Length; i++)
                    {
                        BoneCoordCopy.Slot s = slots[i];
                        if (object.ReferenceEquals(s, null)) { e.PerCoordinate[i] = null; continue; }
                        var v = new BoneCoordValue();
                        v.ScaleX = s.ScaleX; v.ScaleY = s.ScaleY; v.ScaleZ = s.ScaleZ;
                        v.PosX = s.PosX; v.PosY = s.PosY; v.PosZ = s.PosZ;
                        v.RotX = s.RotX; v.RotY = s.RotY; v.RotZ = s.RotZ;
                        v.Length = s.Length;
                        e.PerCoordinate[i] = v;
                    }
                    BoneEntryOps.MirrorFirstSlot(e);
                    list.Add(e);
                }
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] bone capture failed: " + ex.Message);
            }
            return list;
        }

        /// <summary>True when the bone belongs to one of the selected groups.</summary>
        internal static bool GroupAcceptsBone(string boneName, int location, ClipOptions opt)
        {
            BoneGroup g = BoneRules.Classify(boneName);
            if (g == BoneGroup.Head) return opt.Head;
            if (g == BoneGroup.Bust) return opt.Bust;
            if (g == BoneGroup.Mouth) return opt.Mouth;
            // Body bones follow the four body parts (2026-10-25).  ClipOptions.EffectiveBodyParts
            // resolves legacy snapshots, whose BodyParts is absent and only BodySplit is set.
            int parts = opt.EffectiveBodyParts();
            if (parts == 0) return false;
            if (g == BoneGroup.Legs) return (parts & ClipOptions.BodyPartLegs) != 0;
            if (g == BoneGroup.WaistHip) return (parts & ClipOptions.BodyPartWaistHip) != 0;
            if (g == BoneGroup.Height) return (parts & ClipOptions.BodyPartHeight) != 0;
            // 其他 (2026-10-30): bones no rule matched. They used to fall through to 上半身,
            // which meant unticking 上半身 silently dropped modded bones. They now have their
            // own bit so the user can see and choose them.
            if (g == BoneGroup.Other) return (parts & ClipOptions.BodyPartOther) != 0;
            return (parts & ClipOptions.BodyPartUpperTorso) != 0;
        }


        // ==================================================================
        // apply
        // ==================================================================

        /// <summary>
        /// Log the skin-detail type ids a colour apply just wrote. Purely diagnostic.
        ///
        /// 「乳头类别显示未选择」turned out NOT to be a write bug: BBclip writes the snapshot's
        /// nipId verbatim, and 100103013 / 100102765 are legitimate mod ids that the user's cards
        /// have carried for weeks. What makes the Maker show 「未选择」 is the mod that owns the id
        /// not being loaded in the current session. Logging the ids makes that diagnosable without
        /// a live experiment next time.
        /// </summary>
        private static void LogSkinDetailIds(UnifiedSnapshot snap, object cha, bool colorBody)
        {
            if (!colorBody || !ApplyScope.SkinDetail) return;
            if (ReferenceEquals(snap, null) || snap.Ints.Count == 0) return;
            try
            {
                var parts = new List<string>();
                var modIds = new List<string>();
                for (int i = 0; i < BodyIntFields.Length; i++)
                {
                    int v;
                    if (!snap.Ints.TryGetValue(BodyIntFields[i], out v)) continue;
                    int resolved = ChaListIds.Resolve(cha, snap, "body", BodyIntFields[i], v);
                    parts.Add(BodyIntFields[i] + "=" + resolved);
                    // Mod-range ids are renumbered on every launch; log the id that actually went
                    // into the card, not the one the snapshot happens to store.
                    if (resolved >= ChaListIds.ModIdMin)
                        modIds.Add(BodyIntFields[i] + "=" + resolved);
                }
                if (parts.Count > 0)
                    UnifiedClipboardPlugin.Detail("[Unified] 皮肤细节 id 已写入: " + string.Join(" ", parts.ToArray()));
                if (modIds.Count > 0)
                    UnifiedClipboardPlugin.LogInfo("[Unified] 这些皮肤细节 id 来自 mod 列表（非基础游戏，每次启动会重新编号）: "
                        + string.Join(", ", modIds.ToArray())
                        + " —— 已按名称解析为本次启动的 id；若 Maker 面板仍显示「未选择」，"
                        + "说明提供该条目的 mod 未加载");
            }
            catch { }
        }

        /// <summary>Result of one apply: how much was written and what had to be skipped.</summary>
        internal class ApplyResult
        {
            internal int Written;
            internal int Skipped;
            internal readonly List<string> Notes = new List<string>();

            internal void Note(string s) { Notes.Add(s); }

            internal string Summary()
            {
                string extra = Notes.Count == 0 ? "" : (Loc.IsEn ? " (" : "（")
                    + string.Join(Loc.IsEn ? "; " : "; ", Notes.ToArray()) + (Loc.IsEn ? ")" : "）");
                return Loc.F("写入 {0} 项，跳过 {1} 项{2}", "Wrote {0}, skipped {1}{2}", Written, Skipped, extra);
            }
        }

        internal static ApplyResult Apply(UnifiedSnapshot snap, ChaControl cha, ClipOptions opt)
        {
            return Apply(snap, cha, opt, true);
        }

        /// <param name="allowReload">false = the caller needs "done when this returns" (the MCP /
        /// automation bridge), so the optional post-apply character reload is skipped even when the
        /// config has it on. The UI passes true.</param>
        internal static ApplyResult Apply(UnifiedSnapshot snap, ChaControl cha, ClipOptions opt, bool allowReload)
        {
            ApplyResult result = new ApplyResult();
            if (object.ReferenceEquals(snap, null)) { result.Note(Loc.T("没有可用的快照", "no snapshot to apply")); return result; }
            if (object.ReferenceEquals(cha, null) || object.ReferenceEquals(cha.chaFile, null)) { result.Note(Loc.T("没有目标角色", "no target character")); return result; }

            opt = (opt ?? new ClipOptions()).Normalized();

            // The ticks say what the user WANTS replaced; the snapshot says what CAN be restored.
            // Reset and write-back must cover the same set — the intersection. Resetting on the
            // tick set alone (the old behaviour) meant a "bust only" snapshot applied with
            // everything ticked wiped the target's face/body/colours/materials to game defaults
            // and then wrote nothing back, because every write-back is skipped for missing data.
            ClipOptions eff = ClipOptions.Intersect(opt, RestorableGroups(snap));
            NoteUnrestorableGroups(opt, eff, result);

            // A snapshot whose six body colours are all exactly (1,1,1,1) is almost certainly the
            // fossil of the removed colour reset (2026-11-03) — #38「大胸白皮丰满」is the known one.
            // We WARN but still apply: the plugin's promise is "a backup restores exactly what it
            // holds", and refusing would break that. The user decides.
            string allWhite = AllWhiteBodyColorNote(snap);
            if (!ReferenceEquals(allWhite, null))
            {
                result.Note(allWhite);
                UnifiedClipboardPlugin.LogWarning("[Unified] " + allWhite);
            }

            // A legacy snapshot predates the mouth split: its mouth data lives inside the HEAD
            // group, so ticking ONLY 嘴巴 has nothing of its own to write. That would be a silent
            // no-op — say so, and name the tick that does work.
            if (snap.CaptureVersion < 1 && snap.HasFaceSliders && opt.Mouth && !opt.Head)
            {
                string legacyMouthNote = Loc.T(
                    "此快照是旧格式（嘴巴包含在头部组里），单独勾选「嘴巴」没有可恢复的数据；请改勾「头部」",
                    "this snapshot predates the mouth group (its mouth data lives in the head group), "
                    + "so ticking only Mouth has nothing to restore — tick Head instead");
                result.Note(legacyMouthNote);
                UnifiedClipboardPlugin.LogInfo("[Unified] " + legacyMouthNote);
            }

            try
            {
                object custom = Get(cha.chaFile, "custom");
                object body = Get(custom, "body");
                object face = Get(custom, "face");

                // Bust is restored in two halves; each half exists in the snapshot independently.
                bool bustSliders = eff.Bust && snap.HasBodySliders;
                bool bustPhysics = eff.Bust && snap.HasBustPhysics;

                // 头部大小 has its own option since 2026-10-27 (it used to ride along with 头部).
                // It lives in body slider 1, so it is always applied through SetShapeBodyValue.
                bool headSize = (eff.BodyParts & ClipOptions.BodyPartHeadSize) != 0 && snap.HasHeadSize;

                // Legacy snapshots (CaptureVersion 0) store head_size inside BodySliders and let the
                // head group own the WHOLE face array (mouth and ears included); both legacy
                // behaviours are preserved below so an old snapshot restores exactly as before.
                bool legacy = snap.CaptureVersion < 1;
                bool bodySliders = eff.BodyParts != 0 && snap.HasBodySliders;

                // Face slider sub-ranges: 0..40 = head shape, 41..46 = mouth, 47..51 = ears.
                // New snapshots split the mouth out; the ears stay with the head group.
                // Legacy: the head group still covers everything, and the mouth branch is skipped
                // (otherwise the same values would be written twice).
                bool headFace = eff.Head && snap.HasFaceSliders;
                bool mouthFace = !legacy && snap.HasFaceSliders && eff.Mouth;
                FaceRange headRange = legacy ? FaceRange.All : FaceRange.Head;

                // Colour halves: 头部颜色 = the seven ChaFileFace colours,
                // 身体颜色 = the six ChaFileBody colours + skin detail.
                int colorParts = eff.ColorParts;
                bool colorHead = (colorParts & ClipOptions.ColorPartHead) != 0;
                bool colorBody = (colorParts & ClipOptions.ColorPartBody) != 0;
                // 妆容 (2026-12-27): ホクロ + 化粧, its own group (colours included, so makeup
                // colours never travel with 头部颜色 / 身体颜色).  ApplyScope.Makeup is the MCP-side
                // category gate, the same shape as ApplyScope.FaceColors / BodyColors.
                bool makeup = eff.Makeup && ApplyScope.Makeup;

                // Group-level switches (ApplyScope) narrow the work the way the legacy plugins
                // scoped theirs: the body plugin only touched sliders/colours, the ABMX plugin
                // only touched bones. Both are ON by default, so a plain apply is unchanged.
                //
                // 2026-11-14: the snapshot's own DataTypes multiply in. They must: a snapshot
                // captured bone-only carries no slider payload, and clearing the target's sliders
                // for it would be the P0-1 data-loss shape this file has fought twice. The two
                // gates are ANDed, so neither the MCP compatibility layer nor a per-snapshot choice
                // can ever widen the other.
                bool doSliders = ApplyScope.Sliders && eff.WantsSliders();
                bool doBones = ApplyScope.Bones && eff.WantsBones();
                bool anyBones = eff.Head || eff.BodyParts != 0 || eff.Bust || eff.Mouth;

                // ---------- 1) reset the effective groups to the game's defaults ----------
                // Field-scoped: reset covers exactly the fields the snapshot will write back.
                if (headFace && doSliders) ResetFaceSliders(cha, face, result, headRange);
                if (mouthFace && doSliders) ResetFaceSliders(cha, face, result, FaceRange.Mouth);
                // Gated on bodySliders, not on eff.BodyParts: RestorableGroups can now set body
                // bits purely because the snapshot owns bones of that group, and resetting a
                // slider range we have no values for would blank the target's own settings.
                if (bodySliders && doSliders) ResetBodySliders(cha, body, result, false, eff.BodyParts);
                if (bustSliders && doSliders) ResetBodySliders(cha, body, result, true, 0);
                if (bustPhysics && doSliders) ResetBustPhysics(cha, body);
                // Colours are deliberately NOT reset before being written (2026-11-03).
                //
                // ResetColorsForSnapshot used to write (1,1,1,1) over every colour field here and
                // ApplyColors then wrote the snapshot's values over the top. The two loops walk
                // the SAME key set — every field reset was also restored — so the reset could
                // never contribute anything on a successful apply. Its only effect was to leave
                // the target white when the write-back did not happen (an exception mid-apply, or
                // a WriteColor that returned false). Snapshot #38「大胸白皮丰满」carries exactly
                // that white shape and was captured on 2026-10-30 when the old code ran.
                // Sliders and bones DO need their reset (the target array may be longer than the
                // snapshot's); colours do not, because the key sets are identical.
                // See AICreator/reviews/颜色丢失BUG分析.md §六.
                if (anyBones && doBones) ClearBones(cha, snap, eff, result);
                int materialParts = eff.MaterialParts;
                // Shader availability must be decided BEFORE the reset: an apply is "clear then
                // write", so a material skipped only at write time would be left reset to nothing.
                // One set, used by both halves (2026-10-31).
                HashSet<string> blockedMaterials = null;
                // 增量模式（2026-11-29）的两个集合也在这里一次算好，清除与写入共用：
                //   payloadKeys       — 快照真正会写回的条目身份；清除阶段只允许删这些，
                //                       其余是目标自己的编辑（例：目标自带的 _AlphaMask 贴图）。
                //   preservedTextures — 目标自己已有图片的贴图；增量下两边都不碰（"保留原始有的"）。
                HashSet<string> payloadKeys = null;
                HashSet<string> preservedTextures = null;
                Dictionary<string, MaterialPayload> inScopeMaterials = null;
                if (materialParts != 0 && MaterialSupport.Available && !ReferenceEquals(snap.Materials, null))
                {
                    inScopeMaterials = new Dictionary<string, MaterialPayload>();
                    foreach (KeyValuePair<string, MaterialPayload> kv in snap.Materials)
                        if (MaterialGroups.Accepts(kv.Key, materialParts)) inScopeMaterials[kv.Key] = kv.Value;
                    blockedMaterials = MaterialSupport.MaterialsWithMissingShaders(inScopeMaterials);
                    if (blockedMaterials.Count > 0)
                        result.Note(Loc.F("目标缺少 shader，已跳过 {0} 个材质",
                                          "target is missing a shader — skipped {0} material(s)",
                                          blockedMaterials.Count));
                    if (MaterialSupport.IncrementalMaterials)
                    {
                        MaterialEditorCharaController meCtrl = MaterialSupport.GetController(cha);
                        preservedTextures = MaterialSupport.TargetOwnedTextures(meCtrl, inScopeMaterials, blockedMaterials);
                        payloadKeys = MaterialSupport.PayloadEntryKeys(meCtrl, inScopeMaterials);
                    }
                }
                // The mode is reported with a COUNT, not just a word: the two modes look identical
                // on screen when ME cannot restore the texture it removes, so "did it really run as
                // full replace?" has to be answerable from the summary.
                int clearedMaterialEntries = 0;
                if (materialParts != 0)
                {
                    clearedMaterialEntries = MaterialSupport.ClearMaterials(cha, materialParts, blockedMaterials,
                        payloadKeys, preservedTextures);
                    result.Note(MaterialSupport.IncrementalMaterials
                        ? Loc.F("材质: 增量（替换 {0} 条，保留目标已有贴图 {1} 项）",
                                "materials: incremental ({0} entries replaced, {1} target textures kept)",
                                clearedMaterialEntries,
                                (ReferenceEquals(preservedTextures, null) ? 0 : preservedTextures.Count))
                        : Loc.F("材质: 全量替换（清除 {0} 条 ME 编辑）",
                                "materials: full replace ({0} ME edits cleared)",
                                clearedMaterialEntries));
                }

                // ---------- 2) write the snapshot back ----------
                // Colours belong to the slider half of DataTypes (see ClipOptions.DataTypeSliders):
                // a bone-only apply must not repaint the target either. Zeroing the two flags here
                // covers the write, the render sync and the skin-detail log with one gate.
                if (!doSliders) { colorHead = false; colorBody = false; makeup = false; }
                if (headFace && doSliders) ApplyFaceSliders(cha, face, snap, result, headRange);
                if (mouthFace && doSliders) ApplyFaceSliders(cha, face, snap, result, FaceRange.Mouth);
                if (bodySliders && doSliders) ApplyBodySliders(cha, body, snap, false, result, legacy, eff.BodyParts);
                if (bustSliders && doSliders) ApplyBodySliders(cha, body, snap, true, result, legacy, 0);
                if (headSize && doSliders) ApplyHeadSize(cha, body, snap, result);
                if (bustPhysics && doSliders) ApplyBustPhysics(cha, body, snap, result);
                if (colorHead || colorBody || makeup)
                    ApplyColors(cha, body, face, snap, colorHead, colorBody, makeup, result);

                // Writing the ChaFile colour fields alone changes nothing on screen: the body/face
                // textures are generated from them and have to be rebuilt. Skipping this was why
                // "颜色没有生效" — the data was correct but no texture was ever regenerated.
                // (The old plugin called a batch of ChangeSetting*Color methods here; those do not
                // exist on ChaControl, so its reflection calls were no-ops. The methods below are
                // the ones that actually exist and do the work.)
                // A head-only colour apply still rebuilds both: the body texture is cheap and a
                // stale face texture is the failure this call exists to prevent.
                if (colorHead || colorBody || makeup) SyncColorRender(cha);
                if (anyBones && doBones) ApplyBones(cha, snap, eff, result);
                if (materialParts != 0) ApplyMaterials(cha, snap, materialParts, result, blockedMaterials, preservedTextures);

                // ---------- 3) the sync steps the individual plugins proved necessary ----------
                FinishApply(cha, snap, eff, doSliders);
                // 清掉已销毁材质的缓存条目（换场景/删角色后不残留）
                MaterialSupport.PruneTextureCache();
                // 该角色已被我们写过 → 它"当前的值"不再能当作卡默认值（见 ScalarBaseline）。
                ScalarBaseline.MarkApplied(cha);
                ScalarBaseline.Prune();

                // Skin-detail ids, logged so a later "乳头类别显示未选择" question can be answered
                // from the log instead of a round trip. BBclip writes the snapshot's value verbatim;
                // when the game shows 「未选择」 it means that id's mod is not loaded in THIS session
                // (measured 2026-11-03: mt_nip holds 244 ids, yet the 855 that 256 healthy user cards
                // use is not among them, so a presence check on that list would reject good data).
                // See AICreator/reviews/颜色丢失BUG分析.md §六 缺陷 2.
                LogSkinDetailIds(snap, cha, colorBody);

                // ---------- 3.5) UncensorSelector 身体（2026-12-29，可选） ----------
                // Must run BEFORE the reload below: the reload writes a temp card, and
                // UncensorSelector stores BodyGUID in the card on save (OnCardBeingSaved) and
                // re-applies it on load (OnReload → UpdateUncensor). Setting it afterwards would be
                // overwritten by the card's old value.
                bool willReload = allowReload && UnifiedClipboardPlugin.ReloadAfterApply && result.Written > 0;
                if (UnifiedClipboardPlugin.ReplaceUncensorBody)
                {
                    string chosen = UnifiedClipboardPlugin.UncensorBodyGuid;
                    if (string.IsNullOrEmpty(chosen))
                    {
                        result.Note(Loc.T("已勾选替换 UncensorSelector 身体，但还没选身体",
                                          "UncensorSelector body replacement is ticked but no body is picked"));
                    }
                    else if (!UncensorBodySupport.Available)
                    {
                        result.Note(Loc.T("未安装 UncensorSelector，跳过身体替换",
                                          "UncensorSelector is not installed — body replacement skipped"));
                    }
                    else
                    {
                        string display = UncensorBodySupport.DisplayNameOf(chosen);
                        if (UncensorBodySupport.SetGuid(cha, chosen))
                        {
                            // Without a following reload nothing else will rebuild the body.
                            if (!willReload) UncensorBodySupport.NotifyChange(cha);
                            result.Note(Loc.F("UncensorSelector 身体 → {0}", "UncensorSelector body → {0}",
                                string.IsNullOrEmpty(display) ? chosen : display));
                            UnifiedClipboardPlugin.LogInfo("[Unified] UncensorSelector 身体 → " + chosen
                                + "（" + display + "），随后重读=" + willReload);
                        }
                        else
                        {
                            result.Note(Loc.T("UncensorSelector 身体写入失败（见日志）",
                                              "UncensorSelector body write failed (see log)"));
                        }
                    }
                }

                // ---------- 4) 应用后重读人物（可选，2026-11-29） ----------
                // 恋活原生的问题：直接改 chaFile / 材质后，画面与"重新读一遍卡"的结果不一致
                // （派生贴图、材质副本、Pushup 基准等只有一次完整读取才会重建）。用户的手工办法
                // 就是"导出人物→再读取"，这里用同一招：临时卡往返 + 完整 Reload，见下方协程说明。
                if (allowReload && UnifiedClipboardPlugin.ReloadAfterApply && result.Written > 0)
                    StartReloadFromTempCard(cha, snap, eff, doSliders);
            }
            catch (Exception ex)
            {
                // Log the STACK, not just the message. The 2026-10-27 NullReferenceException
                // cost a full round-trip to diagnose because "apply failed: Object reference not
                // set..." names neither the field nor the line.
                UnifiedClipboardPlugin.LogWarning("[Unified] apply failed: " + ex.Message
                    + "\n" + ex.StackTrace);
                result.Note(Loc.T("异常: ", "error: ") + ex.Message);
            }

            UnifiedClipboardPlugin.LogInfo("[Unified] 应用完成 [勾选: " + opt.Describe()
                + " | 生效: " + eff.Describe()
                + (eff.MaterialParts != 0
                    ? " | 材质模式: " + (MaterialSupport.IncrementalMaterials ? "增量(保留目标已有)" : "全量替换")
                    : "")
                + "]: " + result.Summary());
            return result;
        }

        /// <summary>
        /// The groups a snapshot can actually write back — the capture ticks narrowed down by the
        /// payload that really made it into the snapshot (a group can be ticked while its data
        /// failed to read; writing back then skips everything, so it must not be reset either).
        ///
        /// `Captured` is the capture-time tick state (serialised with the snapshot). Snapshots
        /// written before that field existed have it as null; the payload itself is then the only
        /// evidence, so each group is inferred from what the snapshot holds.
        /// </summary>
        private static ClipOptions RestorableGroups(UnifiedSnapshot snap)
        {
            ClipOptions c = new ClipOptions { Head = false, Body = false, Bust = false, Makeup = false, Mouth = false, Colors = false, Material = false };

            bool hasSliders = snap.HasBodySliders;
            // Each colour half is restorable only if its own payload exists — a snapshot taken
            // with only 身体颜色 ticked carries no face colours, and resetting the face for it
            // would blank the target's face colours with nothing written back.
            bool hasBodyColorPayload = SnapHasBodyColorPayload(snap);
            bool hasHeadColorPayload = snap.FaceColors.Count > 0 || snap.FaceInts.Count > 0
                || snap.FaceFloats.Count > 0 || snap.FaceBools.Count > 0 || snap.FaceLayout.Count > 0
                || snap.FaceFlags.Count > 0;

            ClipOptions declared = snap.Captured;
            int declaredParts;
            int declaredColors;
            // Data types the snapshot was captured with. Legacy snapshots have no field -> the
            // derivation yields DataTypeAll, which is right: they always carry both halves.
            int declaredDataTypes = object.ReferenceEquals(declared, null)
                ? ClipOptions.DataTypeAll : declared.EffectiveDataTypes();
            if (object.ReferenceEquals(declared, null))
            {
                // Predates Captured entirely: the payload is the only evidence.
                declaredParts = hasSliders ? ClipOptions.BodyPartAll : 0;
                declaredColors = ClipOptions.ColorPartAll;
            }
            else
            {
                declaredParts = declared.EffectiveBodyParts();
                declaredColors = declared.EffectiveColorParts();
            }

            c.Head = (object.ReferenceEquals(declared, null) ? snap.HasFaceSliders : declared.Head)
                     && snap.HasFaceSliders;
            c.BodyParts = hasSliders ? declaredParts : 0;
            // Head size lives outside BodySliders for new snapshots, so its bit must follow
            // HasHeadSize rather than HasBodySliders.
            if (snap.HasHeadSize) c.BodyParts |= ClipOptions.BodyPartHeadSize;
            else c.BodyParts &= ~ClipOptions.BodyPartHeadSize;
            // The neck sliders (2,3) ride with the body array; they are only restorable when it
            // is.  EffectiveBodyParts above may have added the neck bit for a ticked head.
            if (hasSliders && c.Head) c.BodyParts |= ClipOptions.BodyPartNeck;
            c.Body = c.BodyParts != 0;
            c.BodySplit = ClipOptions.LegacyBodySplit(c.BodyParts);
            c.Bust = (object.ReferenceEquals(declared, null) ? true : declared.Bust)
                     && (hasSliders || snap.HasBustPhysics);
            // The mouth shares the face array with the head; it is restorable exactly when that
            // array is and the capture declared it (new snapshots) or owns it via the head group
            // (legacy ones, where `declared.Mouth` comes from the field initializer).
            c.Mouth = (object.ReferenceEquals(declared, null) ? true : declared.Mouth)
                      && snap.HasFaceSliders;
            c.ColorParts = 0;
            if ((declaredColors & ClipOptions.ColorPartHead) != 0 && hasHeadColorPayload)
                c.ColorParts |= ClipOptions.ColorPartHead;
            if ((declaredColors & ClipOptions.ColorPartBody) != 0 && hasBodyColorPayload)
                c.ColorParts |= ClipOptions.ColorPartBody;
            c.Colors = c.ColorParts != 0;

            // 妆容 (2026-12-27): restorable when the snapshot carries a makeup payload (baseMakeup
            // dictionaries) or the ホクロ layer this group now owns.  A snapshot written before
            // this version has no baseMakeup dictionaries, so it is "mole only" — exactly what it
            // always restored, just under the new group.
            c.Makeup = (object.ReferenceEquals(declared, null) ? true : declared.Makeup)
                       && SnapHasMakeupPayload(snap);

            // Material: narrow the declared groups down to the ones the snapshot's payload really
            // contains.  Without this, applying a "主要材质 only" snapshot with everything ticked
            // would clear 脸部材质 / 其他材质 on the target and write nothing back.
            int materialParts = SnapshotMaterialParts(snap);
            c.MaterialParts = materialParts;
            c.Material = materialParts != 0;

            // ---- bone payload can outlive the slider payload it shares a bit with ----
            // The bits above are driven by SLIDER/COLOUR presence, but each also gates BONES.
            // A snapshot that carries 上半身 bones but no body-slider array (an ABMX-only import,
            // or a capture from before "capture everything") used to get BodyParts = 0 here, so
            // ClearBones/ApplyBones skipped that whole group — silently, with no note. The cause
            // was reported by the user as "总觉得有丢失数据". A group's bones are restorable
            // whenever the snapshot actually holds a bone of that group, independently of
            // whether the slider half exists. (Slider writes stay gated by HasBodySliders /
            // HasFaceSliders further down, so this cannot reset a slider with nothing to write.)
            //
            // 2026-11-14: this widening is skipped entirely when the snapshot was captured
            // without bones. Adding bone-derived bits to a slider-only snapshot would make the
            // apply path think those groups can be restored, and the reset would then run for a
            // group whose write-back is empty — the P0-1 shape, one field later.
            if ((declaredDataTypes & ClipOptions.DataTypeBones) != 0 && !ReferenceEquals(snap.Bones, null))
            {
                var names = new List<string>(snap.Bones.Count);
                for (int i = 0; i < snap.Bones.Count; i++)
                {
                    BoneEntry b = snap.Bones[i];
                    if (!object.ReferenceEquals(b, null) && !string.IsNullOrEmpty(b.Name)) names.Add(b.Name);
                }
                BoneRestorability.Result boneGroups = BoneRestorability.FromBones(names);
                if (boneGroups.Head) c.Head = true;
                if (boneGroups.Mouth) c.Mouth = true;
                if (boneGroups.Bust) c.Bust = true;
                c.BodyParts |= boneGroups.BodyParts;
                c.Body = c.BodyParts != 0;
                c.BodySplit = ClipOptions.LegacyBodySplit(c.BodyParts);
            }

            // Carry the capture-time data types through, so the apply path can gate on them and
            // the summary can say "仅骨骼". DataTypeNone (the UI's "neither ticked" marker) must
            // not survive into restorability: it would make every group look unrestorable, which
            // Intersect would then report as "快照不含 …" for a perfectly good snapshot.
            c.DataTypes = (declaredDataTypes == ClipOptions.DataTypeNone)
                ? ClipOptions.DataTypeAll : declaredDataTypes;
            return c;
        }

        /// <summary>
        /// The material groups a snapshot's payload actually contains.
        ///
        /// Legacy snapshots (and the pre-2026-10-25 plugin) only ever captured the five body
        /// materials, which are all 主要材质 — deriving the groups from the payload rather than
        /// from the declared mask keeps the list summary honest ("主材" not "主材+脸材+他材")
        /// and keeps the apply path from clearing groups it has nothing to write back.
        /// </summary>
        internal static int SnapshotMaterialParts(UnifiedSnapshot snap)
        {
            int parts = 0;
            if (object.ReferenceEquals(snap, null) || ReferenceEquals(snap.Materials, null)) return 0;
            foreach (string name in snap.Materials.Keys)
            {
                int cls = MaterialGroups.Classify(name);
                if (cls != 0) parts |= cls;
            }
            return parts;
        }

        /// <summary>The 身体颜色 half: body colours plus the skin-detail fields.</summary>
        private static bool SnapHasBodyColorPayload(UnifiedSnapshot snap)
        {
            return snap.BodyColors.Count > 0
                || snap.Ints.Count > 0
                || snap.Floats.Count > 0
                || snap.IntArrays.Count > 0
                || snap.Bools.Count > 0
                || snap.ColorArrays.Count > 0
                || snap.Vector4Arrays.Count > 0;
        }

        /// <summary>妆容 payload: the ChaFileMakeup dictionaries plus the ホクロ keys it owns
        /// (which live in the face dictionaries for compatibility).</summary>
        private static bool SnapHasMakeupPayload(UnifiedSnapshot snap)
        {
            return snap.MakeupInts.Count > 0
                || snap.MakeupColors.Count > 0
                || snap.MakeupIntArrays.Count > 0
                || snap.MakeupColorArrays.Count > 0
                || snap.MakeupLayouts.Count > 0
                || snap.FaceInts.ContainsKey(MoleIdField)
                || snap.FaceColors.ContainsKey(MoleColorField)
                || snap.FaceLayout.ContainsKey(FaceLayoutField);
        }

        /// <summary>Tell the player, in the apply summary, which ticked groups the snapshot could
        /// not restore — otherwise "nothing happened" for a group is indistinguishable from silence.
        ///
        /// The names are spelled here (not taken from ClipOptions.Describe) so the sentence can be
        /// shown in the UI language; the bit tests are the same ones the engine acts on.</summary>
        private static void NoteUnrestorableGroups(ClipOptions opt, ClipOptions eff, ApplyResult result)
        {
            var names = new List<string>();

            // Data-type narrowing comes first: it explains why a ticked range did nothing, and the
            // range checks below would otherwise silently produce an empty message for it.
            int wantedTypes = opt.EffectiveDataTypes();
            int lostTypes = wantedTypes & ~eff.EffectiveDataTypes();
            if ((lostTypes & ClipOptions.DataTypeSliders) != 0) names.Add(Loc.T("滑块数据", "slider data"));
            if ((lostTypes & ClipOptions.DataTypeBones) != 0) names.Add(Loc.T("骨骼数据", "bone data"));

            if (opt.Head && !eff.Head) names.Add(Loc.T("头部", "head"));
            int lostParts = opt.EffectiveBodyParts() & ~eff.BodyParts;
            if ((lostParts & ClipOptions.BodyPartUpperTorso) != 0) names.Add(Loc.T("上半身", "upper body"));
            if ((lostParts & ClipOptions.BodyPartWaistHip) != 0) names.Add(Loc.T("腰臀", "waist & hips"));
            if ((lostParts & ClipOptions.BodyPartLegs) != 0) names.Add(Loc.T("腿部", "legs"));
            if ((lostParts & ClipOptions.BodyPartHeight) != 0) names.Add(Loc.T("身高", "height"));
            if ((lostParts & ClipOptions.BodyPartHeadSize) != 0) names.Add(Loc.T("头部大小", "head size"));
            if ((lostParts & ClipOptions.BodyPartOther) != 0) names.Add(Loc.T("其他", "other"));
            if (opt.Bust && !eff.Bust) names.Add(Loc.T("胸部", "bust"));
            if (opt.Makeup && !eff.Makeup) names.Add(Loc.T("妆容", "makeup"));
            if (opt.Mouth && !eff.Mouth) names.Add(Loc.T("嘴巴", "mouth"));
            int lostColors = opt.ColorParts & ~eff.ColorParts;
            if ((lostColors & ClipOptions.ColorPartHead) != 0) names.Add(Loc.T("头部颜色", "head colors"));
            if ((lostColors & ClipOptions.ColorPartBody) != 0) names.Add(Loc.T("身体颜色", "body colors"));
            int lostMats = opt.EffectiveMaterialParts() & ~eff.MaterialParts;
            if ((lostMats & MaterialGroups.PartMain) != 0) names.Add(Loc.T("主要材质", "main materials"));
            if ((lostMats & MaterialGroups.PartEye) != 0) names.Add(Loc.T("眼睛材质", "eye materials"));
            if ((lostMats & MaterialGroups.PartFaceDetail) != 0) names.Add(Loc.T("脸部材质", "face materials"));
            if ((lostMats & MaterialGroups.PartOther) != 0) names.Add(Loc.T("其他材质", "other materials"));
            if (names.Count == 0) return;
            string joined = string.Join(Loc.T("、", ", "), names.ToArray());
            string msg = Loc.F("快照不含 {0}，该部分未改动目标",
                               "snapshot has no {0}; the target was left unchanged for those",
                               joined);
            result.Note(msg);
            UnifiedClipboardPlugin.LogInfo("[Unified] " + msg);
        }

        // ---- reset helpers ----

        /// <summary>Face slider sub-ranges. Verified against slider_map.json:
        /// 0..40 head/face shape, 41..46 mouth (嘴巴上下/宽度/前后/上形状/下形状/嘴角),
        /// 47..51 ears.</summary>
        internal enum FaceRange { All, Head, Mouth }

        /// <summary>
        /// Face slider sub-ranges (see FaceRanges in ClipGroups.cs — one source of truth for
        /// the engine, the help text and the tests):
        ///   0..40  head/face shape
        ///   41..46 mouth
        ///   47..51 ears (owned by 头部)
        /// </summary>
        private static void ForEachFaceIndex(FaceRange range, int length, Action<int> body)
        {
            int[] idx = range == FaceRange.Mouth ? FaceRanges.Mouth(length)
                      : range == FaceRange.All   ? FaceRanges.All(length)
                      :                            FaceRanges.Head(length);
            for (int i = 0; i < idx.Length; i++) body(idx[i]);
        }

        private static void ResetFaceSliders(ChaControl cha, object face, ApplyResult result, FaceRange range)
        {
            float[] defaults = FaceDefaults();
            float[] current = Get(face, "shapeValueFace") as float[];
            if (ReferenceEquals(current, null) || ReferenceEquals(defaults, null)) { result.Skipped++; return; }

            int n = Math.Min(current.Length, defaults.Length);
            if (range == FaceRange.All)
            {
                for (int i = 0; i < n; i++)
                {
                    current[i] = defaults[i];
                    Call(cha, "SetShapeFaceValue", new object[] { i, defaults[i] });
                }
                for (int i = n; i < current.Length; i++) current[i] = 0.5f;   // beyond the known table
                return;
            }

            ForEachFaceIndex(range, n, delegate (int i)
            {
                current[i] = defaults[i];
                Call(cha, "SetShapeFaceValue", new object[] { i, defaults[i] });
            });
        }

        /// <summary>
        /// Reset the body sliders a body-part mask covers.
        ///
        /// Head size (index 1) is part of the mask since 2026-10-27.  Resetting it here is
        /// correct even for new snapshots: the real value is written afterwards by
        /// ApplyHeadSize, and reset-then-write is the same order used everywhere else.
        /// </summary>
        private static void ResetBodySliders(ChaControl cha, object body, ApplyResult result, bool bustOnly,
            int bodyParts)
        {
            float[] current = Get(body, "shapeValueBody") as float[];
            if (ReferenceEquals(current, null)) { result.Skipped++; return; }

            int[] indices = bustOnly ? BustIndices : SliderGroups.BodyPartsIndices(bodyParts);

            for (int k = 0; k < indices.Length; k++)
            {
                int i = indices[k];
                if (i >= current.Length) continue;
                current[i] = 0.5f;                       // every body slider defaults to 0.5
                Call(cha, "SetShapeBodyValue", new object[] { i, 0.5f });
            }
        }

        private static void ResetBustPhysics(ChaControl cha, object body)
        {
            Set(body, "bustSoftness", 0.5f);
            Set(body, "bustWeight", 0.5f);
            Call(cha, "ChangeBustSoftness", new object[] { 0.5f });
            Call(cha, "ChangeBustGravity", new object[] { 0.5f });
        }

        // ResetColorsForSnapshot used to live here. It is GONE on purpose (2026-11-03): it
        // wrote (1,1,1,1) over every colour field ResetColorsForSnapshot-then-ApplyColors would
        // immediately overwrite, so on a successful apply it changed nothing, and on a failed
        // one it left the target pure white. Snapshot #38 is the fossil of that. The apply site
        // in Apply() carries the full reasoning; see AICreator/reviews/颜色丢失BUG分析.md §六.
        // ---- apply helpers ----

        private static void ApplyFaceSliders(ChaControl cha, object face, UnifiedSnapshot snap, ApplyResult result, FaceRange range)
        {
            if (!snap.HasFaceSliders) { result.Skipped++; return; }
            float[] current = Get(face, "shapeValueFace") as float[];
            if (ReferenceEquals(current, null)) { result.Skipped++; return; }

            int n = Math.Min(current.Length, snap.FaceSliders.Length);
            ForEachFaceIndex(range, n, delegate (int i)
            {
                current[i] = snap.FaceSliders[i];
                Call(cha, "SetShapeFaceValue", new object[] { i, snap.FaceSliders[i] });
                result.Written++;
            });
        }

        /// <summary>
        /// Write the body sliders a body-part mask covers.
        ///
        /// Head size (index 1) is skipped here: new snapshots keep the real value in
        /// <c>snap.HeadSize</c> and their BodySliders[1] is a neutral placeholder, so writing
        /// the array value would overwrite the head with 0.5. Legacy snapshots DO carry it in
        /// the array (<paramref name="legacy"/> true) and are written exactly as before.
        /// </summary>
        private static void ApplyBodySliders(ChaControl cha, object body, UnifiedSnapshot snap,
            bool bustOnly, ApplyResult result, bool legacy, int bodyParts = 0)
        {
            if (!snap.HasBodySliders) { result.Skipped++; return; }
            float[] current = Get(body, "shapeValueBody") as float[];
            if (ReferenceEquals(current, null)) { result.Skipped++; return; }

            int[] indices = bustOnly ? BustIndices : SliderGroups.BodyPartsIndices(bodyParts);
            for (int k = 0; k < indices.Length; k++)
            {
                int i = indices[k];
                if (i == HeadSizeIndex && !legacy) continue;    // ApplyHeadSize owns it
                if (i >= current.Length || i >= snap.BodySliders.Length) { result.Skipped++; continue; }
                float val = snap.BodySliders[i];
                current[i] = val;
                Call(cha, "SetShapeBodyValue", new object[] { i, val });
                if (bustOnly) MirrorPushup(cha, i, val);
                result.Written++;
            }
        }

        /// <summary>Write the snapshot's head size (body slider 1). Its own option since
        /// 2026-10-27: applied only when 头部大小 is ticked, and independently of 头部.</summary>
        private static void ApplyHeadSize(ChaControl cha, object body, UnifiedSnapshot snap, ApplyResult result)
        {
            if (!snap.HasHeadSize) { result.Skipped++; return; }
            float[] current = Get(body, "shapeValueBody") as float[];
            if (ReferenceEquals(current, null) || current.Length <= HeadSizeIndex) { result.Skipped++; return; }

            current[HeadSizeIndex] = snap.HeadSize;
            Call(cha, "SetShapeBodyValue", new object[] { HeadSizeIndex, snap.HeadSize });
            result.Written++;
        }

        private static void ApplyBustPhysics(ChaControl cha, object body, UnifiedSnapshot snap, ApplyResult result)
        {
            if (!snap.HasBustPhysics) { result.Skipped++; return; }
            if (!Set(body, "bustSoftness", snap.BustSoftness)) { result.Skipped++; return; }
            if (!Set(body, "bustWeight", snap.BustWeight)) { result.Skipped++; return; }
            Call(cha, "ChangeBustSoftness", new object[] { snap.BustSoftness });
            Call(cha, "ChangeBustGravity", new object[] { snap.BustWeight });
            result.Written += 2;
        }

        private static void ApplyColors(object cha, object body, object face, UnifiedSnapshot snap,
            bool includeHead, bool includeBody, bool includeMakeup, ApplyResult result)
        {
            // Colour-group sub-filter (ported from Body Data Clipboard Pro's per-category toggles).
            // All three buckets are on by default, so a plain apply behaves exactly as before;
            // a caller that sets the filter (MCP body/apply's categories parameter) can write just
            // the skin detail, just the body colours or just the face colours.
            // Since 2026-10-25 the UI can additionally restrict the group to 头部颜色 or 身体颜色;
            // skin detail belongs to the body half.
            if (includeBody && ApplyScope.SkinDetail)
            {
                foreach (KeyValuePair<string, int> kv in snap.Ints)
                    if (!Set(body, kv.Key, ChaListIds.Resolve(cha, snap, "body", kv.Key, kv.Value))) result.Skipped++; else result.Written++;
                foreach (KeyValuePair<string, float> kv in snap.Floats)
                    if (!Set(body, kv.Key, kv.Value)) result.Skipped++; else result.Written++;
                foreach (KeyValuePair<string, int[]> kv in snap.IntArrays)
                {
                    int[] target = Get(body, kv.Key) as int[];
                    if (ReferenceEquals(target, null)) { result.Skipped++; continue; }
                    int n = Math.Min(target.Length, kv.Value.Length);
                    for (int i = 0; i < n; i++) target[i] = kv.Value[i];
                    result.Written++;
                }
                foreach (KeyValuePair<string, bool> kv in snap.Bools)
                    if (!Set(body, kv.Key, kv.Value)) result.Skipped++; else result.Written++;
                foreach (KeyValuePair<string, float[][]> kv in snap.ColorArrays)
                {
                    // Read/modify/Set in one place: ReadColorArray returns a fresh copy, so writing
                    // into that copy (the old code) left the target's paintColor untouched.
                    if (!WriteColorArray(body, kv.Key, kv.Value)) result.Skipped++; else result.Written++;
                }
                foreach (KeyValuePair<string, float[][]> kv in snap.Vector4Arrays)
                {
                    // paintLayout — same read/modify/Set shape as paintColor above.
                    if (!WriteVector4Array(body, kv.Key, kv.Value)) result.Skipped++; else result.Written++;
                }
            }
            else if (!includeBody)
            {
                // not in scope at all — count nothing, the group was never asked for
            }
            else
            {
                result.Skipped += snap.Ints.Count + snap.Floats.Count + snap.IntArrays.Count
                    + snap.Bools.Count + snap.ColorArrays.Count + snap.Vector4Arrays.Count;
            }

            if (includeBody && ApplyScope.BodyColors)
            {
                foreach (KeyValuePair<string, float[]> kv in snap.BodyColors)
                    if (!WriteColor(body, kv.Key, kv.Value)) result.Skipped++; else result.Written++;
            }
            else if (includeBody) result.Skipped += snap.BodyColors.Count;

            if (includeHead && ApplyScope.FaceColors)
            {
                // 妆容 owns the ホクロ layer now (2026-12-27): moleColor / moleId / moleLayout are
                // NOT part of 头部颜色 any more, so a "head colours" apply no longer moves the mole
                // (user: 化妆类的颜色要和身体其他的颜色区分开).  They are written by the makeup
                // block below.
                foreach (KeyValuePair<string, float[]> kv in snap.FaceColors)
                {
                    if (kv.Key == MoleColorField) continue;
                    if (!WriteColor(face, kv.Key, kv.Value)) result.Skipped++; else result.Written++;
                }
                // Face texture ids / positions / flags — see the capture comment.
                foreach (KeyValuePair<string, int> kv in snap.FaceInts)
                {
                    if (kv.Key == MoleIdField) continue;
                    if (!Set(face, kv.Key, ChaListIds.Resolve(cha, snap, "face", kv.Key, kv.Value))) result.Skipped++; else result.Written++;
                }
                foreach (KeyValuePair<string, float> kv in snap.FaceFloats)
                    if (!Set(face, kv.Key, kv.Value)) result.Skipped++; else result.Written++;
                foreach (KeyValuePair<string, bool> kv in snap.FaceBools)
                    if (!Set(face, kv.Key, kv.Value)) result.Skipped++; else result.Written++;
                foreach (KeyValuePair<string, float[]> kv in snap.FaceLayout)
                {
                    if (kv.Key == FaceLayoutField) continue;   // moleLayout → 妆容
                    if (!WriteVector4(face, kv.Key, kv.Value)) result.Skipped++; else result.Written++;
                }
                // isPupilSameSetting (2026-10-30) — plain bool on ChaFileFace.
                foreach (KeyValuePair<string, bool> kv in snap.FaceFlags)
                    if (!Set(face, kv.Key, kv.Value)) result.Skipped++; else result.Written++;
            }
            else if (includeHead)
            {
                result.Skipped += snap.FaceColors.Count + snap.FaceInts.Count
                    + snap.FaceFloats.Count + snap.FaceBools.Count + snap.FaceLayout.Count
                    + snap.FaceFlags.Count;
            }

            // ---- 妆容: ホクロ + 化粧 (ChaFileFace.baseMakeup) ----
            // Own gate (not 头部颜色): the mole and the makeup layers travel with 妆容 only.
            if (includeMakeup)
            {
                ApplyMole(cha, face, snap, result);
                ApplyMakeup(cha, face, snap, result);
            }
            else
            {
                // Not asked for: count what the snapshot carries for this group so the summary
                // says "skipped N" instead of silently dropping it.  The mole half lives in the
                // face dictionaries, so it is counted here only when a face group was ticked
                // (otherwise the 头部颜色 branch above already counted those keys).
                int moleCount = (snap.FaceInts.ContainsKey(MoleIdField) ? 1 : 0)
                    + (snap.FaceColors.ContainsKey(MoleColorField) ? 1 : 0)
                    + (snap.FaceLayout.ContainsKey(FaceLayoutField) ? 1 : 0);
                int makeupCount = snap.MakeupInts.Count + snap.MakeupColors.Count
                    + snap.MakeupIntArrays.Count + snap.MakeupColorArrays.Count + snap.MakeupLayouts.Count;
                if (includeHead) result.Skipped += makeupCount;
                else result.Skipped += moleCount + makeupCount;
            }
        }

        /// <summary>Write the ホクロ layer (moleId / moleColor / moleLayout) onto ChaFileFace.</summary>
        private static void ApplyMole(object cha, object face, UnifiedSnapshot snap, ApplyResult result)
        {
            int moleId;
            if (snap.FaceInts.TryGetValue(MoleIdField, out moleId))
            {
                if (!Set(face, MoleIdField, ChaListIds.Resolve(cha, snap, "face", MoleIdField, moleId))) result.Skipped++;
                else result.Written++;
            }
            float[] moleColor;
            if (snap.FaceColors.TryGetValue(MoleColorField, out moleColor))
            {
                if (!WriteColor(face, MoleColorField, moleColor)) result.Skipped++;
                else result.Written++;
            }
            float[] moleLayout;
            if (snap.FaceLayout.TryGetValue(FaceLayoutField, out moleLayout))
            {
                if (!WriteVector4(face, FaceLayoutField, moleLayout)) result.Skipped++;
                else result.Written++;
            }
        }

        /// <summary>
        /// Write ChaFileFace.baseMakeup (ChaFileMakeup): eyeshadow / cheek / lip ids + colours and
        /// the two face-paint layers (id, colour, Vector4 layout).
        ///
        /// Legacy snapshots hold none of this — the dictionaries are empty and the loop does
        /// nothing, so an old snapshot still restores exactly what it always did.
        /// </summary>
        private static void ApplyMakeup(object cha, object face, UnifiedSnapshot snap, ApplyResult result)
        {
            if (snap.MakeupInts.Count == 0 && snap.MakeupColors.Count == 0
                && snap.MakeupIntArrays.Count == 0 && snap.MakeupColorArrays.Count == 0
                && snap.MakeupLayouts.Count == 0) return;

            object makeup = Get(face, "baseMakeup");
            if (object.ReferenceEquals(makeup, null))
            {
                result.Skipped += snap.MakeupInts.Count + snap.MakeupColors.Count + snap.MakeupIntArrays.Count
                    + snap.MakeupColorArrays.Count + snap.MakeupLayouts.Count;
                return;
            }

            foreach (KeyValuePair<string, int> kv in snap.MakeupInts)
            {
                if (!Set(makeup, kv.Key, ChaListIds.Resolve(cha, snap, "makeup", kv.Key, kv.Value))) result.Skipped++;
                else result.Written++;
            }
            foreach (KeyValuePair<string, float[]> kv in snap.MakeupColors)
            {
                if (!WriteColor(makeup, kv.Key, kv.Value)) result.Skipped++;
                else result.Written++;
            }
            foreach (KeyValuePair<string, int[]> kv in snap.MakeupIntArrays)
            {
                int[] target = Get(makeup, kv.Key) as int[];
                if (ReferenceEquals(target, null)) { result.Skipped++; continue; }
                int n = Math.Min(target.Length, kv.Value.Length);
                for (int i = 0; i < n; i++)
                    target[i] = ChaListIds.Resolve(cha, snap, "makeup", kv.Key + i, kv.Value[i]);
                result.Written++;
            }
            foreach (KeyValuePair<string, float[][]> kv in snap.MakeupColorArrays)
            {
                if (!WriteColorArray(makeup, kv.Key, kv.Value)) result.Skipped++;
                else result.Written++;
            }
            foreach (KeyValuePair<string, float[][]> kv in snap.MakeupLayouts)
            {
                if (!WriteVector4Array(makeup, kv.Key, kv.Value)) result.Skipped++;
                else result.Written++;
            }
        }

        /// <summary>
        /// Clear the bone slots this snapshot is about to overwrite.
        ///
        /// Was: collect matching modifiers, then <c>BoneController.RemoveModifier</c> each one.
        /// That deletes the WHOLE modifier — all seven outfit slots — so applying a snapshot that
        /// only knew coordinate 0 destroyed the other six outfits' bone edits with no way back.
        /// It also physically removed the modifier, and the following GetOrAddModifier recreated it
        /// with a single shared slot, which is why every outfit ended up showing coordinate 0's
        /// shape (reproduced offline by AICreator/tools/abmx_coord_repro mode=old).
        ///
        /// Now (decision D1): per bone, clear ONLY the slots the snapshot actually carries, and
        /// remove the modifier only when every slot is empty afterwards. A bone the snapshot has no
        /// entry for is not touched at all — "I don't know it" must never mean "clear it".
        ///
        /// 全量应用数据 (2026-11-29, opt-in via <see cref="UnifiedClipboardPlugin.FullApplyData"/>)
        /// deliberately reverses that for the SELECTED scope: a bone the snapshot has no entry for,
        /// and every coordinate slot of a bone the snapshot only partially covers, is cleared back
        /// to the game default. It stays an explicit choice because the default rule exists for a
        /// good reason — an old/partial snapshot knows nothing about bones a mod added later.
        /// </summary>
        private static void ClearBones(ChaControl cha, UnifiedSnapshot snap, ClipOptions opt, ApplyResult result)
        {
            BoneController bc = GetBoneController(cha);
            if (object.ReferenceEquals(bc, null)) { result.Skipped++; return; }
            bool fullApply = UnifiedClipboardPlugin.FullApplyData;
            int resetByFull = 0;
            try
            {
                // What each bone of this snapshot covers, so clearing and writing use one set.
                var coverage = new Dictionary<string, BoneEntry>();
                if (!ReferenceEquals(snap.Bones, null))
                    for (int i = 0; i < snap.Bones.Count; i++)
                    {
                        BoneEntry e = snap.Bones[i];
                        if (!object.ReferenceEquals(e, null) && !string.IsNullOrEmpty(e.Name))
                            coverage[e.Name] = e;
                    }

                var toRemove = new List<BoneModifier>();
                // Bones queued because of 全量应用 (no snapshot entry). Counted only when the
                // removal actually succeeds, so the note cannot claim work that threw.
                var fullQueued = new List<BoneModifier>();
                int preserved = 0;
                foreach (BoneModifier mod in bc.GetAllModifiers())
                {
                    if (object.ReferenceEquals(mod, null)) continue;
                    int loc = (int)mod.BoneLocation;
                    if (!GroupAcceptsBone(mod.BoneName, loc, opt)) continue;
                    // Clear must use the SAME filter as apply, or a category-filtered apply would
                    // wipe bones it is not allowed to touch (the P0-1 shape, bone edition).
                    if (!BoneScope.Accepts(mod.BoneName, loc)) continue;

                    BoneEntry entry;
                    if (!coverage.TryGetValue(mod.BoneName, out entry))
                    {
                        if (!fullApply)
                        {
                            // The snapshot says nothing about this bone -> leave it exactly as is.
                            // Counted, not logged one line per bone: a legacy snapshot applied to a
                            // character with 60+ modifiers used to emit 60+ notes into the summary.
                            preserved++;
                            continue;
                        }
                        // 全量应用：快照没提到这根骨骼 = 该回默认（RemoveModifier 内部会 Reset）。
                        // 必须排队后再删：GetAllModifiers() 是 ModifierDict 的惰性视图，
                        // 边遍历边删会抛 "Collection was modified"。
                        toRemove.Add(mod);
                        fullQueued.Add(mod);
                        continue;
                    }

                    int slotCount = BoneCoordCopy.SlotCount(mod);
                    if (slotCount <= 0) continue;
                    BoneCoordCopy.Scope scope = CurrentBoneScope();
                    bool[] covered = BoneEntryOps.CoveredSlots(entry, slotCount);
                    if (fullApply)
                    {
                        // 全量应用：这张快照只覆盖部分坐标的骨骼，其余坐标也要回默认，
                        // 否则"快照没有的"就分成了两种不同待遇。
                        for (int c = 0; c < covered.Length; c++) covered[c] = true;
                    }
                    bool allEmpty;
                    try { allEmpty = BoneCoordCopy.ClearCovered(mod, covered, scope); }
                    catch (Exception ex)
                    {
                        result.Skipped++;
                        UnifiedClipboardPlugin.Detail("[Unified] bone clear failed for " + mod.BoneName + ": " + ex.Message);
                        continue;
                    }
                    if (allEmpty) toRemove.Add(mod);
                }
                for (int i = 0; i < toRemove.Count; i++)
                {
                    try
                    {
                        bc.RemoveModifier(toRemove[i]);
                        if (fullQueued.Contains(toRemove[i])) resetByFull++;
                    }
                    catch { result.Skipped++; }
                }
                if (preserved > 0)
                    result.Note(Loc.F("保留 {0} 根快照未包含的骨骼",
                                      "kept {0} bone(s) the snapshot does not carry", preserved));
                if (resetByFull > 0)
                    result.Note(Loc.F("全量应用: 重置 {0} 根快照外骨骼",
                                      "full apply: reset {0} bone(s) outside the snapshot", resetByFull));
            }
            catch (Exception ex) { UnifiedClipboardPlugin.LogWarning("[Unified] bone clear failed: " + ex.Message); }
        }

        /// <summary>The attribute switches (scale/position/rotation/length) as the coordinate
        /// helper wants them. Shared by clear and apply so a disabled channel is never reset by
        /// one and left alone by the other.</summary>
        private static BoneCoordCopy.Scope CurrentBoneScope()
        {
            var s = new BoneCoordCopy.Scope();
            s.Scale = BoneScope.Scale;
            s.Position = BoneScope.Position;
            s.Rotation = BoneScope.Rotation;
            s.Length = BoneScope.Length;
            return s;
        }

        private static void ApplyBones(ChaControl cha, UnifiedSnapshot snap, ClipOptions opt, ApplyResult result)
        {
            BoneController bc = GetBoneController(cha);
            if (object.ReferenceEquals(bc, null)) { result.Skipped++; return; }

            try
            {
                for (int i = 0; i < snap.Bones.Count; i++)
                {
                    BoneEntry e = snap.Bones[i];
                    if (object.ReferenceEquals(e, null) || string.IsNullOrEmpty(e.Name)) { result.Skipped++; continue; }
                    if (!GroupAcceptsBone(e.Name, e.Location, opt)) continue;
                    // Fine-grained category filter (MCP bones/apply). Capture is never filtered;
                    // this gate exists so the bridge can apply, say, only the head bones.
                    if (!BoneScope.Accepts(e.Name, e.Location)) { result.Skipped++; continue; }

                    try
                    {
                        BoneEntry entry = e;
                        BoneCoordCopy.Slot[] slots = BoneEntryOps.SlotsOf(entry);
                        if (slots.Length == 0) { result.Skipped++; continue; }

                        BoneModifier mod = bc.GetOrAddModifier(entry.Name, (BoneLocation)entry.Location);
                        if (object.ReferenceEquals(mod, null)) { result.Skipped++; continue; }

                        // Every outfit slot this entry carries (2026-10-30). A legacy entry yields a
                        // single slot, which the helper maps to coordinate 0 only — the other
                        // outfits are left alone rather than reset.
                        int written = BoneCoordCopy.Apply(mod, slots, CurrentBoneScope());
                        if (written > 0) result.Written++;
                        else result.Skipped++;
                    }
                    catch (Exception ex)
                    {
                        result.Skipped++;
                        UnifiedClipboardPlugin.Detail("[Unified] bone apply failed for " + e.Name + ": " + ex.Message);
                    }
                }
                bc.NeedsFullRefresh = true;
            }
            catch (Exception ex) { UnifiedClipboardPlugin.LogWarning("[Unified] bone apply failed: " + ex.Message); }
        }

        /// <summary>
        /// Write the snapshot's material payload for the selected groups only.
        ///
        /// 2026-10-27 bug: this used to hand the WHOLE Materials dictionary to
        /// MaterialSupport.ApplyMaterials, so ticking only 眼睛材质 still wrote all five
        /// materials (93 edits instead of the 2 eye materials).  Clearing was filtered by group
        /// but writing was not — the filter has to be applied on both sides, or the tick is
        /// decorative.
        ///
        /// <paramref name="preservedTextures"/> comes from the same scope builder as the clear
        /// phase (UnifiedEngine.Apply) so the incremental mode cannot clear one set and write
        /// another.
        /// </summary>
        private static void ApplyMaterials(ChaControl cha, UnifiedSnapshot snap, int materialParts,
            ApplyResult result, HashSet<string> blockedMaterials, HashSet<string> preservedTextures)
        {
            if (!MaterialSupport.Available) { result.Skipped++; return; }
            if (ReferenceEquals(snap.Materials, null) || snap.Materials.Count == 0) { result.Skipped++; return; }

            var selected = new Dictionary<string, MaterialPayload>();
            foreach (KeyValuePair<string, MaterialPayload> kv in snap.Materials)
                if (MaterialGroups.Accepts(kv.Key, materialParts)) selected[kv.Key] = kv.Value;
            if (selected.Count == 0) return;   // nothing in scope; Reset already skipped it

            List<string> missing;
            var missingShaders = new List<string>();
            int n = MaterialSupport.ApplyMaterials(cha, selected, blockedMaterials, out missing, missingShaders,
                preservedTextures);
            result.Written += n;
            if (!ReferenceEquals(missing, null))
            {
                result.Skipped += missing.Count;
                if (missing.Count > 0) result.Note(Loc.T("目标缺少材质: ", "target is missing material(s): ")
                    + string.Join(",", missing.ToArray()));
            }
            if (missingShaders.Count > 0)
                result.Note(Loc.T("目标缺少 shader（未改动这些材质）: ", "target is missing a shader (left untouched): ")
                    + string.Join(",", missingShaders.ToArray()));
            MaterialSupport.Reapply(MaterialSupport.GetController(cha));
        }

        /// <summary>
        /// Rebuild the body/face textures so colour and skin-detail edits become visible.
        /// These are the game's own members (verified against Assembly-CSharp); the flag setters
        /// decide which channels get regenerated, then the textures and materials are refreshed.
        /// </summary>
        private static void SyncColorRender(ChaControl cha)
        {
            if (object.ReferenceEquals(cha, null)) return;
            try
            {
                // ORDER MATTERS, and getting it wrong is why "乳首种类被清空" happened.
                //
                // CreateBodyTexture() REBUILDS the body material, so anything written directly onto
                // that material beforehand is wiped. The game keeps the two concerns separate:
                //   * CvsSunburn / CvsNail / CvsBodyAll -> flags + CreateBodyTexture + SetBodyBaseMaterial
                //   * CvsBreast (nipple kind)           -> ChangeSettingNip() alone, no rebuild
                // So: regenerate first, then apply the direct material setters.
                //
                // The method NAMES below are the real ones — verified against Assembly-CSharp.
                // The previous version called ChangeSettingNipId / ChangeSettingSkinId /
                // ChangeSettingPaintColor etc., none of which exist; reflection made them silent
                // no-ops (and Call() swallows missing methods, so nothing ever complained).

                // --- 1) regenerate the generated textures (covers base/sub/paint/sunburn/nail, face colours) ---
                // 5 channels: base, sub, paint01, paint02, sunburn
                Call(cha, "AddUpdateCMBodyTexFlags", new object[] { true, true, true, true, true });
                // 6 channels: base, sub, paint01, paint02, sunburn, nail
                Call(cha, "AddUpdateCMBodyColorFlags", new object[] { true, true, true, true, true, true });
                // 2 channels: paint01, paint02 layout
                Call(cha, "AddUpdateCMBodyLayoutFlags", new object[] { true, true });

                // 7 channels: base, sub, paint01, paint02, cheek, lipLine, mole
                Call(cha, "AddUpdateCMFaceTexFlags", new object[] { true, true, true, true, true, true, true });
                Call(cha, "AddUpdateCMFaceColorFlags", new object[] { true, true, true, true, true, true, true });
                // 3 channels: paint01, paint02, mole layout
                Call(cha, "AddUpdateCMFaceLayoutFlags", new object[] { true, true, true });

                Call(cha, "CreateBodyTexture");
                Call(cha, "SetBodyBaseMaterial");
                Call(cha, "CreateFaceTexture");
                Call(cha, "SetFaceBaseMaterial");

                // --- 2) direct material setters, AFTER the rebuild (these write onto the fresh material) ---
                // Nipple: the "乳首種類" is a texture picked by nipId and applied by ChangeSettingNip().
                Call(cha, "ChangeSettingNip");
                Call(cha, "ChangeSettingNipColor");
                Call(cha, "ChangeSettingNipGlossPower");
                Call(cha, "ChangeSettingUnderhair");
                Call(cha, "ChangeSettingUnderhairColor");
                Call(cha, "ChangeSettingBodyDetail");
                Call(cha, "ChangeSettingBodyDetailPower");
                Call(cha, "ChangeSettingSkinGlossPower");
                Call(cha, "ChangeSettingNailGlossPower");
                Call(cha, "ChangeSettingAreolaSize");
                Call(cha, "ChangeSettingCheekGlossPower");

                try
                {
                    if (!object.ReferenceEquals(cha.gameObject, null))
                        cha.gameObject.SendMessage("ChangeCustomBodyColor", SendMessageOptions.DontRequireReceiver);
                }
                catch { }
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] color render sync failed: " + ex.Message);
            }
        }

        /// <summary>Post-apply synchronization: rebuild the body, refresh ME and the Maker sliders.</summary>
        private static void FinishApply(ChaControl cha, UnifiedSnapshot snap, ClipOptions eff, bool doSliders)
        {
            try
            {
                // RecalculateBody / CharacterLoading belong to the breast PushupController (a mod
                // component), NOT to ChaControl — calling them on the character was a silent no-op.

                MaterialEditorCharaController meCtrl = MaterialSupport.GetController(cha);
                if (!object.ReferenceEquals(meCtrl, null)) MaterialSupport.Reapply(meCtrl);

                // ChaControl has no ChangeCoordinate member — the old call was a silent no-op.
                // The real "resync the worn character from chaFile" call is this one (same call
                // AccClip and SceneQuickPanel use after writing character data).
                Call(cha, "ChangeCoordinateTypeAndReload", new object[] { false });

                // ---- Pushup must be re-synced AFTER the reload (2026-11-15) ----------------
                // The reload above runs PushupController.OnReload, whose last two statements are
                //     LoadedBaseData.CopyTo(BaseData);      // card's old values win
                //     RecalculateBody(true, false);         // -> MapBodyInfoToChaFile(BaseData)
                // and MapBodyInfoToChaFile writes shapeValueBody[4..13] back from BaseData. So the
                // bust sliders this Apply just wrote get reverted to whatever the card held, which
                // is exactly the reported "裸体下应用后胸部还是不一样".
                //
                // Writing the snapshot's bust values once more, into BOTH BodyData instances and
                // then recalculating, is what makes the applied value stick. Only meaningful when
                // the caller was allowed to touch sliders and the snapshot holds them.
                if (doSliders && eff.Bust && snap.HasBodySliders)
                {
                    ResyncPushup(cha, snap);
                }

                if (MakerAPI.InsideAndLoaded)
                {
                    try
                    {
                        // GetMakerBase returns object; SendMessage needs the Component/GameObject.
                        object makerBase = MakerAPI.GetMakerBase();
                        Component comp = makerBase as Component;
                        if (!object.ReferenceEquals(comp, null) && !object.ReferenceEquals(comp.gameObject, null))
                            comp.gameObject.SendMessage("UpdateInterface", SendMessageOptions.DontRequireReceiver);
                    }
                    catch { }
                }
            }
            catch (Exception ex) { UnifiedClipboardPlugin.LogWarning("[Unified] post-apply sync failed: " + ex.Message); }
        }

        // ==================================================================
        // 应用后重读人物（2026-11-29）
        // ==================================================================
        //
        // Why this exists: an apply writes chaFile and pushes material/bone edits onto the live
        // objects, but the game keeps DERIVED state — regenerated body/face textures, material
        // copies, renderer flags, Pushup baselines — that only a real read of the character
        // rebuilds. The user's workaround was "export the character, then load it again", which is
        // exactly a card round trip; this reproduces it in-process.
        //
        // Speed/trace notes:
        //   * The card is written WITHOUT the PNG preview (SaveCharaFile(Stream, savePng:false)) —
        //     the preview is the expensive half of a save and nothing reads it back
        //     (LoadCharaFile(noLoadPng:true)).
        //   * The file lives in <UserData>/UnifiedClipboard/.reload and is deleted as soon as the
        //     data is in memory. Leftovers from a crash are pruned on the next run.
        //   * Studio uses its own OCIChar.ChangeChara(path) — the same entry the game's 角色读取
        //     uses. Calling ChaControl.Reload there would skip Studio's hair-bone/FK re-init.
        //     Maker (and anything else) loads into ChaFileControl and does a FULL
        //     ChaControl.Reload so KKAPI's reload hooks run (they are what fires ME/ABMX OnReload
        //     and refreshes the Maker UI).
        //   * Everything after the synchronous save/load runs on a coroutine: Reload/ChangeChara
        //     start their own coroutines for head/hair/clothes rebuilds.

        internal static void StartReloadFromTempCard(ChaControl cha, UnifiedSnapshot snap,
            ClipOptions eff, bool doSliders)
        {
            if (object.ReferenceEquals(UnifiedClipboardPlugin.Instance, null)) return;
            try
            {
                UnifiedClipboardPlugin.Instance.StartCoroutine(
                    ReloadFromTempCard(cha, snap, eff, doSliders));
                UnifiedClipboardPlugin.LogInfo("[Unified] 重读人物: 已排队（临时卡读到内存后立即删除）");
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] 重读人物启动失败: " + ex.Message);
            }
        }

        /// <summary>
        /// Manual 「重读人物」(2026-11-29): the same temp-card round trip with no snapshot to
        /// re-align — the card IS the current state, so a reload alone is what the user asked for.
        /// Returns false when there is nothing to reload.
        /// </summary>
        internal static bool ReloadCharacter(ChaControl cha)
        {
            if (object.ReferenceEquals(cha, null) || object.ReferenceEquals(cha.chaFile, null)) return false;
            if (object.ReferenceEquals(UnifiedClipboardPlugin.Instance, null)) return false;
            StartReloadFromTempCard(cha, null, null, false);
            return true;
        }

        private static IEnumerator ReloadFromTempCard(ChaControl cha, UnifiedSnapshot snap,
            ClipOptions eff, bool doSliders)
        {
            // Let the coordinate reload FinishApply just started settle first: two rebuilds racing
            // over the same renderers is the one thing that makes this fragile. A manual reload has
            // nothing pending, so it can start almost immediately.
            // Real-time waits, not WaitForSeconds: the game's time scale is not ours to assume
            // (a paused Studio scene would otherwise freeze this coroutine forever).
            yield return WaitRealtime(ReferenceEquals(snap, null) ? 0.05f : 0.35f);

            string path = WriteTempCard(cha);
            if (ReferenceEquals(path, null)) yield break;

            bool loaded;
            // Our own reload re-raises KKAPI's card/reload events; recording a "default" from it
            // would store the values an apply just wrote. Suppress until the rebuild has settled.
            ScalarBaseline.Suppressed = true;
            try
            {
                try { loaded = LoadTempCard(cha, path); }
                finally { DeleteTempCard(path); }
                if (!loaded) yield break;

                // Head/hair/clothes rebuilds are coroutines started by Reload/ChangeChara.
                yield return WaitRealtime(1.2f);

                FinishReload(cha, snap, eff, doSliders);
            }
            finally
            {
                ScalarBaseline.Suppressed = false;
            }
        }

        private static IEnumerator WaitRealtime(float seconds)
        {
            float until = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < until) yield return null;
        }

        /// <summary>Folder for the transient card. Private to this plugin; every file in it is
        /// deleted after use.</summary>
        private static string TempCardDir
        {
            get { return Path.Combine(UnifiedClipboardPlugin.LibraryPath, ".reload"); }
        }

        /// <summary>Save the character to a PNG-less temp card. Returns the path, or null.</summary>
        private static string WriteTempCard(ChaControl cha)
        {
            string path = null;
            try
            {
                if (object.ReferenceEquals(cha, null) || object.ReferenceEquals(cha.chaFile, null)) return null;
                string dir = TempCardDir;
                Directory.CreateDirectory(dir);
                PruneTempCards(dir);
                path = Path.Combine(dir, "bbclip_" + DateTime.Now.Ticks + ".png");
                // Ask the game what path it will actually open: with the global "bytes" save mode on,
                // ChaFileControl converts the extension, and the Studio path (which loads by name)
                // would otherwise look for a file we never wrote. Harmless normalisation otherwise.
                try { path = cha.chaFile.ConvertCharaFilePath(path, byte.MaxValue); }
                catch { }
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    if (!cha.chaFile.SaveCharaFile(fs, false))
                    {
                        UnifiedClipboardPlugin.LogWarning("[Unified] 重读人物: 临时卡保存失败（数据已应用，画面可能未刷新）");
                        DeleteTempCard(path);
                        return null;
                    }
                }
                return path;
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] 重读人物: 临时卡保存异常: " + ex.Message);
                DeleteTempCard(path);
                return null;
            }
        }

        /// <summary>Read the temp card back into the character the way the game does.</summary>
        private static bool LoadTempCard(ChaControl cha, string path)
        {
            try
            {
                // Studio has its own card-load entry that also re-inits hair bones and FK.
                object studioChar = FindStudioChar(cha);
                if (!object.ReferenceEquals(studioChar, null))
                {
                    // ChangeChara loads by FILE NAME, which makes the game overwrite chaFile.charaFileName
                    // (it is what the Maker uses as the default save name). Put it back so the reload
                    // leaves no trace.
                    object savedName = Get(cha.chaFile, "charaFileName");
                    bool done;
                    try { done = Call(studioChar, "ChangeChara", new object[] { path }); }
                    finally { Set(cha.chaFile, "charaFileName", savedName); }
                    if (done) return true;
                }

                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (!cha.chaFile.LoadCharaFile(fs, true, true))
                    {
                        UnifiedClipboardPlugin.LogWarning("[Unified] 重读人物: LoadCharaFile 返回 false（数据仍是应用后的状态）");
                        return false;
                    }
                }
                // Full reload: KKAPI's postfix fires every controller's OnReload (ME re-reads its
                // containers, ABMX re-reads its modifiers) and refreshes the Maker UI.
                cha.Reload(false, false, false, false);
                return true;
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] 重读人物失败: " + ex.Message);
                return false;
            }
        }

        /// <summary>The Studio character object owning this ChaControl (null outside Studio).</summary>
        private static object FindStudioChar(ChaControl cha)
        {
            if (KoikatuAPI.GetCurrentGameMode() != GameMode.Studio) return null;
            try
            {
                // Non-generic enumeration on purpose: adding `using Studio;` to this file would pull
                // a whole game namespace in for one type, and the lookup below is reflection anyway.
                foreach (object oc in (IEnumerable)StudioAPI.GetSelectedCharacters())
                {
                    if (object.ReferenceEquals(oc, null)) continue;
                    if (object.ReferenceEquals(Get(oc, "charInfo"), cha)) return oc;
                }
            }
            catch { }
            return null;
        }

        /// <summary>Post-reload sync: rebuild what the reload cannot know about, in the order the
        /// renderers need it.</summary>
        private static void FinishReload(ChaControl cha, UnifiedSnapshot snap, ClipOptions eff, bool doSliders)
        {
            try
            {
                if (object.ReferenceEquals(cha, null) || object.ReferenceEquals(cha.chaFile, null)) return;

                // Maker: Reload's internal head/hair rebuild has been measured to leave them
                // unbuilt in some combinations; ask again explicitly. Studio's ChangeChara already
                // did this as part of its own sequence.
                if (KoikatuAPI.GetCurrentGameMode() != GameMode.Studio)
                {
                    Call(cha, "ChangeHead", new object[] { true });
                    Call(cha, "ChangeHair", new object[] { true });
                }

                // Bones: the skeleton was rebuilt above; write the snapshot's modifiers again so the
                // result does not depend on when ABMX's own OnReload happened to run.
                // (eff/snap are null for a manual 重读人物 — the card already IS the state.)
                if (!ReferenceEquals(eff, null) && !ReferenceEquals(snap, null)
                    && eff.WantsBones() && (eff.Head || eff.BodyParts != 0 || eff.Bust || eff.Mouth)
                    && !ReferenceEquals(snap.Bones, null) && snap.Bones.Count > 0)
                {
                    ApplyBones(cha, snap, eff, new ApplyResult());
                }

                // Materials: containers came back from the temp card; push them onto the live ones.
                MaterialSupport.Reapply(MaterialSupport.GetController(cha));

                // Bust: the reload's Pushup pass rewrites shapeValueBody from its own BaseData.
                if (doSliders && !ReferenceEquals(eff, null) && !ReferenceEquals(snap, null)
                    && eff.Bust && snap.HasBodySliders)
                    ResyncPushup(cha, snap);

                Call(cha, "UpdateShapeFace", new object[0]);
                Call(cha, "UpdateShapeBody", new object[0]);

                // UncensorSelector body (2026-12-29): the reload re-reads BodyGUID from the temp
                // card. If the card save did not carry our value, re-assert it here (no-op in the
                // normal case — the value matches and OnReload already rebuilt the body).
                UncensorBodySupport.EnsureAfterReload(cha);

                if (MakerAPI.InsideAndLoaded)
                {
                    object makerBase = MakerAPI.GetMakerBase();
                    Component comp = makerBase as Component;
                    if (!object.ReferenceEquals(comp, null) && !object.ReferenceEquals(comp.gameObject, null))
                        comp.gameObject.SendMessage("UpdateInterface", SendMessageOptions.DontRequireReceiver);
                }

                UnifiedClipboardPlugin.LogInfo("[Unified] 重读人物完成（临时卡已删除）");
            }
            catch (Exception ex) { UnifiedClipboardPlugin.LogWarning("[Unified] 重读人物收尾失败: " + ex.Message); }
        }

        /// <summary>Delete leftover temp cards (a crash between save and delete). Only files older
        /// than a few minutes, so two applies in flight cannot remove each other's card.</summary>
        private static void PruneTempCards(string dir)
        {
            try
            {
                string[] files = Directory.GetFiles(dir);
                DateTime cutoff = DateTime.Now.AddMinutes(-5);
                for (int i = 0; i < files.Length; i++)
                {
                    try
                    {
                        // Our own naming only ("bbclip_*.png" / "bbclip_*.bytes" in a folder nobody
                        // else writes to). Age guard: a second apply may still be about to read its card.
                        if (!Path.GetFileName(files[i]).StartsWith("bbclip_")) continue;
                        if (File.GetLastWriteTime(files[i]) < cutoff) File.Delete(files[i]);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void DeleteTempCard(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        /// <summary>Keep the breast PushupController's BaseData in step with the sliders.</summary>
        private static void MirrorPushup(ChaControl cha, int bodyIndex, float value)
        {
            try
            {
                MonoBehaviour pu = FindPushup(cha.gameObject);
                if (object.ReferenceEquals(pu, null)) return;

                // index 4..13 -> Size, VerticalPosition, HorizontalAngle, HorizontalPosition,
                //               VerticalAngle, Depth, Roundness, AreolaDepth, NippleWidth, NippleDepth
                string[] names =
                {
                    "Size", "VerticalPosition", "HorizontalAngle", "HorizontalPosition",
                    "VerticalAngle", "Depth", "Roundness", "AreolaDepth", "NippleWidth", "NippleDepth"
                };
                int slot = bodyIndex - 4;
                if (slot < 0 || slot >= names.Length) return;

                // BOTH BodyData instances, not just BaseData (2026-11-15: user report
                // "裸体下应用后胸部还是不一样" — reproduced, and the mechanism is below).
                //
                // PushupController.OnReload ends with
                //     LoadedBaseData.CopyTo(BaseData);   // IL_0207~0212
                //     RecalculateBody(true, false);      // IL_021A
                // and LoadedBaseData is refilled from the CARD's extended data key
                // "Pushup_BodyData". So writing only BaseData survives until the next reload,
                // which silently reverts it; RecalculateBody then calls MapBodyInfoToChaFile
                // (BaseData), which writes shapeValueBody[4..13] BACK — undoing the sliders this
                // same Apply just wrote. (Wearing == None takes exactly that branch: the bare
                // body has no cloth push to calculate, so the sliders are the whole story.)
                //
                //   LoadedBaseData = what OnReload starts from
                //   BaseData       = what RecalculateBody reads
                //   -> both must carry the snapshot value.
                SetPushupField(pu, "BaseData", names[slot], value);
                SetPushupField(pu, "LoadedBaseData", names[slot], value);
            }
            catch { }
        }

        /// <summary>
        /// Push the snapshot's ten bust slider values back into the Pushup controller and make it
        /// recalculate. Called after the post-apply reload, because that reload restores the
        /// card's own Pushup data and reverts the sliders (see FinishApply).
        ///
        /// RecalculateBody(recalculateIfCharacterLoading, coroutine):
        ///   * coroutine = false -> synchronous, which is what we want here (we are already at the
        ///     end of Apply and the caller may immediately read the result);
        ///   * recalculateIfCharacterLoading = true -> do not skip just because the game still
        ///     thinks the character is loading.
        /// The call is skipped when the mod is absent (FindPushup returns null).
        /// </summary>
        private static void ResyncPushup(ChaControl cha, UnifiedSnapshot snap)
        {
            try
            {
                MonoBehaviour pu = FindPushup(cha.gameObject);
                if (object.ReferenceEquals(pu, null)) return;

                int[] bust = BustIndices;
                int n = Math.Min(bust.Length, snap.BodySliders.Length);
                for (int k = 0; k < n; k++)
                {
                    int idx = bust[k];
                    float val = snap.BodySliders[idx];
                    // Re-write the slider array entry too: MapBodyInfoToChaFile may have replaced it.
                    Call(cha, "SetShapeBodyValue", new object[] { idx, val });
                    MirrorPushup(cha, idx, val);
                }

                // 衣物「高级推挤」（ClothData.UseAdvanced）会把衣服里存的整具 BodyData 覆盖到
                // 滑块上（CalculatePushFromClothes -> cData.CopyTo(CurrentPushupData) -> 
                // MapBodyInfoToChaFile），于是刚写好的胸型立刻变回衣服里那份值 —— 真机复现：
                // 写 0.73、RecalculateBody 后读回 0.76，而 BaseData 仍是 0.73。
                // 只有把衣物数据一起同步，"应用胸部"才真正生效（2026-12-13）。
                //
                // 同理，MapBodyInfoToChaFile 还会用 BodyData.Softness / .Weight 覆盖
                // bustSoftness / bustWeight（真机复现：快照 0.10/0.06，应用后读回 0.6645/0.6419
                // = 卡里的旧值）。所以软度/重量也必须一起同步进去（2026-12-13 第二轮）。
                MirrorPushupPhysics(pu, snap);

                int clothFixed = 0;
                if (SyncPushupClothData)
                    clothFixed = MirrorPushupClothData(pu, snap);

                try { Call(pu, "RecalculateBody", new object[] { true, false }); }
                catch (Exception ex) { UnifiedClipboardPlugin.LogWarning("[Unified] Pushup RecalculateBody failed: " + ex.Message); }

                UnifiedClipboardPlugin.Detail("[Unified] Pushup re-synced after reload (" + n + " bust sliders"
                    + (clothFixed > 0 ? ", " + clothFixed + " cloth data sets" : "") + ")");

                // 回读：Pushup 的推挤是设计行为（Firmness/Lift/Squeeze 会把值夹住），所以这里不强行
                // 覆盖，而是如实报告"滑块≠快照"以及为什么，免得用户以为是插件没生效。
                ReportPushupOverride(cha, snap, clothFixed);
            }
            catch (Exception ex) { UnifiedClipboardPlugin.LogWarning("[Unified] ResyncPushup failed: " + ex.Message); }
        }

        /// <summary>Whether to also rewrite Pushup's per-outfit cloth data (default on).
        /// Only the entries that would otherwise override the body (UseAdvanced) are touched.</summary>
        internal static bool SyncPushupClothData = true;

        /// <summary>
        /// Copy the snapshot's bust softness / weight into Pushup's two BodyData instances.
        /// `MapBodyInfoToChaFile` ends with `ChangeBustSoftness(bodyData.Softness)` +
        /// `ChangeBustGravity(bodyData.Weight)`, so those two fields get reverted to the card's
        /// values on every RecalculateBody unless they are mirrored here (2026-12-13).
        /// </summary>
        private static void MirrorPushupPhysics(MonoBehaviour pu, UnifiedSnapshot snap)
        {
            if (object.ReferenceEquals(pu, null) || object.ReferenceEquals(snap, null)) return;
            if (!snap.HasBustPhysics) return;
            foreach (string field in new[] { "BaseData", "LoadedBaseData" })
            {
                object data = Get(pu, field);
                if (object.ReferenceEquals(data, null)) continue;
                Set(data, "Softness", snap.BustSoftness);
                Set(data, "Weight", snap.BustWeight);
            }
        }

        /// <summary>
        /// Push the snapshot's bust values into the Pushup cloth data sets of EVERY outfit that
        /// carries "advanced" pushup (UseAdvanced = true). Without this the outfit's own BodyData
        /// wins over the sliders and a bust apply looks like a no-op.
        /// Returns how many ClothData instances were updated.
        /// </summary>
        private static int MirrorPushupClothData(MonoBehaviour pu, UnifiedSnapshot snap)
        {
            int fixedCount = 0;
            string[] names =
            {
                "Size", "VerticalPosition", "HorizontalAngle", "HorizontalPosition",
                "VerticalAngle", "Depth", "Roundness", "AreolaDepth", "NippleWidth", "NippleDepth"
            };
            int[] bust = BustIndices;
            int n = Math.Min(bust.Length, snap.BodySliders.Length);
            foreach (string dictName in new[] { "BraDataDictionary", "TopDataDictionary" })
            {
                IDictionary dict = Get(pu, dictName) as IDictionary;
                if (object.ReferenceEquals(dict, null)) continue;
                foreach (DictionaryEntry entry in dict)
                {
                    object cloth = entry.Value;
                    if (object.ReferenceEquals(cloth, null)) continue;
                    object adv = Get(cloth, "UseAdvanced");
                    if (!(adv is bool) || !(bool)adv) continue;    // only the overriders
                    for (int k = 0; k < n; k++)
                        Set(cloth, names[k], snap.BodySliders[bust[k]]);
                    // Advanced 模式会把 ClothData 的整具 BodyData 复制给 CurrentPushupData，
                    // 所以软度/重量也必须跟着改，否则 MapBodyInfoToChaFile 又把它们写回旧值。
                    if (snap.HasBustPhysics)
                    {
                        Set(cloth, "Softness", snap.BustSoftness);
                        Set(cloth, "Weight", snap.BustWeight);
                    }
                    fixedCount++;
                }
            }
            return fixedCount;
        }

        /// <summary>After a bust apply, compare the live sliders with the snapshot and explain any
        /// difference caused by Pushup's clothing push-down (a designed feature, not a bug).</summary>
        private static void ReportPushupOverride(ChaControl cha, UnifiedSnapshot snap, int clothFixed)
        {
            try
            {
                object body = Get(Get(cha.chaFile, "custom"), "body");
                float[] cur = Get(body, "shapeValueBody") as float[];
                if (object.ReferenceEquals(cur, null)) return;
                int[] bust = BustIndices;
                int diff = 0;
                for (int i = 0; i < bust.Length; i++)
                {
                    int idx = bust[i];
                    if (idx >= cur.Length || idx >= snap.BodySliders.Length) continue;
                    if (Math.Abs(cur[idx] - snap.BodySliders[idx]) > 0.0005f) diff++;
                }
                // 软度/重量是独立字段（bustSoftness / bustWeight），Pushup 也会覆盖它们
                if (snap.HasBustPhysics)
                {
                    if (Math.Abs(ToFloat(Get(body, "bustSoftness")) - snap.BustSoftness) > 0.0005f) diff++;
                    if (Math.Abs(ToFloat(Get(body, "bustWeight")) - snap.BustWeight) > 0.0005f) diff++;
                }
                if (diff == 0)
                {
                    if (clothFixed > 0)
                        UnifiedClipboardPlugin.LogInfo("[Unified] Pushup 衣物推挤数据已同步（" + clothFixed
                            + " 套服装），胸部数值与快照一致");
                    return;
                }
                string msg = Loc.F(
                    "胸部有 {0}/10 项与快照不同：Pushup 的衣物推挤按衣服的柔软度/托举/挤压设置重新计算了滑块"
                    + "（这是 Pushup 的设计）。想要完全一致，请在 Pushup 面板把该服装的推挤设为中性，或关掉 Advanced。",
                    "{0}/10 bust sliders differ from the snapshot: Pushup's clothing push recomputed them from the "
                    + "outfit's firmness/lift/squeeze settings (by design). For an exact match, set that outfit's "
                    + "pushup to neutral in the Pushup panel, or turn its Advanced mode off.", diff);
                UnifiedClipboardPlugin.LogInfo("[Unified] " + msg);
            }
            catch (Exception ex) { UnifiedClipboardPlugin.LogWarning("[Unified] pushup report failed: " + ex.Message); }
        }

        /// <summary>Write one named Pushup BodyData field; tolerates a build without it.</summary>
        private static void SetPushupField(MonoBehaviour pu, string dataField, string property, float value)
        {
            if (object.ReferenceEquals(pu, null)) return;
            object data = Get(pu, dataField);
            if (object.ReferenceEquals(data, null)) return;
            Set(data, property, value);
        }

        private static MonoBehaviour FindPushup(GameObject root)
        {
            if (object.ReferenceEquals(root, null)) return null;
            try
            {
                MonoBehaviour[] all = root.GetComponentsInChildren<MonoBehaviour>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    MonoBehaviour mb = all[i];
                    if (object.ReferenceEquals(mb, null)) continue;
                    Type t = mb.GetType();
                    string full = (t.FullName ?? "") + "|" + (t.Name ?? "");
                    if (full.IndexOf("PushupController", StringComparison.Ordinal) >= 0) return mb;
                }
            }
            catch { }
            return null;
        }

        private static BoneController GetBoneController(ChaControl cha)
        {
            if (object.ReferenceEquals(cha, null) || object.ReferenceEquals(cha.gameObject, null)) return null;
            try { return cha.gameObject.GetComponent<BoneController>(); }
            catch { return null; }
        }

        /// <summary>Face slider defaults, read from a freshly constructed ChaFileFace (cf_faceInitValue).</summary>
        private static float[] _faceDefaults;

        private static float[] FaceDefaults()
        {
            if (!ReferenceEquals(_faceDefaults, null)) return _faceDefaults;
            try
            {
                var fresh = new ChaFileFace();
                _faceDefaults = fresh.shapeValueFace;
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] could not build face defaults, falling back to 0.5: " + ex.Message);
                _faceDefaults = new float[52];
                for (int i = 0; i < _faceDefaults.Length; i++) _faceDefaults[i] = 0.5f;
            }
            return _faceDefaults;
        }

        // ==================================================================
        // reflection helpers (Mono 3.5 safe: no Type == null comparisons)
        // ==================================================================

        internal static object Get(object obj, string name)
        {
            if (object.ReferenceEquals(obj, null)) return null;
            try
            {
                Type t = obj.GetType();
                BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo f = t.GetField(name, bf);
                if (!object.ReferenceEquals(f, null)) return f.GetValue(obj);
                PropertyInfo p = t.GetProperty(name, bf);
                if (!object.ReferenceEquals(p, null) && p.CanRead) return p.GetValue(obj, null);
            }
            catch { }
            return null;
        }

        private static bool Set(object obj, string name, object value)
        {
            if (object.ReferenceEquals(obj, null)) return false;
            try
            {
                Type t = obj.GetType();
                BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo f = t.GetField(name, bf);
                if (!object.ReferenceEquals(f, null)) { f.SetValue(obj, ConvertTo(value, f.FieldType)); return true; }
                PropertyInfo p = t.GetProperty(name, bf);
                if (!object.ReferenceEquals(p, null) && p.CanWrite) { p.SetValue(obj, ConvertTo(value, p.PropertyType), null); return true; }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Invoke a game method by name.
        ///
        /// A missing method is reported, not ignored. That is deliberate: an earlier version
        /// silently swallowed "method not found", which let a whole batch of misspelled calls
        /// (ChangeSettingNipId instead of ChangeSettingNip, etc.) look like they were working
        /// while doing nothing at all. Missing members must be visible in the log.
        /// </summary>
        private static bool Call(object obj, string method, object[] args = null)
        {
            if (object.ReferenceEquals(obj, null)) return false;
            try
            {
                Type t = obj.GetType();
                BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo[] methods = t.GetMethods(bf);
                for (int i = 0; i < methods.Length; i++)
                {
                    MethodInfo m = methods[i];
                    if (m.Name != method) continue;
                    ParameterInfo[] ps = m.GetParameters();
                    int want = ReferenceEquals(args, null) ? 0 : args.Length;
                    if (ps.Length != want) continue;
                    m.Invoke(obj, args);
                    return true;
                }
                UnifiedClipboardPlugin.Detail("[Unified] no member " + t.Name + "." + method + "/"
                    + (args == null ? 0 : args.Length) + " on the target — call skipped");
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] " + method + " failed: " + ex.Message);
            }
            return false;
        }

        private static object ConvertTo(object value, Type target)
        {
            try
            {
                if (object.ReferenceEquals(value, null)) return null;
                if (target.IsInstanceOfType(value)) return value;
                if (target.IsEnum) return Enum.ToObject(target, value);
                return Convert.ChangeType(value, target);
            }
            catch { return value; }
        }

        private static float[] ReadColor(object holder, string field)
        {
            object v = Get(holder, field);
            if (object.ReferenceEquals(v, null)) return null;
            try
            {
                Color c = (Color)v;
                return new float[] { c.r, c.g, c.b, c.a };
            }
            catch { return null; }
        }

        /// <summary>Read a UnityEngine.Vector4 field as four floats (moleLayout etc).</summary>
        private static float[] ReadVector4(object holder, string field)
        {
            object v = Get(holder, field);
            if (object.ReferenceEquals(v, null)) return null;
            try
            {
                Vector4 q = (Vector4)v;
                return new float[] { q.x, q.y, q.z, q.w };
            }
            catch { return null; }
        }

        private static bool WriteVector4(object holder, string field, float[] xyzw)
        {
            object v = Get(holder, field);
            if (object.ReferenceEquals(v, null) || ReferenceEquals(xyzw, null) || xyzw.Length < 4) return false;
            try
            {
                Vector4 q = (Vector4)v;
                q.x = xyzw[0]; q.y = xyzw[1]; q.z = xyzw[2]; q.w = xyzw[3];
                return Set(holder, field, q);
            }
            catch { return false; }
        }

        private static bool WriteColor(object holder, string field, float[] rgba)
        {
            object v = Get(holder, field);
            if (object.ReferenceEquals(v, null) || ReferenceEquals(rgba, null)) return false;
            try
            {
                Color c = (Color)v;
                c.r = rgba[0]; c.g = rgba[1]; c.b = rgba[2]; c.a = rgba[3];
                return Set(holder, field, c);
            }            catch { return false; }
        }

        /// <summary>
        /// Read a Vector4[] as an array of 4-float arrays (ChaFileBody.paintLayout).
        ///
        /// A generic "array of structs" reader would need reflection per element; there are only a
        /// handful of paint layers, so the direct cast is both simpler and faster. Sizes are NOT
        /// assumed: the array length comes from the game.
        /// </summary>
        private static float[][] ReadVector4Array(object holder, string field)
        {
            object v = Get(holder, field);
            if (object.ReferenceEquals(v, null)) return null;
            try
            {
                Vector4[] arr = (Vector4[])v;
                float[][] result = new float[arr.Length][];
                for (int i = 0; i < arr.Length; i++)
                    result[i] = new float[] { arr[i].x, arr[i].y, arr[i].z, arr[i].w };
                return result;
            }
            catch { return null; }
        }

        /// <summary>Write a Vector4[] back. Same trap as WriteColorArray: writing into a copy of
        /// the array is silently lost, so the array read back from the holder is mutated in place
        /// and then Set() back onto it. Length is the game's; extra stored entries are ignored and
        /// a null element leaves that layer as it is.</summary>
        private static bool WriteVector4Array(object holder, string field, float[][] xyzw)
        {
            object v = Get(holder, field);
            if (object.ReferenceEquals(v, null) || ReferenceEquals(xyzw, null)) return false;
            try
            {
                Vector4[] arr = (Vector4[])v;
                int n = Math.Min(arr.Length, xyzw.Length);
                for (int i = 0; i < n; i++)
                {
                    if (ReferenceEquals(xyzw[i], null) || xyzw[i].Length < 4) continue;
                    Vector4 q = arr[i];
                    q.x = xyzw[i][0]; q.y = xyzw[i][1]; q.z = xyzw[i][2]; q.w = xyzw[i][3];
                    arr[i] = q;
                }
                return Set(holder, field, arr);
            }
            catch { return false; }
        }

        private static float[][] ReadColorArray(object holder, string field)
        {
            object v = Get(holder, field);
            if (object.ReferenceEquals(v, null)) return null;
            try
            {
                Color[] arr = (Color[])v;
                float[][] result = new float[arr.Length][];
                for (int i = 0; i < arr.Length; i++)
                    result[i] = new float[] { arr[i].r, arr[i].g, arr[i].b, arr[i].a };
                return result;
            }
            catch { return null; }
        }

        /// <summary>Write a colour array back onto the holder (the counterpart of ReadColorArray —
        /// without it every array write landed in a temporary copy and was silently lost).</summary>
        private static bool WriteColorArray(object holder, string field, float[][] rgba)
        {
            object v = Get(holder, field);
            if (object.ReferenceEquals(v, null) || ReferenceEquals(rgba, null)) return false;
            try
            {
                Color[] arr = (Color[])v;
                int n = Math.Min(arr.Length, rgba.Length);
                for (int i = 0; i < n; i++)
                {
                    if (ReferenceEquals(rgba[i], null)) continue;
                    arr[i] = new Color(rgba[i][0], rgba[i][1], rgba[i][2], rgba[i][3]);
                }
                return Set(holder, field, arr);
            }
            catch { return false; }
        }

        private static float ToFloat(object v)
        {
            try { return Convert.ToSingle(v); }
            catch { return 0f; }
        }

        private static int ToInt(object v)
        {
            try { return Convert.ToInt32(v); }
            catch { return 0; }
        }

        // ==================================================================
        // diff / compare
        // ==================================================================

        /// <summary>One differing field in a snapshot-vs-live comparison.</summary>
        public class DiffRow
        {
            public string Group;      // 头部 / 身体 / 胸部 / 颜色 / 骨骼 / 材质
            public string Field;      // e.g. "脸部滑块[3]" / "skinMainColor" / "cf_j_head.ScaleX"
            public string Expected;   // what the snapshot holds
            public string Actual;     // what the character holds now
            public float Delta;       // numeric delta where meaningful, else 0
        }

        /// <summary>
        /// Compare a snapshot against a live character and report every difference.
        ///
        /// Ported from the two per-plugin Compare tools (Body Data Clipboard Pro's body/face
        /// differ and KKABMX Clipboard's four-way bone differ), unified into one implementation
        /// over the snapshot model — so it can compare ANY stored snapshot against ANY character,
        /// not just the last clipboard entry. Thresholds are per-family: slider/bone numerics use
        /// an epsilon, colours compare channel-wise.
        ///
        /// This is the tool the repo's own workflow needed repeatedly ("the value looks right,
        /// is the character actually holding it?"), and it is read-only: nothing is written.
        /// </summary>
        internal static List<DiffRow> Compare(UnifiedSnapshot snap, ChaControl cha)
        {
            var rows = new List<DiffRow>();
            if (object.ReferenceEquals(snap, null) || object.ReferenceEquals(cha, null)
                || object.ReferenceEquals(cha.chaFile, null)) return rows;

            const float EPS = 0.0005f;
            try
            {
                object custom = Get(cha.chaFile, "custom");
                object body = Get(custom, "body");
                object face = Get(custom, "face");

                // ---- head: face sliders ----
                if (snap.HasFaceSliders)
                {
                    float[] cur = Get(face, "shapeValueFace") as float[];
                    if (!ReferenceEquals(cur, null))
                    {
                        int n = Math.Min(cur.Length, snap.FaceSliders.Length);
                        for (int i = 0; i < n; i++)
                        {
                            float d = cur[i] - snap.FaceSliders[i];
                            if (Math.Abs(d) <= EPS) continue;
                            rows.Add(new DiffRow { Group = "头部", Field = "脸部滑块[" + i + "]",
                                Expected = snap.FaceSliders[i].ToString("F4"), Actual = cur[i].ToString("F4"), Delta = d });
                        }
                    }
                }

                // ---- body + bust sliders ----
                bool legacySnap = snap.CaptureVersion < 1;
                if (snap.HasBodySliders)
                {
                    float[] cur = Get(body, "shapeValueBody") as float[];
                    if (!ReferenceEquals(cur, null))
                    {
                        int n = Math.Min(cur.Length, snap.BodySliders.Length);
                        for (int i = 0; i < n; i++)
                        {
                            // head_size lives in HeadSize for new snapshots; the copy inside their
                            // BodySliders array is merely whatever the source character had at
                            // capture time and is never applied, so it must not be diffed either.
                            if (i == HeadSizeIndex && !legacySnap) continue;

                            float d = cur[i] - snap.BodySliders[i];
                            if (Math.Abs(d) <= EPS) continue;
                            bool bust = false;
                            for (int b = 0; b < BustIndices.Length; b++) if (BustIndices[b] == i) { bust = true; break; }
                            rows.Add(new DiffRow { Group = bust ? "胸部" : SliderGroups.PartLabel(i),
                                Field = "身体滑块[" + i + "] " + SliderGroups.Name(i),
                                Expected = snap.BodySliders[i].ToString("F4"), Actual = cur[i].ToString("F4"), Delta = d });
                        }
                    }
                }

                // ---- head size (its own option since 2026-10-27) ----
                if (snap.HasHeadSize && !legacySnap)
                {
                    float[] cur = Get(body, "shapeValueBody") as float[];
                    if (!ReferenceEquals(cur, null) && cur.Length > HeadSizeIndex)
                    {
                        float d = cur[HeadSizeIndex] - snap.HeadSize;
                        if (Math.Abs(d) > EPS)
                            rows.Add(new DiffRow { Group = "头部大小", Field = "头大小 (身体滑块[" + HeadSizeIndex + "])",
                                Expected = snap.HeadSize.ToString("F4"), Actual = cur[HeadSizeIndex].ToString("F4"), Delta = d });
                    }
                }

                // ---- bust physics ----
                if (snap.HasBustPhysics)
                {
                    float soft = ToFloat(Get(body, "bustSoftness"));
                    float weight = ToFloat(Get(body, "bustWeight"));
                    if (Math.Abs(soft - snap.BustSoftness) > EPS)
                        rows.Add(new DiffRow { Group = "胸部", Field = "bustSoftness",
                            Expected = snap.BustSoftness.ToString("F4"), Actual = soft.ToString("F4"), Delta = soft - snap.BustSoftness });
                    if (Math.Abs(weight - snap.BustWeight) > EPS)
                        rows.Add(new DiffRow { Group = "胸部", Field = "bustWeight",
                            Expected = snap.BustWeight.ToString("F4"), Actual = weight.ToString("F4"), Delta = weight - snap.BustWeight });
                }

                // ---- colours ----
                foreach (KeyValuePair<string, float[]> kv in snap.BodyColors)
                {
                    float[] cur = ReadColor(body, kv.Key);
                    AppendColorDiff(rows, "身体颜色", "body." + kv.Key, kv.Value, cur);
                }
                foreach (KeyValuePair<string, float[]> kv in snap.FaceColors)
                {
                    float[] cur = ReadColor(face, kv.Key);
                    // ホクロ moved to 妆容 (2026-12-27): the diff should say which group owns it.
                    AppendColorDiff(rows, kv.Key == MoleColorField ? "妆容" : "头部颜色", "face." + kv.Key, kv.Value, cur);
                }
                foreach (KeyValuePair<string, int> kv in snap.Ints)
                {
                    int cur = ToInt(Get(body, kv.Key));
                    if (cur != kv.Value)
                        rows.Add(new DiffRow { Group = "身体颜色", Field = kv.Key,
                            Expected = kv.Value.ToString(), Actual = cur.ToString(), Delta = cur - kv.Value });
                }
                foreach (KeyValuePair<string, float> kv in snap.Floats)
                {
                    float cur = ToFloat(Get(body, kv.Key));
                    if (Math.Abs(cur - kv.Value) > EPS)
                        rows.Add(new DiffRow { Group = "身体颜色", Field = kv.Key,
                            Expected = kv.Value.ToString("F4"), Actual = cur.ToString("F4"), Delta = cur - kv.Value });
                }
                foreach (KeyValuePair<string, bool> kv in snap.Bools)
                {
                    object raw = Get(body, kv.Key);
                    bool cur = !ReferenceEquals(raw, null) && (bool)raw;
                    if (cur != kv.Value)
                        rows.Add(new DiffRow { Group = "身体颜色", Field = kv.Key,
                            Expected = kv.Value.ToString(), Actual = cur.ToString(), Delta = 0f });
                }
                // paintLayout (Vector4[]) — compare layer by layer so a shifted tattoo shows up.
                foreach (KeyValuePair<string, float[][]> kv in snap.Vector4Arrays)
                {
                    float[][] cur = ReadVector4Array(body, kv.Key);
                    if (ReferenceEquals(cur, null)) { rows.Add(new DiffRow { Group = "身体颜色", Field = kv.Key + " (读不到)", Expected = "有", Actual = "无", Delta = 0f }); continue; }
                    int n = Math.Min(cur.Length, kv.Value.Length);
                    for (int i = 0; i < n; i++)
                    {
                        if (ReferenceEquals(kv.Value[i], null) || ReferenceEquals(cur[i], null)) continue;
                        for (int k = 0; k < Math.Min(kv.Value[i].Length, cur[i].Length); k++)
                        {
                            float d = cur[i][k] - kv.Value[i][k];
                            if (Math.Abs(d) <= EPS) continue;
                            rows.Add(new DiffRow { Group = "身体颜色", Field = kv.Key + "[" + i + "]." + "xyzw"[k],
                                Expected = kv.Value[i][k].ToString("F4"), Actual = cur[i][k].ToString("F4"), Delta = d });
                        }
                    }
                }
                // 头部颜色 的贴图选择/位置/标志 (2026-10-27 + 2026-10-30 additions)
                foreach (KeyValuePair<string, int> kv in snap.FaceInts)
                {
                    int cur = ToInt(Get(face, kv.Key));
                    if (cur != kv.Value)
                        rows.Add(new DiffRow { Group = kv.Key == MoleIdField ? "妆容" : "头部颜色", Field = "face." + kv.Key,
                            Expected = kv.Value.ToString(), Actual = cur.ToString(), Delta = cur - kv.Value });
                }
                foreach (KeyValuePair<string, float> kv in snap.FaceFloats)
                {
                    float cur = ToFloat(Get(face, kv.Key));
                    if (Math.Abs(cur - kv.Value) > EPS)
                        rows.Add(new DiffRow { Group = "头部颜色", Field = "face." + kv.Key,
                            Expected = kv.Value.ToString("F4"), Actual = cur.ToString("F4"), Delta = cur - kv.Value });
                }
                foreach (KeyValuePair<string, bool> kv in snap.FaceBools)
                {
                    object raw = Get(face, kv.Key);
                    bool cur = !ReferenceEquals(raw, null) && (bool)raw;
                    if (cur != kv.Value)
                        rows.Add(new DiffRow { Group = "头部颜色", Field = "face." + kv.Key,
                            Expected = kv.Value.ToString(), Actual = cur.ToString(), Delta = 0f });
                }
                foreach (KeyValuePair<string, bool> kv in snap.FaceFlags)
                {
                    object raw = Get(face, kv.Key);
                    if (ReferenceEquals(raw, null)) continue;
                    bool cur = (bool)raw;
                    if (cur != kv.Value)
                        rows.Add(new DiffRow { Group = "头部颜色", Field = "face." + kv.Key,
                            Expected = kv.Value.ToString(), Actual = cur.ToString(), Delta = 0f });
                }
                foreach (KeyValuePair<string, float[]> kv in snap.FaceLayout)
                {
                    float[] cur = ReadVector4(face, kv.Key);
                    string grp = kv.Key == FaceLayoutField ? "妆容" : "头部颜色";
                    for (int k = 0; k < kv.Value.Length; k++)
                    {
                        float c = (ReferenceEquals(cur, null) || k >= cur.Length) ? 0f : cur[k];
                        if (Math.Abs(c - kv.Value[k]) > EPS)
                            rows.Add(new DiffRow { Group = grp, Field = "face." + kv.Key + "." + "xyzw"[k],
                                Expected = kv.Value[k].ToString("F4"), Actual = c.ToString("F4"), Delta = c - kv.Value[k] });
                    }
                }

                // ---- 妆容 (baseMakeup = ChaFileMakeup, 2026-12-27) ----
                if (snap.MakeupInts.Count + snap.MakeupColors.Count + snap.MakeupIntArrays.Count
                    + snap.MakeupColorArrays.Count + snap.MakeupLayouts.Count > 0)
                {
                    object makeup = Get(face, "baseMakeup");
                    if (object.ReferenceEquals(makeup, null))
                    {
                        rows.Add(new DiffRow { Group = "妆容", Field = "face.baseMakeup", Expected = "有", Actual = "无", Delta = 0f });
                    }
                    else
                    {
                        foreach (KeyValuePair<string, int> kv in snap.MakeupInts)
                        {
                            int cur = ToInt(Get(makeup, kv.Key));
                            if (cur != kv.Value)
                                rows.Add(new DiffRow { Group = "妆容", Field = "makeup." + kv.Key,
                                    Expected = kv.Value.ToString(), Actual = cur.ToString(), Delta = cur - kv.Value });
                        }
                        foreach (KeyValuePair<string, float[]> kv in snap.MakeupColors)
                        {
                            float[] cur = ReadColor(makeup, kv.Key);
                            AppendColorDiff(rows, "妆容", "makeup." + kv.Key, kv.Value, cur);
                        }
                        foreach (KeyValuePair<string, int[]> kv in snap.MakeupIntArrays)
                        {
                            int[] cur = Get(makeup, kv.Key) as int[];
                            if (ReferenceEquals(cur, null)) continue;
                            int n = Math.Min(cur.Length, kv.Value.Length);
                            for (int i = 0; i < n; i++)
                            {
                                if (cur[i] == kv.Value[i]) continue;
                                rows.Add(new DiffRow { Group = "妆容", Field = "makeup." + kv.Key + "[" + i + "]",
                                    Expected = kv.Value[i].ToString(), Actual = cur[i].ToString(), Delta = cur[i] - kv.Value[i] });
                            }
                        }
                        foreach (KeyValuePair<string, float[][]> kv in snap.MakeupColorArrays)
                        {
                            float[][] cur = ReadColorArray(makeup, kv.Key);
                            if (ReferenceEquals(cur, null)) continue;
                            int n = Math.Min(cur.Length, kv.Value.Length);
                            for (int i = 0; i < n; i++)
                            {
                                if (ReferenceEquals(kv.Value[i], null) || ReferenceEquals(cur[i], null)) continue;
                                for (int k = 0; k < Math.Min(kv.Value[i].Length, cur[i].Length); k++)
                                {
                                    float d = cur[i][k] - kv.Value[i][k];
                                    if (Math.Abs(d) <= EPS) continue;
                                    rows.Add(new DiffRow { Group = "妆容", Field = "makeup." + kv.Key + "[" + i + "]." + "rgba"[k],
                                        Expected = kv.Value[i][k].ToString("F4"), Actual = cur[i][k].ToString("F4"), Delta = d });
                                }
                            }
                        }
                        foreach (KeyValuePair<string, float[][]> kv in snap.MakeupLayouts)
                        {
                            float[][] cur = ReadVector4Array(makeup, kv.Key);
                            if (ReferenceEquals(cur, null)) continue;
                            int n = Math.Min(cur.Length, kv.Value.Length);
                            for (int i = 0; i < n; i++)
                            {
                                if (ReferenceEquals(kv.Value[i], null) || ReferenceEquals(cur[i], null)) continue;
                                for (int k = 0; k < Math.Min(kv.Value[i].Length, cur[i].Length); k++)
                                {
                                    float d = cur[i][k] - kv.Value[i][k];
                                    if (Math.Abs(d) <= EPS) continue;
                                    rows.Add(new DiffRow { Group = "妆容", Field = "makeup." + kv.Key + "[" + i + "]." + "xyzw"[k],
                                        Expected = kv.Value[i][k].ToString("F4"), Actual = cur[i][k].ToString("F4"), Delta = d });
                                }
                            }
                        }
                    }
                }

                // ---- bones ----
                BoneController bc = GetBoneController(cha);
                if (!object.ReferenceEquals(bc, null) && snap.Bones.Count > 0)
                {
                    var live = new Dictionary<string, BoneModifier>();
                    foreach (BoneModifier mod in bc.GetAllModifiers())
                    {
                        if (object.ReferenceEquals(mod, null) || mod.IsEmpty()) continue;
                        string key = mod.BoneName;
                        if (!live.ContainsKey(key)) live[key] = mod;
                    }
                    for (int i = 0; i < snap.Bones.Count; i++)
                    {
                        BoneEntry e = snap.Bones[i];
                        if (object.ReferenceEquals(e, null) || string.IsNullOrEmpty(e.Name)) continue;
                        BoneModifier mod;
                        if (!live.ContainsKey(e.Name))
                        {
                            rows.Add(new DiffRow { Group = "骨骼", Field = e.Name + " (缺失)",
                                Expected = "有编辑", Actual = "无", Delta = 0f });
                            continue;
                        }
                        mod = live[e.Name];
                        // Compare every outfit slot this entry covers; a legacy entry covers slot 0
                        // only, so the diff reports exactly what an apply would touch.
                        BoneCoordCopy.Slot[] want = BoneEntryOps.SlotsOf(e);
                        for (int ci = 0; ci < want.Length; ci++)
                        {
                            BoneCoordCopy.Slot s = want[ci];
                            if (object.ReferenceEquals(s, null)) continue;
                            BoneModifierData data = BoneCoordCopy.DataAt(mod, ci);
                            if (object.ReferenceEquals(data, null)) continue;
                            string pfx = e.Name + (want.Length > 1 ? "[坐标" + ci + "]" : "");
                            AppendBoneDiff(rows, pfx + ".ScaleX", s.ScaleX, data.ScaleModifier.x, EPS);
                            AppendBoneDiff(rows, pfx + ".ScaleY", s.ScaleY, data.ScaleModifier.y, EPS);
                            AppendBoneDiff(rows, pfx + ".ScaleZ", s.ScaleZ, data.ScaleModifier.z, EPS);
                            AppendBoneDiff(rows, pfx + ".PosX", s.PosX, data.PositionModifier.x, EPS);
                            AppendBoneDiff(rows, pfx + ".PosY", s.PosY, data.PositionModifier.y, EPS);
                            AppendBoneDiff(rows, pfx + ".PosZ", s.PosZ, data.PositionModifier.z, EPS);
                            AppendBoneDiff(rows, pfx + ".RotX", s.RotX, data.RotationModifier.x, EPS);
                            AppendBoneDiff(rows, pfx + ".RotY", s.RotY, data.RotationModifier.y, EPS);
                            AppendBoneDiff(rows, pfx + ".RotZ", s.RotZ, data.RotationModifier.z, EPS);
                            AppendBoneDiff(rows, pfx + ".Length", s.Length, data.LengthModifier, EPS);
                        }
                        live.Remove(e.Name);
                    }
                    foreach (KeyValuePair<string, BoneModifier> kv in live)
                        rows.Add(new DiffRow { Group = "骨骼", Field = kv.Key + " (多余)",
                            Expected = "无", Actual = "有编辑", Delta = 0f });
                }

                // ---- materials ----
                if (MaterialSupport.Available && !ReferenceEquals(snap.Materials, null) && snap.Materials.Count > 0)
                {
                    List<string> missing;
                    // Compare only the groups this snapshot actually carries; asking for all three
                    // would report every unticked 其他材质 as a difference.
                    int declared = (ReferenceEquals(snap.Captured, null) ? MaterialGroups.PartAll
                                    : snap.Captured.EffectiveMaterialParts());
                    int groups = 0;
                    foreach (string name in snap.Materials.Keys)
                    {
                        int cls = MaterialGroups.Classify(name);
                        if (cls != 0 && (cls & declared) != 0) groups |= cls;
                    }
                    Dictionary<string, MaterialPayload> liveMats = MaterialSupport.CaptureMaterials(cha, groups, out missing);
                    foreach (string name in snap.Materials.Keys)
                    {
                        if (ReferenceEquals(liveMats, null) || !liveMats.ContainsKey(name))
                            rows.Add(new DiffRow { Group = MaterialGroups.PartLabel(MaterialGroups.Classify(name)),
                                Field = name, Expected = "有编辑", Actual = "无", Delta = 0f });
                    }
                    foreach (string name in (ReferenceEquals(liveMats, null) ? new List<string>() : new List<string>(liveMats.Keys)))
                    {
                        if (!snap.Materials.ContainsKey(name))
                            rows.Add(new DiffRow { Group = MaterialGroups.PartLabel(MaterialGroups.Classify(name)),
                                Field = name, Expected = "无", Actual = "有编辑", Delta = 0f });
                    }
                }
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] compare failed: " + ex.Message);
            }
            return rows;
        }

        private static void AppendColorDiff(List<DiffRow> rows, string group, string field, float[] expected, float[] actual)
        {
            if (ReferenceEquals(expected, null)) return;
            if (ReferenceEquals(actual, null))
            {
                rows.Add(new DiffRow { Group = group, Field = field, Expected = "颜色", Actual = "缺失", Delta = 0f });
                return;
            }
            int n = Math.Min(expected.Length, actual.Length);
            for (int i = 0; i < n; i++)
            {
                float d = actual[i] - expected[i];
                if (Math.Abs(d) <= 0.002f) continue;
                string ch = i == 0 ? "r" : i == 1 ? "g" : i == 2 ? "b" : "a";
                rows.Add(new DiffRow { Group = group, Field = field + "." + ch,
                    Expected = expected[i].ToString("F3"), Actual = actual[i].ToString("F3"), Delta = d });
            }
        }

        private static void AppendBoneDiff(List<DiffRow> rows, string field, float expected, float actual, float eps)
        {
            float d = actual - expected;
            if (Math.Abs(d) <= eps) return;
            rows.Add(new DiffRow { Group = "骨骼", Field = field,
                Expected = expected.ToString("F4"), Actual = actual.ToString("F4"), Delta = d });
        }

        /// <summary>Human-readable summary of a Compare() result (mirrors ApplyResult.Summary).</summary>
        internal static string DiffSummary(List<DiffRow> rows)
        {
            if (ReferenceEquals(rows, null) || rows.Count == 0) return "一致（0 处差异）";
            var byGroup = new Dictionary<string, int>();
            for (int i = 0; i < rows.Count; i++)
            {
                string g = rows[i].Group ?? "?";
                byGroup[g] = (byGroup.ContainsKey(g) ? byGroup[g] : 0) + 1;
            }
            var parts = new List<string>();
            foreach (KeyValuePair<string, int> kv in byGroup) parts.Add(kv.Key + " " + kv.Value);
            return rows.Count + " 处差异（" + string.Join("、", parts.ToArray()) + "）";
        }
    }

    // ==================================================================
    // bridge facade (MCP remote control)
    // ==================================================================

    /// <summary>
    /// Public, stable surface for the MCP bridge. Everything the bridge needs goes through here
    /// rather than poking at the engine's internals, so the bridge and the UI share one path:
    /// a capture done from MCP is the same capture the button does.
    ///
    /// The legacy plugins were reached by reflecting private static fields (_entries) and UI
    /// toggles (_cSize, _fScale, ...). That contract is why deleting them would have broken the
    /// AI chain — this class is its replacement, with names that say what they do.
    /// </summary>
    public static class BridgeFacade
    {
        /// <summary>Ensure the on-disk snapshot list is loaded (idempotent).</summary>
        public static void EnsureLoaded() { UnifiedStore.EnsureLoaded(); }

        /// <summary>Number of stored snapshots.</summary>
        public static int SnapshotCount { get { UnifiedStore.EnsureLoaded(); return UnifiedStore.Snapshots.Count; } }

        /// <summary>Snapshot labels, in order. Empty string for a null label.</summary>
        public static string[] SnapshotLabels()
        {
            UnifiedStore.EnsureLoaded();
            var labels = new string[UnifiedStore.Snapshots.Count];
            for (int i = 0; i < labels.Length; i++)
            {
                UnifiedSnapshot s = UnifiedStore.Snapshots[i];
                labels[i] = (object.ReferenceEquals(s, null) || string.IsNullOrEmpty(s.Label)) ? "" : s.Label;
            }
            return labels;
        }

        /// <summary>Capture the target into a new snapshot and persist it. Returns the index, or -1.</summary>
        public static int CaptureToStore(ChaControl cha, ClipOptions opt, string label)
        {
            try
            {
                UnifiedStore.EnsureLoaded();
                if (object.ReferenceEquals(cha, null)) return -1;
                UnifiedSnapshot snap = UnifiedEngine.Capture(cha, opt ?? new ClipOptions());
                if (!string.IsNullOrEmpty(label)) snap.Label = label;
                // AddAndSave：保存失败即回滚内存加入（否则内存/磁盘不一致，后续操作前提错误）
                if (!UnifiedStore.AddAndSave(snap)) return -1;
                return UnifiedStore.Snapshots.Count - 1;
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] BridgeFacade.CaptureToStore failed: " + ex.Message);
                return -1;
            }
        }

        /// <summary>
        /// Delete one snapshot. Returns true when something was removed **and persisted**.
        /// expectedLabel（可选）：调用方持有列表时把当时看到的标签传进来 —— 不符即拒绝
        /// （V5 审计 C7：索引可能是过期/错位的，身份校验不能只靠索引）。
        /// 删除与恢复都写审计日志（V6 §二）。
        /// </summary>
        /// <summary>
        /// Delete one snapshot (legacy signature). ⚠️ 必须是**恰好 1 个参数**：MCP 桥的
        /// InvokeFacade 按 `名字 + 参数个数` 反射查找（BodyBridge.cs），旧版曾在这里用
        /// `string expectedLabel = null` 默认参数 —— C# 默认参数**不生成重载**，方法仍是 2 参，
        /// 桥传 1 个参数就会 "facade member not found: DeleteSnapshot/1"（2026-10-11 真机验收抓到）。
        /// </summary>
        public static bool DeleteSnapshot(int index)
        {
            return DeleteSnapshot(index, null);
        }

        /// <summary>Delete one snapshot with identity check（expectedLabel 不符即拒绝）。</summary>
        public static bool DeleteSnapshot(int index, string expectedLabel)
        {
            try
            {
                UnifiedStore.EnsureLoaded();
                return UnifiedStore.DeleteAtAndSave(index, expectedLabel);
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] BridgeFacade.DeleteSnapshot failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Rename one snapshot (label only — the captured data is untouched).
        /// Returns true only when the new label was persisted.
        ///
        /// Two parameters on purpose: the MCP bridge matches facade members by name + arity,
        /// and a C# default argument does not create a 1-arg overload (the DeleteSnapshot/1 bug
        /// documented above).  Callers that do not hold a label pass null.
        /// </summary>
        public static bool RenameSnapshot(int index, string newLabel, string expectedLabel)
        {
            try
            {
                UnifiedStore.EnsureLoaded();
                return UnifiedStore.RenameAndSave(index, newLabel, expectedLabel);
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] BridgeFacade.RenameSnapshot failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>Remove every snapshot and persist. 返回**实际删掉的条数**（0=失败或本来就空）。</summary>
        public static int ClearSnapshots()
        {
            try
            {
                UnifiedStore.EnsureLoaded();
                int n = UnifiedStore.Snapshots.Count;
                if (n == 0) return 0;
                if (!UnifiedStore.ClearAndSave()) return 0;   // 保存失败自动回滚
                UnifiedClipboardPlugin.LogWarning("[Unified] snapshots CLEARED: " + n + " removed");
                return n;
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] BridgeFacade.ClearSnapshots failed: " + ex.Message);
                return 0;
            }
        }

        /// <summary>Apply a stored snapshot to a character. Returns the summary string.
        ///
        /// No post-apply reload by default: the bridge contract is "the result is final when this
        /// returns", while the reload runs as a coroutine (head/hair/material rebuilds need a few
        /// frames). Callers that can wait can ask for it with the 4-argument overload.</summary>
        public static string ApplyStored(int index, ChaControl cha, ClipOptions opt)
        {
            return ApplyStored(index, cha, opt, false);
        }

        public static string ApplyStored(int index, ChaControl cha, ClipOptions opt, bool reloadAfterApply)
        {
            try
            {
                UnifiedStore.EnsureLoaded();
                if (index < 0 || index >= UnifiedStore.Snapshots.Count) return "快照索引越界";
                UnifiedSnapshot snap = UnifiedStore.Snapshots[index];
                UnifiedEngine.ApplyResult r = UnifiedEngine.Apply(snap, cha, opt ?? new ClipOptions(), reloadAfterApply);
                return r.Summary();
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] BridgeFacade.ApplyStored failed: " + ex.Message);
                return "应用失败: " + ex.Message;
            }
        }

        // ---- option helpers so the bridge does not have to build ClipOptions by reflection ----

        /// <summary>
        /// Write a human-readable inventory of one snapshot to the BepInEx log — the merged
        /// equivalent of the old plugins' "Dump Bones" / "Dump" buttons (2026-11-14, 需求 1 收尾).
        ///
        /// Output goes to the log rather than the UI because the useful part (every slider index,
        /// every bone name, every material) is hundreds of lines; the log is where the user
        /// already looks when comparing two characters. Prefix stays "[Unified] " so existing
        /// log greps keep working.
        /// </summary>
        public static string DumpSnapshot(int index)
        {
            try
            {
                UnifiedStore.EnsureLoaded();
                if (index < 0 || index >= UnifiedStore.Snapshots.Count) return Loc.T("快照索引越界", "snapshot index out of range");
                UnifiedSnapshot snap = UnifiedStore.Snapshots[index];
                if (ReferenceEquals(snap, null)) return Loc.T("快照为空", "snapshot is null");

                var lines = new List<string>();
                ClipOptions captured = snap.Captured;
                lines.Add("== 快照 #" + (index + 1) + " 「" + (snap.Label ?? "?") + "」 ==");
                lines.Add("  捕获时间: " + (snap.CapturedAt ?? "?")
                    + " | 格式版本: " + snap.CaptureVersion);
                lines.Add("  数据类型: " + ClipOptions.DataTypeNames(
                    ReferenceEquals(captured, null) ? ClipOptions.DataTypeAll : captured.EffectiveDataTypes()));
                lines.Add("  范围: " + (ReferenceEquals(captured, null) ? "(未知)" : captured.Describe()));

                if (snap.HasFaceSliders)
                {
                    lines.Add("-- 脸部滑块 (" + snap.FaceSliders.Length + ") --");
                    for (int i = 0; i < snap.FaceSliders.Length; i++)
                        lines.Add("  face[" + i + "] " + SliderGroups.PartLabel(i) + " = "
                            + snap.FaceSliders[i].ToString("F4"));
                }
                if (snap.HasHeadSize)
                    lines.Add("-- 头部大小 --\n  body[1] = " + snap.HeadSize.ToString("F4"));
                if (snap.HasBodySliders)
                {
                    int[] indices = SliderGroups.BodyPartsIndices(
                        ReferenceEquals(captured, null) ? ClipOptions.BodyPartAll : captured.EffectiveBodyParts());
                    lines.Add("-- 身体滑块 (" + indices.Length + " 项在范围内) --");
                    for (int i = 0; i < indices.Length; i++)
                    {
                        int idx = indices[i];
                        if (idx == UnifiedEngine.HeadSizeIndexPublic) continue;   // stored in HeadSize above
                        string v = (idx < snap.BodySliders.Length)
                            ? snap.BodySliders[idx].ToString("F4") : "(缺失)";
                        lines.Add("  body[" + idx + "] " + SliderGroups.Name(idx) + " = " + v);
                    }
                }
                if (snap.HasBustPhysics)
                    lines.Add("-- 胸部物理 --\n  bustSoftness = " + snap.BustSoftness.ToString("F4")
                        + " / bustWeight = " + snap.BustWeight.ToString("F4"));

                if (!ReferenceEquals(snap.Bones, null) && snap.Bones.Count > 0)
                {
                    lines.Add("-- 骨骼 (" + snap.Bones.Count + ") --");
                    for (int i = 0; i < snap.Bones.Count; i++)
                    {
                        BoneEntry e = snap.Bones[i];
                        if (ReferenceEquals(e, null)) continue;
                        lines.Add("  " + e.Name + " [" + BoneRules.Classify(e.Name) + "]"
                            + " 覆盖" + BoneEntryOps.Coverage(e) + "套");
                    }
                }

                if (!ReferenceEquals(snap.Materials, null) && snap.Materials.Count > 0)
                {
                    lines.Add("-- 材质 (" + snap.Materials.Count + ") --");
                    foreach (KeyValuePair<string, MaterialPayload> kv in snap.Materials)
                        lines.Add("  " + kv.Key + " [" + MaterialGroups.PartLabel(
                            MaterialGroups.Classify(kv.Key)) + "]");
                }

                string header = "[Unified] Dump 快照 #" + (index + 1) + " (" + lines.Count + " 行)";
                UnifiedClipboardPlugin.LogInfo(header);
                for (int i = 0; i < lines.Count; i++) UnifiedClipboardPlugin.LogInfo("[Unified] " + lines[i]);
                return Loc.F("已 Dump 到 BepInEx 日志（{0} 行）", "dumped to the BepInEx log ({0} lines)", lines.Count);
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] DumpSnapshot failed: " + ex.Message);
                return Loc.T("Dump 失败: ", "dump failed: ") + ex.Message;
            }
        }

        /// <summary>Options with only the named groups enabled. Recognised: head, mouth, body,
        /// bust, colors, makeup, material. Empty/null means all of them (the old plugins' default).</summary>
        public static ClipOptions OptionsFor(List<string> groups)
        {
            if (object.ReferenceEquals(groups, null) || groups.Count == 0) return new ClipOptions();
            // "body" means the whole body.  "upper" / "legs" are the pre-2026-10-25 halves;
            // "upper_torso" / "waist_hip" / "height" select the finer parts.  When neither a
            // whole-body token nor any part token is present, no body part is selected.
            bool wholeBody = groups.Contains("body");
            int parts = 0;
            if (groups.Contains("upper") || groups.Contains("upper_torso"))
                parts |= ClipOptions.BodyPartUpperTorso;
            if (groups.Contains("upper") || groups.Contains("waist_hip"))
                parts |= ClipOptions.BodyPartWaistHip;
            if (groups.Contains("upper") || groups.Contains("height"))
                parts |= ClipOptions.BodyPartHeight;
            if (groups.Contains("legs")) parts |= ClipOptions.BodyPartLegs;
            if (wholeBody) parts = ClipOptions.BodyPartAll;

            int colors = 0;
            if (groups.Contains("colors"))
                colors = ClipOptions.ColorPartAll;
            else
            {
                if (groups.Contains("head_colors")) colors |= ClipOptions.ColorPartHead;
                if (groups.Contains("body_colors")) colors |= ClipOptions.ColorPartBody;
            }

            int materials = 0;
            if (groups.Contains("material"))
                materials = MaterialGroups.PartAll;
            else
            {
                if (groups.Contains("material_main")) materials |= MaterialGroups.PartMain;
                if (groups.Contains("material_face")) materials |= MaterialGroups.PartFaceDetail;
                if (groups.Contains("material_other")) materials |= MaterialGroups.PartOther;
            }

            return new ClipOptions
            {
                Head = groups.Contains("head"),
                Mouth = groups.Contains("mouth"),
                BodyParts = parts,
                Body = parts != 0,
                BodySplit = ClipOptions.LegacyBodySplit(parts),
                Bust = groups.Contains("bust"),
                Makeup = groups.Contains("makeup"),
                ColorParts = colors,
                Colors = colors != 0,
                MaterialParts = materials,
                Material = materials != 0
            };
        }

        /// <summary>Options for the legacy body-plugin scope: sliders + colours, no bones/materials,
        /// and the colour buckets taken from the MCP category list.
        ///
        /// Mouth is OFF: the legacy Body Data plugin predates the mouth group, and turning it on
        /// would make a body apply touch the mouth — exactly the kind of scope creep this bridge
        /// exists to avoid. (The mouth group is reachable through OptionsFor.)</summary>
        public static ClipOptions BodyScopeOptions(List<string> categories)
        {
            ApplyScope.SetCategories(categories);
            // Skeleton only: this is the legacy Body Data scope, and the snapshot it produces
            // says so in its own DataTypes mask, so replaying it later cannot silently grow bones.
            // ApplyScope.Sliders/Bones are deliberately NOT touched here: they are process state
            // the bridge sets around an apply, and CaptureBody calls this builder too — writing
            // them would leak a narrowed scope into the NEXT unrelated UI apply.
            return new ClipOptions
            {
                Head = true, Mouth = false, Body = true, BodyParts = ClipOptions.BodyPartAll,
                BodySplit = 0, Bust = true, Makeup = true, Colors = true, ColorParts = ClipOptions.ColorPartAll,
                Material = false, MaterialParts = 0,
                DataTypes = ClipOptions.DataTypeSliders
            };
        }

        /// <summary>Options for the legacy ABMX-plugin scope: bones only.
        /// Mouth is ON here: the legacy ABMX plugin owned the mouth bones (CheckMapping's mouth
        /// branch), so keeping them in scope preserves that behaviour.</summary>
        public static ClipOptions BoneScopeOptions(List<string> categories)
        {
            BoneScope.SetCategories(categories);
            return new ClipOptions
            {
                Head = true, Mouth = true, Body = true, BodyParts = ClipOptions.BodyPartAll,
                BodySplit = 0, Bust = true, Makeup = false, Colors = false, ColorParts = 0,
                Material = false, MaterialParts = 0,
                DataTypes = ClipOptions.DataTypeBones
            };
        }

        // ---- headless XML import / export (no UI) ----
        //
        // The UI's DoExport/DoImport are private instance methods on the window, so an
        // external tool could not drive them without opening the window and simulating
        // clicks. These two entry points perform exactly the same round-trip
        // (MessagePack inside the CDATA, same encoder settings) so a file written here is
        // byte-compatible with the UI's export and vice versa.

        /// <summary>
        /// Export every stored snapshot to an XML file, same layout as the UI export.
        /// Returns the number of entries written, or -1 on failure.
        /// </summary>
        public static int ExportXml(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return -1;
                UnifiedStore.EnsureLoaded();
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                using (XmlWriter w = XmlWriter.Create(path,
                    new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) }))
                {
                    w.WriteStartDocument();
                    w.WriteStartElement("UnifiedClipboard");
                    w.WriteElementString("Version", UnifiedClipboardPlugin.Version);
                    foreach (UnifiedSnapshot snap in UnifiedStore.Snapshots)
                    {
                        if (object.ReferenceEquals(snap, null)) continue;
                        w.WriteStartElement("Entry");
                        w.WriteElementString("Label", snap.Label ?? "");
                        w.WriteElementString("CapturedAt", snap.CapturedAt ?? "");
                        w.WriteElementString("Groups", GroupMaskFor(snap));
                        w.WriteStartElement("Data");
                        w.WriteCData(EncodeSnapshotFor(snap));
                        w.WriteEndElement();
                        w.WriteEndElement();
                    }
                    w.WriteEndElement();
                    w.WriteEndDocument();
                }
                return UnifiedStore.Snapshots.Count;
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] BridgeFacade.ExportXml failed: "
                    + ex.Message);
                return -1;
            }
        }

        /// <summary>
        /// Import the FIRST entry of an XML file into the store and persist it.
        /// Returns the new snapshot's index, or -1 on failure. Nothing is added unless the
        /// store save succeeds (same rollback rule as the UI import).
        /// </summary>
        public static int ImportXml(string path)
        {
            try
            {
                if (!File.Exists(path)) return -1;
                UnifiedStore.EnsureLoaded();
                UnifiedSnapshot snap = ReadFirstSnapshot(path);
                if (object.ReferenceEquals(snap, null)) return -1;
                if (!string.IsNullOrEmpty(snap.Label)) { /* keep the file's label */ }
                int before = UnifiedStore.Snapshots.Count;
                if (!UnifiedStore.AddAndSave(snap)) return -1;
                return UnifiedStore.Snapshots.Count > before ? UnifiedStore.Snapshots.Count - 1 : -1;
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] BridgeFacade.ImportXml failed: "
                    + ex.Message);
                return -1;
            }
        }

        /// <summary>Read the first &lt;Entry&gt; from an exported XML and decode its payload.</summary>
        private static UnifiedSnapshot ReadFirstSnapshot(string path)
        {
            string label = null, capturedAt = null, data = null;
            bool haveEntry = false;
            using (XmlReader r = XmlReader.Create(path))
            {
                while (r.Read())
                {
                    if (r.NodeType == XmlNodeType.Element && r.Name == "Entry")
                    {
                        label = null; capturedAt = null; data = null; haveEntry = true;
                    }
                    else if (r.NodeType == XmlNodeType.Element && r.Name == "Label")
                        label = r.ReadElementContentAsString();
                    else if (r.NodeType == XmlNodeType.Element && r.Name == "CapturedAt")
                        capturedAt = r.ReadElementContentAsString();
                    else if (r.NodeType == XmlNodeType.Element && r.Name == "Data")
                        data = r.ReadElementContentAsString();
                    else if (r.NodeType == XmlNodeType.EndElement && r.Name == "Entry")
                    {
                        UnifiedSnapshot s = DecodeSnapshot(data);
                        if (!object.ReferenceEquals(s, null))
                        {
                            if (string.IsNullOrEmpty(s.Label)) s.Label = label ?? "Imported";
                            if (string.IsNullOrEmpty(s.CapturedAt)) s.CapturedAt = capturedAt ?? "";
                            return s;
                        }
                    }
                }
            }
            if (!haveEntry) return null;
            return null;
        }

        private static string GroupMaskFor(UnifiedSnapshot s)
        {
            if (object.ReferenceEquals(s, null) || object.ReferenceEquals(s.Captured, null)) return "";
            var sb = new StringBuilder();
            if (s.Captured.Head) sb.Append("H");
            if (s.Captured.Mouth) sb.Append("O");
            int parts = s.Captured.EffectiveBodyParts();
            if ((parts & ClipOptions.BodyPartUpperTorso) != 0) sb.Append("U");
            if ((parts & ClipOptions.BodyPartWaistHip) != 0) sb.Append("W");
            if ((parts & ClipOptions.BodyPartHeight) != 0) sb.Append("S");
            if ((parts & ClipOptions.BodyPartLegs) != 0) sb.Append("B");
            if (s.Captured.Bust) sb.Append("T");
            int colors = s.Captured.EffectiveColorParts();
            if ((colors & ClipOptions.ColorPartHead) != 0) sb.Append("C");
            if ((colors & ClipOptions.ColorPartBody) != 0) sb.Append("D");
            int mats = s.Captured.EffectiveMaterialParts();
            if ((mats & MaterialGroups.PartMain) != 0) sb.Append("M");
            if ((mats & MaterialGroups.PartEye) != 0) sb.Append("E");
            if ((mats & MaterialGroups.PartFaceDetail) != 0) sb.Append("F");
            if ((mats & MaterialGroups.PartOther) != 0) sb.Append("R");
            return sb.ToString();
        }

        private static string EncodeSnapshotFor(UnifiedSnapshot snap)
        {
            try
            {
                byte[] bytes = MessagePackSerializer.Serialize<UnifiedSnapshot>(
                    snap, ContractlessStandardResolver.Instance);
                return Convert.ToBase64String(bytes);
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] export encode failed: " + ex.Message);
                return "";
            }
        }

        private static UnifiedSnapshot DecodeSnapshot(string base64)
        {
            if (string.IsNullOrEmpty(base64)) return null;
            try
            {
                byte[] bytes = Convert.FromBase64String(base64);
                UnifiedSnapshot snap = MessagePackSerializer.Deserialize<UnifiedSnapshot>(
                    bytes, ContractlessStandardResolver.Instance);
                if (!object.ReferenceEquals(snap, null)) snap.EnsureCollections();
                return snap;
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] import decode failed: " + ex.Message);
                return null;
            }
        }

        /// <summary>Slider-index → category name, the map the legacy body plugin's UI tables
        /// provided (`debug/body_parts` uses it). Built from SliderGroups so there is one copy of
        /// the table. Recognised names match the legacy plugin: size / upbody / dnbody / breast /
        /// arm / leg for the body, and facesize / ear / jaw / cheek / ebrow / eyes / nose / mouth
        /// for the face. The first name wins for an index that appears twice (mirrors the legacy
        /// AddGroup order).</summary>
        public static Dictionary<int, string> BodyIndexCategories()
        {
            var map = new Dictionary<int, string>();
            AddGroup(map, "size", SliderGroups.Size);
            AddGroup(map, "upbody", SliderGroups.UpBody);
            AddGroup(map, "dnbody", SliderGroups.DnBody);
            AddGroup(map, "breast", SliderGroups.Breast);
            AddGroup(map, "arm", SliderGroups.Arm);
            AddGroup(map, "leg", SliderGroups.Leg);
            return map;
        }

        /// <summary>Face slider index → category name (same source as BodyIndexCategories).</summary>
        public static Dictionary<int, string> FaceIndexCategories()
        {
            var map = new Dictionary<int, string>();
            AddGroup(map, "facesize", SliderGroups.FaceSize);
            AddGroup(map, "mouth", SliderGroups.Mouth);
            AddGroup(map, "ear", SliderGroups.Ear);
            AddGroup(map, "jaw", SliderGroups.Jaw);
            AddGroup(map, "cheek", SliderGroups.Cheek);
            AddGroup(map, "ebrow", SliderGroups.Eyebrow);
            AddGroup(map, "eyes", SliderGroups.Eyes);
            AddGroup(map, "nose", SliderGroups.Nose);
            return map;
        }

        private static void AddGroup(Dictionary<int, string> map, string category, int[] indices)
        {
            for (int i = 0; i < indices.Length; i++)
                if (!map.ContainsKey(indices[i])) map[indices[i]] = category;
        }

        /// <summary>Read the live slider arrays (the legacy body plugin's read path).</summary>
        public static float[] ReadBodySliders(ChaControl cha)        {
            try
            {
                if (object.ReferenceEquals(cha, null) || object.ReferenceEquals(cha.chaFile, null)) return null;
                object custom = UnifiedEngine.Get(cha.chaFile, "custom");
                object body = UnifiedEngine.Get(custom, "body");
                return UnifiedEngine.Get(body, "shapeValueBody") as float[];
            }
            catch { return null; }
        }

        /// <summary>Read the live face slider array.</summary>
        public static float[] ReadFaceSliders(ChaControl cha)
        {
            try
            {
                if (object.ReferenceEquals(cha, null) || object.ReferenceEquals(cha.chaFile, null)) return null;
                object custom = UnifiedEngine.Get(cha.chaFile, "custom");
                object face = UnifiedEngine.Get(custom, "face");
                return UnifiedEngine.Get(face, "shapeValueFace") as float[];
            }
            catch { return null; }
        }

        /// <summary>Compare a stored snapshot against a live character. Returns rows as a
        /// List&lt;object&gt; of {Group, Field, Expected, Actual, Delta} for the bridge to hand to MCP.</summary>
        public static List<object> CompareStored(int index, ChaControl cha)
        {
            var result = new List<object>();
            try
            {
                UnifiedStore.EnsureLoaded();
                if (index < 0 || index >= UnifiedStore.Snapshots.Count) return result;
                List<UnifiedEngine.DiffRow> rows = UnifiedEngine.Compare(UnifiedStore.Snapshots[index], cha);
                for (int i = 0; i < rows.Count; i++)
                {
                    UnifiedEngine.DiffRow r = rows[i];
                    result.Add(new { group = r.Group, field = r.Field, expected = r.Expected,
                                     actual = r.Actual, delta = r.Delta });
                }
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] BridgeFacade.CompareStored failed: " + ex.Message);
            }
            return result;
        }

        /// <summary>Human-readable diff summary for a stored snapshot vs a character.</summary>
        public static string CompareSummary(int index, ChaControl cha)
        {
            try
            {
                UnifiedStore.EnsureLoaded();
                if (index < 0 || index >= UnifiedStore.Snapshots.Count) return "快照索引越界";
                return UnifiedEngine.DiffSummary(UnifiedEngine.Compare(UnifiedStore.Snapshots[index], cha));
            }
            catch (Exception ex) { return "比较失败: " + ex.Message; }
        }

        /// <summary>Reset every scope filter to its default (the bridge calls this in a finally).</summary>
        public static void ResetScope() { ApplyScope.Reset(); BoneScope.Reset(); }
    }
}
