using System;
using System.Collections.Generic;
using System.Text;
using ClipRules;

namespace ClipRules.Tests
{
    /// <summary>
    /// Offline unit tests for the pure grouping logic (Shared/ClipRules/ClipGroups.cs):
    ///   ClipOptions  — part masks, legacy fallbacks, intersection
    ///   SliderGroups — which body-slider indices each option covers
    ///   MaterialGroups — which ME material names each material option covers
    ///   BoneRules    — which bone names each option covers (ordered table)
    ///   SnapshotLabels — label sanitising
    ///   ContentHelp  — the user-facing rule text, generated from the tables above
    ///
    /// No game assemblies: these run against the real code with `dotnet run -c Release`.
    /// </summary>
    internal static class Program
    {
        private static int _passed, _failed;

        private static void Check(string id, string desc, object expected, object actual)
        {
            bool ok = Equals(expected, actual);
            Console.WriteLine((ok ? "  PASS " : "  FAIL ") + id + " — " + desc);
            if (!ok)
            {
                Console.WriteLine("        expected: " + expected);
                Console.WriteLine("        actual  : " + actual);
            }
            if (ok) _passed++; else _failed++;
        }

        private static string Dump(int[] a)
        {
            if (a == null) return "null";
            var sb = new StringBuilder();
            for (int i = 0; i < a.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(a[i]);
            }
            return sb.ToString();
        }

        private static int CountOverlap(string[] a, string[] b)
        {
            var set = new HashSet<string>(a);
            int n = 0;
            foreach (string s in b) if (set.Contains(s)) n++;
            return n;
        }

        /// <summary>True when the old two-argument SplitIndices still exists (it should not:
        /// every caller goes through BodyPartsIndices now, so there is one mapping only).</summary>
        /// <summary>True when every bone the classifier sends to 嘴巴 really is mouth/tongue/lip
        /// related. Guards against a keyword accidentally sweeping unrelated bones in.</summary>
        private static bool MouthOnlyExpected(string[] bones)
        {
            string[] allowed = { "mouth", "lip", "gag_", "tang" };
            foreach (string b in bones)
            {
                if (BoneRules.Classify(b) != BoneGroup.Mouth) continue;
                string low = b.ToLowerInvariant();
                bool ok = false;
                foreach (string a in allowed) if (low.Contains(a)) { ok = true; break; }
                if (!ok) return false;
            }
            return true;
        }

        private static int CountAccepted(string[] names, int parts)
        {
            int n = 0;
            foreach (string s in names) if (MaterialGroups.Accepts(s, parts)) n++;
            return n;
        }

        /// <summary>The nine ME edit containers the plugin knows about (kept in sync with
        /// MaterialSupport.ContainerKeys); counts the ones with an entry identity.</summary>
        private static int CountKeyedContainers()
        {
            string[] containers =
            {
                "RendererPropertyList", "ProjectorPropertyList", "MaterialShaderList",
                "MaterialFloatPropertyList", "MaterialColorPropertyList", "MaterialTexturePropertyList",
                "MaterialKeywordPropertyList", "MaterialNamePropertyList", "MaterialCopyList"
            };
            int n = 0;
            foreach (string c in containers) if (MaterialGroups.EntryKeyFields(c).Length > 0) n++;
            return n;
        }

        private static int CountOverlapInt(int[] a, int[] b)
        {
            var set = new HashSet<int>(a);
            int n = 0;
            foreach (int v in b) if (set.Contains(v)) n++;
            return n;
        }

        private static bool HasSplitIndices()
        {
            return typeof(SliderGroups).GetMethod("SplitIndices") != null;
        }

        private static int Main()
        {
            Console.OutputEncoding = Encoding.UTF8;

            // ---------------- A. tables ----------------
            // 2026-10-27: the neck (2,3) moved out of 上半身 into 头部, head size (1) became its
            // own option, so the torso table is now 14..19 + 37..43.
            Check("A1.upper_torso", "上半身 = 14-19,37-43",
                "14,15,16,17,18,19,37,38,39,40,41,42,43", Dump(SliderGroups.UpperTorso));
            Check("A1b.neck", "颈部 = 2,3（归头部）", "2,3", Dump(SliderGroups.Neck));
            Check("A2.waist_hip", "腰臀 = 20-27",
                "20,21,22,23,24,25,26,27", Dump(SliderGroups.WaistHip));
            Check("A3.height", "身高 = 0", "0", Dump(SliderGroups.Height));
            Check("A4.legs", "腿部 = 28-36",
                "28,29,30,31,32,33,34,35,36", Dump(SliderGroups.Legs));
            Check("A4b.head_size", "头部大小 = 1", "1", Dump(SliderGroups.HeadSizeIndexTable));

            var sets = new[] { SliderGroups.UpperTorso, SliderGroups.Neck, SliderGroups.WaistHip,
                               SliderGroups.Height, SliderGroups.Legs, SliderGroups.HeadSizeIndexTable };
            var seen = new HashSet<int>();
            var dupes = new List<int>();
            foreach (int[] t in sets)
                foreach (int i in t)
                    if (!seen.Add(i)) dupes.Add(i);
            Check("A5.disjoint", "各部位互不重叠（含颈部与头部大小）", "", string.Join(",", dupes.ToArray()));

            var expectedBody = new SortedSet<int>();
            for (int i = 0; i < 44; i++)
            {
                if (i >= 4 && i <= 13) continue;      // bust → 胸部
                expectedBody.Add(i);
            }
            var leftover = new List<string>();
            foreach (int i in expectedBody)
                if (!seen.Contains(i)) leftover.Add(i.ToString());
            foreach (int i in seen)
                if (!expectedBody.Contains(i)) leftover.Add("+" + i);
            Check("A6.complete", "各部位恰好覆盖 44 − 胸部", "",
                string.Join(",", leftover.ToArray()));

            // ---------------- B. mask semantics ----------------
            var fresh = new ClipOptions();
            Check("B1.default_all", "新建 ClipOptions 默认全选所有部位",
                ClipOptions.BodyPartAll, fresh.EffectiveBodyParts());
            Check("B2.default_colors", "新建 ClipOptions 默认两类颜色都选",
                ClipOptions.ColorPartAll, fresh.EffectiveColorParts());

            // legacy snapshot: BodySplit 1 (old "upper") with no BodyParts field at all
            var legacyUpper = new ClipOptions { Body = true, BodySplit = 1, Head = false };
            Check("B3.legacy_upper", "旧快照 BodySplit=1 → 上半身+腰臀+身高+头部大小",
                ClipOptions.BodyPartUpperTorso | ClipOptions.BodyPartWaistHip
                | ClipOptions.BodyPartHeight | ClipOptions.BodyPartHeadSize,
                legacyUpper.EffectiveBodyParts());

            var legacyWhole = new ClipOptions { Body = true, BodySplit = 0, Head = false };
            // The neck bit follows the 头部 toggle, so a body-only legacy selection excludes it.
            Check("B4.legacy_whole", "旧快照 BodySplit=0 → 整个身体（颈部随头部，故不含）",
                ClipOptions.BodyPartAll & ~ClipOptions.BodyPartNeck,
                legacyWhole.EffectiveBodyParts());

            var legacyNone = new ClipOptions { Body = false, BodySplit = 0, Head = false };
            Check("B5.legacy_none", "旧快照 Body=false → 不碰身体", 0, legacyNone.EffectiveBodyParts());

            var legacyMem = new ClipOptions { BodyParts = 0, ColorParts = 0, Head = false };
            // simulate deserialisation of a snapshot whose Captured had BodySplit=2 only
            legacyMem.Body = true;
            legacyMem.BodySplit = 2;
            Check("B6.legacy_legs", "旧快照 BodySplit=2 → 腿部+头部大小",
                ClipOptions.BodyPartLegs | ClipOptions.BodyPartHeadSize,
                legacyMem.EffectiveBodyParts());

            // the 头部 toggle now owns the neck sliders
            var headOn = new ClipOptions { Head = true, Body = false, BodyParts = 0 };
            Check("B6b.head_owns_neck", "勾头部 → 颈部滑块位随之打开",
                ClipOptions.BodyPartNeck, headOn.EffectiveBodyParts());
            var headOff = new ClipOptions { Head = false, Body = true, BodySplit = 0 };
            Check("B6c.head_off_no_neck", "不勾头部 → 整个身体也不含颈部",
                ClipOptions.BodyPartAll & ~ClipOptions.BodyPartNeck,
                headOff.EffectiveBodyParts());

            var noColors = new ClipOptions { Colors = false };
            Check("B7.legacy_no_colors", "旧快照 Colors=false → 不碰颜色",
                0, noColors.EffectiveColorParts());

            // Normalized() must round-trip and keep the legacy fields in step
            var n = new ClipOptions { Head = false, BodyParts = ClipOptions.BodyPartWaistHip,
                                      ColorParts = ClipOptions.ColorPartHead };
            ClipOptions nn = n.Normalized();
            Check("B8.normalized_parts", "Normalized 保留精确掩码",
                ClipOptions.BodyPartWaistHip, nn.BodyParts);
            Check("B9.normalized_legacy", "Normalized 把腰臀折进旧 BodySplit 的 upper 位",
                1, nn.BodySplit);
            Check("B10.normalized_colors", "Normalized 保留颜色掩码",
                ClipOptions.ColorPartHead, nn.ColorParts);

            // ---------------- C. Intersect ----------------
            var uiAll = new ClipOptions { BodyParts = ClipOptions.BodyPartAll,
                                          ColorParts = ClipOptions.ColorPartAll, Head = false };
            ClipOptions withLegacy = ClipOptions.Intersect(uiAll, legacyUpper);
            Check("C1.intersect_legacy", "UI 全选 ∩ 旧快照(upper) = 上半身+腰臀+身高+头部大小",
                ClipOptions.BodyPartUpperTorso | ClipOptions.BodyPartWaistHip
                | ClipOptions.BodyPartHeight | ClipOptions.BodyPartHeadSize,
                withLegacy.EffectiveBodyParts());
            Check("C2.intersect_legacy_body", "交集的 Body 聚合位不为 0",
                true, withLegacy.Body);

            var uiWaist = new ClipOptions { Head = false, BodyParts = ClipOptions.BodyPartWaistHip };
            ClipOptions narrow = ClipOptions.Intersect(uiWaist, uiAll);
            Check("C3.intersect_narrow", "UI 只勾腰臀 ∩ 快照全选 = 只腰臀",
                ClipOptions.BodyPartWaistHip, narrow.EffectiveBodyParts());
            Check("C4.intersect_narrow_legacy", "只勾腰臀后旧 BodySplit 只剩 upper 位",
                1, narrow.BodySplit);

            // "no body parts" must be expressed as BodyParts = 0 AND Body = false: 0 alone
            // means "unspecified", which deliberately falls back to the legacy Body switch.
            var uiNone = new ClipOptions { BodyParts = 0, Body = false, Head = false };
            ClipOptions empty = ClipOptions.Intersect(uiNone, uiAll);
            Check("C5.intersect_none", "未勾身体 ∩ 快照 = 不碰身体", 0, empty.EffectiveBodyParts());

            var colorNarrow = ClipOptions.Intersect(
                new ClipOptions { ColorParts = ClipOptions.ColorPartBody }, uiAll);
            Check("C6.intersect_colors", "勾身体颜色 ∩ 快照全选 = 只有身体颜色",
                ClipOptions.ColorPartBody, colorNarrow.EffectiveColorParts());

            // ---------------- D. PartLabel ----------------
            Check("D1.label_height", "0 → 身高", "身高", SliderGroups.PartLabel(0));
            Check("D2.label_head_size", "1 → 头部大小", "头部大小", SliderGroups.PartLabel(1));
            Check("D2b.label_neck", "2 → 头部（颈部滑块归头部）", "头部", SliderGroups.PartLabel(2));
            Check("D2c.label_neck3", "3 → 头部", "头部", SliderGroups.PartLabel(3));
            Check("D3.label_torso", "14 → 上半身", "上半身", SliderGroups.PartLabel(14));
            Check("D4.label_waist", "22 → 腰臀", "腰臀", SliderGroups.PartLabel(22));
            Check("D5.label_legs", "30 → 腿部", "腿部", SliderGroups.PartLabel(30));
            Check("D6.label_bust", "5 → 胸部", "胸部", SliderGroups.PartLabel(5));
            Check("D7.label_arm", "40 → 上半身", "上半身", SliderGroups.PartLabel(40));

            // ---------------- E. Describe ----------------
            var d1 = new ClipOptions
            {
                Head = false, BodyParts = ClipOptions.BodyPartWaistHip, Bust = false,
                Mouth = false, ColorParts = ClipOptions.ColorPartBody, Material = false,
                Makeup = false
            };
            Check("E1.describe_narrow", "描述串只列勾选的部分", "腰臀,身体颜色", d1.Describe());

            var d2 = new ClipOptions();
            Check("E2.describe_all", "默认描述 = 全部内容",
                "头部,整个身体,胸部,嘴巴,头部颜色,身体颜色,妆容,全部材质", d2.Describe());

            var d3 = new ClipOptions
            {
                Head = false, BodyParts = ClipOptions.BodyPartUpperTorso | ClipOptions.BodyPartHeight,
                Bust = false, Mouth = false, ColorParts = 0, Colors = false, Material = false,
                Makeup = false
            };
            Check("E3.describe_two_parts", "两个部位用 + 连接", "上半身+身高", d3.Describe());

            Check("E4.any_false", "全不选时 Any=false", false,
                new ClipOptions { Head = false, Body = false, BodyParts = 0, Bust = false,
                                  Mouth = false, Colors = false, ColorParts = 0, Material = false,
                                  Makeup = false }.Any);
            Check("E5.describe_makeup", "妆容 是独立选项名", "妆容",
                new ClipOptions
                {
                    Head = false, Body = false, BodyParts = 0, Bust = false, Mouth = false,
                    Colors = false, ColorParts = 0, Material = false, Makeup = true
                }.Describe());
            Check("E6.intersect_makeup", "妆容 取交集(取消勾选则妆容不生效)", false,
                ClipOptions.Intersect(new ClipOptions { Makeup = false }, new ClipOptions()).Makeup);

            // ---------------- F. indices ----------------
            Check("F1.indices_waist", "腰臀索引展开",
                "20,21,22,23,24,25,26,27", Dump(SliderGroups.BodyPartsIndices(ClipOptions.BodyPartWaistHip)));
            Check("F2.indices_waist_head", "腰臀+头部大小",
                "1,20,21,22,23,24,25,26,27",
                Dump(SliderGroups.BodyPartsIndices(ClipOptions.BodyPartWaistHip | ClipOptions.BodyPartHeadSize)));
            // 44 sliders − 10 bust = 34 (head size is now a part of its own)
            Check("F3.indices_all", "全部部位 = 34 项",
                34, SliderGroups.BodyPartsIndices(ClipOptions.BodyPartAll).Length);
            Check("F4.indices_without_head", "去掉头部大小 = 33 项",
                33, SliderGroups.BodyPartsIndices(ClipOptions.BodyPartAll & ~ClipOptions.BodyPartHeadSize).Length);
            Check("F5.split_removed", "旧的 SplitIndices 已删除（口径统一到 BodyPartsIndices）",
                false, HasSplitIndices());

            // ---------------- G. snapshot label rules ----------------
            Check("G1.trim", "前后空白被去掉", "细腰版", SnapshotLabels.Normalize("  细腰版  "));
            Check("G2.ideographic_space", "全角空格也算空白（中文输入法常带）",
                "细腰版", SnapshotLabels.Normalize("\u3000细腰版\u3000"));
            Check("G3.newline", "换行被替换成空格", "a b", SnapshotLabels.Normalize("a\nb"));
            Check("G4.tab", "制表符被替换成空格", "a b", SnapshotLabels.Normalize("a\tb"));
            Check("G5.collapse", "连续空格合并成一个", "a b", SnapshotLabels.Normalize("a   b"));
            Check("G6.crlf", "CRLF 只留一个空格", "a b", SnapshotLabels.Normalize("a\r\nb"));
            Check("G7.empty", "空字符串 -> null（调用方据此拒绝）", (object)null, (object)SnapshotLabels.Normalize(""));
            Check("G8.spaces_only", "纯空格 -> null", (object)null, (object)SnapshotLabels.Normalize("   "));
            Check("G9.null", "null -> null", (object)null, (object)SnapshotLabels.Normalize(null));
            Check("G10.cjk_kept", "中文/标点原样保留",
                "细腰·长腿（V2）", SnapshotLabels.Normalize("细腰·长腿（V2）"));

            string max = new string('x', SnapshotLabels.MaxLength + 20);
            Check("G11.truncate", "超长截断到上限",
                SnapshotLabels.MaxLength, SnapshotLabels.Normalize(max).Length);
            Check("G12.truncate_trim", "截断后不留尾随空格", "abc",
                SnapshotLabels.Normalize("abc" + new string(' ', 80)));
            string boundary = new string('y', SnapshotLabels.MaxLength);
            Check("G13.at_limit", "正好等于上限不截断",
                SnapshotLabels.MaxLength, SnapshotLabels.Normalize(boundary).Length);

            Check("G14.auto_has_name_and_time", "自动名 = 角色名 + 时间",
                "春野 千佳  10-25 01:02:03",
                SnapshotLabels.Auto("春野 千佳", new DateTime(2026, 10, 25, 1, 2, 3)));
            Check("G15.auto_empty_name", "空名字回落到 Character",
                "Character  10-25 01:02:03",
                SnapshotLabels.Auto("   ", new DateTime(2026, 10, 25, 1, 2, 3)));
            Check("G16.auto_collapses", "自动名也做空格折叠",
                "woo wee  10-25 01:02:03",
                SnapshotLabels.Auto("woo   wee", new DateTime(2026, 10, 25, 1, 2, 3)));

            // A name that normalises to the same string must be treated as "no change":
            // RenameAndSave short-circuits on equality, so a no-op rename must not touch mtime.
            Check("G17.idempotent", "规范化是幂等的",
                SnapshotLabels.Normalize("  细腰   版 "),
                SnapshotLabels.Normalize(SnapshotLabels.Normalize("  细腰   版 ")));

            // ---------------- H. material groups ----------------
            // Name lists come from the game's reserved list (KKBP_Exporter/PmxBuilder.cs
            // ignoreList == MaterialEditor's EyeMaterials/MouthParts).
            Check("H1.main_names", "主要材质恰好 4 个（眼睛已拆出）", 4, MaterialGroups.MainNames.Length);
            Check("H1b.eye_names", "眼睛材质恰好 2 个", 2, MaterialGroups.EyeNames.Length);
            Check("H1c.eye_names_list", "眼睛材质 = 瞳孔 + 眼白",
                "cf_m_hitomi_00,cf_m_sirome_00", string.Join(",", MaterialGroups.EyeNames));
            Check("H2.face_names", "脸部材质恰好 5 个", 5, MaterialGroups.FaceDetailNames.Length);
            Check("H3.main_bits", "主要/脸部/其他/眼睛 互不重叠且覆盖 All",
                "1,2,4,8,15",
                string.Join(",", new[] {
                    MaterialGroups.PartMain.ToString(),
                    MaterialGroups.PartFaceDetail.ToString(),
                    MaterialGroups.PartOther.ToString(),
                    MaterialGroups.PartEye.ToString(),
                    MaterialGroups.PartAll.ToString() }));
            Check("H4.names_disjoint", "两个名单没有交集",
                0, CountOverlap(MaterialGroups.MainNames, MaterialGroups.FaceDetailNames));
            Check("H4b.eye_disjoint", "眼睛与主要/脸部无交集",
                0, CountOverlap(MaterialGroups.EyeNames, MaterialGroups.MainNames)
                   + CountOverlap(MaterialGroups.EyeNames, MaterialGroups.FaceDetailNames));

            Check("H5.classify_body", "cf_m_body → 主要", MaterialGroups.PartMain, MaterialGroups.Classify("cf_m_body"));
            Check("H6.classify_face", "cf_m_face_00 → 主要", MaterialGroups.PartMain, MaterialGroups.Classify("cf_m_face_00"));
            Check("H7.classify_tang", "cf_m_tang → 主要", MaterialGroups.PartMain, MaterialGroups.Classify("cf_m_tang"));
            Check("H8.classify_tooth", "cf_m_tooth → 主要", MaterialGroups.PartMain, MaterialGroups.Classify("cf_m_tooth"));
            Check("H9.classify_hitomi", "cf_m_hitomi_00 → 眼睛", MaterialGroups.PartEye, MaterialGroups.Classify("cf_m_hitomi_00"));
            Check("H10.classify_sirome", "cf_m_sirome_00 → 眼睛", MaterialGroups.PartEye, MaterialGroups.Classify("cf_m_sirome_00"));

            Check("H11.classify_mayuge", "cf_m_mayuge_00 → 脸部", MaterialGroups.PartFaceDetail, MaterialGroups.Classify("cf_m_mayuge_00"));
            Check("H12.classify_eyeline_up", "cf_m_eyeline_00_up → 脸部", MaterialGroups.PartFaceDetail, MaterialGroups.Classify("cf_m_eyeline_00_up"));
            Check("H13.classify_eyeline_kage", "cf_m_eyeline_kage → 脸部", MaterialGroups.PartFaceDetail, MaterialGroups.Classify("cf_m_eyeline_kage"));
            Check("H14.classify_eyeline_down", "cf_m_eyeline_down → 脸部", MaterialGroups.PartFaceDetail, MaterialGroups.Classify("cf_m_eyeline_down"));
            Check("H15.classify_noseline", "cf_m_noseline_00 → 脸部", MaterialGroups.PartFaceDetail, MaterialGroups.Classify("cf_m_noseline_00"));

            Check("H16.classify_other_namida", "cf_m_namida_00 → 其他", MaterialGroups.PartOther, MaterialGroups.Classify("cf_m_namida_00"));
            Check("H17.classify_other_gageye", "cf_m_gageye_00 → 其他", MaterialGroups.PartOther, MaterialGroups.Classify("cf_m_gageye_00"));
            Check("H18.classify_other_canine", "cf_m_canine → 其他", MaterialGroups.PartOther, MaterialGroups.Classify("cf_m_canine"));
            Check("H19.classify_other_hit", "o_hit_armL_M → 其他", MaterialGroups.PartOther, MaterialGroups.Classify("o_hit_armL_M"));

            Check("H20.variant_tooth_00", "cf_m_tooth_00 仍是主要", MaterialGroups.PartMain, MaterialGroups.Classify("cf_m_tooth_00"));
            Check("H21.variant_hitomi_01", "cf_m_hitomi_01 仍是眼睛", MaterialGroups.PartEye, MaterialGroups.Classify("cf_m_hitomi_01"));
            Check("H21b.variant_sirome_01", "cf_m_sirome_01 仍是眼睛", MaterialGroups.PartEye, MaterialGroups.Classify("cf_m_sirome_01"));
            Check("H21c.ohitomi", "cf_Ohitomi_L 归眼睛", MaterialGroups.PartEye, MaterialGroups.Classify("cf_Ohitomi_L"));
            Check("H22.variant_body_01", "cf_m_body_01 仍是主要", MaterialGroups.PartMain, MaterialGroups.Classify("cf_m_body_01"));
            Check("H23.instance_suffix", "Unity 的 (Instance) 后缀不影响分类", MaterialGroups.PartMain,
                MaterialGroups.Classify("cf_m_body (Instance)"));
            Check("H24.case", "大小写不敏感", MaterialGroups.PartFaceDetail, MaterialGroups.Classify("CF_M_MAYUGE_00"));

            // the user wrote "cf_m_eyeline_oo_up" (letter o); the game name is 00 (zero)
            Check("H25.oo_means_00", "手写的 oo 等价于 00",
                "cf_m_eyeline_00_up", MaterialGroups.Canon("cf_m_eyeline_oo_up"));
            Check("H26.oo_classify", "cf_m_eyeline_oo_up 归脸部", MaterialGroups.PartFaceDetail,
                MaterialGroups.Classify("cf_m_eyeline_oo_up"));
            Check("H27.tooth_not_digitized", "cf_m_tooth 不会被误转成数字（不误判）",
                "cf_m_tooth", MaterialGroups.Canon("cf_m_tooth"));
            Check("H28.noseline_oo", "cf_m_noseline_oo 等价于 00", MaterialGroups.PartFaceDetail,
                MaterialGroups.Classify("cf_m_noseline_oo"));

            Check("H29.empty", "空名字 → 0（不归任何组）", 0, MaterialGroups.Classify(""));
            Check("H30.label_main", "主要材质 标签", "主要材质", MaterialGroups.PartLabel(MaterialGroups.PartMain));
            Check("H30b.label_eye", "眼睛材质 标签", "眼睛材质", MaterialGroups.PartLabel(MaterialGroups.PartEye));
            Check("H31.label_face", "脸部材质 标签", "脸部材质", MaterialGroups.PartLabel(MaterialGroups.PartFaceDetail));
            Check("H32.label_other", "其他材质 标签", "其他材质", MaterialGroups.PartLabel(MaterialGroups.PartOther));

            Check("H33.describe_all", "全部材质 描述", "全部材质", MaterialGroups.Describe(MaterialGroups.PartAll));
            Check("H34.describe_two", "两组合并描述", "主要材质+脸部材质",
                MaterialGroups.Describe(MaterialGroups.PartMain | MaterialGroups.PartFaceDetail));
            Check("H35.describe_none", "空掩码 → 空串", "", MaterialGroups.Describe(0));

            Check("H36.expected_count_main", "主要材质槽位数 = 4", 4, MaterialGroups.ExpectedCount(MaterialGroups.PartMain));
            Check("H37.expected_count_face", "脸部材质槽位数 = 5", 5, MaterialGroups.ExpectedCount(MaterialGroups.PartFaceDetail));
            Check("H38.expected_count_all", "全部 = 4+2+5+1(其他含不固定) = 12", 12, MaterialGroups.ExpectedCount(MaterialGroups.PartAll));
            Check("H39.expected_count_eye", "眼睛材质槽位数 = 2", 2, MaterialGroups.ExpectedCount(MaterialGroups.PartEye));

            // ---------------- I. material mask in ClipOptions ----------------
            var mDefault = new ClipOptions();
            Check("I1.default_all", "默认全选三组材质", MaterialGroups.PartAll, mDefault.EffectiveMaterialParts());
            Check("I2.legacy_false", "旧快照 Material=false → 不碰材质", 0,
                new ClipOptions { Material = false }.EffectiveMaterialParts());
            Check("I3.legacy_true", "旧快照 Material=true → 三组（由载荷再收窄）", MaterialGroups.PartAll,
                new ClipOptions { Material = true }.EffectiveMaterialParts());
            Check("I4.mask_wins", "有掩码时以掩码为准", MaterialGroups.PartOther,
                new ClipOptions { Material = true, MaterialParts = MaterialGroups.PartOther }.EffectiveMaterialParts());

            var matNarrow = ClipOptions.Intersect(
                new ClipOptions { MaterialParts = MaterialGroups.PartFaceDetail },
                new ClipOptions { MaterialParts = MaterialGroups.PartAll });
            Check("I5.intersect", "只勾脸部材质 ∩ 快照全选 = 只脸部",
                MaterialGroups.PartFaceDetail, matNarrow.EffectiveMaterialParts());
            Check("I6.intersect_legacy", "只勾脸部材质 ∩ 旧快照(全选) = 只脸部",
                MaterialGroups.PartFaceDetail,
                ClipOptions.Intersect(new ClipOptions { MaterialParts = MaterialGroups.PartFaceDetail },
                                      new ClipOptions { Material = true }).EffectiveMaterialParts());

            var matNone = new ClipOptions
            { Head = false, Body = false, BodyParts = 0, Bust = false, Mouth = false,
              Colors = false, ColorParts = 0, Material = false, MaterialParts = 0, Makeup = false };
            Check("I7.any_false", "材质全不选时 Any=false", false, matNone.Any);

            var matDesc = new ClipOptions
            { Head = false, Body = false, BodyParts = 0, Bust = false, Mouth = false,
              Colors = false, ColorParts = 0, Material = true, MaterialParts = MaterialGroups.PartOther,
              Makeup = false };
            Check("I8.describe", "描述串只说其他材质", "其他材质", matDesc.Describe());

            var matNorm = new ClipOptions { Material = true, MaterialParts = MaterialGroups.PartMain }.Normalized();
            Check("I9.normalized", "Normalized 保留材质掩码", MaterialGroups.PartMain, matNorm.MaterialParts);
            Check("I10.normalized_legacy", "Normalized 同步旧 Material 开关", true, matNorm.Material);

            // ---------------- I2. data types (2026-11-14) ----------------
            // 0 = "field absent" and must derive to All: every snapshot written before this field
            // existed carried both halves, so widening is the only safe reading.
            Check("I2a.default_all", "DataTypes=0 → 滑块+骨骼（旧快照语义）",
                ClipOptions.DataTypeAll, new ClipOptions().EffectiveDataTypes());
            Check("I2b.wants_sliders", "DataTypes=Sliders → 只认滑块", true,
                new ClipOptions { DataTypes = ClipOptions.DataTypeSliders }.WantsSliders());
            Check("I2c.bones_only_no_sliders", "DataTypes=Bones → 不要滑块", false,
                new ClipOptions { DataTypes = ClipOptions.DataTypeBones }.WantsSliders());
            Check("I2d.bones_only_wants_bones", "DataTypes=Bones → 要骨骼", true,
                new ClipOptions { DataTypes = ClipOptions.DataTypeBones }.WantsBones());
            Check("I2e.none_is_nothing", "DataTypeNone → 滑块和骨骼都不要", false,
                new ClipOptions { DataTypes = ClipOptions.DataTypeNone }.WantsSliders()
                || new ClipOptions { DataTypes = ClipOptions.DataTypeNone }.WantsBones());

            // A range with no data type must not look "selected": otherwise Apply runs, resets
            // nothing and reports success — a silent no-op the user cannot diagnose.
            Check("I2f.any_false_when_no_data_type", "勾了部位但数据类型全不勾 → Any=false", false,
                new ClipOptions { DataTypes = ClipOptions.DataTypeNone }.Any);
            Check("I2g.any_true_default", "默认（未指定数据类型）→ Any=true", true, new ClipOptions().Any);

            var dtInter = ClipOptions.Intersect(
                new ClipOptions { DataTypes = ClipOptions.DataTypeSliders },
                new ClipOptions { DataTypes = ClipOptions.DataTypeAll });
            Check("I2h.intersect_narrows", "滑块 ∩ 全部 = 只滑块",
                ClipOptions.DataTypeSliders, dtInter.EffectiveDataTypes());
            var dtEmpty = ClipOptions.Intersect(
                new ClipOptions { DataTypes = ClipOptions.DataTypeSliders },
                new ClipOptions { DataTypes = ClipOptions.DataTypeBones });
            Check("I2i.intersect_empty_stays_empty", "滑块 ∩ 骨骼 = 空（不得被 0→All 重新放大）",
                false, dtEmpty.WantsSliders() || dtEmpty.WantsBones());
            Check("I2j.clone_carries", "Clone 带上 DataTypes",
                ClipOptions.DataTypeBones,
                new ClipOptions { DataTypes = ClipOptions.DataTypeBones }.Clone().DataTypes);
            Check("I2k.describe_narrowed", "收窄的数据类型出现在描述串里", true,
                new ClipOptions { DataTypes = ClipOptions.DataTypeBones }.Describe().Contains("仅骨骼"));
            Check("I2l.describe_default_unchanged", "默认描述不多出数据类型字样", false,
                new ClipOptions().Describe().Contains("仅"));
            Check("I2m.allcontent_all", "AllContent = 滑块+骨骼",
                ClipOptions.DataTypeAll, ClipOptions.AllContent().DataTypes);

            // ---------------- I3. eye material layer (需求 3) ----------------
            Check("I3a.hitomi_is_eye", "cf_m_hitomi_00 是眼睛材质", true,
                MaterialGroups.IsEyeMaterial("cf_m_hitomi_00"));
            Check("I3b.sirome_is_eye", "cf_m_sirome_00 是眼睛材质", true,
                MaterialGroups.IsEyeMaterial("cf_m_sirome_00"));
            Check("I3c.body_is_not_eye", "cf_m_body 不是眼睛材质", false,
                MaterialGroups.IsEyeMaterial("cf_m_body"));
            // Canon() must run first: a raw Contains would miss both of these spellings.
            Check("I3d.clone_suffix", "cf_m_hitomi_00(Instance) 仍判定为眼睛", true,
                MaterialGroups.IsEyeMaterial("cf_m_hitomi_00(Instance)"));
            Check("I3e.oo_spelling", "cf_m_eyeline_oo_up 不误判为眼睛", false,
                MaterialGroups.IsEyeMaterial("cf_m_eyeline_oo_up"));
            Check("I3f.ohitomi_family", "cf_Ohitomi_L02 归眼睛（第二瞳孔实例）", true,
                MaterialGroups.IsEyeMaterial("cf_Ohitomi_L02"));

            // The one predicate both clear and write call.
            Check("I3g.eye_texture_skipped_by_default", "默认不搬 hitomi 的 MainTex", false,
                MaterialGroups.AcceptsTexture("cf_m_hitomi_00", "MainTex", false, false, false));
            Check("I3h.eye_overtex_skipped_by_default", "默认不搬 sirome 的 overtex2", false,
                MaterialGroups.AcceptsTexture("cf_m_sirome_00", "overtex2", false, false, false));
            Check("I3i.eye_texture_included_when_on", "勾上后搬 hitomi 的 MainTex", true,
                MaterialGroups.AcceptsTexture("cf_m_hitomi_00", "MainTex", false, false, true));
            Check("I3j.eye_params_always_allowed", "眼睛材质的非贴图属性不受眼部开关影响", true,
                MaterialGroups.AcceptsTexture("cf_m_hitomi_00", "_Color", false, false, false));
            Check("I3k.body_texture_unaffected", "眼睛开关不影响身体 MainTex", true,
                MaterialGroups.AcceptsTexture("cf_m_body", "MainTex", false, false, false));
            Check("I3l.global_switch_still_applies", "包含MainTex 关 → 身体 MainTex 也不写", false,
                MaterialGroups.AcceptsTexture("cf_m_body", "MainTex", true, false, true));

            // ---------------- J. bone rules ----------------
            // Order-sensitive routing. Each assertion names the trap it guards.
            Check("J1.mouth_before_head", "cf_j_tang_01 归嘴巴（tang 先于 head 判定）",
                BoneGroup.Mouth, BoneRules.Classify("cf_j_tang_01"));
            Check("J2.tooth_is_head", "cf_j_tooth 归头部（牙齿在脸上，不在口腔）",
                BoneGroup.Head, BoneRules.Classify("cf_j_tooth"));
            Check("J3.neck_is_head", "cf_j_neck 归头部", BoneGroup.Head, BoneRules.Classify("cf_j_neck"));
            Check("J4.leg_before_torso", "cf_s_leg01_L 归腿部（leg 先于 arm/waist）",
                BoneGroup.Legs, BoneRules.Classify("cf_s_leg01_L"));
            Check("J5.ik_hip_is_height", "cf_j_ik_hip 归身高（ik_hip 先于 hip）",
                BoneGroup.Height, BoneRules.Classify("cf_j_ik_hip"));
            Check("J6.hip_is_waist", "cf_j_hip 归腰臀", BoneGroup.WaistHip, BoneRules.Classify("cf_j_hip"));
            Check("J7.waist_is_waist", "cf_j_waist 归腰臀", BoneGroup.WaistHip, BoneRules.Classify("cf_j_waist"));
            Check("J8.spine_is_torso", "cf_j_spine01 归上半身", BoneGroup.UpperBody, BoneRules.Classify("cf_j_spine01"));
            Check("J9.shoulder_is_torso", "cf_s_shoulder_L 归上半身", BoneGroup.UpperBody,
                BoneRules.Classify("cf_s_shoulder_L"));
            Check("J10.bust", "cf_j_bust02_L 归胸部", BoneGroup.Bust, BoneRules.Classify("cf_j_bust02_L"));
            Check("J11.bnip", "cf_j_bnip02_L 归胸部", BoneGroup.Bust, BoneRules.Classify("cf_j_bnip02_L"));
            Check("J12.finger", "cf_j_index01_L 归上半身（手指）", BoneGroup.UpperBody,
                BoneRules.Classify("cf_j_index01_L"));
            Check("J13.foot", "cf_j_foot_L 归腿部", BoneGroup.Legs, BoneRules.Classify("cf_j_foot_L"));
            Check("J14.knee", "cf_j_kneeF_L 归腿部", BoneGroup.Legs, BoneRules.Classify("cf_j_kneeF_L"));
            // regression: "forearm" CONTAINS "ear" — the ear rule used to claim it
            Check("J14b.forearm_not_ear", "cf_s_forearm_L 归上半身（forearm 含 ear，必须排除）",
                BoneGroup.UpperBody, BoneRules.Classify("cf_s_forearm_L"));
            Check("J14c.ear_still_head", "cf_s_ear_L 仍归头部", BoneGroup.Head, BoneRules.Classify("cf_s_ear_L"));
            Check("J14d.elbo", "cf_s_elbo_L 归上半身", BoneGroup.UpperBody, BoneRules.Classify("cf_s_elbo_L"));
            // 2026-10-30 (D2′): unclassified bones go to 其他 instead of silently joining 上半身.
            // The old default made a modded bone invisible — captured under a label the user had
            // no reason to connect to it. Now it is a visible bucket whose non-emptiness is a
            // signal that the keyword table is missing an entry.
            Check("J15.unknown_is_other", "未知骨骼归其他（不再静默并入上半身）", BoneGroup.Other,
                BoneRules.Classify("some_mod_bone_xyz"));
            Check("J16.empty_is_other", "空名字归其他", BoneGroup.Other, BoneRules.Classify(""));
            Check("J16b.other_has_sliders", "其他不占任何 body 滑块（44 条已被 7 类分完）", 0,
                SliderGroups.BodyPartsIndices(ClipOptions.BodyPartOther).Length);
            Check("J16c.other_bit", "BodyPartOther 是独立位且计入全选", true,
                ClipOptions.BodyPartOther == 64
                && (ClipOptions.BodyPartAll & ClipOptions.BodyPartOther) != 0);
            Check("J16d.legacy_all_keeps_other", "旧快照的 63（全选）折算后仍覆盖其他", true,
                (new ClipOptions { BodyParts = ClipOptions.BodyPartLegacyAll }.EffectiveBodyParts()
                    & ClipOptions.BodyPartOther) != 0);
            Check("J16e.narrow_keeps_other_off", "只勾腿部时不覆盖其他", false,
                (new ClipOptions { BodyParts = ClipOptions.BodyPartLegs }.EffectiveBodyParts()
                    & ClipOptions.BodyPartOther) != 0);
            Check("J17.exact_head", "cf_j_head 精确命中头部", BoneGroup.Head, BoneRules.Classify("cf_j_head"));
            Check("J18.case", "分类大小写不敏感", BoneGroup.Head, BoneRules.Classify("CF_J_HEAD"));

            // every keyword in the table must actually route to its own group
            var misrouted = new List<string>();
            foreach (BoneRules.Rule r in BoneRules.Ordered)
                foreach (string kw in r.Keywords)
                {
                    string probe = r.Exact ? kw : ("probe_" + kw + "_probe");
                    BoneGroup got = BoneRules.Classify(probe);
                    if (got != r.Group && !(r.Group == BoneGroup.UpperBody && got == BoneGroup.UpperBody))
                        misrouted.Add(kw + "→" + got);
                }
            Check("J19.table_selfconsistency", "表里每个关键字都能路由到它自己的组",
                "", string.Join(",", misrouted.ToArray()));

            Check("J20.group_label", "组的显示名", "腰臀", BoneRules.GroupLabel(BoneGroup.WaistHip));

            // ---------------- K. ContentHelp (must match the real tables) ----------------
            string help = ContentHelp.Text();
            Check("K1.help_nonempty", "规则说明非空", true, help != null && help.Length > 500);
            Check("K2.help_mentions_every_option", "说明里出现全部 15 个选项名",
                true,
                help.Contains("头部") && help.Contains("上半身") && help.Contains("腰臀")
                && help.Contains("身高") && help.Contains("头部大小") && help.Contains("腿部")
                && help.Contains("嘴巴") && help.Contains("胸部")
                && help.Contains("【其他】")
                && help.Contains("头部颜色") && help.Contains("身体颜色")
                && help.Contains("妆容")
                && help.Contains("主要材质") && help.Contains("脸部材质") && help.Contains("其他材质"));

            // Every body slider index the help claims must equal what SliderGroups actually returns.
            var helpMismatch = new List<string>();
            foreach (KeyValuePair<string, int> kv in ContentHelp.SliderIndexClaims())
            {
                if (!help.Contains(kv.Key)) helpMismatch.Add("missing:" + kv.Key);
            }
            Check("K3.help_slider_claims", "说明里的滑块索引与实现一致（由同一份表生成）",
                "", string.Join(",", helpMismatch.ToArray()));

            // Every bone keyword in the ordered table must appear in the help text.
            var missingKeywords = new List<string>();
            foreach (BoneRules.Rule r in BoneRules.Ordered)
                foreach (string kw in r.Keywords)
                    if (!help.Contains(kw)) missingKeywords.Add(kw);
            Check("K4.help_covers_bone_keywords", "所有骨骼关键字都在说明里逐一列出",
                "", string.Join(",", missingKeywords.ToArray()));

            // Every material name must appear too.
            var missingMats = new List<string>();
            foreach (string m in MaterialGroups.MainNames)
                if (!help.Contains(m)) missingMats.Add(m);
            foreach (string m in MaterialGroups.FaceDetailNames)
                if (!help.Contains(m)) missingMats.Add(m);
            Check("K5.help_covers_materials", "所有材质名都在说明里列出",
                "", string.Join(",", missingMats.ToArray()));

            Check("K6.help_one_line_per_item", "每项说明各占一行（用 \\n 分隔，便于阅读与纠错）",
                true, help.Contains("\n"));
            // 2026-10-30 additions must be listed too, or the help silently under-describes what a
            // snapshot carries (the exact drift this text exists to prevent).
            Check("K7.help_lists_new_fields", "说明里列出 paintLayout 与 isPupilSameSetting", true,
                help.Contains("paintLayout 涂装位置") && help.Contains("isPupilSameSetting 左右瞳孔同设定"));

            if (Environment.GetEnvironmentVariable("DUMP_HELP") == "1")
            {
                Console.WriteLine("------ ContentHelp.Text() ------");
                Console.WriteLine(ContentHelp.Text());
                Console.WriteLine("------ end ------");
            }

            // ---------------- L. audit against the REAL skeleton (446 cf_ bones) ----------------
            // Names captured from a live Studio character via /api/debug/skeleton and stored here
            // verbatim, so this stays a pure offline test.  Each expectation below is the group
            // the audit decided is correct; the 2026-10-27 audit produced them.
            string[] realBones = {
            "cf_J_CheekLow_s_L", "cf_J_CheekLow_s_R", "cf_J_CheekUp2_L", "cf_J_CheekUp2_R", "cf_J_CheekUpBase", "cf_J_CheekUp_s_L",
            "cf_J_CheekUp_s_R", "cf_J_ChinLow", "cf_J_ChinTip_Base", "cf_J_Chin_Base", "cf_J_Chin_s", "cf_J_EarBase_ry_L",
            "cf_J_EarBase_ry_R", "cf_J_EarLow_L", "cf_J_EarLow_R", "cf_J_EarRing_L", "cf_J_EarRing_R", "cf_J_EarUp_L",
            "cf_J_EarUp_R", "cf_J_Eye01_s_L", "cf_J_Eye01_s_R", "cf_J_Eye02_s_L", "cf_J_Eye02_s_R", "cf_J_Eye03_s_L",
            "cf_J_Eye03_s_R", "cf_J_Eye04_s_L", "cf_J_Eye04_s_R", "cf_J_Eye05_s_L", "cf_J_Eye05_s_R", "cf_J_Eye06_s_L",
            "cf_J_Eye06_s_R", "cf_J_Eye07_s_L", "cf_J_Eye07_s_R", "cf_J_Eye08_s_L", "cf_J_Eye08_s_R", "cf_J_Eye_rz_L",
            "cf_J_Eye_rz_R", "cf_J_Eye_tx_L", "cf_J_Eye_tx_R", "cf_J_Eye_txdam_L", "cf_J_Eye_txdam_R", "cf_J_Eye_tz",
            "cf_J_FaceBase", "cf_J_FaceLow_sx", "cf_J_FaceLow_tz", "cf_J_FaceRoot", "cf_J_FaceUp_ty", "cf_J_FaceUp_tz",
            "cf_J_MayuMid_s_L", "cf_J_MayuMid_s_R", "cf_J_MayuTip_s_L", "cf_J_MayuTip_s_R", "cf_J_Mayu_L", "cf_J_Mayu_R",
            "cf_J_Mayu_ty", "cf_J_Mayumoto_L", "cf_J_Mayumoto_R", "cf_J_MouthBase_rx", "cf_J_MouthBase_ty", "cf_J_MouthCavity",
            "cf_J_MouthLow", "cf_J_MouthMove", "cf_J_Mouth_L", "cf_J_Mouth_R", "cf_J_Mouthup", "cf_J_N_FaceRoot",
            "cf_J_NoseBase", "cf_J_NoseBase_rx", "cf_J_NoseBridge_rx", "cf_J_NoseBridge_ty", "cf_J_Nose_rx", "cf_J_Nose_tip",
            "cf_J_hairBL_00", "cf_J_hairBL_01", "cf_J_hairBL_02", "cf_J_hairBL_03", "cf_J_hairBL_04", "cf_J_hairBL_05",
            "cf_J_hairBL_06", "cf_J_hairBR_00", "cf_J_hairBR_01", "cf_J_hairBR_02", "cf_J_hairBR_03", "cf_J_hairBR_04",
            "cf_J_hairBR_05", "cf_J_hairBR_06", "cf_J_hairB_00", "cf_J_hairB_01", "cf_J_hairB_02", "cf_J_hairB_03",
            "cf_J_hairB_04", "cf_J_hairB_05", "cf_J_hairB_06", "cf_J_hairB_top", "cf_J_hairFL_00", "cf_J_hairFL_01",
            "cf_J_hairFL_02", "cf_J_hairFL_02_00", "cf_J_hairFL_02_01", "cf_J_hairFL_02_02", "cf_J_hairFL_s", "cf_J_hairFR_00",
            "cf_J_hairFR_01", "cf_J_hairFR_02", "cf_J_hairFR_02_00", "cf_J_hairFR_02_01", "cf_J_hairFR_02_02", "cf_J_hairFR_s",
            "cf_J_hairF_00", "cf_J_hairF_01", "cf_J_hairF_02", "cf_J_hairF_s", "cf_J_hairF_top", "cf_J_hitomi_tx_L",
            "cf_J_hitomi_tx_R", "cf_J_megane_rx_ear", "cf_N_J_hairback_021", "cf_N_J_hairfront_008", "cf_N_J_hairoption_07", "cf_O_canine",
            "cf_O_eyeline", "cf_O_eyeline_low", "cf_O_face", "cf_O_gag_eye_00", "cf_O_gag_eye_01", "cf_O_gag_eye_02",
            "cf_O_mayuge", "cf_O_namida_L", "cf_O_namida_M", "cf_O_namida_S", "cf_O_noseline", "cf_O_tooth",
            "cf_Ohitomi_L", "cf_Ohitomi_L02", "cf_Ohitomi_R", "cf_Ohitomi_R02", "cf_d_ana", "cf_d_arm01_L",
            "cf_d_arm01_R", "cf_d_arm02_L", "cf_d_arm02_R", "cf_d_arm03_L", "cf_d_arm03_R", "cf_d_backsk_00",
            "cf_d_bnip01_L", "cf_d_bnip01_R", "cf_d_bust00", "cf_d_bust01_L", "cf_d_bust01_R", "cf_d_bust02_L",
            "cf_d_bust02_R", "cf_d_bust03_L", "cf_d_bust03_R", "cf_d_forearm02_L", "cf_d_forearm02_R", "cf_d_hand_L",
            "cf_d_hand_R", "cf_d_kneeF_L", "cf_d_kneeF_R", "cf_d_kokan", "cf_d_leg02_L", "cf_d_leg02_R",
            "cf_d_leg03_L", "cf_d_leg03_R", "cf_d_shoulder02_L", "cf_d_shoulder02_R", "cf_d_shoulder_L", "cf_d_shoulder_R",
            "cf_d_siri01_L", "cf_d_siri01_R", "cf_d_siri_L", "cf_d_siri_R", "cf_d_sk_00_00", "cf_d_sk_01_00",
            "cf_d_sk_02_00", "cf_d_sk_03_00", "cf_d_sk_04_00", "cf_d_sk_05_00", "cf_d_sk_06_00", "cf_d_sk_07_00",
            "cf_d_sk_top", "cf_d_spinesk_00", "cf_d_thigh01_L", "cf_d_thigh01_R", "cf_d_thigh02_L", "cf_d_thigh02_R",
            "cf_d_thigh03_L", "cf_d_thigh03_R", "cf_d_wrist_L", "cf_d_wrist_R", "cf_hair_b_21_00", "cf_hair_b_21_01",
            "cf_hair_b_21_02", "cf_hair_b_21_03", "cf_hair_f_08", "cf_hair_o_07_01", "cf_hair_o_07_02", "cf_ik_hips",
            "cf_j_ana", "cf_j_arm00_L", "cf_j_arm00_R", "cf_j_backsk_C_01", "cf_j_backsk_C_02", "cf_j_backsk_L_01",
            "cf_j_backsk_L_02", "cf_j_backsk_R_01", "cf_j_backsk_R_02", "cf_j_bnip02_L", "cf_j_bnip02_R", "cf_j_bnip02root_L",
            "cf_j_bnip02root_R", "cf_j_bust01_L", "cf_j_bust01_L_01", "cf_j_bust01_R", "cf_j_bust01_R_01", "cf_j_bust02_L",
            "cf_j_bust02_L_01", "cf_j_bust02_R", "cf_j_bust02_R_01", "cf_j_bust03_L", "cf_j_bust03_L_01", "cf_j_bust03_R",
            "cf_j_bust03_R_01", "cf_j_foot_L", "cf_j_foot_R", "cf_j_forearm01_L", "cf_j_forearm01_R", "cf_j_hand_L",
            "cf_j_hand_R", "cf_j_head", "cf_j_hips", "cf_j_index01_L", "cf_j_index01_R", "cf_j_index02_L",
            "cf_j_index02_R", "cf_j_index03_L", "cf_j_index03_R", "cf_j_index04_L", "cf_j_index04_R", "cf_j_kokan",
            "cf_j_leg01_L", "cf_j_leg01_R", "cf_j_leg03_L", "cf_j_leg03_R", "cf_j_little01_L", "cf_j_little01_R",
            "cf_j_little02_L", "cf_j_little02_R", "cf_j_little03_L", "cf_j_little03_R", "cf_j_little04_L", "cf_j_little04_R",
            "cf_j_middle01_L", "cf_j_middle01_R", "cf_j_middle02_L", "cf_j_middle02_R", "cf_j_middle03_L", "cf_j_middle03_R",
            "cf_j_middle04_L", "cf_j_middle04_R", "cf_j_neck", "cf_j_ring01_L", "cf_j_ring01_R", "cf_j_ring02_L",
            "cf_j_ring02_R", "cf_j_ring03_L", "cf_j_ring03_R", "cf_j_ring04_L", "cf_j_ring04_R", "cf_j_root",
            "cf_j_shoulder_L", "cf_j_shoulder_R", "cf_j_siri_L", "cf_j_siri_L_01", "cf_j_siri_R", "cf_j_siri_R_01",
            "cf_j_sk_00_00", "cf_j_sk_00_01", "cf_j_sk_00_02", "cf_j_sk_00_03", "cf_j_sk_00_04", "cf_j_sk_00_05",
            "cf_j_sk_01_00", "cf_j_sk_01_01", "cf_j_sk_01_02", "cf_j_sk_01_03", "cf_j_sk_01_04", "cf_j_sk_01_05",
            "cf_j_sk_02_00", "cf_j_sk_02_01", "cf_j_sk_02_02", "cf_j_sk_02_03", "cf_j_sk_02_04", "cf_j_sk_02_05",
            "cf_j_sk_03_00", "cf_j_sk_03_01", "cf_j_sk_03_02", "cf_j_sk_03_03", "cf_j_sk_03_04", "cf_j_sk_03_05",
            "cf_j_sk_04_00", "cf_j_sk_04_01", "cf_j_sk_04_02", "cf_j_sk_04_03", "cf_j_sk_04_04", "cf_j_sk_04_05",
            "cf_j_sk_05_00", "cf_j_sk_05_01", "cf_j_sk_05_02", "cf_j_sk_05_03", "cf_j_sk_05_04", "cf_j_sk_05_05",
            "cf_j_sk_06_00", "cf_j_sk_06_01", "cf_j_sk_06_02", "cf_j_sk_06_03", "cf_j_sk_06_04", "cf_j_sk_06_05",
            "cf_j_sk_07_00", "cf_j_sk_07_01", "cf_j_sk_07_02", "cf_j_sk_07_03", "cf_j_sk_07_04", "cf_j_sk_07_05",
            "cf_j_spine01", "cf_j_spine02", "cf_j_spine03", "cf_j_spinesk_00", "cf_j_spinesk_01", "cf_j_spinesk_02",
            "cf_j_spinesk_03", "cf_j_spinesk_04", "cf_j_spinesk_05", "cf_j_tang2_L_05", "cf_j_tang2_R_05", "cf_j_tang_01",
            "cf_j_tang_02", "cf_j_tang_03", "cf_j_tang_04", "cf_j_tang_05", "cf_j_tang_L_03", "cf_j_tang_L_04",
            "cf_j_tang_L_05", "cf_j_tang_R_03", "cf_j_tang_R_04", "cf_j_tang_R_05", "cf_j_thigh00_L", "cf_j_thigh00_R",
            "cf_j_thumb01_L", "cf_j_thumb01_R", "cf_j_thumb02_L", "cf_j_thumb02_R", "cf_j_thumb03_L", "cf_j_thumb03_R",
            "cf_j_thumb04_L", "cf_j_thumb04_R", "cf_j_toes_L", "cf_j_toes_R", "cf_j_waist01", "cf_j_waist02",
            "cf_kk_shoulder", "cf_kk_waist", "cf_n_height", "cf_n_pee", "cf_pv_elbo_L", "cf_pv_elbo_R",
            "cf_pv_foot_L", "cf_pv_foot_R", "cf_pv_hand_L", "cf_pv_hand_R", "cf_pv_heel_L", "cf_pv_heel_R",
            "cf_pv_hips", "cf_pv_knee_L", "cf_pv_knee_R", "cf_pv_leg_L", "cf_pv_leg_R", "cf_pv_root",
            "cf_pv_shoulder_L", "cf_pv_shoulder_R", "cf_pv_waist_L", "cf_pv_waist_R", "cf_s_ana", "cf_s_arm01_L",
            "cf_s_arm01_R", "cf_s_arm02_L", "cf_s_arm02_R", "cf_s_arm03_L", "cf_s_arm03_R", "cf_s_bnip015_L",
            "cf_s_bnip015_R", "cf_s_bnip01_L", "cf_s_bnip01_R", "cf_s_bnip025_L", "cf_s_bnip025_R", "cf_s_bnip02_L",
            "cf_s_bnip02_R", "cf_s_bnipacc_L", "cf_s_bnipacc_R", "cf_s_bust00_L", "cf_s_bust00_R", "cf_s_bust01_L",
            "cf_s_bust01_R", "cf_s_bust02_L", "cf_s_bust02_R", "cf_s_bust03_L", "cf_s_bust03_R", "cf_s_elbo_L",
            "cf_s_elbo_R", "cf_s_elboback_L", "cf_s_elboback_R", "cf_s_forearm01_L", "cf_s_forearm01_R", "cf_s_forearm02_L",
            "cf_s_forearm02_R", "cf_s_hand_L", "cf_s_hand_R", "cf_s_head", "cf_s_kneeB_L", "cf_s_kneeB_R",
            "cf_s_leg01_L", "cf_s_leg01_R", "cf_s_leg02_L", "cf_s_leg02_R", "cf_s_leg03_L", "cf_s_leg03_R",
            "cf_s_leg_L", "cf_s_leg_R", "cf_s_neck", "cf_s_shoulder02_L", "cf_s_shoulder02_R", "cf_s_siri_L",
            "cf_s_siri_R", "cf_s_spine01", "cf_s_spine02", "cf_s_spine03", "cf_s_thigh01_L", "cf_s_thigh01_R",
            "cf_s_thigh02_L", "cf_s_thigh02_R", "cf_s_thigh03_L", "cf_s_thigh03_R", "cf_s_waist01", "cf_s_waist02",
            "cf_s_wrist_L", "cf_s_wrist_R",
            };
            Check("L1.bone_count", "真实骨骼清单非空（446 根）", 446, realBones.Length);

            // The specific routings the audit fixed / confirmed.
            Check("L2.forearm_torso", "前臂骨骼归上半身（游戏 dump 自己按 ear 误分了）",
                BoneGroup.UpperBody, BoneRules.Classify("cf_s_forearm01_L"));
            Check("L3.pv_elbo", "cf_pv_elbo_L 归上半身（pv_ 曾一把抓进头部）",
                BoneGroup.UpperBody, BoneRules.Classify("cf_pv_elbo_L"));
            Check("L4.pv_foot", "cf_pv_foot_L 归腿部", BoneGroup.Legs, BoneRules.Classify("cf_pv_foot_L"));
            Check("L5.pv_hips", "cf_pv_hips 归腰臀", BoneGroup.WaistHip, BoneRules.Classify("cf_pv_hips"));
            Check("L6.pv_root", "cf_pv_root 归身高", BoneGroup.Height, BoneRules.Classify("cf_pv_root"));
            Check("L7.hair_head", "头发骨骼归头部（46+ 根，曾落到上半身）",
                BoneGroup.Head, BoneRules.Classify("cf_J_hairB_00"));
            Check("L8.hair_variant", "cf_hair_o_07_01 也归头部", BoneGroup.Head, BoneRules.Classify("cf_hair_o_07_01"));
            Check("L9.o_face_head", "cf_O_face 归头部（曾落到上半身）", BoneGroup.Head, BoneRules.Classify("cf_O_face"));
            Check("L10.gag_eye_head", "cf_O_gag_eye_00 归头部（gag_ 曾把它拉进嘴巴）",
                BoneGroup.Head, BoneRules.Classify("cf_O_gag_eye_00"));
            Check("L11.gag_mouth_still", "cf_O_gag_01 仍归嘴巴", BoneGroup.Mouth, BoneRules.Classify("cf_O_gag_01"));
            Check("L12.ik_hips_waist", "cf_ik_hips 归腰臀（不是身高）",
                BoneGroup.WaistHip, BoneRules.Classify("cf_ik_hips"));
            Check("L13.ik_hip_marker", "cf_ik_hip（无 s）仍归身高", BoneGroup.Height, BoneRules.Classify("cf_ik_hip"));
            Check("L14.tongue_mouth", "舌头骨骼归嘴巴", BoneGroup.Mouth, BoneRules.Classify("cf_j_tang_01"));
            Check("L15.bust", "cf_s_bust02_L 归胸部", BoneGroup.Bust, BoneRules.Classify("cf_s_bust02_L"));
            Check("L16.legs", "cf_s_thigh01_L 归腿部", BoneGroup.Legs, BoneRules.Classify("cf_s_thigh01_L"));
            Check("L17.foot", "cf_j_foot_L 归腿部", BoneGroup.Legs, BoneRules.Classify("cf_j_foot_L"));
            Check("L18.spine", "cf_s_spine01 归上半身", BoneGroup.UpperBody, BoneRules.Classify("cf_s_spine01"));
            Check("L19.waist", "cf_j_waist01 归腰臀", BoneGroup.WaistHip, BoneRules.Classify("cf_j_waist01"));
            Check("L20.none_to_mouth_by_accident", "只有嘴/舌/唇/口腔类骨骼进嘴巴",
                true, MouthOnlyExpected(realBones));

            // No real bone may land in a group with no checkbox at all.
            var orphan = new List<string>();
            foreach (string b in realBones)
            {
                BoneGroup g = BoneRules.Classify(b);
                if (g != BoneGroup.Head && g != BoneGroup.Mouth && g != BoneGroup.Bust
                    && g != BoneGroup.UpperBody && g != BoneGroup.WaistHip
                    && g != BoneGroup.Height && g != BoneGroup.Legs)
                    orphan.Add(b);
            }
            Check("L21.no_orphans", "没有骨骼落进未知分组", "", string.Join(",", orphan.ToArray()));
            // Stronger than "no orphans": the base game must land in ZERO of the 其他 bucket, which
            // is what makes a non-empty 其他 a meaningful diagnostic (modded bone) instead of noise.
            Check("L22.real_skeleton_has_no_other", "455 根真实骨骼没有一根落进「其他」", 0, orphan.Count);

            // ---- N. a snapshot's bones are restorable independently of its sliders ----
            // 2026-10-30: RestorableGroups derived the body bits from the SLIDER payload, so a
            // bones-only snapshot got BodyParts = 0 and both ClearBones and ApplyBones skipped it
            // without a note. These four cases pin the new rule.
            var legsOnly = BoneRestorability.FromBones(new[] { "cf_j_thigh00_L", "cf_j_foot_L" });
            Check("N8.bones_make_legs_restorable", "只有腿部骨骼 → 腿部位可恢复",
                ClipOptions.BodyPartLegs, legsOnly.BodyParts);
            Check("N9.bones_set_head_flag", "只有头部骨骼 → 头部可恢复", true,
                BoneRestorability.FromBones(new[] { "cf_j_neck" }).Head);
            Check("N10.bones_set_mouth_bust", "嘴巴/胸部骨骼各自置位", true,
                BoneRestorability.FromBones(new[] { "cf_j_mouth" }).Mouth
                && BoneRestorability.FromBones(new[] { "cf_d_bust00_L" }).Bust);
            Check("N11.null_and_empty_are_safe", "null / 空名不产生任何位", 0,
                BoneRestorability.FromBones(null).BodyParts
                + BoneRestorability.FromBones(new[] { "", null }).BodyParts);
            Check("N12.mixed_bones_union", "混合骨骼取并集（不互相覆盖）",
                ClipOptions.BodyPartLegs | ClipOptions.BodyPartWaistHip | ClipOptions.BodyPartHeight,
                BoneRestorability.FromBones(new[] { "cf_j_thigh00_L", "cf_j_waist01", "cf_n_height" }).BodyParts);

            // ---------------- M. face slider ranges (audit finding) ----------------
            // The mouth range used to run to the end of the array, so the five EAR sliders
            // (47..51) were owned by 嘴巴 and never restored by 头部.
            int[] headSpan = ContentHelp.HeadFaceIndices(52);
            int[] mouthSpan = ContentHelp.MouthFaceIndices(52);
            Check("M1.head_span", "头部覆盖 0..40 + 47..51（41+5=46 项）", 46, headSpan.Length);
            Check("M2.head_contains_ears", "头部包含耳朵 47..51",
                "47,48,49,50,51", Dump(new int[] { headSpan[41], headSpan[42], headSpan[43], headSpan[44], headSpan[45] }));
            Check("M3.mouth_span", "嘴巴只有 41..46（6 项，不再吃到耳朵）", 6, mouthSpan.Length);
            Check("M4.mouth_first_last", "嘴巴范围首尾", "41..46", mouthSpan[0] + ".." + mouthSpan[mouthSpan.Length - 1]);
            Check("M5.no_overlap", "头部与嘴巴无重叠", 0, CountOverlapInt(headSpan, mouthSpan));
            Check("M6.covers_all_52", "两者合计覆盖全部 52 项", 52, headSpan.Length + mouthSpan.Length);

            // ---------------- N. apply/reset use ONE predicate (the eyes-only bug) ----------------
            // 2026-10-27: ticking only 眼睛材质 applied all 93 edits, because ClearMaterials was
            // filtered by group while ApplyMaterials got the whole dictionary.
            Check("N1.accepts_eye_only", "只勾眼睛 → 瞳孔/眼白被接受",
                true, MaterialGroups.Accepts("cf_m_hitomi_00", MaterialGroups.PartEye)
                      && MaterialGroups.Accepts("cf_m_sirome_00", MaterialGroups.PartEye));
            Check("N2.rejects_main_when_eye_only", "只勾眼睛 → 身体/脸/舌/牙被拒绝",
                true, !MaterialGroups.Accepts("cf_m_body", MaterialGroups.PartEye)
                      && !MaterialGroups.Accepts("cf_m_face_00", MaterialGroups.PartEye)
                      && !MaterialGroups.Accepts("cf_m_tang", MaterialGroups.PartEye)
                      && !MaterialGroups.Accepts("cf_m_tooth", MaterialGroups.PartEye));
            Check("N3.accepts_main_only", "只勾主要 → 四个主体材质被接受、眼睛被拒绝",
                true, MaterialGroups.Accepts("cf_m_body", MaterialGroups.PartMain)
                      && MaterialGroups.Accepts("cf_m_tooth", MaterialGroups.PartMain)
                      && !MaterialGroups.Accepts("cf_m_hitomi_00", MaterialGroups.PartMain));
            Check("N4.accepts_all", "全勾 → 11 个具名材质全部被接受",
                11, CountAccepted(MaterialGroups.MainNames, MaterialGroups.PartAll)
                  + CountAccepted(MaterialGroups.EyeNames, MaterialGroups.PartAll)
                  + CountAccepted(MaterialGroups.FaceDetailNames, MaterialGroups.PartAll));
            Check("N5.rejects_other", "全勾也不拒绝其他材质", true,
                MaterialGroups.Accepts("cf_m_namida_00", MaterialGroups.PartAll));
            Check("N6.rejects_all", "一个都没勾 → 全部拒绝", 0,
                CountAccepted(MaterialGroups.MainNames, 0) + CountAccepted(MaterialGroups.EyeNames, 0));
            Check("N7.unknown_rejected", "未知材质在只勾眼睛时被拒绝", false,
                MaterialGroups.Accepts("", MaterialGroups.PartEye));

            // ---------------- O. 角色自身贴图过滤（2026-10-31） ----------------
            // 「不复制角色自身贴图」：关闭时全量复制（备份即完整恢复），开启时 MainTex/overtex1-3
            // 既不写入也不清除。清除与写入必须共用 AcceptsTexture，否则会清掉却没写回。
            Check("O1.self_names", "自身贴图名单是 MainTex + overtex1-3", 4,
                MaterialGroups.SelfTextureNames.Length);
            Check("O2.off_copies_all", "选项关闭时 MainTex 照常复制（备份完整）", true,
                MaterialGroups.AcceptsTexture("MainTex", false));
            Check("O3.off_copies_overtex", "选项关闭时 overtex1 照常复制", true,
                MaterialGroups.AcceptsTexture("overtex1", false));
            Check("O4.on_skips_main", "选项开启时跳过 MainTex", false,
                MaterialGroups.AcceptsTexture("MainTex", true));
            Check("O5.on_skips_all_overtex", "选项开启时跳过 overtex1/2/3", false,
                MaterialGroups.AcceptsTexture("overtex1", true) || MaterialGroups.AcceptsTexture("overtex2", true)
                || MaterialGroups.AcceptsTexture("overtex3", true));
            Check("O6.on_keeps_others", "选项开启时仍复制普通贴图（NormalMap/DetailMask）", true,
                MaterialGroups.AcceptsTexture("NormalMap", true) && MaterialGroups.AcceptsTexture("DetailMask", true));
            Check("O7.case_insensitive", "属性名大小写不敏感", false,
                MaterialGroups.AcceptsTexture("maintex", true) || MaterialGroups.AcceptsTexture("OVERTEX2", true));
            Check("O8.empty_safe", "空属性名不崩且视为可复制", true,
                MaterialGroups.AcceptsTexture(null, true) && MaterialGroups.AcceptsTexture("", true));
            Check("O9.no_false_positive", "部分匹配不算（MainTexBlur 不是 MainTex）", true,
                MaterialGroups.AcceptsTexture("MainTexBlur", true));
            Check("O10.isSelfTexture", "IsSelfTexture 只认精确名字", true,
                MaterialGroups.IsSelfTexture("overtex3") && !MaterialGroups.IsSelfTexture("overtex4"));

            // 关键守卫：清除侧与写入侧必须调用同一个谓词。
            string matSrc = System.IO.File.ReadAllText(
                System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                    "..", "..", "..", "..", "..", "MaterialSupport.cs"));
            // 断言"在清除循环里"，不是"文件里出现过这个词"——否则删掉调用它照样通过。
            int clearStart = matSrc.IndexOf("internal static int ClearMaterials");
            int clearEnd = matSrc.IndexOf("internal static int ApplyMaterials");
            string clearBody = (clearStart >= 0 && clearEnd > clearStart)
                ? matSrc.Substring(clearStart, clearEnd - clearStart) : "";
            Check("O11.clear_uses_predicate", "ClearMaterials 的循环里按 AcceptsTexture 过滤", true,
                clearBody.Contains("IsTextureAllowed(item)"));
            // 2026-10-31 第二轮：写入侧统一走 ShouldSkipTexture（含按材质的"只套参数"层）。
            Check("O12.write_uses_predicate", "ApplyToLive 按 ShouldSkipTexture 过滤", true,
                matSrc.Contains("ShouldSkipTexture(materialName, t.Property)"));
            // 清除侧与写入侧必须调用同一个决策函数，否则会出现"清了不写回"。
            int clrStart = matSrc.IndexOf("internal static int ClearMaterials(ChaControl cha, int materialParts, HashSet<string> blocked)");
            int clrEnd = matSrc.IndexOf("internal static int ApplyMaterials(ChaControl cha, Dictionary<string, MaterialPayload> payloads, out List<string> missing)");
            string clrBody = (clrStart >= 0 && clrEnd > clrStart) ? matSrc.Substring(clrStart, clrEnd - clrStart) : "";
            Check("O14.both_sides_same_decision", "清空与写入都走 ShouldSkipTexture", true,
                clrBody.Contains("IsTextureAllowed(item)") && matSrc.Contains("ShouldSkipTexture(materialName, t.Property)"));
            // 贴图层级顺序（2026-11-14 起三层，最具体的先判）：
            //   0 眼睛材质 → 1 「只套参数」名单 → 2 全局 MainTex/overtex 开关。
            // 顺序错了会出两种事故：眼睛层放后面 = 勾上眼部开关仍被全局开关挡住；
            // 名单层放后面 = 瞳孔贴图被全局开关放行复制。
            int skipFn = matSrc.IndexOf("internal static bool ShouldSkipTexture");
            string skipBody = skipFn >= 0 ? matSrc.Substring(skipFn, 1200) : "";
            int eyeAt = skipBody.IndexOf("IsEyeMaterial(materialName)");
            int listAt = skipBody.IndexOf("ParameterOnlyMaterials.Contains(materialName)");
            int globalAt = skipBody.IndexOf("AcceptsTexture(property");
            Check("O15.eye_layer_first", "眼睛材质层先于「只套参数」名单",
                true, eyeAt >= 0 && listAt > eyeAt);
            Check("O15b.per_material_before_global", "「只套参数」名单先于全局贴图开关",
                true, listAt >= 0 && globalAt > listAt);
            Check("O13.capture_unaffected", "捕获侧不读 SkipOwnTextures（备份永远全量）", false,
                matSrc.Contains("SkipOwnTextures") &&
                matSrc.Substring(matSrc.IndexOf("private static MaterialPayload CaptureOne"),
                                 matSrc.IndexOf("private static void CaptureTexture") - matSrc.IndexOf("private static MaterialPayload CaptureOne"))
                      .Contains("SkipOwnTextures"));

            // ---------------- Q. 贴图种类分级（2026-10-31 第二轮） ----------------
            // MainTex 与 overtex 必须能独立控制：瞳孔通常只改参数，而身体皮肤贴图值得带走。
            Check("Q1.classify_maintex", "MainTex 归类为 MainTex",
                MaterialGroups.SelfTextureKind.MainTex, MaterialGroups.ClassifySelfTexture("MainTex"));
            Check("Q2.classify_overtex", "overtex1 归类为 Overtex",
                MaterialGroups.SelfTextureKind.Overtex, MaterialGroups.ClassifySelfTexture("overtex1"));
            Check("Q3.classify_normal", "NormalMap 不是自身贴图",
                MaterialGroups.SelfTextureKind.None, MaterialGroups.ClassifySelfTexture("NormalMap"));
            Check("Q4.skip_main_only", "只跳 MainTex 时 overtex 仍复制", true,
                !MaterialGroups.AcceptsTexture("MainTex", true, false)
                && MaterialGroups.AcceptsTexture("overtex1", true, false));
            Check("Q5.skip_overtex_only", "只跳 overtex 时 MainTex 仍复制", true,
                MaterialGroups.AcceptsTexture("MainTex", false, true)
                && !MaterialGroups.AcceptsTexture("overtex1", false, true));
            Check("Q6.skip_both", "两者都跳时都不复制", true,
                !MaterialGroups.AcceptsTexture("MainTex", true, true)
                && !MaterialGroups.AcceptsTexture("overtex2", true, true));
            Check("Q7.skip_none", "都不跳时全部复制", true,
                MaterialGroups.AcceptsTexture("MainTex", false, false)
                && MaterialGroups.AcceptsTexture("overtex3", false, false));
            Check("Q8.normal_unaffected", "普通贴图不受任一开关影响", true,
                MaterialGroups.AcceptsTexture("DetailMask", true, true)
                && MaterialGroups.AcceptsTexture("NormalMap", true, true));
            Check("Q9.case_insensitive", "种类判断大小写不敏感",
                MaterialGroups.SelfTextureKind.Overtex, MaterialGroups.ClassifySelfTexture("OVERTEX2"));
            Check("Q10.no_prefix_false_positive", "MainTexBlur 不算 MainTex",
                MaterialGroups.SelfTextureKind.None, MaterialGroups.ClassifySelfTexture("MainTexBlur"));
            Check("Q11.overtex_list", "overtex 名单是 1/2/3 三项", 3, MaterialGroups.OvertexNames.Length);
            Check("Q12.opaque_kind_order", "MainTex 判定先于 overtex（不会互相吞）", true,
                MaterialGroups.ClassifySelfTexture("MainTex") == MaterialGroups.SelfTextureKind.MainTex
                && MaterialGroups.ClassifySelfTexture("overtex1") == MaterialGroups.SelfTextureKind.Overtex);

            // ---------------- P. 材质贴图属性谓词（与 shader/残留修复配套） ----------------
            // shader 校验与贴图残留修复本身要游戏类型，这里锁住它们的"纯数据前提"：
            // 自身贴图判定必须与材质分组正交，否则两个过滤会互相干扰。
            // 两个谓词相互独立：材质分组决定"哪些材质"，贴图属性决定"材质里的哪些贴图"。
            // 开启跳过后 MainTex 应被拒、普通贴图应放行，且与材质分组无关。
            Check("P1.predicates_orthogonal", "材质分组与贴图属性是两个独立谓词",
                true, MaterialGroups.Accepts("cf_m_body", MaterialGroups.PartAll)
                      && !MaterialGroups.AcceptsTexture("MainTex", true)
                      && MaterialGroups.AcceptsTexture("NormalMap", true));

            // ---------------- S. 增量材质模式（2026-11-29） ----------------
            // 用户报告：没有选材质项，应用后目标自己的 alphamask 贴图仍然丢失。原因是"清空所选
            // 材质的全部 ME 编辑再写回"——快照里没有的条目（目标的 _AlphaMask 贴图编辑）被删了，
            // 而 ME 无法靠移除编辑把贴图还原。增量模式只替换快照真正携带的条目，目标已有的贴图
            // 一律保留，快照只补缺口。
            string[] texKey = MaterialGroups.EntryKeyFields(MaterialGroups.TextureContainer);
            Check("S1.texture_key_fields", "贴图条目身份 = 材质名 + 属性名", "MaterialName,Property",
                texKey.Length == 2 ? texKey[0] + "," + texKey[1] : "bad");
            Check("S2.all_containers_covered", "九个 ME 容器都有条目身份", 9, CountKeyedContainers());
            Check("S3.unknown_container", "未知容器没有身份（增量模式宁可保留也不误删）", 0,
                MaterialGroups.EntryKeyFields("BogusPropertyList").Length);
            Check("S4.key_case_insensitive_trim", "身份大小写不敏感、忽略首尾空白",
                MaterialGroups.EntryKey("MaterialTexturePropertyList", "CF_M_BODY", "_AlphaMask"),
                MaterialGroups.EntryKey("MaterialTexturePropertyList", " cf_m_body ", "_alphamask"));
            Check("S5.container_separates_kinds", "同一属性在不同容器的身份不同", true,
                MaterialGroups.EntryKey("MaterialFloatPropertyList", "cf_m_body", "x")
                != MaterialGroups.EntryKey("MaterialColorPropertyList", "cf_m_body", "x"));
            Check("S6.shader_key_only_material", "shader 身份只看材质名（第二字段固定为空）", true,
                MaterialGroups.EntryKeyFields("MaterialShaderList")[1] == ""
                && MaterialGroups.EntryKey("MaterialShaderList", "cf_m_body", "")
                   != MaterialGroups.EntryKey("MaterialShaderList", "cf_m_face_00", ""));
            Check("S7.different_properties_differ", "同材质不同属性的身份不同", true,
                MaterialGroups.EntryKey(MaterialGroups.TextureContainer, "cf_m_body", "_AlphaMask")
                != MaterialGroups.EntryKey(MaterialGroups.TextureContainer, "cf_m_body", "_AlphaMask2"));

            // 两侧共用同一份增量 scope：清除只允许删快照会写回的条目，写入同样跳过目标已有贴图。
            int incStart = matSrc.IndexOf(
                "internal static int ClearMaterials(ChaControl cha, int materialParts, HashSet<string> blocked,");
            int incEnd = matSrc.IndexOf("internal static int ApplyMaterials(ChaControl cha, Dictionary<string, MaterialPayload> payloads, out List<string> missing)");
            string incBody = (incStart >= 0 && incEnd > incStart) ? matSrc.Substring(incStart, incEnd - incStart) : "";
            Check("S8.clear_merge_only", "增量清除只删快照会写回的条目，并保留目标已有贴图",
                true, incBody.Contains("rewriteOnly.Contains(key)")
                      && incBody.Contains("IsPreservedTexture(item, preservedTextures)"));
            Check("S9.write_respects_preserved", "写入侧同样跳过目标已有贴图", true,
                matSrc.Contains("IsPreservedTexture(item, preservedTextures)")
                && matSrc.Contains("IsPreservedTextureName(materialName, t.Property, preservedTextures)"));

            string pluginSrc = System.IO.File.ReadAllText(
                System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                    "..", "..", "..", "..", "..", "UnifiedClipboard.cs"));
            Check("S10.default_incremental", "默认增量（安全方向）", true,
                pluginSrc.Contains("Config.Bind(\"General\", \"IncrementalMaterials\", true"));

            // ---------------- T. 应用后重读人物（2026-11-29） ----------------
            // 恋活原生：只改数据后画面与"重新读卡"不一致，用户的手工办法是导出再读取。
            // 这里锁住三个关键前提：默认开启、临时卡不带 PNG 且用完即删、自动化桥不改变同步契约。
            Check("T1.reload_default_on", "「应用后重读人物」默认开", true,
                pluginSrc.Contains("Config.Bind(\"General\", \"ReloadAfterApply\", true"));
            Check("T2.temp_card_no_png_and_deleted", "临时卡不写 PNG 预览，读到内存后立即删除", true,
                pluginSrc.Contains("SaveCharaFile(fs, false)")
                && pluginSrc.Contains("finally { DeleteTempCard(path); }"));
            Check("T3.studio_uses_changechara", "Studio 走自己的 OCIChar.ChangeChara（会重挂头发骨骼/FK）", true,
                pluginSrc.Contains("\"ChangeChara\""));
            Check("T4.bridge_keeps_synchronous_contract", "MCP 桥默认不排队重读（返回即完成）", true,
                pluginSrc.Contains("return ApplyStored(index, cha, opt, false);")
                && pluginSrc.Contains("allowReload && UnifiedClipboardPlugin.ReloadAfterApply"));

            // ---------------- U. 全量替换仍然可选（2026-11-29 用户反馈） ----------------
            // 上一版把「增量」勾选框挤在贴图开关同一行，520 px 窗口里第四个勾选框被挤出可视区，
            // 用户无法取消勾选 → 表现成"全量模式没了"。要素：
            //   ① 两个集合只在增量开启时构建，关掉必然走全量（rewriteOnly == null）；
            //   ② 模式独占一行，且用正向措辞「全量替换材质」，旁边写明当前生效模式；
            //   ③ 手动「重读人物」按钮存在（自动重读可以关，但不能"只能用一次"）。
            int incBlock = pluginSrc.IndexOf("if (MaterialSupport.IncrementalMaterials)");
            int clearCall = pluginSrc.IndexOf("clearedMaterialEntries = MaterialSupport.ClearMaterials");
            string modeScope = (incBlock >= 0 && clearCall > incBlock)
                ? pluginSrc.Substring(incBlock, clearCall - incBlock) : "";
            Check("U1.scope_only_incremental", "增量集合只在增量模式内构建（关掉即全量）", true,
                modeScope.Length > 0
                && modeScope.Contains("preservedTextures = MaterialSupport.TargetOwnedTextures")
                && modeScope.Contains("payloadKeys = MaterialSupport.PayloadEntryKeys"));
            Check("U2.mode_reported_with_counts", "摘要写明模式与条数（两种模式都能自证）", true,
                pluginSrc.Contains("材质: 全量替换（清除 ") && pluginSrc.Contains("材质: 增量（替换 "));

            string uiSrc = System.IO.File.ReadAllText(
                System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                    "..", "..", "..", "..", "..", "UnifiedClipboardUI.cs"));
            Check("U3.full_replace_toggle_own_row", "「全量替换材质」独占一行且有当前模式提示", true,
                uiSrc.Contains(" 全量替换材质")
                && uiSrc.Contains("当前: 全量（先清空所选材质的全部 ME 编辑再写回）")
                && uiSrc.Contains("当前: 增量（保留目标已有贴图/编辑，只补缺口）"));
            Check("U4.manual_reload_button", "「重读人物」按钮与「自动重读」开关同一行", true,
                uiSrc.Contains("GUILayout.Button(Loc.T(\"重读人物\", \"Reload\")")
                && uiSrc.Contains("UnifiedEngine.ReloadCharacter(target)")
                && uiSrc.Contains("\" 自动重读\""));
            Check("U5.manual_reload_is_snapshot_free", "手动重读不依赖快照（null 安全）", true,
                pluginSrc.Contains("StartReloadFromTempCard(cha, null, null, false)")
                && pluginSrc.Contains("!ReferenceEquals(eff, null) && !ReferenceEquals(snap, null)"));

            // ---------------- V. 全量应用数据（2026-11-29） ----------------
            // 用户需求：形状区加一个开关，选区内快照没包含的骨骼不再"跳过"，而是回默认。
            // 默认必须保持 D1（保留），否则旧快照/部分快照会清掉目标后来加的骨骼。
            Check("V1.full_apply_default_off", "「全量应用数据」默认关（D1 保留语义不变）", true,
                pluginSrc.Contains("Config.Bind(\"General\", \"FullApplyData\", false"));
            Check("V2.full_apply_resets_unknown_bones", "开启后快照外骨骼走 RemoveModifier（重置为默认）", true,
                pluginSrc.Contains("bool fullApply = UnifiedClipboardPlugin.FullApplyData;")
                && pluginSrc.Contains("fullQueued.Add(mod);"));
            Check("V3.full_apply_covers_all_slots", "开启后部分坐标覆盖也按全量处理", true,
                pluginSrc.Contains("for (int c = 0; c < covered.Length; c++) covered[c] = true;"));
            Check("V4.full_apply_reported", "摘要区分两种语义（保留 / 重置）", true,
                pluginSrc.Contains("全量应用: 重置 ") && pluginSrc.Contains("保留 {0} 根快照未包含的骨骼"));
            Check("V5.full_apply_toggle_in_shape_section", "形状区有「全量应用数据」勾选与当前语义提示", true,
                uiSrc.Contains(" 全量应用数据")
                && uiSrc.Contains("当前: 选区内完全对齐快照")
                && uiSrc.Contains("当前: 只替换快照有的"));
            Check("V6.full_apply_queues_before_remove", "移除排队后再删（遍历中不能改集合）", true,
                pluginSrc.Contains("var fullQueued = new List<BoneModifier>();")
                && pluginSrc.Contains("if (fullQueued.Contains(toRemove[i])) resetByFull++;"));

            // ---------------- W. 拉条「默认」= 读卡时记录的卡默认值（2026-11-30） ----------------
            // 用户需求：Studio 读场景卡 / Maker 读人物卡时记录作者的身高与头部大小，之后无论应用
            // 什么数据，「默认」按钮都能一键回到这张卡的原值（游戏默认 0.5 是别人的身材）。
            string baseSrc = System.IO.File.ReadAllText(
                System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                    "..", "..", "..", "..", "..", "ScalarBaseline.cs"));
            Check("W1.maker_card_hook", "Maker 读卡时记录（ChaFileLoaded，覆盖旧记录）", true,
                baseSrc.Contains("MakerAPI.ChaFileLoaded += OnMakerCardLoaded")
                && baseSrc.Contains("Record(cha, Loc.T(\"Maker 读卡\", \"Maker card load\"), true)"));
            Check("W2.studio_scene_hook", "Studio 读场景卡时逐个记录（Load/Import 覆盖，Clear 清空）", true,
                baseSrc.Contains("StudioSaveLoadApi.SceneLoad += OnSceneLoad")
                && baseSrc.Contains("SceneOperationKind.Clear")
                && baseSrc.Contains("Record(oc.charInfo, \"Studio 读场景卡\", true)"));
            Check("W3.reads_card_data", "记录读 chaFile 的 shapeValueBody（不被 Pushup 回写污染）", true,
                baseSrc.Contains("UnifiedEngine.ReadLiveBodySlider(cha, HeightIndex")
                && baseSrc.Contains("UnifiedEngine.ReadLiveBodySlider(cha, HeadSizeIndex"));
            Check("W4.own_reload_suppressed", "自己触发的重读不会把应用结果当成默认值", true,
                baseSrc.Contains("internal static bool Suppressed;")
                && pluginSrc.Contains("ScalarBaseline.Suppressed = true;")
                && pluginSrc.Contains("ScalarBaseline.Suppressed = false;"));
            Check("W5.applied_char_not_used_as_default", "已应用过的角色不再用\"当前值\"当默认", true,
                baseSrc.Contains("_written.Contains(cha)")
                && pluginSrc.Contains("ScalarBaseline.MarkApplied(cha);"));
            Check("W6.default_button_uses_baseline", "「默认」按钮走卡默认值，无记录才用 0.5", true,
                uiSrc.Contains("ScalarBaseline.TryGet(target, bodyIndex, out baseline)")
                && uiSrc.Contains("恢复读卡时的值")
                && uiSrc.Contains("已恢复读卡时的默认值"));
            Check("W7.deleted_char_forgotten", "删除人物后丢弃其记录", true,
                baseSrc.Contains("StudioSaveLoadApi.ObjectDeleted += OnObjectDeleted"));
            Check("W8.reload_hook_fills_gaps_only", "角色读取事件只补空缺（不覆盖场景卡记录）", true,
                baseSrc.Contains("CharacterApi.CharacterReloaded += OnCharacterReloaded")
                && baseSrc.Contains("Record(cha, Loc.T(\"角色读取\", \"character reload\"), false)"));

            // ---------------- X. 原地替换人物后拉条要刷新（2026-11-30 bug） ----------------
            // Studio 的替换是"同一 ChaControl 上 LoadCharaFile"，实例不变 → 只比对对象身份
            // 永远不会重读，身高/头部大小停留在上一个人物。用"被重新读取"的版本号 + 兜底轮询。
            Check("X1.revision_counter", "按角色维护\"重新读取\"版本号", true,
                baseSrc.Contains("private static readonly Dictionary<ChaControl, int> _revision")
                && baseSrc.Contains("internal static int Revision(ChaControl cha)"));
            Check("X2.reload_bumps_always", "角色读取事件无条件递增版本号（不能只在记录变化时）", true,
                baseSrc.Contains("Record(cha, Loc.T(\"角色读取\", \"character reload\"), false);")
                && baseSrc.Contains("BumpRevision(cha);")
                && baseSrc.Contains("ALWAYS bump"));
            Check("X3.ui_watches_revision", "UI 除了对象身份还比对版本号", true,
                uiSrc.Contains("int rev = hasTarget ? ScalarBaseline.Revision(target) : 0;")
                && uiSrc.Contains("|| rev != _sliderRevision"));
            Check("X4.poll_safety_net", "无事件的改动由节流轮询采纳（>1 格才采纳，写后 5 帧内跳过）", true,
                uiSrc.Contains("Mathf.Abs(cur - _sliderValue[slot]) > 0.01f")
                && uiSrc.Contains("Time.frameCount - _sliderWroteFrame > 5 && Time.frameCount % 6 == 0"));
            Check("X5.applied_bumps_revision", "应用后递增版本号（桥接等非 UI 路径也会刷新）", true,
                baseSrc.Contains("_written.Add(cha);")
                && baseSrc.Contains("BumpRevision(cha);")
                && pluginSrc.Contains("ScalarBaseline.MarkApplied(cha);"));

            Console.WriteLine();
            Console.WriteLine(_passed + "/" + (_passed + _failed) + " passed");
            return _failed == 0 ? 0 : 1;
        }
    }
}
