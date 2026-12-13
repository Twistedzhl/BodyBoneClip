using System;
using System.Collections.Generic;
using KKAPI;
using KKAPI.Chara;
using KKAPI.Maker;
using KKAPI.Studio.SaveLoad;
using Studio;
using UnityEngine;

namespace UnifiedClipboard
{
    /// <summary>
    /// Per-character "card default" for the two live scalars (身高 / 头部大小), 2026-11-30.
    ///
    /// WHY: the 默认 buttons used to write the GAME default 0.5. That is not what the user means by
    /// 默认 — they mean "the value the character had when its card was read", because after applying
    /// another character's snapshot there is no way back to the author's own proportions (the card
    /// on disk is not re-read, and 0.5 is a different character).
    ///
    /// So the values are remembered ONCE per "card read":
    ///   * Maker  — <see cref="MakerAPI.ChaFileLoaded"/> (a new card = a new baseline; overwrite).
    ///              Entering Maker with an existing character seeds it if nothing was recorded yet.
    ///   * Studio — <see cref="StudioSaveLoadApi.SceneLoad"/> for Load/Import (every character the
    ///              scene card carries is recorded, overwrite). Clear drops everything.
    ///              Deleting a character drops just that one.
    ///
    /// The record is taken from <c>chaFile.custom.body.shapeValueBody</c>, i.e. the CARD's data, not
    /// the live shape: a Pushup recalculation rewrites the live sliders, and reading those would
    /// record whatever a previous apply left behind.
    ///
    /// NEVER recorded from a reload we caused ourselves (<see cref="Suppressed"/>) and never for a
    /// character we already wrote to (<see cref="MarkApplied"/>) — otherwise the "default" would
    /// silently become the snapshot we just applied.
    /// </summary>
    internal static class ScalarBaseline
    {
        /// <summary>Body slider index of 身高.</summary>
        internal const int HeightIndex = UnifiedEngine.HeightIndex;

        /// <summary>Body slider index of 头部大小.</summary>
        internal const int HeadSizeIndex = UnifiedEngine.HeadSizeIndex;

        private sealed class Entry
        {
            internal float Height;
            internal float HeadSize;
            internal string Source;
        }

        private static readonly Dictionary<ChaControl, Entry> _map = new Dictionary<ChaControl, Entry>();
        private static readonly HashSet<ChaControl> _written = new HashSet<ChaControl>();

        /// <summary>
        /// Per-character "something re-read this character" counter (2026-11-30). The window uses
        /// it to refresh the two live sliders.
        ///
        /// WHY a counter and not an object identity check: the game REPLACES a Studio character's
        /// data IN PLACE — <c>OCIChar.ChangeChara</c> does <c>charInfo.chaFile.LoadCharaFile(...)</c>
        /// on the SAME ChaControl. The window's "target changed" test therefore never fires, and the
        /// 身高/头部大小 sliders kept showing the previous character's values until the user
        /// selected another object and came back.
        /// </summary>
        private static readonly Dictionary<ChaControl, int> _revision = new Dictionary<ChaControl, int>();

        internal static int Revision(ChaControl cha)
        {
            if (object.ReferenceEquals(cha, null)) return 0;
            int v;
            return _revision.TryGetValue(cha, out v) ? v : 0;
        }

        private static void BumpRevision(ChaControl cha)
        {
            if (object.ReferenceEquals(cha, null)) return;
            int v;
            _revision.TryGetValue(cha, out v);
            _revision[cha] = v + 1;
        }

        /// <summary>True while MY OWN temp-card reload is running. KKAPI's reload hooks fire from
        /// it, and recording there would store the values an apply just wrote.</summary>
        internal static bool Suppressed;

        internal static int Count { get { return _map.Count; } }

        /// <summary>Record the character's current card values.
        /// <paramref name="overwrite"/> false keeps an existing record (used for the
        /// "entered Maker with a character" seed). Returns true when a record exists afterwards.</summary>
        internal static bool Record(ChaControl cha, string source, bool overwrite)
        {
            if (object.ReferenceEquals(cha, null)) return false;
            if (!overwrite && _map.ContainsKey(cha)) return true;

            float height, headSize;
            if (!UnifiedEngine.ReadLiveBodySlider(cha, HeightIndex, out height)) return false;
            if (!UnifiedEngine.ReadLiveBodySlider(cha, HeadSizeIndex, out headSize)) return false;

            var e = new Entry { Height = height, HeadSize = headSize, Source = source };
            _map[cha] = e;
            // A new baseline is also a "this character was re-read" signal for the live sliders.
            BumpRevision(cha);
            UnifiedClipboardPlugin.Detail(string.Format(
                "[Unified] 记录默认值({0}): 身高 {1:F3} / 头部大小 {2:F3}", source, height, headSize));
            return true;
        }

        /// <summary>
        /// The remembered default for one of the two scalars. When nothing was recorded yet and this
        /// character has never been written by us, the CURRENT value is taken as the baseline — that
        /// covers characters added in Studio after the scene was loaded. Returns false when there is
        /// no trustworthy baseline (we already wrote to it and never saw its card).
        /// </summary>
        internal static bool TryGet(ChaControl cha, int bodyIndex, out float value)
        {
            value = 0.5f;
            if (object.ReferenceEquals(cha, null)) return false;

            Entry e;
            if (!_map.TryGetValue(cha, out e))
            {
                if (_written.Contains(cha)) return false;      // too late: our apply already won
                if (!Record(cha, Loc.T("首次见到该角色", "first sighting"), true)) return false;
                e = _map[cha];
            }
            value = bodyIndex == HeadSizeIndex ? e.HeadSize : e.Height;
            return true;
        }

        /// <summary>Human readable source of the recorded default, for the button tooltip/feedback.</summary>
        internal static string Describe(ChaControl cha)
        {
            Entry e;
            if (object.ReferenceEquals(cha, null) || !_map.TryGetValue(cha, out e)) return Loc.T("未记录", "not recorded");
            return Loc.F("{0}：身高 {1} / 头部大小 {2}", "{0}: height {1} / head size {2}",
                e.Source, e.Height.ToString("F3"), e.HeadSize.ToString("F3"));
        }

        /// <summary>Mark a character as written by this plugin: its "current value" is no longer a
        /// trustworthy default.</summary>
        internal static void MarkApplied(ChaControl cha)
        {
            if (object.ReferenceEquals(cha, null)) return;
            _written.Add(cha);
            BumpRevision(cha);
        }

        internal static void Forget(ChaControl cha)
        {
            if (object.ReferenceEquals(cha, null)) return;
            _map.Remove(cha);
            _written.Remove(cha);
            _revision.Remove(cha);
        }

        internal static void ClearAll()
        {
            _map.Clear();
            _written.Clear();
            _revision.Clear();
        }

        /// <summary>Drop entries whose character was destroyed (scene change / character delete).</summary>
        internal static void Prune()
        {
            if (_map.Count == 0 && _revision.Count == 0) return;
            var dead = new List<ChaControl>();
            foreach (ChaControl c in _map.Keys)
                if (object.ReferenceEquals(c, null)) dead.Add(c);
            for (int i = 0; i < dead.Count; i++) { _map.Remove(dead[i]); _written.Remove(dead[i]); }

            dead.Clear();
            foreach (ChaControl c in _written)
                if (object.ReferenceEquals(c, null)) dead.Add(c);
            for (int i = 0; i < dead.Count; i++) _written.Remove(dead[i]);

            dead.Clear();
            foreach (ChaControl c in _revision.Keys)
                if (object.ReferenceEquals(c, null)) dead.Add(c);
            for (int i = 0; i < dead.Count; i++) _revision.Remove(dead[i]);
        }

        // ==================================================================
        // hooks
        // ==================================================================

        private static bool _hooked;

        /// <summary>Subscribe the card-read events. Safe to call twice.</summary>
        internal static void Initialize()
        {
            if (_hooked) return;
            _hooked = true;
            try
            {
                MakerAPI.ChaFileLoaded += OnMakerCardLoaded;
                MakerAPI.MakerFinishedLoading += OnMakerFinished;
                CharacterApi.CharacterReloaded += OnCharacterReloaded;
                StudioSaveLoadApi.SceneLoad += OnSceneLoad;
                StudioSaveLoadApi.ObjectDeleted += OnObjectDeleted;
                UnifiedClipboardPlugin.LogInfo("[Unified] 默认值记录已挂接（Maker 读卡 / Studio 读场景卡）");
            }
            catch (Exception ex)
            {
                UnifiedClipboardPlugin.LogWarning("[Unified] 默认值记录挂接失败: " + ex.Message);
            }
        }

        private static void OnMakerCardLoaded(object sender, ChaFileLoadedEventArgs e)
        {
            if (Suppressed) return;
            try
            {
                ChaControl cha = MakerAPI.GetCharacterControl();
                // A newly read card replaces the baseline: this IS the author's value.
                Record(cha, Loc.T("Maker 读卡", "Maker card load"), true);
            }
            catch (Exception ex) { UnifiedClipboardPlugin.Detail("[Unified] 记录 Maker 卡默认值失败: " + ex.Message); }
        }

        private static void OnMakerFinished(object sender, EventArgs e)
        {
            if (Suppressed) return;
            try { Record(MakerAPI.GetCharacterControl(), "进入 Maker 时的角色", false); }
            catch { }
        }

        /// <summary>
        /// Any character (re)load KKAPI reports — this is what covers a character ADDED in Studio
        /// after the scene was read, and a Studio character replaced through the game's own UI.
        ///
        /// <paramref name="overwrite"/> false on purpose: a value recorded from the scene card is
        /// the author's, and a later reload (including one caused by this plugin) must not replace
        /// it. Only a missing record is filled in.
        /// </summary>
        private static void OnCharacterReloaded(object sender, CharaReloadEventArgs e)
        {
            if (Suppressed) return;
            try
            {
                if (object.ReferenceEquals(e, null) || object.ReferenceEquals(e.ReloadedCharacter, null)) return;
                ChaControl cha = e.ReloadedCharacter;
                Record(cha, Loc.T("角色读取", "character reload"), false);
                // ALWAYS bump: the character's data was re-read, so the live 身高/头部大小 sliders
                // must refresh even when no new baseline was stored. This is the path Studio's
                // in-place character replacement takes (OCIChar.ChangeChara → Reload →
                // CharacterApi.ReloadChara), and the ChaControl instance does NOT change — an
                // identity check in the window can never notice it.
                BumpRevision(cha);
            }
            catch { }
        }

        private static void OnSceneLoad(object sender, SceneLoadEventArgs e)
        {
            if (Suppressed) return;
            try
            {
                if (e.Operation == SceneOperationKind.Clear)
                {
                    ClearAll();
                    return;
                }
                if (object.ReferenceEquals(e.LoadedObjects, null)) return;

                int n = 0;
                foreach (KeyValuePair<int, ObjectCtrlInfo> kv in e.LoadedObjects)
                {
                    OCIChar oc = kv.Value as OCIChar;
                    if (object.ReferenceEquals(oc, null) || object.ReferenceEquals(oc.charInfo, null)) continue;
                    // The scene card carries the author's values — overwrite anything older.
                    if (Record(oc.charInfo, "Studio 读场景卡", true)) n++;
                    BumpRevision(oc.charInfo);
                }
                if (n > 0)
                    UnifiedClipboardPlugin.LogInfo("[Unified] 已记录 " + n + " 个场景卡人物的默认身高/头部大小");
            }
            catch (Exception ex) { UnifiedClipboardPlugin.LogWarning("[Unified] 记录场景卡默认值失败: " + ex.Message); }
        }

        private static void OnObjectDeleted(object sender, ObjectDeletedEventArgs e)
        {
            try
            {
                OCIChar oc = e.DeletedObject as OCIChar;
                if (object.ReferenceEquals(oc, null) || object.ReferenceEquals(oc.charInfo, null)) return;
                Forget(oc.charInfo);
            }
            catch { }
        }
    }
}
