using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace UnifiedClipboard
{
    /// <summary>
    /// Mod-provided list ids are NOT stable across game launches.
    ///
    /// Measured on this install (2026-12-13): the nipple list (ChaListDefine.CategoryNo.mt_nip)
    /// held the same 245 entries with the same names before and after one restart, but 238 of the
    /// ids had moved (100019208 "Gal nipples" became 100019491 — the whole mod block shifted by
    /// +283; the seven base entries 0..6 stayed put). Something in the mod chain registers those
    /// entries at runtime and numbers them per session, so a snapshot that stores only the number
    /// points at a different entry — or at nothing — the next time the game starts. That is exactly
    /// the "last session's data shows 未选择, this session's is fine" report.
    ///
    /// So a snapshot remembers the entry NAME (plus the category it was found in) for every
    /// mod-range id, and the apply re-resolves the current id from that name.
    /// </summary>
    internal static class ChaListIds
    {
        /// <summary>Game content ids are small; everything at or above this comes from a mod.</summary>
        internal const int ModIdMin = 100000000;

        /// <summary>Best-guess category per field (verified against ChaListDefine.CategoryNo).
        /// A guess is only used when that category really does contain the id; otherwise the
        /// lookup falls back to scanning every category, so a wrong guess costs time, not data.</summary>
        private static readonly Dictionary<string, int> BodyCategories = new Dictionary<string, int>
        {
            { "skinId", 420 },       // mt_body_detail
            { "detailId", 420 },
            { "nipId", 423 },        // mt_nip
            { "underhairId", 424 },  // mt_underhair
            { "sunburnId", 422 },    // mt_sunburn
        };

        private static readonly Dictionary<string, int> FaceCategories = new Dictionary<string, int>
        {
            { "headId", 100 },         // bo_head
            { "skinId", 400 },         // mt_face_detail
            { "detailId", 400 },
            { "eyebrowId", 406 },      // mt_eyebrow
            { "noseId", 414 },         // mt_nose
            { "whiteId", 407 },        // mt_eye_white
            { "hlUpId", 410 },         // mt_eye_hi_up
            { "hlDownId", 411 },       // mt_eye_hi_down
            { "eyelineUpId", 412 },    // mt_eyeline_up
            { "eyelineDownId", 413 },  // mt_eyeline_down
            { "moleId", 415 },         // mt_mole
            { "lipLineId", 404 },      // mt_lipline
        };

        /// <summary>妆容 (ChaFileMakeup) categories; the paint layer id is mt_face_paint (405).</summary>
        private static readonly Dictionary<string, int> MakeupCategories = new Dictionary<string, int>
        {
            { "eyeshadowId", 401 },    // mt_eyeshadow
            { "cheekId", 402 },        // mt_cheek
            { "lipId", 403 },          // mt_lip
        };

        /// <summary>Capture side: remember the name of a mod-range id (no-op for small ids).</summary>
        internal static void Remember(object cha, UnifiedSnapshot snap, string scope, string field, int id)
        {
            if (object.ReferenceEquals(snap, null)) return;
            if (id < ModIdMin) return;
            try
            {
                IDictionary cats = Categories(cha);
                if (object.ReferenceEquals(cats, null)) return;

                int hint = Hint(scope, field);
                string name;
                int cat;
                if (hint >= 0 && TryName(cats, hint, id, out name))
                {
                    cat = hint;
                }
                else if (!ScanForId(cats, id, out cat, out name))
                {
                    return;
                }
                if (string.IsNullOrEmpty(name)) return;

                string key = scope + ":" + field;
                snap.ListNames[key] = name;
                snap.ListCats[key] = cat;
                snap.ListRanks[key] = RankInCategory(cats, cat, id, name);

                // 2026-12-28 (§106): also remember Sideloader's stable identity — GUID (mod manifest) +
                // Slot (id inside the mod's own list file).  (GUID, Slot, CategoryNo) is unique AND
                // survives restarts; the name+rank path stays as the fallback for entries that have
                // no ResolveInfo or installs without Sideloader.
                string swGuid;
                int swSlot;
                if (SideloaderIdentity.TryGetIdentity(cat, id, out swGuid, out swSlot))
                {
                    snap.ListGuids[key] = swGuid;
                    snap.ListSlots[key] = swSlot;
                }
            }
            catch { }
        }

        /// <summary>Apply side: turn the snapshot's (possibly stale) id back into a current one.</summary>
        internal static int Resolve(object cha, UnifiedSnapshot snap, string scope, string field, int id)
        {
            if (object.ReferenceEquals(snap, null) || id < ModIdMin) return id;
            try
            {
                string key = scope + ":" + field;
                string name;
                if (!snap.ListNames.TryGetValue(key, out name) || string.IsNullOrEmpty(name)) return id;

                IDictionary cats = Categories(cha);
                if (object.ReferenceEquals(cats, null)) return id;

                int cat;
                if (!snap.ListCats.TryGetValue(key, out cat)) cat = -1;
                int hint = Hint(scope, field);

                // ---- 1) is the stored id STILL that entry? then keep it untouched ----
                // This is the 2026-12-27 regression fix.  Names repeat (five タイプＮ in mt_mole),
                // so looking the name up unconditionally turned "apply my own backup to myself"
                // into "mole changed to another タイプＮ".  Same session = same numbering, so the
                // stored id matching the recorded name proves the entry is right.
                string liveName;
                if (cat >= 0 && TryName(cats, cat, id, out liveName) && liveName == name) return id;
                if (hint >= 0 && hint != cat && TryName(cats, hint, id, out liveName) && liveName == name) return id;

                // ---- 1.5) Sideloader identity (2026-12-28, skill.md §106) ----
                // (GUID, Slot, CategoryNo) is the only identity that is both unique and stable across
                // launches — it also survives duplicate names (mt_mole's five タイプＮ).  Validate the
                // entry's NAME when we recorded one: a mod that reordered its list keeps the GUID but
                // shifts what every Slot means, and that must fall through to the name path instead of
                // silently restoring a different item.
                string gGuid;
                int gSlot;
                if (!object.ReferenceEquals(snap.ListGuids, null) && !object.ReferenceEquals(snap.ListSlots, null)
                    && snap.ListGuids.TryGetValue(key, out gGuid) && !string.IsNullOrEmpty(gGuid)
                    && snap.ListSlots.TryGetValue(key, out gSlot))
                {
                    int useCat = cat >= 0 ? cat : hint;
                    if (useCat >= 0)
                    {
                        int byId = SideloaderIdentity.ResolveBySlot(useCat, gSlot, gGuid);
                        if (byId >= 0)
                        {
                            string gName;
                            if (TryName(cats, useCat, byId, out gName) && gName == name)
                            {
                                if (byId != id)
                                    UnifiedClipboardPlugin.LogInfo("[Unified] 列表 id 按 GUID+Slot 重新解析: "
                                        + field + " " + id + " → " + byId + "（" + name + "，"
                                        + gGuid + "#" + gSlot + "）");
                                return byId;
                            }
                            UnifiedClipboardPlugin.LogWarning("[Unified] GUID+Slot 指到的条目名称不符（" + field
                                + ": 期望 " + name + "，实际 " + (gName ?? "?") + "），改按名称解析");
                        }
                    }
                }

                // ---- 2) collect every entry carrying that name ----
                List<int> cand = IdsNamed(cats, cat, name);
                if (cand.Count == 0 && hint >= 0 && hint != cat) cand = IdsNamed(cats, hint, name);
                if (cand.Count == 0) cand = IdsNamedAll(cats, name);

                if (cand.Count == 0)
                {
                    UnifiedClipboardPlugin.LogWarning("[Unified] 列表条目已不存在，按原 id 写入: "
                        + field + "=" + id + "（" + name + "，提供它的 mod 可能已移除）");
                    return id;
                }
                if (cand.Contains(id)) return id;   // still valid, just in another category

                // ---- 3) pick among same-named entries ----
                // All mod ids shift by one global delta per launch, so the order inside a
                // same-name group is preserved; the rank captured in Remember is the tiebreaker.
                int rank;
                int found;
                if (snap.ListRanks.TryGetValue(key, out rank) && rank >= 0 && rank < cand.Count)
                {
                    found = cand[rank];
                    if (cand.Count > 1)
                        UnifiedClipboardPlugin.LogInfo("[Unified] 同名条目 " + cand.Count + " 个，按记录序号 "
                            + rank + " 取第 " + (rank + 1) + " 个（" + name + "）");
                }
                else if (cand.Count == 1)
                {
                    found = cand[0];
                }
                else
                {
                    found = Nearest(cand, id);
                    UnifiedClipboardPlugin.LogWarning("[Unified] 同名条目 " + cand.Count + " 个且没有序号记录，"
                        + "按最接近的 id 选择: " + field + " " + id + " → " + found + "（" + name + "）");
                }

                if (found != id)
                {
                    UnifiedClipboardPlugin.LogInfo("[Unified] 列表 id 按名称重新解析: "
                        + field + " " + id + " → " + found + "（" + name + "，mod id 每次启动会变）");
                }
                return found;
            }
            catch { return id; }
        }

        private static int Hint(string scope, string field)
        {
            Dictionary<string, int> map = scope == "face" ? FaceCategories
                : scope == "makeup" ? MakeupCategories : BodyCategories;
            int v;
            if (map.TryGetValue(field, out v)) return v;
            // 妆容 paint layers: "paintId0" / "paintId1" (ChaFileMakeup.paintId), mt_face_paint.
            if (scope == "makeup" && field.StartsWith("paintId", StringComparison.Ordinal)) return 405;
            return -1;
        }

        /// <summary>ChaListControl, reached through the character (KK keeps it on ChaInfo.lstCtrl).</summary>
        private static IDictionary Categories(object cha)
        {
            if (object.ReferenceEquals(cha, null)) return null;
            object listCtrl = UnifiedEngine.Get(cha, "chaListCtrl");
            if (object.ReferenceEquals(listCtrl, null)) listCtrl = UnifiedEngine.Get(cha, "lstCtrl");
            if (object.ReferenceEquals(listCtrl, null)) return null;
            return UnifiedEngine.Get(listCtrl, "dictListInfo") as IDictionary;
        }

        private static IDictionary Items(IDictionary cats, int category)
        {
            if (object.ReferenceEquals(cats, null) || category < 0) return null;
            foreach (DictionaryEntry e in cats)
            {
                if (Convert.ToInt32(e.Key) != category) continue;
                return e.Value as IDictionary;
            }
            return null;
        }

        private static bool TryName(IDictionary cats, int category, int id, out string name)
        {
            name = null;
            IDictionary items = Items(cats, category);
            if (object.ReferenceEquals(items, null) || !items.Contains(id)) return false;
            name = NameOf(items[id]);
            return !string.IsNullOrEmpty(name);
        }

        private static bool ScanForId(IDictionary cats, int id, out int category, out string name)
        {
            category = -1;
            name = null;
            foreach (DictionaryEntry e in cats)
            {
                var items = e.Value as IDictionary;
                if (object.ReferenceEquals(items, null) || !items.Contains(id)) continue;
                string nm = NameOf(items[id]);
                if (string.IsNullOrEmpty(nm)) continue;
                category = Convert.ToInt32(e.Key);
                name = nm;
                return true;
            }
            return false;
        }

        private static int RankInCategory(IDictionary cats, int category, int id, string name)
        {
            if (string.IsNullOrEmpty(name)) return -1;
            if (category >= 0)
            {
                List<int> same = IdsNamed(cats, category, name);
                int idx = same.IndexOf(id);
                if (idx >= 0) return idx;
            }
            List<int> all = IdsNamedAll(cats, name);
            return all.IndexOf(id);
        }

        /// <summary>Ids of the entries called <paramref name="name"/> in one category, ascending.</summary>
        private static List<int> IdsNamed(IDictionary cats, int category, string name)
        {
            var ids = new List<int>();
            if (category < 0 || string.IsNullOrEmpty(name)) return ids;
            IDictionary items = Items(cats, category);
            if (object.ReferenceEquals(items, null)) return ids;
            foreach (DictionaryEntry e in items)
                if (NameOf(e.Value) == name) ids.Add(Convert.ToInt32(e.Key));
            ids.Sort();
            return ids;
        }

        private static List<int> IdsNamedAll(IDictionary cats, string name)
        {
            var ids = new List<int>();
            if (string.IsNullOrEmpty(name)) return ids;
            foreach (DictionaryEntry c in cats)
            {
                var items = c.Value as IDictionary;
                if (object.ReferenceEquals(items, null)) continue;
                foreach (DictionaryEntry e in items)
                    if (NameOf(e.Value) == name) ids.Add(Convert.ToInt32(e.Key));
            }
            ids.Sort();
            return ids;
        }

        /// <summary>Closest candidate to the recorded id (last resort when no rank was stored).</summary>
        private static int Nearest(List<int> cand, int id)
        {
            int best = cand[0];
            long bestD = Math.Abs((long)cand[0] - id);
            for (int i = 1; i < cand.Count; i++)
            {
                long d = Math.Abs((long)cand[i] - id);
                if (d < bestD) { bestD = d; best = cand[i]; }
            }
            return best;
        }

        /// <summary>ListInfoBase.Name (KK) — property on newer builds, field on older ones.</summary>
        private static string NameOf(object entry)
        {
            if (object.ReferenceEquals(entry, null)) return null;
            object v = UnifiedEngine.Get(entry, "Name");
            if (object.ReferenceEquals(v, null)) v = UnifiedEngine.Get(entry, "name");
            return object.ReferenceEquals(v, null) ? null : Convert.ToString(v);
        }
    }
}
