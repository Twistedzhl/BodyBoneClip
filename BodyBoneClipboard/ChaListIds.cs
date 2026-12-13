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

                // Same category first (the entry may have been renamed but kept its slot), then
                // the category recorded at capture time, then anywhere.
                int found = FindByName(cats, cat, name);
                if (found < 0) found = FindByName(cats, Hint(scope, field), name);
                if (found < 0) found = FindByName(cats, -1, name);

                if (found < 0)
                {
                    UnifiedClipboardPlugin.LogWarning("[Unified] 列表条目已不存在，按原 id 写入: "
                        + field + "=" + id + "（" + name + "，提供它的 mod 可能已移除）");
                    return id;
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
            Dictionary<string, int> map = scope == "face" ? FaceCategories : BodyCategories;
            int v;
            return map.TryGetValue(field, out v) ? v : -1;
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

        private static int FindByName(IDictionary cats, int category, string name)
        {
            if (string.IsNullOrEmpty(name)) return -1;
            if (category >= 0)
            {
                IDictionary only = Items(cats, category);
                if (!object.ReferenceEquals(only, null))
                {
                    foreach (DictionaryEntry e in only)
                        if (NameOf(e.Value) == name) return Convert.ToInt32(e.Key);
                }
            }
            foreach (DictionaryEntry c in cats)
            {
                var items = c.Value as IDictionary;
                if (object.ReferenceEquals(items, null)) continue;
                foreach (DictionaryEntry e in items)
                    if (NameOf(e.Value) == name) return Convert.ToInt32(e.Key);
            }
            return -1;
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
