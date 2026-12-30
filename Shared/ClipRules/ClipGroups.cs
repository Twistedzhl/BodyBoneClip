using System;
using System.Collections.Generic;

namespace ClipRules
{
    // ==================================================================
    // content groups (pure data: no game types, so tests can run offline)
    // ==================================================================
    //
    // These two classes decide WHICH sliders and bones a checkbox covers.  They are
    // deliberately free of UnityEngine/ChaControl references so the mapping can be
    // unit-tested without starting the game (see tests/ClipGroupsTests).

    /// <summary>Which content groups a capture or apply should touch.</summary>
    [Serializable]
    public class ClipOptions
    {
        // ---- body part bits (BodyParts) ----
        // 2026-10-25: the old "upper body" half was split along the game's own panel
        // boundaries (身体对应关系参考V3.txt).  "Upper" used to mean height + neck/torso +
        // waist/hip + arms at once, so a waist-only edit could not be expressed.
        // 2026-10-27: head size became its own option and the neck (sliders 2,3) moved from
        // 上半身 into 头部 — the same split the bone classifier already used (cf_j_neck is a
        // HEAD bone, cf_j_spine/shoulder/arm are upper-body bones).
        public const int BodyPartUpperTorso = 1;   // sliders 14..19 + 37..43 (torso/arms)
        public const int BodyPartWaistHip   = 2;   // sliders 20..27
        public const int BodyPartHeight     = 4;   // slider 0
        public const int BodyPartLegs       = 8;   // sliders 28..36
        public const int BodyPartHeadSize   = 16;  // slider 1
        /// <summary>Neck sliders 2,3. There is no checkbox for it: the 头部 toggle drives
        /// Head AND this bit together, so the sliders and the neck bones (which
        /// ClassifyBone already assigns to BoneGroup.Head) finally agree.</summary>
        public const int BodyPartNeck       = 32;

        /// <summary>
        /// 其他 — bones the classifier could not place. It owns NO body sliders (all 44 are
        /// already owned: 0 height / 1 head size / 2,3 neck / 4..13 bust / 14..19 + 37..43
        /// upper / 20..27 waist-hip / 28..36 legs), so this bit only gates bones.
        ///
        /// Why it exists (2026-10-30, user decision D2′): the seven real groups were verified
        /// against all 455 `cf_*` bones in the live skeleton and cover every one of them, so
        /// this bucket is EMPTY for the base game. What it catches is modded/renamed bones
        /// (e.g. Bone Implantor targets). Before it existed those fell through to 上半身
        /// silently — a user who unticked 上半身 lost them with no way to know. Now they are
        /// visible, and a NON-EMPTY 其他 in a diagnostic dump means the keyword table needs
        /// one more entry.
        /// </summary>
        public const int BodyPartOther      = 64;

        public const int BodyPartAll =
            BodyPartUpperTorso | BodyPartWaistHip | BodyPartHeight | BodyPartLegs
            | BodyPartHeadSize | BodyPartNeck | BodyPartOther;

        /// <summary>The value BodyPartAll had before 其他 existed (63). Snapshots written before
        /// 2026-10-30 store this when the user selected everything; EffectiveBodyParts treats it
        /// as "everything, including 其他", so an old全选 snapshot still covers modded bones.</summary>
        public const int BodyPartLegacyAll =
            BodyPartUpperTorso | BodyPartWaistHip | BodyPartHeight | BodyPartLegs
            | BodyPartHeadSize | BodyPartNeck;

        // ---- colour part bits (ColorParts) ----
        public const int ColorPartHead = 1;        // ChaFileFace's seven colours
        public const int ColorPartBody = 2;        // ChaFileBody's six colours + skin detail
        public const int ColorPartAll  = ColorPartHead | ColorPartBody;

        public bool Head = true;

        /// <summary>
        /// Body part bitmask (BodyPart*).  0 = unspecified -> derive from Body/BodySplit,
        /// which is the only meaning that existed before this field (see EffectiveBodyParts).
        ///
        /// An int, not five bools, for the same reason BodySplit was an int: MessagePack's
        /// contractless resolver constructs the object (running field initializers) and only
        /// then fills the members it finds.  Five `bool ... = true` fields would turn a legacy
        /// snapshot captured with 身体 UNTICKED into "everything selected".  Zero is the CLR
        /// default and is unambiguous.
        /// </summary>
        public int BodyParts;

        /// <summary>Legacy aggregate, kept readable for snapshots and plugin versions written
        /// before the 2026-10-25 split: 0 = whole body / 1 = old upper (torso+waist/hip+height)
        /// / 2 = legs / 3 = both.  New captures derive it from BodyParts via LegacyBodySplit()
        /// so an older plugin still applies roughly the right region.</summary>
        public bool Body = true;
        public int BodySplit;

        public bool Bust = true;
        /// <summary>妆容 (makeup, 2026-12-27): the ホクロ (mole) layer — moleId / moleColor / moleLayout —
        /// plus ChaFileFace.baseMakeup (eyeshadow / cheek / lip ids + colours, and the two face-paint
        /// layers with their colour and Vector4 layout).
        ///
        /// It is its OWN group on purpose (user decision, 2026-12-27):
        ///   * the mole used to ride inside 头部颜色, so a "head colours" apply silently moved the
        ///     mole (and its colour) even though the user thought of it as makeup;
        ///   * 化妆类的颜色要和身体/头部的颜色分开 —— makeup colours are written for this group
        ///     only, never as part of ColorPartHead / ColorPartBody.
        /// Default true so a plain "everything ticked" apply behaves exactly as before, and a
        /// legacy snapshot (which has no baseMakeup payload but does carry the mole) still restores
        /// the mole through this group.
        /// </summary>
        public bool Makeup = true;
        /// <summary>Mouth: face sliders 41..46 (mouth vertical/width/depth/upper/lower/corner)
        /// plus the mouth bones (cf_j_mouth* / cf_j_tang* / lip / gag). Split out of the head group
        /// on 2026-10-08 at the user's request, so a head edit does not carry the mouth with it.</summary>
        public bool Mouth = true;

        /// <summary>Colour part bitmask (ColorPart*).  0 = unspecified -> derive from Colors.
        /// int for the same MessagePack reason as BodyParts.</summary>
        public int ColorParts;

        /// <summary>Legacy aggregate colour switch; new captures set it to ColorParts != 0.</summary>
        public bool Colors = true;

        /// <summary>Material part bitmask (MaterialGroups.Part*).  0 = unspecified -> derive
        /// from the legacy Material switch.  int for the same MessagePack reason as BodyParts:
        /// three `bool = true` fields would turn a legacy "材质未勾选" snapshot into "all three".</summary>
        public int MaterialParts;

        /// <summary>Legacy aggregate material switch; new captures set it to MaterialParts != 0.</summary>
        public bool Material = true;

        // ---- data type bits (DataTypes, 2026-11-14) ----
        // The range bits above say WHICH BODY PART; this says WHICH KIND OF DATA. The two are
        // orthogonal on purpose: the old Body Data plugin only ever touched sliders/colours and
        // the old ABMX plugin only ever touched bones, and until this field existed that scope
        // could only be expressed by the MCP-only global ApplyScope switches — a snapshot itself
        // could not say "I hold bones only".
        public const int DataTypeSliders = 1;   // shape sliders + colours + bust physics
        public const int DataTypeBones   = 2;   // ABMX bone modifiers
        public const int DataTypeAll     = DataTypeSliders | DataTypeBones;

        /// <summary>0 = unspecified -> derive <see cref="DataTypeAll"/> (the only behaviour that
        /// existed before this field).
        ///
        /// An int rather than two bools, for the same MessagePack reason as BodyParts: the
        /// contractless resolver constructs the object (running field initializers) and only then
        /// fills the members it finds, so `bool Bones = true` would turn a legacy snapshot whose
        /// bones were never captured into "bones selected". Zero is the CLR default and is
        /// unambiguous.
        ///
        /// Direction check against <c>UnifiedSnapshot.CaptureVersion</c> (both fields are
        /// "missing = old meaning", but only one of them may carry an initializer):
        ///   CaptureVersion — missing must stay legacy, so it MUST NOT default to 2.
        ///   DataTypes      — missing must mean "sliders + bones", which is exactly what the
        ///                    0 -> DataTypeAll derivation produces, so no initializer is needed.
        /// </summary>
        public int DataTypes;

        /// <summary>
        /// Explicit "no data type selected" marker for the UI's transient tick state.
        ///
        /// <see cref="DataTypes"/> uses 0 as "unspecified → <see cref="DataTypeAll"/>" so legacy
        /// snapshots keep their old meaning, which leaves no way to write "the user unticked
        /// both". This value fills that gap: it has no overlap with the real type bits, so
        /// <see cref="WantsSliders"/>/<see cref="WantsBones"/> are both false.
        ///
        /// Never captured: <see cref="AllContent"/> selects everything and the MCP scopes select
        /// one half, so this only ever exists in a live ClipOptions the UI handed to Apply.
        /// ⚠️ Do not reuse 4 as a future data-type bit without changing this constant.
        /// </summary>
        public const int DataTypeNone = 4;

        public ClipOptions Clone()
        {
            return new ClipOptions { Head = Head, Body = Body, BodySplit = BodySplit,
                BodyParts = BodyParts, Bust = Bust, Makeup = Makeup, Mouth = Mouth,
                ColorParts = ColorParts, Colors = Colors, MaterialParts = MaterialParts,
                Material = Material, DataTypes = DataTypes };
        }

        /// <summary>Options that select every piece of content. Used by the capture path:
        /// a backup always stores everything (the checkboxes only narrow an apply).</summary>
        public static ClipOptions AllContent()
        {
            return new ClipOptions
            {
                Head = true,
                BodyParts = BodyPartAll,
                Body = true,
                BodySplit = 0,
                Bust = true,
                Makeup = true,
                Mouth = true,
                ColorParts = ColorPartAll,
                Colors = true,
                MaterialParts = MaterialGroups.PartAll,
                Material = true,
                DataTypes = DataTypeAll
            };
        }

        /// <summary>
        /// Fill in the new masks from the legacy switches (or vice versa) and keep the three
        /// representations consistent.  Called before a snapshot is written, so what lands on
        /// disk is self-describing: a reader that only knows BodySplit/Colors/Material still
        /// sees the right region, and a reader that knows the masks gets the exact parts.
        /// </summary>
        public ClipOptions Normalized()
        {
            ClipOptions c = Clone();
            c.BodyParts = EffectiveBodyParts();
            c.BodySplit = LegacyBodySplit(c.BodyParts);
            c.Body = c.BodyParts != 0;
            c.ColorParts = EffectiveColorParts();
            c.Colors = c.ColorParts != 0;
            c.MaterialParts = EffectiveMaterialParts();
            c.Material = c.MaterialParts != 0;
            c.DataTypes = EffectiveDataTypes();
            return c;
        }

        /// <summary>
        /// Effective data types, resolving the legacy "unspecified" 0.  A zero mask can only mean
        /// "written before this field existed", where both kinds were always in play (the engine
        /// had no per-snapshot way to say otherwise).  Note that this is the same direction as
        /// <see cref="EffectiveBodyParts"/>: zero = derive, never zero = nothing.
        /// </summary>
        public int EffectiveDataTypes()
        {
            return DataTypes != 0 ? DataTypes : DataTypeAll;
        }

        /// <summary>True when this mask covers shape sliders / colours / bust physics.</summary>
        public bool WantsSliders()
        {
            return (EffectiveDataTypes() & DataTypeSliders) != 0;
        }

        /// <summary>True when this mask covers ABMX bone modifiers.</summary>
        public bool WantsBones()
        {
            return (EffectiveDataTypes() & DataTypeBones) != 0;
        }

        /// <summary>Chinese label of a data-type mask ("滑块参数+骨骼" style).</summary>
        public static string DataTypeNames(int dataTypes)
        {
            int t = dataTypes != 0 ? dataTypes : DataTypeAll;
            if (t == DataTypeAll) return "滑块参数+骨骼";
            if (t == DataTypeSliders) return "滑块参数";
            if (t == DataTypeBones) return "骨骼";
            return "";
        }

        /// <summary>
        /// Effective body parts, resolving the legacy 0/1/2/3 BodySplit when BodyParts is
        /// absent.
        ///
        /// Legacy snapshots stored the whole 44-element array with head size in it (index 1)
        /// and applied it whenever the body group was ticked, so the head-size bit is part of
        /// every legacy body selection.  Old "upper" (bit 1) also meant neck + torso +
        /// waist/hip + arms together; the neck half now lives in 头部, which a legacy snapshot
        /// still covers because 头部 was a separate tick that owned the face array.
        /// </summary>
        public int EffectiveBodyParts()
        {
            if (BodyParts != 0)
            {
                // The 头部 toggle owns the neck sliders: add the bit when the head is ticked and
                // drop it when it is not, so "颈滑块" and "颈骨骼" can never disagree.
                int p = Head ? (BodyParts | BodyPartNeck) : (BodyParts & ~BodyPartNeck);
                // A snapshot written before 其他 existed that ticked everything (63) also means
                // "everything I could see", so it keeps covering 其他. Any narrower selection is
                // taken literally — unticking 其他 must mean "leave those bones alone".
                if ((p & BodyPartLegacyAll) == BodyPartLegacyAll) p |= BodyPartOther;
                return p;
            }
            if (!Body) return Head ? BodyPartNeck : 0;
            // Head size was part of every legacy body apply (BodySliders[1] carried the value).
            int parts = BodyPartHeadSize;
            if (BodySplit == 0) parts = BodyPartAll;
            else
            {
                if ((BodySplit & 1) != 0)
                    parts |= BodyPartUpperTorso | BodyPartWaistHip | BodyPartHeight;
                if ((BodySplit & 2) != 0) parts |= BodyPartLegs;
            }
            // The neck lives in the body array but was always owned by the head tick: follow the
            // head toggle instead of the body switch, so "不勾头部" really means "不碰颈部".
            parts &= ~BodyPartNeck;
            if (Head) parts |= BodyPartNeck;
            return parts;
        }

        /// <summary>Effective colour parts, resolving the legacy single Colors switch.</summary>
        public int EffectiveColorParts()
        {
            if (ColorParts != 0) return ColorParts;
            return Colors ? ColorPartAll : 0;
        }

        /// <summary>Effective material parts, resolving the legacy single Material switch.
        /// A legacy snapshot captured with 材质 ticked owns all three groups (it could only
        /// ever have carried the five body materials, and RestorableGroups narrows that down
        /// to the groups its payload actually has).</summary>
        public int EffectiveMaterialParts()
        {
            if (MaterialParts != 0) return MaterialParts;
            return Material ? MaterialGroups.PartAll : 0;
        }

        /// <summary>
        /// The legacy BodySplit value that best describes a set of body parts.  Whole body
        /// becomes 0 (the old "unspecified = whole body" value), everything else is folded
        /// into upper/legs so an older plugin over-applies rather than silently skipping.
        ///
        /// Head size and neck have no legacy equivalent of their own (they rode along with the
        /// body array / the head group), so they are ignored here rather than forcing a bogus
        /// "upper" bit.
        /// </summary>
        public static int LegacyBodySplit(int bodyParts)
        {
            // Head size, neck and 其他 have no legacy equivalent of their own (they rode along
            // with the body array / the head group / did not exist), so they are ignored here
            // rather than forcing a bogus "upper" bit.  Masking 其他 keeps a full selection
            // collapsing to 0 = "whole body" instead of 3.
            int halves = bodyParts & ~(BodyPartHeadSize | BodyPartNeck | BodyPartOther);
            if (halves == (BodyPartUpperTorso | BodyPartWaistHip | BodyPartHeight | BodyPartLegs)) return 0;
            int split = 0;
            if ((halves & (BodyPartUpperTorso | BodyPartWaistHip | BodyPartHeight)) != 0) split |= 1;
            if ((halves & BodyPartLegs) != 0) split |= 2;
            return split;
        }

        public static string BodyPartNames(int bodyParts)
        {
            if (bodyParts == BodyPartAll) return "整个身体";
            var parts = new List<string>();
            if ((bodyParts & BodyPartUpperTorso) != 0) parts.Add("上半身");
            if ((bodyParts & BodyPartWaistHip) != 0) parts.Add("腰臀");
            if ((bodyParts & BodyPartHeight) != 0) parts.Add("身高");
            if ((bodyParts & BodyPartLegs) != 0) parts.Add("腿部");
            if ((bodyParts & BodyPartHeadSize) != 0) parts.Add("头部大小");
            if ((bodyParts & BodyPartNeck) != 0) parts.Add("颈部");
            if ((bodyParts & BodyPartOther) != 0) parts.Add("其他");
            return parts.Count == 0 ? "" : string.Join("+", parts.ToArray());
        }

        /// <summary>Groups enabled in BOTH options. Used to intersect the UI ticks with what a
        /// snapshot can actually restore — see UnifiedEngine.RestorableGroups.
        ///
        /// Intersection happens on the EFFECTIVE masks: an old snapshot carries only
        /// BodySplit (BodyParts == 0), and taking its raw 0 as "nothing" would erase the body
        /// from every legacy apply.</summary>
        public static ClipOptions Intersect(ClipOptions a, ClipOptions b)
        {
            if (object.ReferenceEquals(a, null)) return object.ReferenceEquals(b, null) ? new ClipOptions() : b.Clone();
            if (object.ReferenceEquals(b, null)) return a.Clone();
            int bodyParts = a.EffectiveBodyParts() & b.EffectiveBodyParts();
            int colorParts = a.EffectiveColorParts() & b.EffectiveColorParts();
            int materialParts = a.EffectiveMaterialParts() & b.EffectiveMaterialParts();
            int dataTypes = a.EffectiveDataTypes() & b.EffectiveDataTypes();
            return new ClipOptions
            {
                Head = a.Head && b.Head,
                BodyParts = bodyParts,
                Body = bodyParts != 0,
                BodySplit = LegacyBodySplit(bodyParts),
                Bust = a.Bust && b.Bust,
                Makeup = a.Makeup && b.Makeup,
                Mouth = a.Mouth && b.Mouth,
                ColorParts = colorParts,
                Colors = colorParts != 0,
                MaterialParts = materialParts,
                Material = materialParts != 0,
                // 0 here would be re-derived as DataTypeAll by EffectiveDataTypes, silently
                // widening the intersection. DataTypeNone keeps an empty result empty.
                DataTypes = dataTypes != 0 ? dataTypes : DataTypeNone
            };
        }

        public bool Any
        {
            get
            {
                // A range with no data type is nothing: "头部 + neither sliders nor bones" would
                // otherwise pass the check and then do no work at all, silently.
                if (!WantsSliders() && !WantsBones()) return false;
                return Head || EffectiveBodyParts() != 0 || Bust || Makeup || Mouth
                    || EffectiveColorParts() != 0 || EffectiveMaterialParts() != 0;
            }
        }

        public string Describe()
        {
            var parts = new List<string>();
            if (Head) parts.Add("头部");
            string body = BodyPartNames(EffectiveBodyParts());
            if (body.Length > 0) parts.Add(body);
            if (Bust) parts.Add("胸部");
            if (Mouth) parts.Add("嘴巴");
            int colors = EffectiveColorParts();
            if ((colors & ColorPartHead) != 0) parts.Add("头部颜色");
            if ((colors & ColorPartBody) != 0) parts.Add("身体颜色");
            if (Makeup) parts.Add("妆容");
            string materials = MaterialGroups.Describe(EffectiveMaterialParts());
            if (materials.Length > 0) parts.Add(materials);
            if (parts.Count == 0) return "(无)";
            // Only name the data type when it is narrowed: a plain "everything" tick stays the
            // same readable string it has always been (log lines and tests depend on it).
            int dataTypes = EffectiveDataTypes();
            if (dataTypes != DataTypeAll)
            {
                string label = DataTypeNames(dataTypes);
                if (label.Length > 0) parts.Add("仅" + label);
            }
            return string.Join(",", parts.ToArray());
        }
    }

    /// <summary>
    /// Slider index groups, ported from Body Data Clipboard Pro's UI tables so the MCP
    /// `debug/body_parts` map keeps the same categories (size / upbody / dnbody / breast / arm /
    /// leg for the body, and the face groups). Values are verified against slider_map.json.
    /// </summary>
    public static class SliderGroups
    {
        public static readonly int[] Size = { 0, 1 };

        /// <summary>Upper body: height(0) + upbody(2,3,14..19) + dnbody(20..27) + arm(37..43).
        /// Panels per 身体对应关系参考V3.txt. Index 1 (head size) is owned by the head group
        /// and 4..13 (bust) by the bust group, so neither appears here.
        ///
        /// Since 2026-10-25 the UI offers three finer body parts; this aggregate is kept because
        /// it is still the "old upper half" that legacy snapshots (BodySplit 0/1/2/3) mean, and
        /// because the MCP debug maps are built from the panel groups below.</summary>
        public static readonly int[] UpperBody =
            { 0, 2, 3, 14, 15, 16, 17, 18, 19,
              20, 21, 22, 23, 24, 25, 26, 27,
              37, 38, 39, 40, 41, 42, 43 };

        /// <summary>上半身 (torso / arms): sliders 14..19 + 37..43.
        /// Height (0), head size (1), the neck (2,3) and waist/hip (20..27) are separate
        /// parts since 2026-10-27; the neck moved to 头部 so the sliders and the bones
        /// (cf_j_neck is a HEAD bone) finally agree.</summary>
        public static readonly int[] UpperTorso =
            { 14, 15, 16, 17, 18, 19, 37, 38, 39, 40, 41, 42, 43 };

        /// <summary>颈部: sliders 2,3 — owned by 头部 (2026-10-27).</summary>
        public static readonly int[] Neck = { 2, 3 };

        /// <summary>腰臀: sliders 20..27 (waist position / belly / waist upper+lower / hip).</summary>
        public static readonly int[] WaistHip = { 20, 21, 22, 23, 24, 25, 26, 27 };

        /// <summary>身高: slider 0.</summary>
        public static readonly int[] Height = { 0 };

        /// <summary>头部大小: slider 1 (its own option since 2026-10-27).</summary>
        public static readonly int[] HeadSizeIndexTable = { 1 };

        /// <summary>Legs: 腿部 panel 28..36 (thigh / below-knee / calf / ankle).</summary>
        public static readonly int[] Legs = { 28, 29, 30, 31, 32, 33, 34, 35, 36 };

        /// <summary>Body slider indices for a ClipOptions body-part mask.
        /// Head size (index 1) is a bit of its own; callers that write the value from
        /// snapshot.HeadSize strip it back out with <see cref="WithoutHeadSize"/>.</summary>
        public static int[] BodyPartsIndices(int bodyParts)
        {
            // net35 has no SortedSet; a small List with a contains-check is enough.
            var list = new List<int>();
            if ((bodyParts & ClipOptions.BodyPartUpperTorso) != 0) AddAll(list, UpperTorso);
            if ((bodyParts & ClipOptions.BodyPartNeck) != 0) AddAll(list, Neck);
            if ((bodyParts & ClipOptions.BodyPartWaistHip) != 0) AddAll(list, WaistHip);
            if ((bodyParts & ClipOptions.BodyPartHeight) != 0) AddAll(list, Height);
            if ((bodyParts & ClipOptions.BodyPartLegs) != 0) AddAll(list, Legs);
            if ((bodyParts & ClipOptions.BodyPartHeadSize) != 0) AddAll(list, HeadSizeIndexTable);
            list.Sort();
            return list.ToArray();
        }

        /// <summary>The same index list with the head-size slot removed (new snapshots keep that
        /// value in <c>UnifiedSnapshot.HeadSize</c>, not in BodySliders[1]).</summary>
        public static int[] WithoutHeadSize(int[] indices)
        {
            if (ReferenceEquals(indices, null)) return new int[0];
            var list = new List<int>();
            for (int i = 0; i < indices.Length; i++)
                if (indices[i] != 1) list.Add(indices[i]);
            return list.ToArray();
        }

        private static void AddAll(List<int> list, int[] source)
        {
            for (int i = 0; i < source.Length; i++)
                if (!list.Contains(source[i])) list.Add(source[i]);
        }
        public static readonly int[] UpBody = { 2, 3, 14, 15, 16, 17, 18, 19 };
        public static readonly int[] DnBody = { 20, 21, 22, 23, 24, 25, 26, 27 };
        public static readonly int[] Breast = { 4, 5, 6, 7, 8, 9, 10, 11, 12, 13 };
        public static readonly int[] Arm = { 37, 38, 39, 40, 41, 42, 43 };
        public static readonly int[] Leg = { 28, 29, 30, 31, 32, 33, 34, 35, 36 };
        public static readonly int[] FaceSize = { 0, 1, 2, 3, 4, 5 };
        public static readonly int[] Ear = { 47, 48, 49, 50, 51 };
        public static readonly int[] Jaw = { 6, 7, 8, 9, 10, 11, 12, 13 };
        public static readonly int[] Cheek = { 14, 15, 16, 17, 18 };
        public static readonly int[] Eyebrow = { 19, 20, 21, 22, 23 };
        public static readonly int[] Eyes = { 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37 };
        public static readonly int[] Nose = { 38, 39, 40 };
        public static readonly int[] Mouth = { 41, 42, 43, 44, 45, 46 };

        /// <summary>True when the body slider index belongs to the bust group (4..13).</summary>
        public static bool IsBust(int index)
        {
            for (int i = 0; i < Breast.Length; i++) if (Breast[i] == index) return true;
            return false;
        }

        /// <summary>Chinese names of the 44 body sliders, index = shapeValueBody index.
        /// Source of truth: 身体对应关系参考V3.txt (游戏自带 cf_bodyshapename).  Used only for
        /// display — the grouping tables above are what the apply path acts on.</summary>
        private static readonly string[] BodySliderNames =
        {
            "身高", "头大小", "脖子宽", "脖子厚",
            "胸部大小", "胸部上下位置", "胸部左右开合", "胸部左右位置", "胸部上下角度",
            "胸部尖度", "胸部形状", "乳晕隆起", "乳首粗细", "乳首挺立",
            "躯干肩宽", "躯干肩厚", "躯干上宽", "躯干上厚", "躯干下宽", "躯干下厚",
            "腰部位置", "腹部", "腰上宽", "腰上厚", "腰下宽", "腰下厚", "臀部大小", "臀部角度",
            "大腿上宽", "大腿上厚", "大腿下宽", "大腿下厚",
            "膝下宽", "膝下厚", "小腿", "脚踝宽", "脚踝厚",
            "肩宽", "肩厚", "上臂宽", "上臂厚", "手肘宽", "手肘厚", "前臂"
        };

        /// <summary>Display name of one body slider, or "" when the index is unknown.</summary>
        public static string Name(int index)
        {
            return (index >= 0 && index < BodySliderNames.Length) ? BodySliderNames[index] : "";
        }

        /// <summary>English display name of one body slider (same order as BodySliderNames).
        /// Used only by the English help text; the engine never reads names.</summary>
        private static readonly string[] BodySliderNamesEn =
        {
            "height", "head size", "neck width", "neck depth",
            "bust size", "bust vertical", "bust spacing", "bust horizontal", "bust angle",
            "bust tip", "bust shape", "areola raise", "nipple thickness", "nipple erect",
            "shoulder width", "shoulder depth", "upper torso width", "upper torso depth",
            "lower torso width", "lower torso depth",
            "waist position", "belly", "upper waist width", "upper waist depth",
            "lower waist width", "lower waist depth", "hip size", "hip angle",
            "upper thigh width", "upper thigh depth", "lower thigh width", "lower thigh depth",
            "knee width", "knee depth", "calf", "ankle width", "ankle depth",
            "arm width", "arm depth", "upper arm width", "upper arm depth",
            "elbow width", "elbow depth", "forearm"
        };

        /// <summary>English display name of one body slider, or "" when unknown.</summary>
        public static string NameEn(int index)
        {
            return (index >= 0 && index < BodySliderNamesEn.Length) ? BodySliderNamesEn[index] : "";
        }

        /// <summary>The content option a body slider index belongs to, for the diff report.
        /// Matches the UI checkboxes: 头部 / 头部大小 / 胸部 / 身高 / 腰臀 / 腿部 / 上半身.</summary>
        public static string PartLabel(int index)
        {
            if (index == 1) return "头部大小";
            if (Contains(Neck, index)) return "头部";
            if (IsBust(index)) return "胸部";
            if (Contains(Height, index)) return "身高";
            if (Contains(WaistHip, index)) return "腰臀";
            if (Contains(Legs, index)) return "腿部";
            return "上半身";
        }

        private static bool Contains(int[] table, int value)
        {
            for (int i = 0; i < table.Length; i++) if (table[i] == value) return true;
            return false;
        }
    }

    /// <summary>
    /// Material groups (2026-10-25).  The plugin used to manage one fixed list of five body
    /// materials; the user needs to restore "the obvious six" separately from the face-detail
    /// five and from everything else (tears / gag eyes / canines / hit materials ...).
    ///
    /// Names come from the game's own reserved list (KKBP_Exporter/PmxBuilder.cs
    /// `ignoreList`, which mirrors MaterialEditor's EyeMaterials/MouthParts sets):
    ///   main        cf_m_body / cf_m_face_00 / cf_m_tang / cf_m_tooth / cf_m_hitomi_00 / cf_m_sirome_00
    ///   face detail cf_m_mayuge_00 / cf_m_eyeline_00_up / cf_m_eyeline_kage / cf_m_eyeline_down / cf_m_noseline_00
    ///   other       everything else found on objBody / objHead
    ///
    /// Classification is by PREFIX, because several of these come in numbered variants
    /// (cf_m_tooth_00, cf_m_hitomi_01, Ohitomi_L02 ...) and matching the exact string would
    /// silently drop them.  Game-free so it can be unit tested offline.
    /// </summary>
    public static class MaterialGroups
    {
        public const int PartMain       = 1;
        public const int PartFaceDetail = 2;
        public const int PartOther      = 4;
        /// <summary>眼睛材质 (2026-10-27): cf_m_hitomi_00 pupil + cf_m_sirome_00 eye white.
        /// Split out of 主要材质 because eye material edits are the ones most often transplanted
        /// between characters (pupil/iris textures are character-specific).</summary>
        public const int PartEye        = 8;
        public const int PartAll        = PartMain | PartFaceDetail | PartOther | PartEye;

        /// <summary>主要材质: the four non-eye materials every character has.</summary>
        public static readonly string[] MainNames =
        {
            "cf_m_body", "cf_m_face_00", "cf_m_tang", "cf_m_tooth"
        };

        /// <summary>眼睛材质: pupil + eye white.</summary>
        public static readonly string[] EyeNames =
        {
            "cf_m_hitomi_00", "cf_m_sirome_00"
        };

        /// <summary>The five face-detail materials (eyebrows, eyeliner x3, nose line).</summary>
        public static readonly string[] FaceDetailNames =
        {
            "cf_m_mayuge_00", "cf_m_eyeline_00_up", "cf_m_eyeline_kage",
            "cf_m_eyeline_down", "cf_m_noseline_00"
        };

        /// <summary>
        /// Canonical form: lowercase, drop the Unity clone suffix, and treat the hand-written
        /// "oo" as the digit pair it means (cf_m_eyeline_oo_up == cf_m_eyeline_00_up) — but only
        /// where it sits before a separator or at the end, so cf_m_tooth is left alone.
        /// </summary>
        public static string Canon(string name)
        {
            string s = (name ?? "").ToLowerInvariant().Trim();
            if (s.Length == 0) return "";
            s = s.Replace("(instance)", "").Trim();
            s = s.Replace("_oo_", "_00_");
            if (s.EndsWith("_oo")) s = s.Substring(0, s.Length - 2) + "00";
            return s;
        }

        /// <summary>Which group one material belongs to. Unknown names fall into Other, which
        /// is the honest answer: they are not one of the eleven the user enumerated (4 main +
    /// 2 eye + 5 face detail).</summary>
        public static int Classify(string name)
        {
            string n = Canon(name);
            if (n.Length == 0) return 0;

            // face detail first: cf_m_sirome_00 is "eye white" but belongs to the main six,
            // so only the explicit eyebrow/eyeline/noseline families count here.
            if (n.StartsWith("cf_m_mayuge")) return PartFaceDetail;
            if (n.StartsWith("cf_m_eyeline")) return PartFaceDetail;
            if (n.StartsWith("cf_m_noseline")) return PartFaceDetail;

            // eyes before the main body materials: both are "obvious", but they are their own
            // group since 2026-10-27.
            // cf_Ohitomi_L / cf_Ohitomi_L02 are the second pupil instance and do NOT contain
            // "cf_m_hitomi" — match the bare "hitomi" family instead (same as the bone rules).
            if (n.Contains("hitomi")) return PartEye;
            if (n.Contains("sirome")) return PartEye;

            if (n == "cf_m_body" || n.StartsWith("cf_m_body_")) return PartMain;
            if (n == "cf_m_face" || n.StartsWith("cf_m_face_")) return PartMain;
            if (n.StartsWith("cf_m_tang")) return PartMain;
            if (n.StartsWith("cf_m_tooth")) return PartMain;

            return PartOther;
        }

        /// <summary>True when the material is one of the two eye materials (pupil / eye white).
        /// Goes through <see cref="Canon"/> first, so a Unity clone suffix "cf_m_hitomi_00(Instance)"
        /// or the hand-written "oo" spelling still matches — a raw Contains would miss both.
        /// This is the predicate the apply-time texture layer keys on (需求 3).</summary>
        public static bool IsEyeMaterial(string name)
        {
            string n = Canon(name);
            if (n.Length == 0) return false;
            // Same family match as Classify: cf_Ohitomi_L / cf_Ohitomi_L02 are the second pupil
            // instance and do not contain "cf_m_hitomi".
            if (n.Contains("hitomi")) return true;
            if (n.Contains("sirome")) return true;
            return false;
        }

        /// <summary>
        /// True when a material belongs to one of the selected groups.
        ///
        /// Single predicate for BOTH sides of an apply: ClearMaterials (reset) and
        /// ApplyMaterials (write-back) must agree, otherwise ticking a group resets one set of
        /// materials and writes a different set — the 2026-10-27 "eyes-only apply wrote all 93
        /// edits" bug.  Pure data, so it is unit tested offline.
        /// </summary>
        public static bool Accepts(string materialName, int parts)
        {
            int cls = Classify(materialName);
            return cls != 0 && (cls & parts) != 0;
        }

        /// <summary>
        /// Texture properties that usually carry the CHARACTER'S OWN artwork rather than a shader
        /// setting: the body/face main texture and the overlay textures. Copying them onto a
        /// different character paints that character with the source's skin / makeup, which is
        /// wrong — but copying them back onto the SAME character after an edit is exactly what a
        /// backup is for.
        ///
        /// Verified against the user's real snapshot store (2026-10-31, 43 snapshots,
        /// 139 MainTex/overtex references): 97 of them are the SAME image reused across snapshots
        /// (game/shader assets such as cf_m_tang/MainTex — harmless but 36.7 MB of duplication),
        /// and only 42 are unique to one snapshot (23.0 MB — the actual per-character artwork).
        ///
        /// So this is NOT a default-off list. The engine keeps capturing everything (a backup must
        /// be complete) and only skips these at APPLY time, when the user turns the option on.
        /// </summary>
        public static readonly string[] OvertexNames = { "overtex1", "overtex2", "overtex3" };

        public static readonly string[] SelfTextureNames = { "MainTex", "overtex1", "overtex2", "overtex3" };

        /// <summary>Which kind of "own artwork" texture a property is.</summary>
        public enum SelfTextureKind
        {
            /// <summary>Not one of the character's own artwork textures (a normal shader map).</summary>
            None,
            /// <summary>The main texture — skin / face / iris image.</summary>
            MainTex,
            /// <summary>An overlay texture — makeup / tattoo layer.</summary>
            Overtex
        }

        /// <summary>
        /// Classify a texture property. MainTex and overtex are separate kinds because the caller
        /// may want to keep one and overwrite the other: a pupil usually only needs parameter
        /// edits (the iris image is the character's own), while a body skin texture may well be
        /// worth carrying over.
        /// </summary>
        public static SelfTextureKind ClassifySelfTexture(string property)
        {
            if (string.IsNullOrEmpty(property)) return SelfTextureKind.None;
            if (string.Equals("MainTex", property, StringComparison.OrdinalIgnoreCase))
                return SelfTextureKind.MainTex;
            for (int i = 0; i < OvertexNames.Length; i++)
                if (string.Equals(OvertexNames[i], property, StringComparison.OrdinalIgnoreCase))
                    return SelfTextureKind.Overtex;
            return SelfTextureKind.None;
        }

        /// <summary>True when the property is in <see cref="SelfTextureNames"/> (case-insensitive).</summary>
        public static bool IsSelfTexture(string property)
        {
            return ClassifySelfTexture(property) != SelfTextureKind.None;
        }

        /// <summary>
        /// Whether an apply may touch this texture property.
        ///
        /// Single predicate for BOTH sides, for the same reason as <see cref="Accepts"/>: if
        /// clearing skipped a property that writing still replaced (or the reverse), turning the
        /// option on would leave the target's MainTex deleted with nothing written back — the
        /// exact half-apply shape that the eyes-only material bug had. Pure data, unit tested.
        /// </summary>
        public static bool AcceptsTexture(string property, bool skipSelfTextures)
        {
            return !skipSelfTextures || !IsSelfTexture(property);
        }

        /// <summary>Same, with MainTex and overtex controlled independently.</summary>
        public static bool AcceptsTexture(string property, bool skipMainTex, bool skipOvertex)
        {
            switch (ClassifySelfTexture(property))
            {
                case SelfTextureKind.MainTex: return !skipMainTex;
                case SelfTextureKind.Overtex: return !skipOvertex;
                default: return true;
            }
        }

        /// <summary>
        /// The full apply-time texture decision, including the eye-material layer (2026-11-14).
        ///
        ///   0. eye materials (cf_m_hitomi_00 / cf_m_sirome_00): their own MainTex / overtex1-3 are
        ///      governed by <paramref name="includeEyeSelfTextures"/> alone. Default false: a pupil
        ///      or eye-white image is part of the character's identity, so carrying it over paints
        ///      the target with someone else's eyes.
        ///   1. every other material: MainTex and overtex follow their own global switches.
        ///
        /// Lives here (not in the plugin) so the offline tests can prove the two sides agree —
        /// clear and write must call exactly one predicate, or an apply deletes a texture it never
        /// writes back.
        /// </summary>
        public static bool AcceptsTexture(string materialName, string property,
            bool skipMainTex, bool skipOvertex, bool includeEyeSelfTextures)
        {
            if (IsSelfTexture(property) && IsEyeMaterial(materialName))
                return includeEyeSelfTextures;
            return AcceptsTexture(property, skipMainTex, skipOvertex);
        }

        // ---- ME entry identity (incremental apply mode, 2026-11-29) ----
        //
        // An apply used to be "clear every edit of the selected material groups, then write the
        // snapshot back". That deletes data the snapshot does not carry at all: a target's own
        // `_AlphaMask` texture edit is a different property from anything in the snapshot, so it
        // was removed and never written back (reported 2026-11-29: "没有选材质项，alphamask 仍然
        // 丢了"). ME cannot undo a replaced texture by dropping the edit, so the image is simply
        // gone.
        //
        // The incremental mode fixes the shape of that bug: an entry may only be replaced when the
        // snapshot carries an entry describing the SAME edit. "The same edit" is the identity
        // below — the container plus the fields that key it. Pure data, so the offline tests can
        // prove every container is covered.

        /// <summary>The ME list that holds texture edits.</summary>
        public const string TextureContainer = "MaterialTexturePropertyList";

        /// <summary>
        /// Fields that identify one entry inside an ME edit container. A container's entries are
        /// unique per (field0, field1), which is exactly what ME's own setters look up.
        ///
        /// Empty array = unknown container. The incremental mode then never matches it (an
        /// unmatched entry is kept), because guessing an identity could delete the wrong edit.
        /// </summary>
        public static string[] EntryKeyFields(string container)
        {
            switch (container)
            {
                case "RendererPropertyList": return new[] { "RendererName", "Property" };
                case "ProjectorPropertyList": return new[] { "ProjectorName", "Property" };
                case "MaterialShaderList": return new[] { "MaterialName", "" };   // one shader per material
                case "MaterialFloatPropertyList": return new[] { "MaterialName", "Property" };
                case "MaterialColorPropertyList": return new[] { "MaterialName", "Property" };
                case "MaterialTexturePropertyList": return new[] { "MaterialName", "Property" };
                case "MaterialKeywordPropertyList": return new[] { "MaterialName", "Property" };
                case "MaterialNamePropertyList": return new[] { "Renderer", "MaterialName" };
                case "MaterialCopyList": return new[] { "MaterialName", "MaterialCopyName" };
                default: return new string[0];
            }
        }

        /// <summary>
        /// Stable identity of one ME entry: container + its key fields, trimmed and lower-cased
        /// (ME compares material and property names case-insensitively).
        ///
        /// The container is part of the key on purpose: a float edit and a colour edit of the same
        /// property are different edits, and merging them would make one replace the other.
        /// </summary>
        public static string EntryKey(string container, string first, string second)
        {
            return (container ?? "") + "|" + EntryKeyPart(first) + "|" + EntryKeyPart(second);
        }

        private static string EntryKeyPart(string value)
        {
            return (value ?? "").Trim().ToLowerInvariant();
        }

        /// <summary>Chinese label of one group bit (0 when empty).</summary>
        public static string PartLabel(int part)
        {
            if (part == PartMain) return "主要材质";
            if (part == PartEye) return "眼睛材质";
            if (part == PartFaceDetail) return "脸部材质";
            if (part == PartOther) return "其他材质";
            return "";
        }

        /// <summary>"主要材质+脸部材质" style description of a mask.</summary>
        public static string Describe(int parts)
        {
            if (parts == PartAll) return "全部材质";
            var names = new List<string>();
            if ((parts & PartMain) != 0) names.Add("主要材质");
            if ((parts & PartEye) != 0) names.Add("眼睛材质");
            if ((parts & PartFaceDetail) != 0) names.Add("脸部材质");
            if ((parts & PartOther) != 0) names.Add("其他材质");
            return names.Count == 0 ? "" : string.Join("+", names.ToArray());
        }

        /// <summary>
        /// How many material slots a mask asks for when ME is unavailable (the capture path
        /// counts these as skipped).  Other is open-ended, so it counts as one.
        /// </summary>
        public static int ExpectedCount(int parts)
        {
            int n = 0;
            if ((parts & PartMain) != 0) n += MainNames.Length;
            if ((parts & PartEye) != 0) n += EyeNames.Length;
            if ((parts & PartFaceDetail) != 0) n += FaceDetailNames.Length;
            if ((parts & PartOther) != 0) n += 1;
            return n;
        }
    }

    /// <summary>Which option a bone belongs to. Shared by the classifier and the help text.</summary>
    public enum BoneGroup { Head, UpperBody, WaistHip, Height, Legs, Bust, Mouth, Other }

    /// <summary>
    /// Bone classification as an ORDERED RULE TABLE.
    ///
    /// Ported from the ABMX clipboard's substring table (predicate-for-predicate), then turned
    /// into data so two things can never drift apart:
    ///   * <see cref="Classify"/> — what actually routes a bone during capture/apply
    ///   * <see cref="ContentHelp"/> — the text the user reads to verify the routing
    ///
    /// ORDER IS THE SEMANTICS. The first rule whose keyword matches wins, so:
    ///   * mouth before head  (cf_j_tang_01 is a tongue bone, not a head bone)
    ///   * legs before torso  (cf_s_leg01_L would otherwise be caught by nothing, but
    ///                          cf_j_leg01_L contains "leg" and must not fall to 上半身)
    ///   * ik_hip before hip  (a whole-character marker, not the pelvis)
    ///   * eyeline/noseline before the generic "eye" rule
    /// Anything matching nothing falls to 其他 (2026-10-30). It used to fall to 上半身, which made
    /// an unclassifiable bone invisible: it was captured and applied under a label the user had
    /// no reason to connect to it, so unticking 上半身 silently dropped modded bones.
    /// Verified against all 455 `cf_*` bones of the live skeleton: every one matches a rule, so
    /// 其他 is empty for the base game and a non-empty 其他 is a diagnostic signal.
    /// </summary>
    public static class BoneRules
    {
        /// <summary>One row of the table. Exact=true means "name equals the keyword".</summary>
        public sealed class Rule
        {
            public readonly BoneGroup Group;
            public readonly string[] Keywords;
            public readonly bool Exact;

            /// <summary>Substrings that veto this rule even when a keyword matched.
            /// Exists because "forearm" CONTAINS "ear" — without this the ear rule would
            /// claim every forearm bone as a head bone (a real bug the self-consistency
            /// test caught on 2026-10-27).</summary>
            public readonly string[] Exclude;

            internal Rule(BoneGroup group, bool exact, params string[] keywords)
            {
                Group = group;
                Keywords = keywords;
                Exact = exact;
                Exclude = new string[0];
            }

            internal Rule(BoneGroup group, bool exact, string[] exclude, params string[] keywords)
            {
                Group = group;
                Keywords = keywords;
                Exact = exact;
                Exclude = exclude ?? new string[0];
            }

            /// <summary>True when this rule matches the (already lowercased) bone name.</summary>
            internal bool Matches(string low)
            {
                for (int e = 0; e < Exclude.Length; e++)
                    if (low.Contains(Exclude[e])) return false;
                for (int k = 0; k < Keywords.Length; k++)
                    if (Exact ? low == Keywords[k] : low.Contains(Keywords[k])) return true;
                return false;
            }
        }

        /// <summary>The table, in match order. <see cref="ContentHelp"/> renders this verbatim.</summary>
        public static readonly Rule[] Ordered =
        {
            // ---- bust ----
            new Rule(BoneGroup.Bust, false, "bust", "bnip"),

            // ---- mouth: BEFORE head, these names also match head rules ----
            // "gag_" is the gag mouth-parts family; cf_O_gag_eye_* is the gagged EYE overlay,
            // which the 2026-10-27 audit proved was being pulled into 嘴巴. Eyes stay on the head.
            new Rule(BoneGroup.Mouth, false, new[] { "gag_eye" }, "mouth", "lip", "gag_", "tang"),

            // ---- head / face ----
            new Rule(BoneGroup.Head, true, "cf_j_head", "cf_s_head"),
            // Exclusions, all found by auditing the real 455-bone skeleton:
            //   * "ear" must not claim "forearm" (cf_s_forearm01_L...)
            //   * "pv_" used to be listed here as a catch-all, which swallowed 18 whole-body
            //     preview bones (cf_pv_elbo / _foot / _hips / _knee / _leg / _root / _waist ...).
            //     They now route by the rest of their name (elbo→上半身, foot→腿部, hips→腰臀).
            new Rule(BoneGroup.Head, false, new[] { "forearm" },
                "neck", "faceup", "facelow", "faceroot", "facebase", "mayu",
                "megane", "hitomi", "eyeline", "mayuge", "noseline",
                "eye", "ohitomi", "nose", "ear", "chin", "cheek", "ago",
                "canine", "tooth", "namida",
                // hair is parented to the head (46 cf_J_hair*/cf_hair_* bones) and
                // cf_O_face is the face object — both were falling through to 上半身.
                "hair", "o_face"),

            // ---- legs: BEFORE the generic torso/arm rules ----
            new Rule(BoneGroup.Legs, false, "thigh", "knee", "leg", "foot", "heel", "ankle", "toe"),

            // ---- 身高: whole-character scaling; ik_hip BEFORE the hip rule ----
            // Exclusion: cf_ik_hips is the IK target FOR the hips (a waist/hip bone), and
            // "ik_hips" contains "ik_hip". The game's own skeleton dump groups it with Waist,
            // and cf_j_hips / cf_pv_hips are 腰臀 too — so let it fall through to the hip rule.
            new Rule(BoneGroup.Height, false, new[] { "ik_hips" },
                "ik_hip", "root", "bodytop", "body_bone", "height"),

            // ---- 腰臀 ----
            new Rule(BoneGroup.WaistHip, false, "waist", "hip", "kokan", "siri", "vagina", "ana", "dan", "pee"),

            // ---- 上半身: torso / arms / hands / skin-attached ----
            new Rule(BoneGroup.UpperBody, false,
                "elbo", "forearm", "spine", "back", "shoulder", "arm", "wrist",
                "hand", "thumb", "index", "middle", "ring", "little",
                "_sk_", "ca_", "ao_"),
        };

        /// <summary>Bone group of a bone name. Order-sensitive — see the table comment.</summary>
        public static BoneGroup Classify(string name)
        {
            string low = (name ?? "").ToLowerInvariant();
            for (int i = 0; i < Ordered.Length; i++)
                if (Ordered[i].Matches(low)) return Ordered[i].Group;
            return BoneGroup.Other;   // unclassified: visible as 其他, never silently 上半身
        }

        /// <summary>Chinese label of a bone group (used by help text and diagnostics).</summary>
        public static string GroupLabel(BoneGroup g)
        {
            if (g == BoneGroup.Head) return "头部";
            if (g == BoneGroup.Mouth) return "嘴巴";
            if (g == BoneGroup.Bust) return "胸部";
            if (g == BoneGroup.UpperBody) return "上半身";
            if (g == BoneGroup.WaistHip) return "腰臀";
            if (g == BoneGroup.Height) return "身高";
            if (g == BoneGroup.Legs) return "腿部";
            if (g == BoneGroup.Other) return "其他";
            return g.ToString();
        }

        /// <summary>English label of a bone group (help text only).</summary>
        public static string GroupLabelEn(BoneGroup g)
        {
            if (g == BoneGroup.Head) return "Head";
            if (g == BoneGroup.Mouth) return "Mouth";
            if (g == BoneGroup.Bust) return "Bust";
            if (g == BoneGroup.UpperBody) return "Upper body";
            if (g == BoneGroup.WaistHip) return "Waist/hips";
            if (g == BoneGroup.Height) return "Height";
            if (g == BoneGroup.Legs) return "Legs";
            if (g == BoneGroup.Other) return "Other";
            return g.ToString();
        }

        /// <summary>Every group in UI/help order (the seven real groups, then 其他).</summary>
        public static readonly BoneGroup[] AllGroups =
        {
            BoneGroup.Head, BoneGroup.UpperBody, BoneGroup.WaistHip,
            BoneGroup.Height, BoneGroup.Legs, BoneGroup.Bust, BoneGroup.Mouth, BoneGroup.Other
        };
    }

    /// <summary>
    /// Turns a snapshot's BONE list into the body-part bits it can restore.
    ///
    /// Exists because a snapshot's slider payload and its bone payload are independent: the
    /// 2026-10-27 capture-always-everything rule means both are normally present, but an XML
    /// import, an older plugin, or the MCP bridge can produce bones without sliders. Restorable
    /// groups used to be derived from the SLIDER payload alone, so such a snapshot had
    /// BodyParts = 0 and its bones were skipped by both ClearBones and ApplyBones — silently.
    ///
    /// Pure (takes bone names, no game types) so the rule is unit-testable offline; the engine
    /// calls it with the real names and merges the result into the restorable mask.
    /// </summary>
    public static class BoneRestorability
    {
        /// <summary>Body-part bits implied by a set of bone names.  Head / Bust / Mouth have no
        /// body-part bit of their own, so they are reported separately.</summary>
        public sealed class Result
        {
            public int BodyParts;
            public bool Head;
            public bool Bust;
            public bool Mouth;
        }

        public static Result FromBones(IEnumerable<string> boneNames)
        {
            var r = new Result();
            if (object.ReferenceEquals(boneNames, null)) return r;
            foreach (string name in boneNames)
            {
                if (string.IsNullOrEmpty(name)) continue;
                BoneGroup g = BoneRules.Classify(name);
                if (g == BoneGroup.Head) { r.Head = true; continue; }
                if (g == BoneGroup.Mouth) { r.Mouth = true; continue; }
                if (g == BoneGroup.Bust) { r.Bust = true; continue; }
                if (g == BoneGroup.Legs) r.BodyParts |= ClipOptions.BodyPartLegs;
                else if (g == BoneGroup.WaistHip) r.BodyParts |= ClipOptions.BodyPartWaistHip;
                else if (g == BoneGroup.Height) r.BodyParts |= ClipOptions.BodyPartHeight;
                else if (g == BoneGroup.Other) r.BodyParts |= ClipOptions.BodyPartOther;
                else r.BodyParts |= ClipOptions.BodyPartUpperTorso;
            }
            return r;
        }
    }

    /// <summary>
    /// Snapshot label rules (2026-10-25).  The label is the only thing the user sees in the
    /// list, so it is also the only way to say what a snapshot is good for ("细腰版", "腿部拉长").
    ///
    /// Kept free of game types so the rules can be unit tested offline.  Everything that writes
    /// a label — auto capture, the pre-capture name box, rename — goes through here, so a name
    /// typed in one place can never produce something the others would reject.
    /// </summary>
    public static class SnapshotLabels
    {
        /// <summary>Hard cap. The list column is ~170 px wide and the label also rides in the
        /// XML export; 60 characters covers any descriptive name without pushing either over.</summary>
        public const int MaxLength = 60;

        /// <summary>
        /// Clean a user-entered label.  Returns null when nothing usable is left, so callers
        /// must treat null as "refuse" rather than "empty name".
        ///
        /// Rules:
        ///   * trim leading/trailing whitespace (Trim also eats the full-width space U+3000,
        ///     which a Chinese IME inserts and which would otherwise make a blank-looking name
        ///     possible)
        ///   * turn every control character (newline, tab, CR) into a space: the label is drawn
        ///     in a single-line list row and is written into an XML element, so neither may
        ///     carry line breaks
        ///   * collapse runs of spaces — an accidental double space makes two names that look
        ///     identical in the list
        ///   * truncate to MaxLength
        /// </summary>
        public static string Normalize(string raw)
        {
            if (raw == null) return null;

            var sb = new System.Text.StringBuilder(raw.Length);
            bool lastWasSpace = false;
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (char.IsControl(c)) c = ' ';
                if (c == ' ')
                {
                    if (lastWasSpace) continue;
                    lastWasSpace = true;
                }
                else lastWasSpace = false;
                sb.Append(c);
            }

            string s = sb.ToString().Trim();
            if (s.Length == 0) return null;
            if (s.Length > MaxLength) s = s.Substring(0, MaxLength).TrimEnd();
            return s.Length == 0 ? null : s;
        }

        /// <summary>The automatic label a capture starts with: character name + capture time,
        /// so an unrenamed snapshot is still identifiable and two captures never collide.</summary>
        public static string Auto(string characterName, DateTime capturedAt)
        {
            string name = Normalize(characterName);
            if (name == null) name = "Character";
            return name + "  " + capturedAt.ToString("MM-dd HH:mm:ss");
        }

        /// <summary>Line shown in the capture/rename feedback.</summary>
        public static string RenameFeedback(string label)
        {
            return "已改名: " + (label ?? "");
        }
    }


    /// <summary>
    /// Face slider (shapeValueFace, 52 entries) ranges.  Game-free so the engine, the help text
    /// and the tests all read the same numbers.
    ///
    ///   0..40   head/face shape
    ///   41..46  mouth  (嘴巴上下/宽度/前后/上形状/下形状/嘴角)
    ///   47..51  ears   (耳朵大小/Y角度/Z角度/上部形状/下部形状)
    ///
    /// 2026-10-27 audit: 嘴巴 used to run from 41 to the END of the array (MouthIndexHi was
    /// declared but never used), so the five EAR sliders were owned by 嘴巴 and never restored
    /// by 头部.  Ears belong to the head.
    /// </summary>
    public static class FaceRanges
    {
        public const int MouthLo = 41;
        public const int MouthHi = 46;
        public const int Total = 52;

        /// <summary>Indices owned by 头部: 0..40 then the ears 47..51.</summary>
        public static int[] Head(int length)
        {
            var list = new List<int>();
            int n = Math.Min(length, Total);
            for (int i = 0; i < Math.Min(MouthLo, n); i++) list.Add(i);
            for (int i = MouthHi + 1; i < n; i++) list.Add(i);
            return list.ToArray();
        }

        /// <summary>Indices owned by 嘴巴: 41..46 only.</summary>
        public static int[] Mouth(int length)
        {
            var list = new List<int>();
            int n = Math.Min(length, Total);
            for (int i = MouthLo; i <= MouthHi && i < n; i++) list.Add(i);
            return list.ToArray();
        }

        /// <summary>Every index (0..length-1) — the legacy "whole face" range.</summary>
        public static int[] All(int length)
        {
            var list = new List<int>();
            for (int i = 0; i < length; i++) list.Add(i);
            return list.ToArray();
        }
    }

    /// <summary>
    /// The user-facing rule reference, GENERATED FROM THE REAL TABLES.
    ///
    /// Every claim in this text is read out of <see cref="SliderGroups"/>,
    /// <see cref="MaterialGroups"/> and <see cref="BoneRules"/> at build time, so the help can
    /// never describe a grouping the code does not implement — which is the whole point: the
    /// text is meant to be checked against the code by eye, and to be the place where a future
    /// change is recorded.
    ///
    /// One item per line, on purpose (the user reads this to verify routing):
    ///   * one line per body slider, with its index and its Chinese name
    ///   * one line per bone keyword, grouped by the option that owns it
    ///   * one line per material name
    /// </summary>
    public static class ContentHelp
    {
        /// <summary>Header glyphs so a long list stays readable when scanned.</summary>
        private const string Opt = "[ ]";

        /// <summary>Which option owns each body-slider index, as (line, index) pairs.
        /// Used by the tests to prove the text and the tables agree.</summary>
        public static Dictionary<string, int> SliderIndexClaims()
        {
            var claims = new Dictionary<string, int>();
            AddClaims(claims, "头部", SliderGroups.Neck);
            AddClaims(claims, "上半身", SliderGroups.UpperTorso);
            AddClaims(claims, "腰臀", SliderGroups.WaistHip);
            AddClaims(claims, "身高", SliderGroups.Height);
            AddClaims(claims, "头部大小", SliderGroups.HeadSizeIndexTable);
            AddClaims(claims, "腿部", SliderGroups.Legs);
            AddClaims(claims, "胸部", SliderGroups.Breast);
            return claims;
        }

        private static void AddClaims(Dictionary<string, int> claims, string option, int[] indices)
        {
            for (int i = 0; i < indices.Length; i++)
                claims[SliderLine(option, indices[i])] = indices[i];
        }

        private static string SliderLine(string option, int index)
        {
            return "  " + option + " · 滑块[" + index + "] " + SliderGroups.Name(index);
        }

        /// <summary>Face indices owned by 头部 (tests read this; engine uses FaceRanges).</summary>
        public static int[] HeadFaceIndices(int length) { return FaceRanges.Head(length); }

        /// <summary>Face indices owned by 嘴巴.</summary>
        public static int[] MouthFaceIndices(int length) { return FaceRanges.Mouth(length); }

        /// <summary>Every line of the reference, in display order.</summary>
        public static List<string> Lines()
        {
            var lines = new List<string>();

            lines.Add("【数据类型】（2026-11-14 新增，与下面的分区正交）");
            lines.Add("  · 滑块参数 body = 形状滑块 + 颜色 + 胸部物理（ChaFileBody / ChaFileFace 里的数值）");
            lines.Add("  · 骨骼 bone = ABMX 骨骼修改器（缩放/位移/旋转/长度）");
            lines.Add("  · 分区决定「动哪个部位」，数据类型决定「动哪种数据」；两项都要勾才会动手");
            lines.Add("  · 勾 body 不勾 bone = 原 Body Clip 的工作流：只搬数值，骨骼一根不碰");
            lines.Add("  · 勾 bone 不勾 body = 原 ABMX Clip 的工作流：只搬骨骼，滑块与颜色不碰");
            lines.Add("  · 两个都勾 = 现在的默认行为（滑块 + 骨骼一起替换）");
            lines.Add("  · **不勾的数据类型在应用时既不清也不写**（不是「清空后不回写」）");
            lines.Add("");

            lines.Add("【全量应用数据】（2026-11-29，形状区勾选框；默认不勾）");
            lines.Add("  · 不勾（默认，决策 D1）：选区内的骨骼只替换快照里有的那几根/那几个坐标，");
            lines.Add("    快照没提到的骨骼原样保留（旧快照或部分快照并不知道目标后来加了哪些骨骼）");
            lines.Add("  · 勾上：选区内**完全对齐快照** —— 快照没有的骨骼被移除（重置为默认），");
            lines.Add("    快照只覆盖部分坐标的骨骼，其余坐标也一起重置。适合\"照这张卡整体重做\"的用法");
            lines.Add("  · 滑块本来就按勾选范围整体重置再写回，不需要这个开关；");
            lines.Add("    颜色按既有约定不做前置重置（见颜色丢失事故），本开关不影响颜色");
            lines.Add("  · 应用摘要会写明「保留 N 根快照未包含的骨骼」或「全量应用: 重置 N 根快照外骨骼」");
            lines.Add("");

            lines.Add("【贴图包含规则】（2026-11-14 新增）");
            lines.Add("  · **备份永远完整**：快照总是包含全部贴图数据；三个开关只决定「应用时写不写」");
            lines.Add("  · 包含MainTex / 包含overtex：管 主要材质 + 脸部材质 + 其他材质 的对应贴图");
            lines.Add("  · 眼部mainovertex：只管 " + string.Join(" / ", MaterialGroups.EyeNames)
                + " 的 MainTex + overtex1-3，默认关");
            lines.Add("  · 眼部默认关的原因：瞳孔/眼白贴图是角色身份的一部分，搬过去等于换了别人的眼睛");
            lines.Add("  · 关掉时目标对应贴图原样保留（不清不写），材质的 float/color/keyword/shader 仍照常应用");
            lines.Add("  · 与「眼睛材质」组的关系：眼睛材质不勾 = 参数和贴图都不碰；");
            lines.Add("    勾了 + 眼部mainovertex 不勾（默认）= 只搬参数；两者都勾 = 参数和贴图全搬");
            lines.Add("  · 旧「只套参数」名单仍生效（若 cfg 里不是默认值），其优先于上述全局开关，");
            lines.Add("    但眼睛材质先走眼部mainovertex 判定");
            lines.Add("");

            lines.Add("【增量材质模式】（2026-11-29，UI 勾选「全量替换材质」；默认不勾 = 增量）");
            lines.Add("  · 增量（默认）：只替换快照里真正有的 ME 条目；目标自己的其它编辑（含 _AlphaMask 等贴图）原样保留；");
            lines.Add("    目标已经有图片的贴图属性一律不覆盖，快照只补目标没有的贴图（cfg IncrementalMaterials）");
            lines.Add("  · 全量（勾上）：先清空所选材质的全部 ME 编辑再写回，快照没有的贴图/参数会被删掉（旧行为）");
            lines.Add("  · 应用摘要会写明「材质: 增量（替换 N 条…）」或「材质: 全量替换（清除 N 条）」");
            lines.Add("");

            lines.Add("【应用后重读人物】（2026-11-29，默认开）");
            lines.Add("  · 应用后把角色存成临时卡（不含 PNG 预览）→ 立即读回 → 删除临时卡，等价于手工「导出再读取」");
            lines.Add("  · 恋活原生要一次完整读取，材质/贴图/骨骼/派生贴图才真正生效（否则画面与数据不一致）");
            lines.Add("  · Studio 走游戏自己的角色读取（含头发骨骼/FK 重挂）；Maker 走完整重载 + KKAPI 事件");
            lines.Add("  · 约 1.5 秒；不需要可以在「全选/全不选」那行取消勾选（cfg ReloadAfterApply）");
            lines.Add("");

            lines.Add("【头部】");
            lines.Add("  · 脸部滑块[0..40]：脸整体 / 下颌 / 颧骨 / 眉毛 / 眼睛 / 鼻子（共 41 项）");
            lines.Add("  · 脸部滑块[47..51]：耳朵大小 / Y角度 / Z角度 / 上部形状 / 下部形状（共 5 项）");
            for (int i = 0; i < SliderGroups.Neck.Length; i++)
                lines.Add(SliderLine("头部", SliderGroups.Neck[i]));
            lines.Add("  · 骨骼：见下方「骨骼规则」中归入 头部 的全部关键字");
            lines.Add("");

            lines.Add("【上半身（躯干、手臂）】");
            for (int i = 0; i < SliderGroups.UpperTorso.Length; i++)
                lines.Add(SliderLine("上半身", SliderGroups.UpperTorso[i]));
            lines.Add("");

            lines.Add("【腰臀】");
            for (int i = 0; i < SliderGroups.WaistHip.Length; i++)
                lines.Add(SliderLine("腰臀", SliderGroups.WaistHip[i]));
            lines.Add("");

            lines.Add("【身高】");
            for (int i = 0; i < SliderGroups.Height.Length; i++)
                lines.Add(SliderLine("身高", SliderGroups.Height[i]));
            lines.Add("  · 另有面板拉条：范围 -100..200，显示单位 0.01，50 = 游戏默认 0.5");
            lines.Add("  · 「默认」按钮 = 读卡时记录的值（Maker 读人物卡 / Studio 读场景卡时自动记），");
            lines.Add("    不是游戏默认 0.5 —— 应用别人的数据后可一键回到这张卡的作者值");
            lines.Add("");

            lines.Add("【头部大小】");
            for (int i = 0; i < SliderGroups.HeadSizeIndexTable.Length; i++)
                lines.Add(SliderLine("头部大小", SliderGroups.HeadSizeIndexTable[i]));
            lines.Add("  · 另有面板拉条：范围 -100..200，显示单位 0.01，50 = 游戏默认 0.5");
            lines.Add("  · 「默认」按钮同上：恢复读卡时记录的头部大小");
            lines.Add("");

            lines.Add("【腿部】");
            for (int i = 0; i < SliderGroups.Legs.Length; i++)
                lines.Add(SliderLine("腿部", SliderGroups.Legs[i]));
            lines.Add("");

            lines.Add("【嘴巴】");
            lines.Add("  · 脸部滑块[41..46]：嘴巴上下 / 宽度 / 前后 / 上形状 / 下形状 / 嘴角");
            lines.Add("  · 不含耳朵（47..51 归头部）");
            lines.Add("");

            lines.Add("【胸部】");
            for (int i = 0; i < SliderGroups.Breast.Length; i++)
                lines.Add(SliderLine("胸部", SliderGroups.Breast[i]));
            lines.Add("  · 另含胸部物理：bustSoftness / bustWeight");
            lines.Add("");

            lines.Add("【其他】");
            lines.Add("  · 骨骼：没命中上面任何一条关键字的骨骼（默认落点，见下方骨骼规则末行）");
            lines.Add("  · 不含 body 滑块：44 条滑块已被 身高/头部大小/颈部/胸部/上半身/腰臀/腿部 分完");
            lines.Add("  · 基础游戏 455 根 cf_* 骨骼全部命中 7 类，所以此项通常为空");
            lines.Add("  · 非空 = 有改装/改名骨骼（如 Bone Implantor 目标），说明关键词表可再补一条");
            lines.Add("");

            lines.Add("【头部颜色】（ChaFileFace：8 色 + 贴图选择与位置）");
            for (int i = 0; i < FaceColorFields.Length; i++) lines.Add("  · " + FaceColorFields[i]);
            for (int i = 0; i < FaceIntFields.Length; i++) lines.Add("  · " + FaceIntFields[i] + "（贴图ID）");
            for (int i = 0; i < FaceFloatFields.Length; i++) lines.Add("  · " + FaceFloatFields[i] + "（位置/强度）");
            for (int i = 0; i < FaceBoolFields.Length; i++) lines.Add("  · " + FaceBoolFields[i]);
            for (int i = 0; i < FaceLayoutFields.Length; i++) lines.Add("  · " + FaceLayoutFields[i] + "（位置）");
            for (int i = 0; i < FaceFlagFields.Length; i++) lines.Add("  · " + FaceFlagFields[i]);
            lines.Add("");

            lines.Add("【身体颜色】（ChaFileBody 的 6 个体色 + 皮肤细节）");
            for (int i = 0; i < BodyColorFields.Length; i++) lines.Add("  · " + BodyColorFields[i]);
            for (int i = 0; i < SkinDetailFields.Length; i++) lines.Add("  · " + SkinDetailFields[i]);
            lines.Add("");

            lines.Add("【妆容】（ChaFileFace：ホクロ + 化妆 ChaFileMakeup；颜色独立于头部颜色/身体颜色）");
            for (int i = 0; i < MoleFields.Length; i++) lines.Add("  · " + MoleFields[i]);
            for (int i = 0; i < MakeupIntFields.Length; i++) lines.Add("  · " + MakeupIntFields[i] + "（贴图ID）");
            for (int i = 0; i < MakeupColorFields.Length; i++) lines.Add("  · " + MakeupColorFields[i]);
            for (int i = 0; i < MakeupPaintFields.Length; i++) lines.Add("  · " + MakeupPaintFields[i]);
            lines.Add("  · 泪痣（ホクロ）自 2026-12-27 起归本组，不再随「头部颜色」变动");
            lines.Add("  · 本组自带颜色：不勾「妆容」时，泪痣与化妆的贴图/颜色都不会被改");
            lines.Add("");

            lines.Add("【主要材质】(4)");
            for (int i = 0; i < MaterialGroups.MainNames.Length; i++) lines.Add("  · " + MaterialGroups.MainNames[i]);
            lines.Add("");

            lines.Add("【眼睛材质】(2)");
            for (int i = 0; i < MaterialGroups.EyeNames.Length; i++) lines.Add("  · " + MaterialGroups.EyeNames[i]);
            lines.Add("");

            lines.Add("【脸部材质】(5)");
            for (int i = 0; i < MaterialGroups.FaceDetailNames.Length; i++) lines.Add("  · " + MaterialGroups.FaceDetailNames[i]);
            lines.Add("");

            lines.Add("【其他材质】");
            lines.Add("  · objBody / objHead 上不属于上面 11 个的全部材质（前缀匹配不到即为其他）");
            lines.Add("  · 例：cf_m_namida_00（泪）、cf_m_gageye_00（白眼）、cf_m_canine（犬齿）、o_hit_*（受击）");
            lines.Add("");

            lines.Add("=== 骨骼规则（按判定顺序，先命中先生效）===");
            lines.Add("说明：包含 = 骨骼名含该子串；等于 = 骨骼名完全相同；都未命中则归「其他」");
            for (int r = 0; r < BoneRules.Ordered.Length; r++)
            {
                BoneRules.Rule rule = BoneRules.Ordered[r];
                string how = rule.Exact ? "等于" : "包含";
                lines.Add("【" + BoneRules.GroupLabel(rule.Group) + "】" + how);
                for (int k = 0; k < rule.Keywords.Length; k++)
                    lines.Add("  · " + how + " 「" + rule.Keywords[k] + "」");
                for (int e = 0; e < rule.Exclude.Length; e++)
                    lines.Add("  · 例外：名字含「" + rule.Exclude[e] + "」时本条不生效");
            }
            lines.Add("【其他】兜底");
            lines.Add("  · 上面所有规则都未命中 → 归「其他」（不再默认并入上半身）");
            lines.Add("");

            lines.Add("=== 其它说明 ===");
            lines.Add("  · 备份永远保存全部内容；上面的勾选只决定「应用时替换什么」");
            lines.Add("  · 应用单击即生效；只有删除与清空需要二次确认");
            lines.Add("  · 旧快照（没有分组字段）按 BodySplit 0/1/2/3 折算，颈部随头部开关");
            lines.Add("  · 旧快照没有数据类型字段，按「滑块参数+骨骼」解释（与升级前行为一致）");

            return lines;
        }

        /// <summary>The reference as one string, one item per line (Chinese).</summary>
        public static string Text()
        {
            return string.Join("\n", Lines().ToArray());
        }

        /// <summary>The reference in the requested language (true = English).</summary>
        public static string Text(bool english)
        {
            return string.Join("\n", english ? LinesEn().ToArray() : Lines().ToArray());
        }

        /// <summary>English twin of <see cref="Lines"/>. Kept as a separate method so the Chinese
        /// text the tests and the other clip plugins rely on stays byte-for-byte unchanged.
        /// ⚠ When a group, field list or bone rule changes, update both methods.</summary>
        public static List<string> LinesEn()
        {
            var lines = new List<string>();

            lines.Add("[Data type] (added 2026-11-14; orthogonal to the parts below)");
            lines.Add("  · sliders (body) = shape sliders + colors + bust physics (numbers inside ChaFileBody / ChaFileFace)");
            lines.Add("  · bones = ABMX bone modifiers (scale / position / rotation / length)");
            lines.Add("  · the parts pick WHICH REGION, the data type picks WHICH KIND of data; both must be ticked");
            lines.Add("  · sliders only = the old Body Clip workflow: numbers only, not a single bone is touched");
            lines.Add("  · bones only = the old ABMX Clip workflow: bones only, sliders and colors untouched");
            lines.Add("  · both ticked = the default: sliders and bones are replaced together");
            lines.Add("  · an unticked data type is neither cleared nor written (it is NOT \"clear, then skip the write\")");
            lines.Add("");

            lines.Add("[Full apply] (2026-11-29, tick box in the shape section; off by default)");
            lines.Add("  · off (default, decision D1): inside the selection only the bones / coordinates the snapshot");
            lines.Add("    really holds are replaced; bones it never mentions keep their current values");
            lines.Add("  · on: the selection matches the snapshot completely — bones the snapshot lacks are removed");
            lines.Add("    (reset to default) and partially covered coordinates are reset too. Use it to rebuild a");
            lines.Add("    character from one card");
            lines.Add("  · sliders are always reset and written within the ticked range, so they need no switch;");
            lines.Add("    colors are never pre-reset (see the color-loss incident) and this switch does not touch them");
            lines.Add("  · the summary says \"kept N bone(s) the snapshot does not carry\" or");
            lines.Add("    \"full apply: reset N bone(s) outside the snapshot\"");
            lines.Add("");

            lines.Add("[Texture rules] (2026-11-14)");
            lines.Add("  · a backup is ALWAYS complete: a snapshot carries every texture; the three switches only decide");
            lines.Add("    whether an apply writes them");
            lines.Add("  · MainTex / overtex: cover the matching textures of the Main + Face + Other material groups");
            lines.Add("  · eye mainovertex: only " + string.Join(" / ", MaterialGroups.EyeNames)
                + " MainTex + overtex1-3, off by default");
            lines.Add("  · why it is off by default: pupil / sclera textures are part of a character's identity —");
            lines.Add("    copying them across means wearing somebody else's eyes");
            lines.Add("  · when off, the target keeps its own textures (not cleared, not written); float / color /");
            lines.Add("    keyword / shader of the material are still applied as usual");
            lines.Add("  · relation to the Eye material group: Eye unticked = neither parameters nor textures are touched;");
            lines.Add("    Eye ticked + eye mainovertex off (default) = parameters only; both = parameters and textures");
            lines.Add("  · the legacy parameter-only list still applies when its cfg value is not the default and wins");
            lines.Add("    over the switches above, except that eye materials are judged by eye mainovertex first");
            lines.Add("");

            lines.Add("[Incremental materials] (2026-11-29, UI tick \"Full replace materials\"; unticked = incremental)");
            lines.Add("  · incremental (default): only the ME entries the snapshot really holds are replaced; the");
            lines.Add("    target's own edits (including textures such as _AlphaMask) are kept; a texture the target");
            lines.Add("    already has an image for is never overwritten — the snapshot only fills gaps");
            lines.Add("    (cfg IncrementalMaterials)");
            lines.Add("  · full (ticked): every ME edit of the selected materials is cleared before writing, so");
            lines.Add("    textures / parameters the snapshot lacks are deleted (the old behaviour)");
            lines.Add("  · the summary says \"materials: incremental (N entries replaced…)\" or");
            lines.Add("    \"materials: full replace (N ME edits cleared)\"");
            lines.Add("");

            lines.Add("[Reload after apply] (2026-11-29, on by default)");
            lines.Add("  · after an apply the character is saved to a temp card (no PNG preview) → read straight back");
            lines.Add("    → temp card deleted; the same thing as manually exporting and loading again");
            lines.Add("  · Koikatsu needs one full read before materials / textures / bones / derived textures really");
            lines.Add("    take effect (otherwise the picture and the data disagree)");
            lines.Add("  · Studio uses the game's own character load (hair bones / FK re-attach); Maker does a full");
            lines.Add("    reload plus the KKAPI events");
            lines.Add("  · about 1.5 s; untick it on the All/None row if you do not want it (cfg ReloadAfterApply)");
            lines.Add("");

            lines.Add("[Head]");
            lines.Add("  · face sliders[0..40]: whole face / jaw / cheekbones / eyebrows / eyes / nose (41 items)");
            lines.Add("  · face sliders[47..51]: ear size / Y angle / Z angle / upper shape / lower shape (5 items)");
            for (int i = 0; i < SliderGroups.Neck.Length; i++)
                lines.Add(SliderLineEn("Head", SliderGroups.Neck[i]));
            lines.Add("  · bones: every keyword in \"Bone rules\" below that is assigned to Head");
            lines.Add("");

            lines.Add("[Upper body (torso, arms)]");
            for (int i = 0; i < SliderGroups.UpperTorso.Length; i++)
                lines.Add(SliderLineEn("UpperBody", SliderGroups.UpperTorso[i]));
            lines.Add("");

            lines.Add("[Waist / hips]");
            for (int i = 0; i < SliderGroups.WaistHip.Length; i++)
                lines.Add(SliderLineEn("WaistHip", SliderGroups.WaistHip[i]));
            lines.Add("");

            lines.Add("[Height]");
            for (int i = 0; i < SliderGroups.Height.Length; i++)
                lines.Add(SliderLineEn("Height", SliderGroups.Height[i]));
            lines.Add("  · also a panel slider: range -100..200, unit 0.01, 50 = the game default 0.5");
            lines.Add("  · the \"Default\" button restores the value recorded when the card was read (Maker card load /");
            lines.Add("    Studio scene load), not the game default 0.5 — after applying somebody else's data it puts");
            lines.Add("    this card author's value back in one click");
            lines.Add("");

            lines.Add("[Head size]");
            for (int i = 0; i < SliderGroups.HeadSizeIndexTable.Length; i++)
                lines.Add(SliderLineEn("HeadSize", SliderGroups.HeadSizeIndexTable[i]));
            lines.Add("  · also a panel slider: range -100..200, unit 0.01, 50 = the game default 0.5");
            lines.Add("  · the \"Default\" button works as above: it restores the head size recorded at card load");
            lines.Add("");

            lines.Add("[Legs]");
            for (int i = 0; i < SliderGroups.Legs.Length; i++)
                lines.Add(SliderLineEn("Legs", SliderGroups.Legs[i]));
            lines.Add("");

            lines.Add("[Mouth]");
            lines.Add("  · face sliders[41..46]: mouth up/down / width / depth / upper shape / lower shape / corners");
            lines.Add("  · ears (47..51) belong to Head");
            lines.Add("");

            lines.Add("[Bust]");
            for (int i = 0; i < SliderGroups.Breast.Length; i++)
                lines.Add(SliderLineEn("Bust", SliderGroups.Breast[i]));
            lines.Add("  · plus bust physics: bustSoftness / bustWeight");
            lines.Add("");

            lines.Add("[Other]");
            lines.Add("  · bones: any bone that matched none of the keywords above (the fallback; see the last line of");
            lines.Add("    the bone rules)");
            lines.Add("  · no body sliders: all 44 are already owned by height / head size / neck / bust / upper body /");
            lines.Add("    waist-hips / legs");
            lines.Add("  · all 455 base-game cf_* bones match one of the seven groups, so this is normally empty");
            lines.Add("  · non-empty means modded / renamed bones (e.g. Bone Implantor targets) — the keyword table can");
            lines.Add("    take another entry");
            lines.Add("");

            lines.Add("[Head colors] (ChaFileFace: 8 colors + texture ids and positions)");
            for (int i = 0; i < FaceColorFields.Length; i++) lines.Add("  · " + Ident(FaceColorFields[i]));
            for (int i = 0; i < FaceIntFields.Length; i++) lines.Add("  · " + Ident(FaceIntFields[i]) + " (texture id)");
            for (int i = 0; i < FaceFloatFields.Length; i++) lines.Add("  · " + Ident(FaceFloatFields[i]) + " (position / strength)");
            for (int i = 0; i < FaceBoolFields.Length; i++) lines.Add("  · " + Ident(FaceBoolFields[i]));
            for (int i = 0; i < FaceLayoutFields.Length; i++) lines.Add("  · " + Ident(FaceLayoutFields[i]) + " (layout)");
            for (int i = 0; i < FaceFlagFields.Length; i++) lines.Add("  · " + Ident(FaceFlagFields[i]));
            lines.Add("");

            lines.Add("[Body colors] (the six ChaFileBody colors + skin details)");
            for (int i = 0; i < BodyColorFields.Length; i++) lines.Add("  · " + Ident(BodyColorFields[i]));
            for (int i = 0; i < SkinDetailFields.Length; i++) lines.Add("  · " + Ident(SkinDetailFields[i]));
            lines.Add("");

            lines.Add("[Makeup] (ChaFileFace: mole + ChaFileMakeup: eyeshadow / cheek / lip / paint; colours are independent of Head/Body colors)");
            for (int i = 0; i < MoleFields.Length; i++) lines.Add("  · " + Ident(MoleFields[i]));
            for (int i = 0; i < MakeupIntFields.Length; i++) lines.Add("  · " + Ident(MakeupIntFields[i]) + " (texture id)");
            for (int i = 0; i < MakeupColorFields.Length; i++) lines.Add("  · " + Ident(MakeupColorFields[i]));
            for (int i = 0; i < MakeupPaintFields.Length; i++) lines.Add("  · " + Ident(MakeupPaintFields[i]));
            lines.Add("  · the mole moved to this group on 2026-12-27; Head colors no longer touches it");
            lines.Add("  · this group carries its own colours: untick Makeup and neither the mole nor the makeup colours change");
            lines.Add("");

            lines.Add("[Main materials] (" + MaterialGroups.MainNames.Length + ")");
            for (int i = 0; i < MaterialGroups.MainNames.Length; i++) lines.Add("  · " + MaterialGroups.MainNames[i]);
            lines.Add("");

            lines.Add("[Eye materials] (" + MaterialGroups.EyeNames.Length + ")");
            for (int i = 0; i < MaterialGroups.EyeNames.Length; i++) lines.Add("  · " + MaterialGroups.EyeNames[i]);
            lines.Add("");

            lines.Add("[Face materials] (" + MaterialGroups.FaceDetailNames.Length + ")");
            for (int i = 0; i < MaterialGroups.FaceDetailNames.Length; i++) lines.Add("  · " + MaterialGroups.FaceDetailNames[i]);
            lines.Add("");

            lines.Add("[Other materials]");
            lines.Add("  · every material on objBody / objHead that is not one of the 11 above (no prefix match = other)");
            lines.Add("  · e.g. cf_m_namida_00 (tears), cf_m_gageye_00 (blank eyes), cf_m_canine (fangs), o_hit_* (hit)");
            lines.Add("");

            lines.Add("=== Bone rules (evaluated in order, first match wins) ===");
            lines.Add("how: contains = the bone name contains the substring; equals = the name is exactly that;");
            lines.Add("     no match at all → Other");
            for (int r = 0; r < BoneRules.Ordered.Length; r++)
            {
                BoneRules.Rule rule = BoneRules.Ordered[r];
                string how = rule.Exact ? "equals" : "contains";
                lines.Add("[" + BoneRules.GroupLabelEn(rule.Group) + "] " + how);
                for (int k = 0; k < rule.Keywords.Length; k++)
                    lines.Add("  · " + how + " \"" + rule.Keywords[k] + "\"");
                for (int e = 0; e < rule.Exclude.Length; e++)
                    lines.Add("  · exception: skipped when the name contains \"" + rule.Exclude[e] + "\"");
            }
            lines.Add("[Other] fallback");
            lines.Add("  · nothing above matched → Other (it is no longer folded into upper body by default)");
            lines.Add("");

            lines.Add("=== Notes ===");
            lines.Add("  · a backup always stores everything; the ticks above only decide what an apply replaces");
            lines.Add("  · apply takes one click; only delete and clear-all ask for confirmation");
            lines.Add("  · old snapshots (no group field) are mapped through BodySplit 0/1/2/3, the neck follows Head");
            lines.Add("  · old snapshots have no data-type field and are read as \"sliders + bones\" (the pre-upgrade behaviour)");

            return lines;
        }

        /// <summary>English body-slider line: same tables, English slider and option names.</summary>
        private static string SliderLineEn(string option, int index)
        {
            return "  " + option + " · slider[" + index + "] " + SliderGroups.NameEn(index);
        }

        /// <summary>"whiteBaseColor 白底" -> "whiteBaseColor" (the identifier is the ASCII prefix).</summary>
        private static string Ident(string field)
        {
            if (string.IsNullOrEmpty(field)) return "";
            int sp = field.IndexOf(' ');
            return sp > 0 ? field.Substring(0, sp) : field;
        }

        // ---- the colour / skin-detail field lists live here so the help and the engine
        // ---- cannot disagree about them.  The engine reads its own copies for the actual
        // ---- reflection, but these are what the text prints.
        internal static readonly string[] FaceColorFields =
        {
            "whiteBaseColor 白底", "whiteSubColor 白副", "eyebrowColor 眉毛",
            "hlUpColor 高光上", "hlDownColor 高光下", "eyelineColor 眼线",
            "lipLineColor 唇线"
        };

        internal static readonly string[] FaceIntFields =
        {
            "headId 脸型", "skinId 脸部皮肤", "detailId 脸部细节",
            "eyebrowId 眉毛种类", "noseId 鼻子种类", "whiteId 眼白种类",
            "hlUpId 上高光种类", "hlDownId 下高光种类", "eyelineUpId 上眼线种类",
            "eyelineDownId 下眼线种类", "lipLineId 唇线种类"
        };

        internal static readonly string[] FaceFloatFields =
        {
            "detailPower 细节强度", "cheekGlossPower 脸颊光泽", "pupilWidth 瞳孔宽",
            "pupilHeight 瞳孔高", "pupilX 瞳孔X", "pupilY 瞳孔Y",
            "hlUpY 上高光Y", "hlDownY 下高光Y", "eyelineUpWeight 上眼线粗细",
            "lipGlossPower 嘴唇光泽"
        };

        internal static readonly string[] FaceBoolFields = { "doubleTooth 双排牙" };
        internal static readonly string[] FaceLayoutFields = { };
        /// <summary>True/false flags on ChaFileFace that change how the other face fields are read.
        /// isPupilSameSetting (2026-10-30): without it a restored face can come back with the two
        /// eyes using different pupil settings than the snapshot had.</summary>
        internal static readonly string[] FaceFlagFields = { "isPupilSameSetting 左右瞳孔同设定" };

        // ---- 妆容 (2026-12-27) ----
        // ホクロ (mole: moleId / moleColor / moleLayout) + 化粧 (ChaFileMakeup).
        internal static readonly string[] MoleFields =
        {
            "moleId 泪痣种类", "moleColor 泪痣颜色", "moleLayout 泪痣位置（左右/上下/大小）"
        };
        internal static readonly string[] MakeupIntFields = { "eyeshadowId 眼影种类", "cheekId 腮红种类", "lipId 唇彩种类" };
        internal static readonly string[] MakeupColorFields = { "eyeshadowColor 眼影颜色", "cheekColor 腮红颜色", "lipColor 唇彩颜色" };
        internal static readonly string[] MakeupPaintFields =
        {
            "paintId 化妆涂装ID（2 层）", "paintColor 化妆涂装颜色（2 层）", "paintLayout 化妆涂装位置（2 层）"
        };

        internal static readonly string[] BodyColorFields =
        {
            "skinMainColor 主肤色", "skinSubColor 副肤色", "sunburnColor 晒痕",
            "nipColor 乳首", "nailColor 指甲", "underhairColor 阴毛"
        };

        internal static readonly string[] SkinDetailFields =
        {
            "skinId 肤色种类", "detailId 细节种类", "nipId 乳首种类",
            "underhairId 阴毛种类", "sunburnId 晒痕种类", "typeBone 体型骨",
            "skinGlossPower 皮肤光泽", "detailPower 细节强度",
            "nipGlossPower 乳首光泽", "nailGlossPower 指甲光泽", "areolaSize 乳晕大小",
            "paintId 涂装ID", "paintLayoutId 涂装布局", "paintColor 涂装颜色", "paintLayout 涂装位置",
            "drawAddLine 新增线条"
        };
    }
}
