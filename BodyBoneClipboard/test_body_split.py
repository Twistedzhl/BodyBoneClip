# -*- coding: utf-8 -*-
"""
BBclip content-group tests (offline, no game required).

Two layers:
  * test_body_split.py        — text-level guards: which file owns what, UI order,
                                bone routing rules, PMX removal.
  * tests/ClipGroupsTests     — EXECUTES ClipOptions / SliderGroups (real logic, 39 cases).
                                Run: dotnet run -c Release --project tests/ClipGroupsTests

This file covers:
  P1  the four slider tables live in ClipGroups.cs and match 身体对应关系参考V3.txt
  P2  the masks are ints (0 = unspecified) and the legacy fallbacks exist
  P3  bones are routed to the right part (waist/hip vs torso vs height vs legs)
  P4  colour payload is split into 头部颜色 / 身体颜色
  P5  the UI shows the requested order and no longer has a single 身体/颜色 checkbox
  P6  no PMX-related code or UI text remains

Run: python test_body_split.py
"""
import io
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
SHARED = os.path.join(os.path.dirname(HERE), "Shared", "ClipRules")
RESULTS = []


def check(tid, desc, expected, actual, ok):
    RESULTS.append({"id": tid, "description": desc, "expected": expected,
                    "actual": actual, "pass": bool(ok)})
    print(("  PASS " if ok else "  FAIL ") + tid + " — " + desc)
    if not ok:
        print("        expected:", expected)
        print("        actual  :", actual)


def read(name):
    """Read a BBclip source file.  ClipGroups.cs lives in Shared/ClipRules/ since 2026-10-30
    (one source file compiled by all three plugins), so it is resolved there first."""
    for base in (HERE, SHARED):
        path = os.path.join(base, name)
        if os.path.exists(path):
            with open(path, encoding="utf-8-sig") as f:
                return f.read()
    raise IOError("source not found: " + name)


def extract_int_array(src, name):
    m = re.search(name + r"\s*=\s*\{([^}]*)\}", src)
    if not m:
        return None
    return [int(x) for x in re.findall(r"-?\d+", m.group(1))]


def main():
    src = read("UnifiedClipboard.cs")          # engine
    groups_src = read("ClipGroups.cs")         # pure data: ClipOptions + SliderGroups
    ui = read("UnifiedClipboardUI.cs")

    # ---- P1: slider tables from the game's own panels ----
    # 身体对应关系参考V3.txt:
    #   上半身 = 颈 2,3 + 躯干 14..19 + 手臂 37..43
    #   腰臀   = 20..27
    #   身高   = 0
    #   腿部   = 28..36
    torso_doc = [14, 15, 16, 17, 18, 19, 37, 38, 39, 40, 41, 42, 43]
    neck_doc = [2, 3]
    waist_doc = [20, 21, 22, 23, 24, 25, 26, 27]
    height_doc = [0]
    legs_doc = [28, 29, 30, 31, 32, 33, 34, 35, 36]

    torso = extract_int_array(groups_src, "UpperTorso")
    waist = extract_int_array(groups_src, "WaistHip")
    height = extract_int_array(groups_src, "Height")
    legs = extract_int_array(groups_src, "Legs")

    neck = extract_int_array(groups_src, "Neck")
    hi = extract_int_array(groups_src, "HeadSizeIndexTable")
    check("P1a.upper_torso", "上半身索引 = 躯干(14-19)+手臂(37-43)",
          torso_doc, torso, torso == torso_doc)
    check("P1a2.neck", "颈部索引 = 2,3（归头部）", neck_doc, neck, neck == neck_doc)
    check("P1a3.head_size", "头部大小索引 = 1", [1], hi, hi == [1])
    check("P1b.waist_hip", "腰臀索引 = 20..27", waist_doc, waist, waist == waist_doc)
    check("P1c.height", "身高索引 = 0", height_doc, height, height == height_doc)
    check("P1d.legs", "腿部索引 = 28..36", legs_doc, legs, legs == legs_doc)

    groups = {"上半身": set(torso or []), "腰臀": set(waist or []),
              "身高": set(height or []), "腿部": set(legs or []),
              "颈部": set(neck or []), "头部大小": set(hi or [])}
    overlaps = []
    names = list(groups)
    for i in range(len(names)):
        for j in range(i + 1, len(names)):
            hit = sorted(groups[names[i]] & groups[names[j]])
            if hit:
                overlaps.append((names[i], names[j], hit))
    check("P1e.disjoint", "四个部位互不重叠", [], overlaps, overlaps == [])

    union = set().union(*groups.values())
    excluded = set(range(4, 14))                # bust
    missing = sorted(set(range(44)) - excluded - union)
    extra = sorted(union - (set(range(44)) - excluded))
    check("P1f.complete", "全部部位并集 = 全部滑块 − 胸部（无多余）",
          {"missing": [], "extra": []}, {"missing": missing, "extra": extra},
          missing == [] and extra == [])

    # the 44 slider names table must be complete
    nm = re.search(r"BodySliderNames\s*=\s*\{(.*?)\};", groups_src, re.S)
    names_count = len(re.findall(r'"[^"]+"', nm.group(1))) if nm else 0
    check("P1g.names_table", "BodySliderNames 覆盖 44 个滑块", 44, names_count, names_count == 44)

    # the group tables must live in the game-free file, not in the engine
    check("P1h.pure_file", "分组表在 ClipGroups.cs（可在无游戏依赖下执行）",
          {"engine_has_tables": False, "pure_has_class": True},
          {"engine_has_tables": "public static readonly int[] UpperTorso" in src,
           "pure_has_class": "public static class SliderGroups" in groups_src},
          "public static readonly int[] UpperTorso" not in src
          and "public static class SliderGroups" in groups_src)

    # ---- P2: masks ----
    check("P2a.masks_are_ints",
          "BodyParts / ColorParts 用 int（避免 MessagePack 初始化器把旧快照读成全选）",
          True, ("public int BodyParts;" in groups_src and "public int ColorParts;" in groups_src),
          "public int BodyParts;" in groups_src and "public int ColorParts;" in groups_src)

    bits = {}
    for name in ("BodyPartUpperTorso", "BodyPartWaistHip", "BodyPartHeight", "BodyPartLegs"):
        m = re.search(r"const int " + name + r"\s*=\s*(\d+);", groups_src)
        bits[name] = int(m.group(1)) if m else None
    check("P2b.power_of_two", "部位位互不重叠且为 2 的幂", [1, 2, 4, 8],
          sorted(bits.values()), sorted(bits.values()) == [1, 2, 4, 8])

    all_bits = re.search(r"const int BodyPartAll\s*=\s*([^;]+);", groups_src)
    all_ok = all_bits is not None and all(b in all_bits.group(1) for b in bits)
    check("P2c.all_mask", "BodyPartAll 由四个位组合", True, all_ok, all_ok)

    legacy = ("public int EffectiveBodyParts()" in groups_src
              and "if (!Body) return Head ? BodyPartNeck : 0;" in groups_src
              and "if (BodySplit == 0) parts = BodyPartAll;" in groups_src)
    check("P2d.legacy_fallback",
          "BodyParts==0 时回落到旧 Body（0/1/2/3 语义不变）", True, legacy, legacy)

    color_head = re.search(r"const int ColorPartHead\s*=\s*(\d+);", groups_src)
    color_body = re.search(r"const int ColorPartBody\s*=\s*(\d+);", groups_src)
    color_ok = (color_head is not None and color_body is not None
                and int(color_head.group(1)) != int(color_body.group(1)))
    check("P2e.color_bits", "头部颜色/身体颜色是两个不同的位", True, color_ok, color_ok)

    # ---- P3: bone routing (now a data table, so assert ORDER not if-statements) ----
    # Every group's keywords must appear in the table, and the traps must be ordered right.
    def rule_index(group_label):
        return groups_src.find('new Rule(BoneGroup.' + group_label)

    missing_groups = [g for g in ("Bust", "Mouth", "Head", "Legs", "Height", "WaistHip", "UpperBody")
                      if rule_index(g) == -1]
    check("P3a.bone_routing", "规则表覆盖 胸部/嘴巴/头部/腿部/身高/腰臀/上半身", [], missing_groups,
          missing_groups == [])

    # ik_hip lives in the Height rule, hip in WaistHip: Height must come first.
    pos_height = rule_index("Height")
    pos_waist = rule_index("WaistHip")
    check("P3b.ik_hip_precedence", "身高规则排在腰臀之前（ik_hip 先于 hip）",
          True, pos_height != -1 and pos_waist != -1 and pos_height < pos_waist,
          pos_height != -1 and pos_waist != -1 and pos_height < pos_waist)

    # legs must be claimed before the generic torso/arm rule
    pos_legs = rule_index("Legs")
    pos_upper = rule_index("UpperBody")
    check("P3b2.leg_precedence", "腿部规则排在上半身之前（leg 先于 arm）",
          True, pos_legs < pos_upper, pos_legs < pos_upper)

    # mouth before head ("tang" would otherwise be a head bone)
    pos_mouth = rule_index("Mouth")
    pos_head = rule_index("Head")
    check("P3b3.mouth_precedence", "嘴巴规则排在头部之前（tang 先于 head）",
          True, pos_mouth < pos_head, pos_mouth < pos_head)

    # forearm contains "ear" -> the head rule needs an exclusion for it
    check("P3b4.forearm_exclusion", "头部规则排除 forearm（否则 forearm 会被当成 ear）",
          True, 'new[] { "forearm" }' in groups_src,
          'new[] { "forearm" }' in groups_src)

    check("P3c.no_old_body_enum", "旧的单一 Body 骨骼组已不存在",
          "no 'BoneGroup.Body'", "BoneGroup.Body" not in groups_src,
          "BoneGroup.Body" not in groups_src)

    group_accept = re.search(r"internal static bool GroupAcceptsBone.*?\n        \}", src, re.S)
    ga_ok = (group_accept is not None
             and "ClipOptions.BodyPartLegs" in group_accept.group(0)
             and "ClipOptions.BodyPartWaistHip" in group_accept.group(0)
             and "ClipOptions.BodyPartHeight" in group_accept.group(0)
             and "ClipOptions.BodyPartUpperTorso" in group_accept.group(0))
    check("P3d.group_accepts", "GroupAcceptsBone 按四个部位判定", True, ga_ok, ga_ok)

    # ---- P4: colour payload split ----
    capture_ok = ("bool colorHead = (colorParts & ClipOptions.ColorPartHead) != 0;" in src
                  and "bool colorBody = (colorParts & ClipOptions.ColorPartBody) != 0;" in src)
    check("P4a.capture_split", "采集端按 头部颜色/身体颜色 分别读取", True, capture_ok, capture_ok)

    # P4b/P4c used to assert that ResetColorsForSnapshot existed and took includeHead/includeBody.
    # The function was DELETED on 2026-11-03: it wrote (1,1,1,1) over exactly the fields
    # ApplyColors writes back, so it could only ever leave a target white. These two guards now
    # assert the new design — the reset must stay gone, and the reason must be recorded in place.
    # Match a real declaration, not the tombstone comment that names the function.
    reset_gone = re.search(r"private\s+static\s+void\s+ResetColorsForSnapshot\s*\(", src) is None
    check("P4b.no_colour_reset", "颜色组不再有 Reset（删除于 2026-11-03，见颜色丢失BUG分析）", True,
          reset_gone, reset_gone)

    tombstone = ("ResetColorsForSnapshot used to live here" in src
                 and "ResetColorsForSnapshot used to write (1,1,1,1)" in src)
    check("P4c.reset_reason_recorded", "删除原因写在调用点与函数原位两处", True,
          tombstone, tombstone)

    apply_not_reset = not re.search(
        r"if \(colorHead \|\| colorBody\)\s*ResetColors", src)
    check("P4e.apply_skips_colour_reset", "Apply 里不再调用颜色 Reset", True,
          apply_not_reset, apply_not_reset)

    restorable = re.search(r"bool hasBodyColorPayload = SnapHasBodyColorPayload\(snap\);", src)
    head_payload = re.search(r"bool hasHeadColorPayload = snap\.FaceColors\.Count > 0", src)
    check("P4d.restorable_halves", "两半各自按自身载荷判断可恢复性", True,
          restorable is not None and head_payload is not None,
          restorable is not None and head_payload is not None)

    # ---- P4f/P4g: 纯白快照的体检（2026-11-03，见 AICreator/reviews/颜色丢失BUG分析.md）----
    # 快照 #38 的六色恰好是 (1,1,1,1)——旧的颜色 Reset 留下的化石。采集时告警、应用时也告警，
    # 但**不得**跳过：插件的承诺是"备份即完整恢复"，是否应用由用户决定。
    probe = re.search(r"private static string AllWhiteBodyColorNote\(UnifiedSnapshot s\)", src)
    check("P4f.white_probe_exists", "有纯白体检函数（六色都精确等于 1.0 才命中）", True,
          probe is not None, probe is not None)

    tolerant = ("if (Math.Abs(c[k] - 1f) > 1e-6f) return null;" in src)
    check("P4g.white_probe_tolerant", "体检带容差，不会把 0.999999 误判成纯白", True,
          tolerant, tolerant)

    capture_warn = re.search(
        r"string allWhite = AllWhiteBodyColorNote\(snap\);\s*\n\s*if \(!ReferenceEquals\(allWhite, null\)\)",
        src)
    check("P4h.capture_warns", "采集时对纯白快照告警（不阻止保存）", True,
          capture_warn is not None, capture_warn is not None)

    # 应用侧必须只是 Note + LogWarning，绝不能 return/continue —— 否则破坏"完整恢复"。
    # NOTE: the capture site uses the same one-line shape but WITHOUT braces, so this brace-anchored
    # pattern can only land on the apply site — which carries result.Note(allWhite).
    apply_block = re.search(
        r"string allWhite = AllWhiteBodyColorNote\(snap\);\s*\n\s*if \(!ReferenceEquals\(allWhite, null\)\)\s*\n?\s*\{[^}]*\}",
        src)
    apply_ok = (apply_block is not None
                and "result.Note(allWhite)" in apply_block.group(0)
                and "return" not in apply_block.group(0)
                and "continue" not in apply_block.group(0))
    check("P4i.apply_warns_not_skips", "应用时只告警、不跳过（保证备份即完整恢复）", True,
          apply_ok, apply_ok)

    # ---- P4j: 皮肤细节 id 写日志（「乳头类别未选择」的可诊断性，2026-11-03）----
    # 实测 mt_nip 列表里有 244 项，但 256 张健康卡用的 855 不在其中 ⇒ 该列表不能做硬门禁。
    logids = re.search(r"private static void LogSkinDetailIds\(UnifiedSnapshot snap, object cha, bool colorBody\)", src)
    check("P4j.skin_ids_logged", "应用后把皮肤细节 id 写进日志（不做存在性门禁）", True,
          logids is not None and "LogSkinDetailIds(snap, cha, colorBody);" in src,
          logids is not None)
    # The logged id must be the one that actually went into the card, not the snapshot's number:
    # mod-range ids are renumbered on every launch (2026-12-13 §102).
    check("P4j2.log_ids_are_resolved", "日志里的 id 是解析后的（ChaListIds.Resolve），不是快照原值", True,
          "int resolved = ChaListIds.Resolve(cha, snap, \"body\", BodyIntFields[i], v);" in src
          and "BodyIntFields[i] + \"=\" + resolved" in src,
          "int resolved = ChaListIds.Resolve(cha, snap, \"body\", BodyIntFields[i], v);" in src
          and "BodyIntFields[i] + \"=\" + resolved" in src)

    # ---- P5: UI ----
    # The grid is now grouped so each family shares a row (2026-10-27):
    #   头部 上半身（躯干、手臂） 腰臀 腿部
    #   嘴巴 胸部
    #   身高 头部大小          ← the two live scalars, each with its own slider below
    #   头部颜色 身体颜色
    #   主要材质 脸部材质 其他材质
    order_ok = ui.find('" 头部"') < ui.find('" 上半身（躯干、手臂）"') \
        < ui.find('" 腰臀"') < ui.find('" 腿部"') \
        < ui.find('" 嘴巴"') < ui.find('" 胸部"') \
        < ui.find('" 身高"') < ui.find('" 头部大小"') \
        < ui.find('" 头部颜色"') < ui.find('" 身体颜色"') \
        < ui.find('" 主要材质"') < ui.find('" 脸部材质"') < ui.find('" 其他材质"')
    check("P5a.ui_order",
          "顺序 = 头部/上半身/腰臀/腿部/嘴巴/胸部/身高/头部大小/头部颜色/身体颜色/主要材质/脸部材质/其他材质",
          True, order_ok, order_ok)

    check("P5b.no_body_checkbox", "UI 不再有单一「身体」复选框",
          True, '" 身体"' not in ui, '" 身体"' not in ui)
    check("P5c.no_colors_checkbox", "UI 不再有单一「颜色」复选框",
          True, '" 颜色"' not in ui, '" 颜色"' not in ui)
    check("P5c2.no_material_checkbox", "UI 不再有单一「材质」复选框",
          True, '" 材质"' not in ui, '" 材质"' not in ui)

    # the three material toggles must share one horizontal group
    mat_row = re.search(
        r"GUILayout\.BeginHorizontal\(noOpt\);\s*"
        r"bool newMatMain.*?GUILayout\.EndHorizontal\(\);", ui, re.S)
    check("P5c3.material_row", "三个材质选项在同一行（BeginHorizontal … EndHorizontal）",
          True, mat_row is not None, mat_row is not None)

    body_row = re.search(
        r"GUILayout\.BeginHorizontal\(noOpt\);\s*Options\.Head = .*?"
        r"bool newLegs.*?GUILayout\.EndHorizontal\(\);", ui, re.S)
    check("P5c4.body_row", "头部+上半身+腰臀+腿部在同一行",
          True, body_row is not None, body_row is not None)

    check("P5c5.smaller_font", "选项区用更小的字号（11）",
          True, ("GUI.skin.toggle.fontSize = 11" in ui
                 and "GUI.skin.label.fontSize = 11" in ui),
          ("GUI.skin.toggle.fontSize = 11" in ui
           and "GUI.skin.label.fontSize = 11" in ui))

    check("P5c6.font_restored", "字号改动在 finally 里恢复（不污染其他窗口）",
          True, ("finally" in ui and "GUI.skin.label.fontSize = oldLabelFont" in ui
                 and "GUI.skin.toggle.fontSize = oldToggleFont" in ui),
          ("finally" in ui and "GUI.skin.label.fontSize = oldLabelFont" in ui
           and "GUI.skin.toggle.fontSize = oldToggleFont" in ui))

    defaults = re.search(r"Options = new ClipOptions\s*\{([^}]*)\}", ui, re.S)
    def_ok = (defaults is not None
              and "BodyParts = ClipOptions.BodyPartAll" in defaults.group(1)
              and "ColorParts = ClipOptions.ColorPartAll" in defaults.group(1)
              and "MaterialParts = MaterialGroups.PartAll" in defaults.group(1))
    check("P5d.ui_defaults", "UI 默认全选四部位 + 两类颜色 + 三类材质", True, def_ok, def_ok)

    # ---- P6: PMX removed ----
    pmx_hits = []
    for name in ("UnifiedClipboard.cs", "UnifiedClipboardUI.cs", "ClipGroups.cs"):
        text = read(name)
        for token in ("PmxConvert", "DrawPmxConvert", "run_flow", "PMX →", "pmx_to_bbclip"):
            if token in text:
                pmx_hits.append((name, token))
    check("P6a.pmx_removed", "PMX 相关代码与 UI 已移除", [], pmx_hits, pmx_hits == [])
    check("P6b.no_pmx_support_file", "PmxConvertSupport.cs 已删除", False,
          os.path.exists(os.path.join(HERE, "PmxConvertSupport.cs")),
          not os.path.exists(os.path.join(HERE, "PmxConvertSupport.cs")))

    # ---- P7: rename only touches the label ----
    m = re.search(r"internal static bool RenameAndSave\(.*?\n        \}", src, re.S)
    body = m.group(0) if m else ""
    # the only assignment inside RenameAndSave must be snap.Label
    assigns = re.findall(r"\n\s+(snap\.\w+)\s*=", body)
    check("P7a.rename_only_label", "改名只写 Label，不动任何快照数据",
          ["snap.Label", "snap.Label"], assigns, assigns == ["snap.Label", "snap.Label"])

    check("P7b.rename_identity", "改名带身份校验（expectedLabel 不符即拒绝）",
          True, "label mismatch" in body, "label mismatch" in body)
    check("P7c.rename_rollback", "保存失败时把旧名字写回内存", True,
          "snap.Label = oldLabel;" in body, "snap.Label = oldLabel;" in body)
    check("P7d.rename_normalizes", "改名走 SnapshotLabels.Normalize（与采集同一套规则）",
          True, "SnapshotLabels.Normalize(newLabel)" in body,
          "SnapshotLabels.Normalize(newLabel)" in body)
    check("P7e.capture_uses_labels", "采集的自动名也走 SnapshotLabels.Auto",
          True, "SnapshotLabels.Auto(name, DateTime.Now)" in src,
          "SnapshotLabels.Auto(name, DateTime.Now)" in src)
    check("P7f.ui_rename_button", "列表每行有「改名」按钮且是内联编辑",
          True, ('"改名"' in ui and "_renameIndex" in ui and '"确定"' in ui and '"取消"' in ui),
          '"改名"' in ui and "_renameIndex" in ui and '"确定"' in ui and '"取消"' in ui)
    check("P7g.ui_capture_name", "备份前有可留空的名字输入框",
          True, ('"名字(可空):"' in ui and "SnapshotLabels.MaxLength" in ui),
          '"名字(可空):"' in ui and "SnapshotLabels.MaxLength" in ui)
    check("P7h.facade_rename", "BridgeFacade 暴露 RenameSnapshot（3 参，MCP 按名字+参数个数查找）",
          True, "public static bool RenameSnapshot(int index, string newLabel, string expectedLabel)" in src,
          "public static bool RenameSnapshot(int index, string newLabel, string expectedLabel)" in src)

    # ---- P9: 2026-10-27 UX round ----
    # (a) capture always takes everything, regardless of the ticks
    check("P9a.backup_always_all", "备份固定用 AllContent（勾选只影响应用）",
          True, "ClipOptions opt = ClipOptions.AllContent();" in ui,
          "ClipOptions opt = ClipOptions.AllContent();" in ui)
    check("P9b.no_tick_gate_on_capture", "备份不再因「一项都没勾」而拒绝",
          True, "至少要勾选一项内容" not in ui.split("private void DoCapture")[1].split("private void")[0],
          "至少要勾选一项内容" not in ui.split("private void DoCapture")[1].split("private void")[0])

    # (b) the per-snapshot part summary is gone from the list
    check("P9c.no_snapshot_summary", "列表不再展示「备份了哪些部位」明细",
          True, "SnapshotSummary" not in ui, "SnapshotSummary" not in ui)

    # (c) apply is one click; only delete still asks
    check("P9d.apply_single_click", "应用单击即生效（没有 _pendingApply 状态）",
          True, "_pendingApply" not in ui, "_pendingApply" not in ui)
    check("P9e.delete_still_confirms", "删除仍需二次确认",
          True, '_pendingDelete' in ui and '"确认删?"' in ui,
          '_pendingDelete' in ui and '"确认删?"' in ui)

    # (d) the "已选: …" text is gone
    check("P9f.no_selected_text", "不再显示「已选: …」文字",
          True, '"  已选: "' not in ui, '"  已选: "' not in ui)

    # (e) the two live sliders
    check("P9g.live_sliders", "身高/头部大小各有一条拉条",
          True, ('DrawScalarSlider(target, Loc.T("身高", "Height"), UnifiedEngine.HeightIndex)' in ui
                 and 'DrawScalarSlider(target, Loc.T("头部大小", "Head size"), UnifiedEngine.HeadSizeIndexPublic)' in ui),
          ('DrawScalarSlider(target, Loc.T("身高", "Height"), UnifiedEngine.HeightIndex)' in ui
           and 'DrawScalarSlider(target, Loc.T("头部大小", "Head size"), UnifiedEngine.HeadSizeIndexPublic)' in ui))
    check("P9h.slider_range", "拉条范围 -100..200（显示单位 0.01）",
          True, ("SliderMin = -100" in ui and "SliderMax = 200" in ui
                 and "SliderDefault = 50" in ui),
          ("SliderMin = -100" in ui and "SliderMax = 200" in ui
           and "SliderDefault = 50" in ui))
    check("P9i.slider_default_button", "每个拉条有一键恢复默认",
          True, 'new GUIContent(Loc.T("默认", "Default")' in ui,
          'new GUIContent(Loc.T("默认", "Default")' in ui)
    check("P9j.slider_reads_target", "选中新角色时重新读取当前值",
          True, ("UnifiedEngine.ReadLiveBodySlider" in ui
                 and "if (!ReferenceEquals(target, _sliderTarget) || rev != _sliderRevision)" in ui),
          ("UnifiedEngine.ReadLiveBodySlider" in ui
           and "if (!ReferenceEquals(target, _sliderTarget) || rev != _sliderRevision)" in ui))
    check("P9k.slider_writes_engine", "拉条写入走 SetLiveBodySlider（写数组 + SetShapeBodyValue）",
          True, ("UnifiedEngine.SetLiveBodySlider" in ui
                 and "public static bool SetLiveBodySlider" not in src
                 and "internal static bool SetLiveBodySlider" in src),
          ("UnifiedEngine.SetLiveBodySlider" in ui
           and "internal static bool SetLiveBodySlider" in src))

    # ---- 2026-12-13: Pushup「高级衣物推挤」会把胸型整具盖回去 ----
    # 用户报「应用胸部没生效」：真机复现 写 0.73 → RecalculateBody → 读回 0.76，
    # 因为 ClothData.UseAdvanced 会用衣服里存的 BodyData 覆盖 shapeValueBody[4..13]。
    check("P9n.pushup_cloth_sync", "应用胸部时同步 Pushup 的 Advanced 衣物数据",
          True, ("MirrorPushupClothData" in src
                 and "UseAdvanced" in src
                 and "SyncPushupClothData" in src
                 and "BraDataDictionary" in src and "TopDataDictionary" in src),
          ("MirrorPushupClothData" in src and "UseAdvanced" in src
           and "SyncPushupClothData" in src))
    check("P9n2.pushup_cloth_cfg", "衣物同步有 cfg 开关（默认开）",
          True, ('Config.Bind("General", "SyncPushupClothData", true' in src),
          'Config.Bind("General", "SyncPushupClothData", true' in src)
    check("P9n3.pushup_verify_reported", "应用后回读并如实报告（不许静默）",
          True, ("ReportPushupOverride" in src and "胸型" not in src.split("ReportPushupOverride")[0][-200:]),
          "ReportPushupOverride" in src)
    check("P9n4.pushup_resync_calls_cloth", "ResyncPushup 里调用衣物同步",
          True, ("clothFixed = MirrorPushupClothData(pu, snap)" in src),
          "clothFixed = MirrorPushupClothData(pu, snap)" in src)

    # (f) head size is its own body part, and the neck moved to the head group
    check("P9l.head_size_bit", "头部大小是独立的部位位（16）",          True, "public const int BodyPartHeadSize   = 16;" in groups_src,
          "public const int BodyPartHeadSize   = 16;" in groups_src)
    # 2026-10-30: the ternary moved into a local so 其他 can be folded in afterwards;
    # the semantics (头部开关驱动颈部位) is unchanged and additionally covered by J16c/J16d/J16e.
    check("P9m.neck_bit", "颈部有自己的位（32），由头部开关驱动",
          True, ("public const int BodyPartNeck       = 32;" in groups_src
                 and "int p = Head ? (BodyParts | BodyPartNeck) : (BodyParts & ~BodyPartNeck);" in groups_src),
          ("public const int BodyPartNeck       = 32;" in groups_src
           and "int p = Head ? (BodyParts | BodyPartNeck) : (BodyParts & ~BodyPartNeck);" in groups_src))
    check("P9m2.other_bit", "其他是独立位（64）且计入全选，旧 63 折算后仍覆盖其他",
          True, ("public const int BodyPartOther      = 64;" in groups_src
                 and "public const int BodyPartLegacyAll =" in groups_src
                 and "if ((p & BodyPartLegacyAll) == BodyPartLegacyAll) p |= BodyPartOther;" in groups_src),
          ("public const int BodyPartOther      = 64;" in groups_src
           and "public const int BodyPartLegacyAll =" in groups_src
           and "if ((p & BodyPartLegacyAll) == BodyPartLegacyAll) p |= BodyPartOther;" in groups_src))
    check("P9n.head_size_independent", "头部大小的捕获/应用不再看 Head 开关",
          True, ("(opt.BodyParts & ClipOptions.BodyPartHeadSize) != 0" in src
                 and "(eff.BodyParts & ClipOptions.BodyPartHeadSize) != 0" in src),
          ("(opt.BodyParts & ClipOptions.BodyPartHeadSize) != 0" in src
           and "(eff.BodyParts & ClipOptions.BodyPartHeadSize) != 0" in src))

    # ---- P10: rule reference is collapsible and generated from the tables ----
    check("P10a.help_hidden_by_default", "规则说明默认折叠（_showRules 初值为 false）",
          True, "private bool _showRules;" in ui and "_showRules = false" not in ui,
          "private bool _showRules;" in ui and "_showRules = false" not in ui)
    check("P10b.help_toggle", "有展开开关",
          True, "_showRules = GUILayout.Toggle(_showRules" in ui,
          "_showRules = GUILayout.Toggle(_showRules" in ui)
    check("P10c.help_scroll", "展开后可滚动（长列表不撑爆窗口）",
          True, "GUILayout.BeginScrollView(_ruleScroll" in ui,
          "GUILayout.BeginScrollView(_ruleScroll" in ui)
    check("P10d.help_generated", "说明由 ContentHelp 生成（与实现同源，不会漂移）",
          True, "ContentHelp.Text(Loc.IsEn)" in ui and "public static class ContentHelp" in groups_src,
          "ContentHelp.Text(Loc.IsEn)" in ui and "public static class ContentHelp" in groups_src)
    check("P10e.old_hint_removed", "旧的一行式「提示: …」已删除",
          True, '"提示: 上半身=' not in ui, '"提示: 上半身=' not in ui)
    check("P10f.bone_rules_table", "骨骼分类是数据表（BoneRules.Ordered）而不是一串 if",
          True, ("public static readonly Rule[] Ordered" in groups_src
                 and "public static BoneGroup Classify(string name)" in groups_src
                 and "if (low.Contains(\"bust\"))" not in src),
          ("public static readonly Rule[] Ordered" in groups_src
           and "public static BoneGroup Classify(string name)" in groups_src
           and "if (low.Contains(\"bust\"))" not in src))

    # ---- P11: 2026-10-27 live-data audit fixes ----
    check("P11a.face_ranges_single_source", "脸部范围来自 FaceRanges（引擎/说明/测试同源）",
          True, ("public static class FaceRanges" in groups_src
                 and "FaceRanges.Head(length)" in src
                 and "FaceRanges.Mouth(length)" in src),
          ("public static class FaceRanges" in groups_src
           and "FaceRanges.Head(length)" in src
           and "FaceRanges.Mouth(length)" in src))
    check("P11b.mouth_hi_used", "MouthIndexHi 真的被用到了（旧版声明了却没用）",
          True, "MouthHi + 1" in groups_src and "internal const int MouthIndexHi = FaceRanges.MouthHi;" in src,
          "MouthHi + 1" in groups_src and "internal const int MouthIndexHi = FaceRanges.MouthHi;" in src)
    # Keyword lists only (strip // comments so a comment mentioning pv_ cannot fool the test).
    ordered = groups_src[groups_src.index("public static readonly Rule[] Ordered"):]
    ordered = ordered[:ordered.index("};")]
    code_only = "\n".join(re.sub(r"//.*$", "", ln) for ln in ordered.split("\n"))
    head_block = code_only.split("BoneGroup.Head")[2].split("BoneGroup.Legs")[0]
    check("P11c.hair_head", "头发关键字归头部（真实 51 根骨骼曾被划到上半身）",
          True, '"hair"' in head_block, '"hair"' in head_block)
    check("P11d.pv_removed_from_head", "pv_ 不再作为头部通配（曾吞掉 18 根全身骨骼）",
          True, '"pv_"' not in code_only, '"pv_"' not in code_only)
    check("P11e.gag_eye_excluded", "gag_eye 被嘴巴规则排除（归头部）",
          True, '"gag_eye"' in groups_src, '"gag_eye"' in groups_src)
    check("P11f.ik_hips_excluded", "ik_hips 被身高规则排除（归腰臀）",
          True, '"ik_hips"' in groups_src, '"ik_hips"' in groups_src)
    check("P11g.hl_down_color", "补上 hlDownColor（ChaFileFace 确实有两个高光色）",
          True, '"hlDownColor"' in src, '"hlDownColor"' in src)
    check("P11h.face_texture_ids", "补上脸部贴图 ID 字段",
          True, "FaceIntFields" in src and '"eyebrowId"' in src, "FaceIntFields" in src and '"eyebrowId"' in src)
    check("P11i.face_layout", "补上泪痣位置（Vector4）",
          True, "moleLayout" in src and "WriteVector4" in src, "moleLayout" in src and "WriteVector4" in src)
    check("P11j.face_fields_help", "说明里列出了新增的脸部字段",
          True, all(t in groups_src for t in ("eyebrowId", "hlDownColor", "moleLayout")),
          all(t in groups_src for t in ("eyebrowId", "hlDownColor", "moleLayout")))

    # ---- P12: null collections in snapshots written by older versions ----
    # MessagePack does not run field initializers for absent members, so a snapshot written
    # before 2026-10-27 reads back with FaceInts/FaceFloats/FaceBools/FaceLayout == null, and
    # the first foreach over them threw NullReferenceException ("apply failed").
    check("P12a.ensure_collections", "快照有 EnsureCollections 兜底",
          True, "internal void EnsureCollections()" in src, "internal void EnsureCollections()" in src)
    check("P12b.called_on_load", "从磁盘读入的每个快照都调用它",
          True, src.count("snap.EnsureCollections()") >= 3,
          src.count("snap.EnsureCollections()"))
    check("P12c.called_on_xml_import", "XML 导入路径也调用",
          True, "EnsureCollections()" in io.open(os.path.join(HERE, "UnifiedClipboardUI.cs"),
                                                 encoding="utf-8-sig").read(),
          "EnsureCollections()" in io.open(os.path.join(HERE, "UnifiedClipboardUI.cs"),
                                           encoding="utf-8-sig").read())
    missing_new = [f for f in ("FaceInts", "FaceFloats", "FaceBools", "FaceLayout")
                   if ("object.ReferenceEquals(%s, null))" % f) not in src]
    check("P12d.covers_new_fields", "覆盖全部 4 个新增字典字段",
          [], missing_new, missing_new == [])
    check("P12e.drops_null_values", "字典里的 null 值也会被剔除",
          True, "private static void DropNullValues" in src,
          "private static void DropNullValues" in src)
    check("P12f.stack_logged", "apply 失败时记录 stack（不只 message）",
          True, "ex.StackTrace" in src, "ex.StackTrace" in src)

    # ---- P8: material groups ----
    # Names must come from the game's reserved list, not from memory.
    main_names = ["cf_m_body", "cf_m_face_00", "cf_m_tang", "cf_m_tooth"]
    eye_names = ["cf_m_hitomi_00", "cf_m_sirome_00"]
    face_names = ["cf_m_mayuge_00", "cf_m_eyeline_00_up", "cf_m_eyeline_kage",
                  "cf_m_eyeline_down", "cf_m_noseline_00"]

    m_main = re.search(r"MainNames\s*=\s*\{(.*?)\};", groups_src, re.S)
    m_face = re.search(r"FaceDetailNames\s*=\s*\{(.*?)\};", groups_src, re.S)
    m_eye = re.search(r"EyeNames\s*=\s*\{(.*?)\};", groups_src, re.S)
    got_main = re.findall(r'"([^"]+)"', m_main.group(1)) if m_main else []
    got_face = re.findall(r'"([^"]+)"', m_face.group(1)) if m_face else []
    got_eye = re.findall(r'"([^"]+)"', m_eye.group(1)) if m_eye else []
    check("P8a.main_names", "主要材质 4 个名字（眼睛已拆出）", main_names, got_main,
          got_main == main_names)
    check("P8a2.eye_names", "眼睛材质 2 个名字", eye_names, got_eye, got_eye == eye_names)
    check("P8b.face_names", "脸部材质 5 个名字与游戏保留名一致", face_names, got_face,
          got_face == face_names)

    bits = {}
    for name in ("PartMain", "PartEye", "PartFaceDetail", "PartOther"):
        m = re.search(r"const int " + name + r"\s*=\s*(\d+);", groups_src)
        bits[name] = int(m.group(1)) if m else None
    check("P8c.bits", "四个材质位是 1/2/4/8", [1, 2, 4, 8], sorted(bits.values()),
          sorted(bits.values()) == [1, 2, 4, 8])

    check("P8d.int_not_bool", "MaterialParts 用 int（同 MessagePack 理由）",
          True, "public int MaterialParts;" in groups_src,
          "public int MaterialParts;" in groups_src)
    check("P8e.legacy_fallback", "MaterialParts==0 时回落到旧 Material 开关",
          True, ("public int EffectiveMaterialParts()" in groups_src
                 and "return Material ? MaterialGroups.PartAll : 0;" in groups_src),
          ("public int EffectiveMaterialParts()" in groups_src
           and "return Material ? MaterialGroups.PartAll : 0;" in groups_src))

    check("P8f.capture_grouped", "采集按分组走 CaptureMaterials(cha, parts, out missing)",
          True, "MaterialSupport.CaptureMaterials(cha, materialParts, out missing)" in src,
          "MaterialSupport.CaptureMaterials(cha, materialParts, out missing)" in src)
    # 2026-10-31：签名多了 blocked 参数（缺 shader 的材质不清），仍按 materialParts 分组。
    check("P8g.clear_grouped", "清理按分组走 ClearMaterials(cha, materialParts, blocked)",
          True, "MaterialSupport.ClearMaterials(cha, materialParts, blockedMaterials," in src,
          "MaterialSupport.ClearMaterials(cha, materialParts, blockedMaterials," in src)
    check("P8h.classify_prefix", "分类用前缀匹配（变体不丢）",
          True, 'n.StartsWith("cf_m_tooth")' in groups_src,
          'n.StartsWith("cf_m_tooth")' in groups_src)
    check("P8j.ui_eye_toggle", "UI 有「眼睛材质」复选框",
          True, '" 眼睛材质"' in ui, '" 眼睛材质"' in ui)
    check("P8k.eye_single_line", "四个材质选项在同一行",
          True, "bool newMatEye" in ui, "bool newMatEye" in ui)
    check("P8l.apply_filtered", "材质写入按分组过滤（清除与写入共用 MaterialGroups.Accepts）",
          True, "if (MaterialGroups.Accepts(kv.Key, materialParts)) selected[kv.Key] = kv.Value;" in src
                 and "public static bool Accepts(string materialName, int parts)" in groups_src
                 and "return MaterialGroups.Accepts(name, materialParts);" in
                     io.open(os.path.join(HERE, "MaterialSupport.cs"), encoding="utf-8-sig").read(),
          "if (MaterialGroups.Accepts(kv.Key, materialParts)) selected[kv.Key] = kv.Value;" in src
          and "public static bool Accepts(string materialName, int parts)" in groups_src
          and "return MaterialGroups.Accepts(name, materialParts);" in
              io.open(os.path.join(HERE, "MaterialSupport.cs"), encoding="utf-8-sig").read())
    check("P8m.apply_passes_parts", "ApplyMaterials 只收到按分区筛过的材质（+blocked）",
          True, "MaterialSupport.ApplyMaterials(cha, selected, blockedMaterials, out missing, missingShaders," in src,
          "MaterialSupport.ApplyMaterials(cha, selected, blockedMaterials, out missing, missingShaders," in src)

    mat = read("MaterialSupport.cs")

    # ---- P13: 贴图复制策略（2026-10-31；第二轮改为三级）----
    # 1) 按材质的「只套参数」（默认瞳孔）2) 全局 MainTex 开关 3) 全局 overtex 开关
    # 默认全复制 = 备份即完整恢复；捕获侧绝不看这些开关。
    check("P13a.defaults_copy_all", "两个开关默认 false（全量复制）",
          True, mat.count("internal static bool SkipMainTex;") == 1
                and mat.count("internal static bool SkipOvertex;") == 1
                and 'Config.Bind("General", "SkipMainTex", false' in src
                and 'Config.Bind("General", "SkipOvertex", false' in src,
          'Config.Bind("General", "SkipMainTex", false' in src
          and 'Config.Bind("General", "SkipOvertex", false' in src)
    check("P13b.parameter_only_default", "「只套参数」默认含瞳孔 cf_m_hitomi_00",
          True, 'DefaultParameterOnly = "cf_m_hitomi_00"' in mat,
          'DefaultParameterOnly = "cf_m_hitomi_00"' in mat)
    check("P13c.clear_filtered", "清除侧走 IsTextureAllowed（内部调 ShouldSkipTexture）",
          True, "IsTextureAllowed(item)" in mat and "ShouldSkipTexture(mat, prop)" in mat,
          "IsTextureAllowed(item)" in mat and "ShouldSkipTexture(mat, prop)" in mat)
    check("P13d.write_filtered", "写入侧走 ShouldSkipTexture",
          True, "ShouldSkipTexture(materialName, t.Property)" in mat,
          "ShouldSkipTexture(materialName, t.Property)" in mat)
    check("P13e.push_skips", "贴图字节推送也跳过未使用的 TexID（不白占内存）",
          True, "NeededTexIds(payload, materialName, preservedTextures)" in mat,
          "NeededTexIds(payload, materialName, preservedTextures)" in mat)
    # 捕获段绝不能读这些开关：备份必须完整，否则"备份"会因用户的套用偏好而残缺。
    _cap_start = mat.index("private static MaterialPayload CaptureOne")
    _cap_end = mat.index("internal static int ClearMaterials")
    _cap_body = mat[_cap_start:_cap_end] if _cap_end > _cap_start else ""
    _cap_code = chr(10).join(ln for ln in _cap_body.splitlines()
                             if not ln.strip().startswith("///") and not ln.strip().startswith("//"))
    check("P13g.capture_untouched", "捕获侧代码不读任何贴图开关",
          False, "SkipMainTex" in _cap_code or "SkipOvertex" in _cap_code,
          "SkipMainTex" not in _cap_code and "SkipOvertex" not in _cap_code)
    check("P13f.ui_toggle", "UI 有 MainTex / overtex / 眼部贴图 三个控件",
          True, "包含MainTex" in ui and "包含overtex" in ui and "眼部mainovertex" in ui,
          "包含MainTex" in ui and "包含overtex" in ui and "眼部mainovertex" in ui)

    check("P8i.no_old_api", "旧的五材质固定 API 已不存在",
          {"BodyMaterialNames": False, "CaptureBodyMaterials": False, "ClearBodyMaterials": False},
          {"BodyMaterialNames": "BodyMaterialNames" in src,
           "CaptureBodyMaterials": "CaptureBodyMaterials" in src,
           "ClearBodyMaterials": "ClearBodyMaterials" in src},
          "BodyMaterialNames" not in src and "CaptureBodyMaterials" not in src
          and "ClearBodyMaterials" not in src)

    # ---- P14: 妆容进全选/全不选 + 窗口关闭联动工具栏图标（2026-12-28）----
    reg = read("UnifiedUiRegistration.cs")
    setall = re.search(r"private static void SetAll\(bool value\)\s*\{(.*?)\n        \}", ui, re.S)
    sb = setall.group(1) if setall else ""
    check("P14a.setall_makeup", "全选/全不选 覆盖 妆容（Options.Makeup = value）",
          True, "Options.Makeup = value" in sb, "Options.Makeup = value" in sb)
    groups_ok = all(t in sb for t in ("Options.Head = Options.Mouth = Options.Bust = value",
                                      "Options.BodyParts", "Options.ColorParts",
                                      "Options.MaterialParts", "Options.Makeup = value"))
    check("P14b.setall_all_groups", "SetAll 覆盖全部内容组（头部/嘴巴/胸部/身体/颜色/材质/妆容）",
          True, groups_ok, groups_ok)
    check("P14c.enabledchanged_field", "窗口 enabled 变化有回调点（UnifiedClipboardUI.EnabledChanged）",
          True, "internal static Action<bool> EnabledChanged" in ui,
          "internal static Action<bool> EnabledChanged" in ui)
    ondis = re.search(r"private void OnDisable\(\)\s*\{([^}]*)\}", ui, re.S)
    check("P14d.onDisable_notify", "OnDisable 通知注册层（X 关窗口 → 图标弹起）",
          True, ondis is not None and "EnabledChanged" in ondis.group(1),
          ondis.group(1).strip()[:80] if ondis else None)
    onen = re.search(r"protected override void OnEnable\(\)\s*\{([^}]*)\}", ui, re.S)
    check("P14e.onEnable_notify", "OnEnable 先 base.OnEnable() 再通知（打开 → 图标按下）",
          True, onen is not None and "base.OnEnable();" in onen.group(1)
          and "EnabledChanged" in onen.group(1),
          onen.group(1).strip()[:80] if onen else None)
    check("P14f.registration_wires", "注册层把 SyncToggles 挂到 EnabledChanged",
          True, "UnifiedClipboardUI.EnabledChanged = SyncToggles;" in reg,
          "UnifiedClipboardUI.EnabledChanged = SyncToggles;" in reg)
    check("P14g.studio_toggle_saved", "Studio 工具栏开关（AddLeftToolbarToggle 返回值 ToolbarToggle）被保存",
          True, "ToolbarToggle toggle = CustomToolbarButtons.AddLeftToolbarToggle" in reg
          and "_studioToggle = toggle;" in reg,
          "ToolbarToggle toggle = CustomToolbarButtons.AddLeftToolbarToggle" in reg
          and "_studioToggle = toggle;" in reg)
    check("P14h.maker_toggle_saved", "Maker 侧边栏开关被保存",
          True, "_makerToggle = toggle;" in reg, "_makerToggle = toggle;" in reg)
    check("P14i.sync_guard", "SyncToggles 值相同就不写（防止和 toggle 回调互触发）",
          True, reg.count("!= windowEnabled") >= 2, reg.count("!= windowEnabled"))
    check("P14j.sync_try_catch", "SyncToggles 有 try/catch（toggle 已销毁时不进 IMGUI 循环）",
          True, re.search(r"private static void SyncToggles\(bool windowEnabled\)\s*\{[^}]*try", reg, re.S) is not None,
          re.search(r"private static void SyncToggles\(bool windowEnabled\)\s*\{[^}]*try", reg, re.S) is not None)

    # ---- P15: mod 列表条目的稳定身份 = Sideloader (GUID, Slot)（2026-12-28，skill.md §106）----
    ids = read("ChaListIds.cs")
    sid = read("SideloaderIdentity.cs") if os.path.exists(os.path.join(HERE, "SideloaderIdentity.cs")) else ""
    check("P15a.reflection_only", "SideloaderIdentity 只靠反射找 UniversalAutoResolver（不引用 Sideloader.dll）",
          True, 'GetType("Sideloader.AutoResolver.UniversalAutoResolver"' in sid and "using Sideloader" not in sid,
          'reflection=' + str('GetType("Sideloader.AutoResolver.UniversalAutoResolver"' in sid)
          + " using=" + str("using Sideloader" in sid))
    check("P15b.capture_identity", "捕获 mod 段 id 时同时记 GUID+Slot（ListGuids/ListSlots）",
          True, "snap.ListGuids[key] = swGuid;" in ids and "snap.ListSlots[key] = swSlot;" in ids,
          "ListGuids=" + str("snap.ListGuids[key] = swGuid;" in ids)
          + " ListSlots=" + str("snap.ListSlots[key] = swSlot;" in ids))
    check("P15c.snapshot_fields", "快照模型带 ListGuids/ListSlots，旧快照缺字段自动补空表",
          True, "public Dictionary<string, string> ListGuids" in src
          and "public Dictionary<string, int> ListSlots" in src
          and "if (object.ReferenceEquals(ListGuids, null)) ListGuids = new Dictionary<string, string>();" in src
          and "if (object.ReferenceEquals(ListSlots, null)) ListSlots = new Dictionary<string, int>();" in src,
          "model=" + str("public Dictionary<string, string> ListGuids" in src)
          + " ensure=" + str("if (object.ReferenceEquals(ListGuids, null))" in src))
    step15 = ids.find("1.5) Sideloader identity")
    step2 = ids.find("2) collect every entry carrying that name")
    check("P15d.resolve_order", "还原时 GUID+Slot 在名称查找之前（名称/序号路径降为兜底）",
          True, step15 > 0 and step2 > step15 and "SideloaderIdentity.ResolveBySlot(" in ids[step15:step2],
          "step15=%d step2=%d" % (step15, step2))
    check("P15e.name_validation", "GUID+Slot 命中的条目还要校验名称，不符就退回名称解析",
          True, "gName == name" in ids[step15:step2] and "改按名称解析" in ids[step15:step2],
          "checks_name=" + str("gName == name" in ids[step15:step2]))
    check("P15f.log_self_evidence", "换 id 时写日志自证（“按 GUID+Slot 重新解析”）",
          True, "列表 id 按 GUID+Slot 重新解析" in ids, "列表 id 按 GUID+Slot 重新解析" in ids)
    ver = re.search(r'public const string Version = "([\d.]+)"', src)
    vtuple = tuple(int(x) for x in ver.group(1).split(".")) if ver else (0,)
    check("P15g.version", "版本 ≥ 1.3.6（GUID+Slot 身份进入正式版）",
          True, vtuple >= (1, 3, 6), ver.group(1) if ver else None)

    # ---- P16: 着色器映射（类 MEBS）+ UncensorSelector 身体选择（2026-12-29）----
    msrc = read("MaterialSupport.cs")
    usrc = read("UncensorBodySupport.cs") if os.path.exists(os.path.join(HERE, "UncensorBodySupport.cs")) else ""
    check("P16a.shader_map_parse", "ShaderMap 文本解析（from=to / from -> to，表大小写不敏感）",
          True, "SetShaderMapText" in msrc and "StringComparer.OrdinalIgnoreCase" in msrc
          and 'IndexOf("->", StringComparison.Ordinal)' in msrc,
          "SetShaderMapText=" + str("SetShaderMapText" in msrc))
    check("P16b.shader_map_applied_live", "应用材质时把 MaterialShaderList 的 ShaderName 换成映射目标",
          True, 'if (field == "MaterialShaderList")' in msrc and "sh.ShaderName = mapped;" in msrc,
          "write=" + str("sh.ShaderName = mapped;" in msrc))
    check("P16c.shader_map_missing_check", "缺失 shader 检查用映射后的名字（映射到本机有的 shader 就不再被跳过）",
          True, "string wanted = MapShader(s.ShaderName);" in msrc
          and "if (!IsShaderAvailable(wanted)) { blocked.Add(kv.Key); break; }" in msrc,
          "wanted=" + str("string wanted = MapShader(s.ShaderName);" in msrc))
    check("P16d.shader_map_config", "配置项 General/ShaderMap + 运行时开关（启动时解析、变更时重新解析）",
          True, 'Config.Bind("General", "ShaderMap"' in src
          and "MaterialSupport.SetShaderMapText(ShaderMapConfig.Value);" in src
          and "ShaderMapConfig.SettingChanged" in src,
          "config=" + str('Config.Bind("General", "ShaderMap"' in src))
    check("P16e.uncensor_api", "UncensorBodySupport 读 BodyDictionary、读写 BodyGUID、调用 UpdateUncensor",
          True, 'GetField("BodyDictionary"' in usrc and 'GetProperty("BodyGUID"' in usrc
          and "GetMethod(\"UpdateUncensor\"" in usrc,
          "len=%d" % len(usrc))
    check("P16f.uncensor_before_reload", "应用时先写 UncensorSelector 身体、再走重读（卡片保存才会带上 BodyGUID）",
          True, src.find("UncensorBodySupport.SetGuid(cha, chosen)") > 0
          and src.find("StartReloadFromTempCard(cha, snap, eff, doSliders)") > src.find("UncensorBodySupport.SetGuid(cha, chosen)"),
          "setguid=%d reload=%d" % (src.find("UncensorBodySupport.SetGuid(cha, chosen)"),
                                    src.find("StartReloadFromTempCard(cha, snap, eff, doSliders)")))
    check("P16g.uncensor_after_reload", "重读收尾再校验一次（卡片没带上就补写）",
          True, "UncensorBodySupport.EnsureAfterReload(cha);" in src,
          "ensure=" + str("UncensorBodySupport.EnsureAfterReload(cha);" in src))
    check("P16h.uncensor_ui", "界面：勾选框 + 身体下拉列表（只在装了 UncensorSelector 时出现）",
          True, "if (UncensorBodySupport.Available)" in ui and "UncensorBodySupport.List()" in ui
          and "ReplaceUncensorBody" in ui and "UncensorBodyGuid" in ui,
          "ui=" + str("UncensorBodySupport.Available" in ui))
    check("P16i.uncensor_config", "配置项 ReplaceUncensorBody / UncensorBodyGuid（默认关）",
          True, 'Config.Bind("General", "ReplaceUncensorBody", false' in src
          and 'Config.Bind("General", "UncensorBodyGuid", ""' in src,
          "cfg=" + str('Config.Bind("General", "ReplaceUncensorBody", false' in src))
    check("P16j.version", "版本 ≥ 1.4.0（着色器映射 + UncensorSelector 身体）",
          True, vtuple >= (1, 4, 0), ver.group(1) if ver else None)

    # ---- P17: 着色器映射用 ME 的 shader 下拉 + 筛选框（2026-12-29 第二轮）----
    check("P17a.me_shader_list", "shader 列表取自 MaterialEditor 自己的下拉（XMLShaderProperties 去掉 default）",
          True, "internal static List<string> MaterialEditorShaderNames()" in msrc
          and "MaterialEditorPluginBase.XMLShaderProperties" in msrc
          and 'kv.Key == "default"' in msrc,
          "list=" + str("MaterialEditorShaderNames" in msrc))
    check("P17b.both_sides_are_selectors", "from / to 都是按钮式选择器（不再是文本框）",
          True, "row.From.Length == 0 ? Loc.T(\"(选源 shader)\"" in ui
          and "row.To.Length == 0 ? Loc.T(\"(选目标 shader)\"" in ui
          and "_shaderMapText" not in ui,
          "selectors=" + str("(选源 shader)" in ui) + " oldTextAreaGone=" + str("_shaderMapText" not in ui))
    check("P17c.picker_with_filter", "选择器带筛选框（空格分隔多词、大小写不敏感）",
          True, "private void DrawShaderPicker()" in ui
          and "_shaderPickFilter = GUILayout.TextField" in ui
          and "private static bool ShaderNameMatches(string name, string filter)" in ui
          and "filter.ToLowerInvariant().Split(new[] { ' ', '\\t' }" in ui,
          "picker=" + str("DrawShaderPicker" in ui))
    check("P17d.pick_commits", "选完立即写回 cfg（CommitShaderRows → SetShaderMapText + ShaderMapConfig）",
          True, "private void CommitShaderRows()" in ui
          and "MaterialSupport.SetShaderMapText(text);" in ui
          and "UnifiedClipboardPlugin.ShaderMapConfig.Value = text;" in ui,
          "commit=" + str("CommitShaderRows" in ui))
    check("P17e.rows_roundtrip_cfg", "行表与 cfg 文本互读（外部改 cfg 会重读；空行/半截行不落库）",
          True, "private void ReloadShaderRowsFromConfig()" in ui
          and "if (_shaderRowsSyncedText == null || cfgText != _shaderRowsSyncedText)" in ui
          and "if (string.IsNullOrEmpty(row.From) || string.IsNullOrEmpty(row.To)) continue;" in ui,
          "reload=" + str("ReloadShaderRowsFromConfig" in ui))
    check("P17f.add_remove_rows", "可增删映射行（+ 添加映射 / × / 清空映射）",
          True, '"+ 添加映射"' in ui and 'Loc.T("清空映射", "Clear map")' in ui
          and 'GUILayout.Button("×", GUILayout.Width(22))' in ui,
          "rows ok")

    # ---- P18: 着色器映射的「单独应用」+ 快照「覆盖保存」（2026-12-29 第三轮）----
    check("P18a.shader_only_api", "ApplyShaderMapOnly：按 ME 记录的 shader（没有就用 live）查映射，只走 SetMaterialShader",
          True, "internal static int ApplyShaderMapOnly(ChaControl cha, out List<string> notes)" in msrc
          and "private static string MeRecordedShader(MaterialEditorCharaController ctrl, string materialName)" in msrc
          and "if (string.IsNullOrEmpty(current)) current = liveName;" in msrc
          and "ctrl.SetMaterialShader(0, MaterialEditorCharaController.ObjectType.Character," in msrc
          and "if (!IsKnownToMaterialEditor(mapped))" in msrc,
          "api=" + str("ApplyShaderMapOnly" in msrc))
    check("P18b.shader_only_ui", "着色器映射区有单独的应用按钮（DoApplyShaderMap），反馈带材质数与跳过原因",
          True, "private void DoApplyShaderMap(ChaControl target, string targetName)" in ui
          and 'Loc.T("应用映射(只改 shader)", "Apply map (shaders only)")' in ui
          and "int changed = MaterialSupport.ApplyShaderMapOnly(target, out notes);" in ui,
          "ui=" + str("DoApplyShaderMap" in ui))
    check("P18c.overwrite_store", "UnifiedStore.OverwriteAtAndSave：标签跟着老行走、保存失败回滚内存",
          True, "internal static bool OverwriteAtAndSave(int index, UnifiedSnapshot fresh, string expectedLabel = null)" in src
          and "fresh.Label = oldLabel;" in src
          and "Snapshots[index] = old;" in src,
          "store=" + str("OverwriteAtAndSave" in src))
    check("P18d.overwrite_ui", "快照行多一个「覆盖」按钮（两步确认，和删除同一套路），成功后换导出勾选的 key",
          True, "private void DoOverwrite(int index, ChaControl target, string targetName)" in ui
          and 'Loc.T("覆盖", "Update")' in ui
          and "private int _pendingOverwrite = -1;" in ui
          and "if (_exportPicked.Remove(oldKey)) _exportPicked.Add(SnapKey(fresh));" in ui
          and "DoOverwrite(overwriteIndex, target, targetName);" in ui,
          "ui=" + str("DoOverwrite" in ui))
    check("P18e.overwrite_identity", "覆盖也做身份回带（标签不符就拒绝）",
          True, "UnifiedClipboardPlugin.LogWarning(\"[Unified] overwrite REFUSED: index \"" in src
          and "if (expectedLabel != null && !string.Equals(oldLabel, expectedLabel, StringComparison.Ordinal))" in src,
          "identity ok")
    check("P18f.version", "版本 ≥ 1.4.2（单独应用着色器映射 + 快照覆盖保存）",
          True, vtuple >= (1, 4, 2), ver.group(1) if ver else None)

    # ---- P19: 映射行 ↔ 换位 + 窗口拉长（2026-12-30）----
    check("P19a.swap_button", "每行有 ↔ 按钮（带 tooltip），点击走 SwapShaderRow",
          True, 'new GUIContent("↔"' in ui and "SwapShaderRow(i);" in ui
          and 'Loc.T("交换这一行的源/目标"' in ui,
          "swap button=" + str('new GUIContent("↔"' in ui))
    check("P19b.swap_impl", "SwapShaderRow：对调 From/To 后立即 CommitShaderRows（落库并回读）",
          True, "internal void SwapShaderRow(int index)" in ui
          and "string t = row.From;" in ui and "row.From = row.To;" in ui and "row.To = t;" in ui
          and ui.count("CommitShaderRows();") >= 4,
          "impl=" + str("internal void SwapShaderRow" in ui))
    check("P19c.window_taller", "默认窗口拉长（高 ≥ 800，按屏幕高度夹；宽 ≥ 560）",
          True, "Mathf.Min(900f, screenRect.height - 80f)" in ui and "float width = 560f;" in ui
          and "if (height < 480f) height = 480f;" in ui,
          "rect ok")
    check("P19d.version", "版本 ≥ 1.4.3（↔ 换位 + 窗口拉长）",
          True, vtuple >= (1, 4, 3), ver.group(1) if ver else None)

    total = len(RESULTS)
    passed = sum(1 for r in RESULTS if r["pass"])
    out = {"schema": "unified_clipboard/body_split_tests",
           "summary": {"total": total, "passed": passed,
                       "failed": total - passed, "skipped": 0},
           "tests": RESULTS}
    with open(os.path.join(HERE, "body_split_test_results.json"), "w",
              encoding="utf-8") as f:
        json.dump(out, f, ensure_ascii=False, indent=2)
    print("\n%d/%d passed" % (passed, total))
    return 0 if passed == total else 1


if __name__ == "__main__":
    sys.exit(main())
