using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace UnifiedClipboard
{
    /// <summary>
    /// Reads and writes UncensorSelector's body choice (KK_UncensorSelector 3.12.3, skill.md §107).
    ///
    /// The choice lives in <c>KK_Plugins.UncensorSelector+UncensorSelectorController.BodyGUID</c>
    /// (an internal property). UncensorSelector writes it into the card's extended data when the
    /// card is saved (<c>OnCardBeingSaved</c>) and re-applies it on load (<c>OnReload</c> ends with
    /// <c>UpdateUncensor()</c>) — which is why the value has to be set BEFORE BB Clip's temp-card
    /// reload, not after it.
    ///
    /// Reflection only: without UncensorSelector every call answers "unavailable" and the window
    /// simply does not offer the picker.
    /// </summary>
    internal static class UncensorBodySupport
    {
        internal sealed class Entry
        {
            internal string Guid = "";
            internal string DisplayName = "";
            internal int Sex;   // 0 = male, 1 = female
        }

        private static bool _scanned;
        private static Type _pluginType;       // KK_Plugins.UncensorSelector
        private static Type _controllerType;   // KK_Plugins.UncensorSelector+UncensorSelectorController
        private static PropertyInfo _bodyGuid; // internal string BodyGUID { get; set; }
        private static MethodInfo _updateUncensor;

        private static void Ensure()
        {
            if (_scanned) return;
            _scanned = true;
            try
            {
                Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < asms.Length && object.ReferenceEquals(_pluginType, null); i++)
                {
                    try { _pluginType = asms[i].GetType("KK_Plugins.UncensorSelector", false); }
                    catch { }
                }
                if (object.ReferenceEquals(_pluginType, null)) return;

                _controllerType = _pluginType.GetNestedType("UncensorSelectorController",
                    BindingFlags.Public | BindingFlags.NonPublic);
                if (object.ReferenceEquals(_controllerType, null)) return;

                _bodyGuid = _controllerType.GetProperty("BodyGUID",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                _updateUncensor = _controllerType.GetMethod("UpdateUncensor",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            }
            catch
            {
                _pluginType = null;
                _controllerType = null;
                _bodyGuid = null;
                _updateUncensor = null;
            }
        }

        internal static bool Available
        {
            get
            {
                Ensure();
                return !object.ReferenceEquals(_controllerType, null) && !object.ReferenceEquals(_bodyGuid, null);
            }
        }

        /// <summary>Every body the user can pick (from UncensorSelector's own BodyDictionary).</summary>
        internal static List<Entry> List()
        {
            var list = new List<Entry>();
            Ensure();
            if (object.ReferenceEquals(_pluginType, null)) return list;
            try
            {
                FieldInfo f = _pluginType.GetField("BodyDictionary", BindingFlags.Static | BindingFlags.Public);
                IDictionary dict = object.ReferenceEquals(f, null) ? null : f.GetValue(null) as IDictionary;
                if (object.ReferenceEquals(dict, null)) return list;
                foreach (DictionaryEntry kv in dict)
                {
                    object data = kv.Value;
                    if (object.ReferenceEquals(data, null)) continue;
                    string guid = Convert.ToString(kv.Key) ?? "";
                    if (guid.Length == 0) continue;
                    var e = new Entry();
                    e.Guid = guid;
                    string display = Convert.ToString(Member(data, "DisplayName"));
                    e.DisplayName = string.IsNullOrEmpty(display) ? guid : display;
                    try
                    {
                        object sex = Member(data, "Sex");
                        if (!object.ReferenceEquals(sex, null)) e.Sex = Convert.ToInt32(sex);
                    }
                    catch { }
                    list.Add(e);
                }
            }
            catch { }
            list.Sort(delegate (Entry a, Entry b)
            {
                int c = string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
                return c != 0 ? c : string.Compare(a.Guid, b.Guid, StringComparison.OrdinalIgnoreCase);
            });
            return list;
        }

        internal static string DisplayNameOf(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return "";
            List<Entry> all = List();
            for (int i = 0; i < all.Count; i++)
                if (string.Equals(all[i].Guid, guid, StringComparison.Ordinal)) return all[i].DisplayName;
            return guid;
        }

        private static object Controller(ChaControl cha)
        {
            if (object.ReferenceEquals(cha, null)) return null;
            Ensure();
            if (object.ReferenceEquals(_controllerType, null)) return null;
            try { return cha.GetComponent(_controllerType); }
            catch { return null; }
        }

        /// <summary>BodyGUID this character currently carries ("" when it uses the default body).</summary>
        internal static string CurrentGuid(ChaControl cha)
        {
            object ctrl = Controller(cha);
            if (object.ReferenceEquals(ctrl, null) || object.ReferenceEquals(_bodyGuid, null)) return "";
            try { return Convert.ToString(_bodyGuid.GetValue(ctrl, null)) ?? ""; }
            catch { return ""; }
        }

        /// <summary>Write the choice onto the controller (no rebuild — see <see cref="NotifyChange"/>).</summary>
        internal static bool SetGuid(ChaControl cha, string guid)
        {
            object ctrl = Controller(cha);
            if (object.ReferenceEquals(ctrl, null) || object.ReferenceEquals(_bodyGuid, null)) return false;
            try
            {
                MethodInfo setter = _bodyGuid.GetSetMethod(true);
                if (!object.ReferenceEquals(setter, null)) setter.Invoke(ctrl, new object[] { guid });
                else _bodyGuid.SetValue(ctrl, guid, null);
                return true;
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] UncensorSelector BodyGUID 写入失败: " + ex.Message);
                return false;
            }
        }

        /// <summary>Ask UncensorSelector to rebuild the body with the current BodyGUID.</summary>
        internal static void NotifyChange(ChaControl cha)
        {
            object ctrl = Controller(cha);
            if (object.ReferenceEquals(ctrl, null) || object.ReferenceEquals(_updateUncensor, null)) return;
            try { _updateUncensor.Invoke(ctrl, null); }
            catch (Exception ex) { UnifiedClipboardPlugin.LogWarning("[Unified] UpdateUncensor 调用失败: " + ex.Message); }
        }

        /// <summary>
        /// Set the chosen body and make it take effect immediately. Used when no character reload
        /// follows the apply; with a reload the card round trip does both for us.
        /// </summary>
        internal static bool Apply(ChaControl cha, string guid)
        {
            if (!SetGuid(cha, guid)) return false;
            NotifyChange(cha);
            return true;
        }

        /// <summary>
        /// After the temp-card reload: the reload re-reads BodyGUID from the card, so if the card
        /// save did not capture our value the choice silently reverted. Re-assert it, and only ask
        /// for a rebuild when it really is different (the normal case already ran UpdateUncensor
        /// inside UncensorSelector's own OnReload).
        /// </summary>
        internal static void EnsureAfterReload(ChaControl cha)
        {
            if (!UnifiedClipboardPlugin.ReplaceUncensorBody) return;
            string want = UnifiedClipboardPlugin.UncensorBodyGuid;
            if (string.IsNullOrEmpty(want) || !Available) return;
            try
            {
                string cur = CurrentGuid(cha);
                if (string.Equals(cur, want, StringComparison.Ordinal)) return;
                if (object.ReferenceEquals(Controller(cha), null)) return;
                UnifiedClipboardPlugin.LogInfo("[Unified] UncensorSelector 身体在重读后补写: "
                    + (cur.Length == 0 ? "(default)" : cur) + " → " + want);
                SetGuid(cha, want);
                NotifyChange(cha);
            }
            catch { }
        }

        private static object Member(object obj, string name)
        {
            try
            {
                Type t = obj.GetType();
                FieldInfo f = t.GetField(name);
                if (!object.ReferenceEquals(f, null)) return f.GetValue(obj);
                PropertyInfo p = t.GetProperty(name);
                return object.ReferenceEquals(p, null) ? null : p.GetValue(obj, null);
            }
            catch { return null; }
        }
    }
}
