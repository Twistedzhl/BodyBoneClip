using System;
using System.Reflection;

namespace UnifiedClipboard
{
    /// <summary>
    /// Sideloader's <c>ResolveInfo</c> — the only identity of a mod-provided ChaList entry that is
    /// both UNIQUE and STABLE across game launches (measured 2026-12-28, skill.md §106):
    ///
    ///   * GUID      — the mod's manifest GUID (never changes between launches)
    ///   * Slot      — the entry's original id inside that mod's own list file (never changes)
    ///   * LocalSlot — the id this session assigned to it (shifts on every launch)
    ///
    /// Mod ids get a fresh number per session (one global delta), so the name was the only handle
    /// we had — but names repeat (`mt_mole` holds five 「タイプＮ」) and that forced a rank
    /// tiebreaker.  (GUID, Slot, CategoryNo) has neither problem.
    ///
    /// Reached through reflection only: the clipboard must keep working on installs without
    /// Sideloader (every lookup then answers "no" and the name/rank path takes over).
    /// </summary>
    internal static class SideloaderIdentity
    {
        private static bool _scanned;
        private static Type _categoryEnum;     // ChaListDefine.CategoryNo
        private static MethodInfo _byLocalSlot; // TryGetResolutionInfo(CategoryNo, int)         -> ResolveInfo
        private static MethodInfo _bySlot;      // TryGetResolutionInfo(int, CategoryNo, string) -> ResolveInfo

        private static void Ensure()
        {
            if (_scanned) return;
            _scanned = true;
            try
            {
                Type resolver = null;
                Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < asms.Length; i++)
                {
                    Type t = null;
                    try { t = asms[i].GetType("Sideloader.AutoResolver.UniversalAutoResolver", false); }
                    catch { }
                    if (t != null) { resolver = t; break; }
                }
                if (resolver == null) return;

                MethodInfo[] methods = resolver.GetMethods(BindingFlags.Static | BindingFlags.Public);
                for (int i = 0; i < methods.Length; i++)
                {
                    MethodInfo m = methods[i];
                    if (m.Name != "TryGetResolutionInfo") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 2 && ps[0].ParameterType.IsEnum && ps[1].ParameterType == typeof(int))
                    {
                        _byLocalSlot = m;
                        _categoryEnum = ps[0].ParameterType;
                    }
                    else if (ps.Length == 3 && ps[0].ParameterType == typeof(int)
                             && ps[1].ParameterType.IsEnum && ps[2].ParameterType == typeof(string))
                    {
                        _bySlot = m;
                    }
                }
            }
            catch { _byLocalSlot = null; _bySlot = null; _categoryEnum = null; }
        }

        /// <summary>This session's id → (mod GUID, slot inside the mod's list). False when the entry
        /// is not a Sideloader item, or Sideloader is not loaded.</summary>
        internal static bool TryGetIdentity(int category, int localSlot, out string guid, out int slot)
        {
            guid = null;
            slot = -1;
            Ensure();
            if (object.ReferenceEquals(_byLocalSlot, null) || object.ReferenceEquals(_categoryEnum, null)) return false;
            try
            {
                object ri = _byLocalSlot.Invoke(null, new object[]
                {
                    Enum.ToObject(_categoryEnum, category), localSlot
                });
                if (object.ReferenceEquals(ri, null)) return false;
                object g = UnifiedEngine.Get(ri, "GUID");
                object s = UnifiedEngine.Get(ri, "Slot");
                if (object.ReferenceEquals(g, null) || object.ReferenceEquals(s, null)) return false;
                string gs = Convert.ToString(g);
                if (string.IsNullOrEmpty(gs)) return false;
                guid = gs;
                slot = Convert.ToInt32(s);
                return true;
            }
            catch { return false; }
        }

        /// <summary>(mod GUID, slot) → the id this session gave that entry, or -1 when the entry is
        /// missing (mod not installed) or Sideloader is not loaded.</summary>
        internal static int ResolveBySlot(int category, int slot, string guid)
        {
            Ensure();
            if (object.ReferenceEquals(_bySlot, null) || object.ReferenceEquals(_categoryEnum, null)
                || string.IsNullOrEmpty(guid)) return -1;
            try
            {
                object ri = _bySlot.Invoke(null, new object[]
                {
                    slot, Enum.ToObject(_categoryEnum, category), guid
                });
                if (object.ReferenceEquals(ri, null)) return -1;
                object ls = UnifiedEngine.Get(ri, "LocalSlot");
                if (object.ReferenceEquals(ls, null)) return -1;
                return Convert.ToInt32(ls);
            }
            catch { return -1; }
        }
    }
}
