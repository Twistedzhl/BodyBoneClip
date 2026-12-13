using System;
using System.Globalization;

namespace UnifiedClipboard
{
    internal enum UiLang
    {
        Zh = 0,
        En = 1
    }

    /// <summary>
    /// Minimal bilingual layer: Chinese is the default, the window has a ZH/EN toggle, and the
    /// choice is persisted to the cfg (<c>General/Language</c>).
    ///
    /// Only the UI is translated here. Names that come from the shared rule tables (the 44 body
    /// sliders, bone keywords, material names) are data, not chrome: they are shown in the same
    /// form in both languages so the help panel can never disagree with what the engine acts on.
    /// </summary>
    internal static class Loc
    {
        internal static UiLang Lang = UiLang.Zh;

        internal static string T(string zh, string en)
        {
            return Lang == UiLang.Zh ? zh : (string.IsNullOrEmpty(en) ? zh : en);
        }

        /// <summary>Format helper: picks the string for the current language, then formats it.</summary>
        internal static string F(string zh, string en, params object[] args)
        {
            return string.Format(CultureInfo.InvariantCulture, T(zh, en), args);
        }

        internal static void Load()
        {
            var cfg = UnifiedClipboardPlugin.LanguageConfig;
            string v = ReferenceEquals(cfg, null) ? "zh" : cfg.Value;
            Lang = (!string.IsNullOrEmpty(v) && v.Trim().ToLowerInvariant().StartsWith("en"))
                ? UiLang.En : UiLang.Zh;
        }

        internal static void Set(UiLang lang)
        {
            Lang = lang;
            var cfg = UnifiedClipboardPlugin.LanguageConfig;
            if (!ReferenceEquals(cfg, null))
            {
                string want = lang == UiLang.En ? "en" : "zh";
                if (cfg.Value != want) cfg.Value = want;
            }
        }

        /// <summary>True when English should be used. Read by the help panel generator.</summary>
        internal static bool IsEn { get { return Lang == UiLang.En; } }
    }
}
