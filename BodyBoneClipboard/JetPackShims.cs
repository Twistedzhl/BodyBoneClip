using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using ParadoxNotion.Serialization;
using UnityEngine;

namespace UnifiedClipboard
{
    /// <summary>
    /// Standalone replacements for the JetPack utility methods used by the clipboard code,
    /// ported from AccClip's verified JetPackShims (zero JetPack dependency).
    /// </summary>
    internal static class JetPackShims
    {
        // ---- WaitForEndOfFrame singleton (replaces Toolbox.WaitForEndOfFrame) ----
        internal static readonly WaitForEndOfFrame WaitForEndOfFrame = new WaitForEndOfFrame();

        // ---- GetFullName (replaces JetPack.Extensions.GetFullName / GetFullname) ----
        /// <summary>
        /// Null-safe character full name accessor.
        /// Returns the character's display name, or a diagnostic string if any link in the chain is null.
        /// </summary>
        internal static string GetFullName(ChaControl chaCtrl)
        {
            if (object.ReferenceEquals(chaCtrl, null)) return "(null ChaControl)";
            if (object.ReferenceEquals(chaCtrl.chaFile, null)) return "(no chaFile)";
            if (object.ReferenceEquals(chaCtrl.chaFile.parameter, null)) return "(no parameter)";
            if (object.ReferenceEquals(chaCtrl.chaFile.parameter.fullname, null)) return "(no fullname)";
            string name = chaCtrl.chaFile.parameter.fullname.Trim();
            if (string.IsNullOrEmpty(name)) return "(empty fullname)";
            return name;
        }

        // ---- JsonClone (replaces JetPack.Toolbox.JsonClone / JsonClone<T>) ----
        /// <summary>
        /// Deep-clone an object using ParadoxNotion JSONSerializer round-trip.
        /// Returns null if input is null.
        /// </summary>
        internal static object JsonClone(object obj)
        {
            if (object.ReferenceEquals(obj, null)) return null;
            try
            {
                string json = JSONSerializer.Serialize(obj.GetType(), obj, false, null);
                return JSONSerializer.Deserialize(obj.GetType(), json, null, null);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Deep-clone a typed object using ParadoxNotion JSONSerializer round-trip.
        /// Returns default(T) if input is null or serialization fails.
        /// </summary>
        internal static T JsonClone<T>(T obj)
        {
            if (object.ReferenceEquals(obj, null)) return default(T);
            try
            {
                string json = JSONSerializer.Serialize(typeof(T), obj, false, null);
                object result = JSONSerializer.Deserialize(typeof(T), json, null, null);
                if (object.ReferenceEquals(result, null)) return default(T);
                return (T)result;
            }
            catch
            {
                return default(T);
            }
        }

        // ---- ListElementAt (replaces JetPack.Extensions.RefElementAt / RefElementAt<T>) ----
        /// <summary>
        /// Safely get an element from an IList by index, with bounds checking.
        /// Returns null if the list is null, index is out of bounds, or the list is not an IList.
        /// </summary>
        internal static object ListElementAt(object list, int index)
        {
            if (object.ReferenceEquals(list, null)) return null;
            IList l = list as IList;
            if (object.ReferenceEquals(l, null)) return null;
            if (index < 0 || index >= l.Count) return null;
            return l[index];
        }

        // ---- DictTryGetValue (replaces JetPack.Extensions.RefTryGetValue / RefTryGetValue<T>) ----
        /// <summary>
        /// Safely get a value from an IDictionary by key using reflection-safe access.
        /// Returns null if the dictionary is null, key not found, or the object is not an IDictionary.
        /// </summary>
        internal static object DictTryGetValue(object dict, object key)
        {
            if (object.ReferenceEquals(dict, null)) return null;
            IDictionary d = dict as IDictionary;
            if (object.ReferenceEquals(d, null)) return null;
            if (!d.Contains(key)) return null;
            return d[key];
        }

        // ---- GetPluginInstance (replaces JetPack.Toolbox.GetPluginInstance) ----
        /// <summary>
        /// Get a plugin instance by GUID using Chainloader.
        /// Returns null if the plugin is not installed.
        /// </summary>
        internal static BaseUnityPlugin GetPluginInstance(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return null;
            PluginInfo info;
            if (Chainloader.PluginInfos.TryGetValue(guid, out info))
            {
                if (!object.ReferenceEquals(info, null) && !object.ReferenceEquals(info.Instance, null))
                    return info.Instance;
            }
            return null;
        }

        // ---- IsNullOrWhiteSpace (replaces JetPack.NullCheck.IsNullOrWhiteSpace) ----
        /// <summary>
        /// .NET 3.5 compatible IsNullOrWhiteSpace check.
        /// string.IsNullOrWhiteSpace does not exist in .NET 3.5 / Unity Mono.
        /// </summary>
        internal static bool IsNullOrWhiteSpace(string s)
        {
            if (string.IsNullOrEmpty(s)) return true;
            for (int i = 0; i < s.Length; i++)
            {
                if (!char.IsWhiteSpace(s[i])) return false;
            }
            return true;
        }
}
}
