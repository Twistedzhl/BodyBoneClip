using System;
using System.Collections.Generic;
using KKABMX.Core;
using UnityEngine;

namespace ClipRules
{
    /// <summary>
    /// Reading/writing a BoneModifier across ALL outfit coordinates.
    ///
    /// Why this file exists (2026-10-30, phase 1 of the four-component plan):
    /// ABMX stores a modifier PER OUTFIT COORDINATE — seven of them (School01, School02, Gym,
    /// Swim, Club, Plain, Pajamas, verified against ChaFileDefine.CoordinateType). Both clipboard
    /// plugins only ever read <c>GetModifier(0)</c> / <c>GetModifier(School01)</c>, and clearing
    /// used <c>BoneController.RemoveModifier</c>, which deletes the whole modifier. The result on
    /// a character whose 体操服/泳装 had their own bone edits:
    ///
    ///   capture  → only coordinate 0 is stored (1/7 of the data)
    ///   clear    → RemoveModifier + GetOrAddModifier rebuilds a ONE-coordinate modifier, so the
    ///              modifier stops being coordinate-specific and every outfit now shares whatever
    ///              coordinate 0 holds
    ///   apply    → writes coordinate 0 only
    ///
    /// So applying a snapshot silently collapsed six coordinate sets. It is invisible while you
    /// stay in the outfit you tested, which is why it survived this long.
    ///
    /// The dump path in the same file already iterated CoordinateModifiers, so the author knew;
    /// capture/apply/clear were just never updated.
    ///
    /// Shared source (not a shared DLL): compiled into BodyBoneClipboard (net35),
    /// KKABMXBoneClipboardPro (net48), and the offline repro tool (net8), so the same algorithm
    /// is what the tests exercise and what ships.
    /// </summary>
    public static class BoneCoordCopy
    {
        /// <summary>Coordinates the game defines. Kept as a constant so a snapshot can record how
        /// many slots it covered; the live length comes from CoordinateModifiers.</summary>
        public const int GameCoordinateCount = 7;

        /// <summary>One coordinate's values, plus whether that slot existed at capture time.</summary>
        [Serializable]
        public class Slot
        {
            public float ScaleX, ScaleY, ScaleZ;
            public float PosX, PosY, PosZ;
            public float RotX, RotY, RotZ;
            public float Length;
        }

        /// <summary>
        /// Attribute scope: which of the four channel groups an apply/clear may touch.  Mirrors the
        /// old plugin's _fScale/_fPos/_fRot/_fLen switches; a disabled channel keeps whatever the
        /// target already had (writing defaults would erase an edit the caller asked to keep).
        /// </summary>
        public sealed class Scope
        {
            public bool Scale = true;
            public bool Position = true;
            public bool Rotation = true;
            public bool Length = true;

            public static Scope All { get { return new Scope(); } }
        }

        /// <summary>
        /// Number of coordinate slots a modifier actually has. A modifier created by
        /// <c>new BoneModifier(name, loc)</c> has exactly 1 ("same values for every outfit"),
        /// so this must never be hard-coded to 7. An older ABMX may also report fewer than the
        /// game's current count.
        /// </summary>
        public static int SlotCount(BoneModifier mod)
        {
            if (object.ReferenceEquals(mod, null)) return 0;
            BoneModifierData[] arr = mod.CoordinateModifiers;
            if (object.ReferenceEquals(arr, null)) return 0;
            return arr.Length;
        }

        /// <summary>
        /// Read every slot. Returns an array whose length is <see cref="SlotCount"/>; a null
        /// element means "this slot has no data" — callers must treat that as UNKNOWN (skip it),
        /// never as "reset it", or a partial read would wipe what it did not see.
        /// </summary>
        public static Slot[] Capture(BoneModifier mod)
        {
            int n = SlotCount(mod);
            if (n <= 0) return new Slot[0];
            var slots = new Slot[n];
            BoneModifierData[] arr = mod.CoordinateModifiers;
            for (int i = 0; i < n; i++)
            {
                BoneModifierData d = arr[i];
                if (object.ReferenceEquals(d, null)) { slots[i] = null; continue; }
                var s = new Slot();
                s.ScaleX = d.ScaleModifier.x; s.ScaleY = d.ScaleModifier.y; s.ScaleZ = d.ScaleModifier.z;
                s.PosX = d.PositionModifier.x; s.PosY = d.PositionModifier.y; s.PosZ = d.PositionModifier.z;
                s.RotX = d.RotationModifier.x; s.RotY = d.RotationModifier.y; s.RotZ = d.RotationModifier.z;
                s.Length = d.LengthModifier;
                slots[i] = s;
            }
            return slots;
        }

        /// <summary>
        /// True when the capture holds a value for at least one slot. Used to decide whether a
        /// bone entry is worth storing at all: a modifier that is empty in every slot carries
        /// nothing, and storing it would later "restore" defaults over the target's real edits.
        /// </summary>
        public static bool HasAnyData(Slot[] slots)
        {
            if (object.ReferenceEquals(slots, null)) return false;
            for (int i = 0; i < slots.Length; i++)
            {
                if (object.ReferenceEquals(slots[i], null)) continue;
                Slot s = slots[i];
                if (s.ScaleX != 1f || s.ScaleY != 1f || s.ScaleZ != 1f) return true;
                if (s.PosX != 0f || s.PosY != 0f || s.PosZ != 0f) return true;
                if (s.RotX != 0f || s.RotY != 0f || s.RotZ != 0f) return true;
                if (s.Length != 1f) return true;
            }
            return false;
        }

        /// <summary>
        /// Write stored slots onto a live modifier.
        ///
        /// A one-slot modifier is widened to the snapshot's slot count first
        /// (<c>MakeCoordinateSpecific</c>) — otherwise every write would land on slot 0 and the
        /// other outfits would keep whatever they had, which is the original bug in a new shape.
        ///
        /// Slots the snapshot does not have (null) are left untouched. Returns the number of
        /// slots written.
        /// </summary>
        public static int Apply(BoneModifier mod, Slot[] slots, Scope scope)
        {
            if (object.ReferenceEquals(mod, null) || object.ReferenceEquals(slots, null)) return 0;
            if (slots.Length == 0) return 0;
            if (object.ReferenceEquals(scope, null)) scope = Scope.All;

            EnsureSlotCount(mod, slots.Length);

            int written = 0;
            for (int i = 0; i < slots.Length; i++)
            {
                Slot want = slots[i];
                if (object.ReferenceEquals(want, null)) continue;   // unknown -> do not touch
                BoneModifierData d = DataAt(mod, i);
                if (object.ReferenceEquals(d, null)) continue;       // slot not present on the target
                if (scope.Scale) d.ScaleModifier = new Vector3(want.ScaleX, want.ScaleY, want.ScaleZ);
                if (scope.Position) d.PositionModifier = new Vector3(want.PosX, want.PosY, want.PosZ);
                if (scope.Rotation) d.RotationModifier = new Vector3(want.RotX, want.RotY, want.RotZ);
                if (scope.Length) d.LengthModifier = want.Length;
                written++;
            }
            return written;
        }

        /// <summary>
        /// Reset only the slots the caller actually plans to overwrite (D1: "unknown = do not
        /// touch"). Never call <c>BoneController.RemoveModifier</c> from here — that deletes all
        /// seven slots at once.
        ///
        /// Returns true when every slot of the modifier is now empty, i.e. it is safe to remove the
        /// modifier entirely. The caller owns the removal so a plugin can also mark its refresh
        /// flag.
        /// </summary>
        public static bool ClearCovered(BoneModifier mod, bool[] covered, Scope scope)
        {
            if (object.ReferenceEquals(mod, null) || object.ReferenceEquals(covered, null)) return false;
            if (object.ReferenceEquals(scope, null)) scope = Scope.All;

            for (int i = 0; i < covered.Length; i++)
            {
                if (!covered[i]) continue;                 // slot not in this snapshot -> keep it
                BoneModifierData d = DataAt(mod, i);
                if (object.ReferenceEquals(d, null)) continue;
                if (scope.Scale) d.ScaleModifier = Vector3.one;
                if (scope.Position) d.PositionModifier = Vector3.zero;
                if (scope.Rotation) d.RotationModifier = Vector3.zero;
                if (scope.Length) d.LengthModifier = 1f;
            }
            return IsEmptyAllSlots(mod);
        }

        /// <summary>True when no slot carries a value. Uses the data, not <c>mod.IsEmpty()</c>,
        /// so a partially cleared modifier is reported correctly.</summary>
        public static bool IsEmptyAllSlots(BoneModifier mod)
        {
            int n = SlotCount(mod);
            if (n <= 0) return true;
            BoneModifierData[] arr = mod.CoordinateModifiers;
            for (int i = 0; i < n; i++)
            {
                BoneModifierData d = arr[i];
                if (object.ReferenceEquals(d, null)) continue;
                if (!d.IsEmpty()) return false;
            }
            return true;
        }

        /// <summary>
        /// Grow a one-slot (or shorter) modifier to <paramref name="count"/> slots. The extra slots
        /// are seeded by ABMX's own <c>MakeCoordinateSpecific</c>, which clones slot 0 into every
        /// new slot — so an unmodified outfit keeps the current look instead of jumping to defaults.
        /// </summary>
        public static void EnsureSlotCount(BoneModifier mod, int count)
        {
            if (object.ReferenceEquals(mod, null) || count <= 1) return;
            int have = SlotCount(mod);
            if (have == 0) return;
            if (have >= count) return;
            try { mod.MakeCoordinateSpecific(count); }
            catch
            {
                // Older ABMX throws for count <= 1 only; anything else is genuinely unexpected and
                // must not take the whole apply down — the caller still gets slot 0 written.
            }
        }

        /// <summary>Null-safe slot access: mirrors ABMX's own "not coordinate specific means every
        /// coordinate reads slot 0" rule, so a 1-slot modifier behaves as it always did.</summary>
        public static BoneModifierData DataAt(BoneModifier mod, int index)
        {
            if (object.ReferenceEquals(mod, null) || index < 0) return null;
            BoneModifierData[] arr = mod.CoordinateModifiers;
            if (object.ReferenceEquals(arr, null) || arr.Length == 0) return null;
            if (arr.Length == 1) return arr[0];       // non-coordinate-specific: one shared value
            if (index >= arr.Length) return null;
            return arr[index];
        }
    }

    /// <summary>One outfit slot as stored in a snapshot. Public fields only, no game types, so the
    /// storage shape is identical in the net35 plugin, the net48 plugins and the offline tools.
    /// A null element in an array of these means "this slot had no data" — see BoneSlotPlan.</summary>
    [Serializable]
    public class BoneCoordValue
    {
        public float ScaleX, ScaleY, ScaleZ;
        public float PosX, PosY, PosZ;
        public float RotX, RotY, RotZ;
        public float Length;
    }

    /// <summary>
    /// How a stored per-coordinate array maps onto a live modifier. Pure data in, pure data out so
    /// the legacy/new distinction is unit-testable without the game (the engine calls these from
    /// capture/apply/clear/compare).
    ///
    /// The null/one/many semantics are the whole point:
    ///   null      = legacy snapshot, only the flat mirror fields exist -> coordinate 0 ONLY.
    ///               The other six outfits must be left alone; treating "absent" as "clear" is the
    ///               data-loss shape this file exists to prevent.
    ///   length 1  = the modifier was not coordinate-specific (one shared value for every outfit).
    ///   length >1 = one value per outfit slot, elements may be null (= slot had no data -> skip).
    /// </summary>
    public static class BoneSlotPlan
    {
        /// <summary>A single slot built from the legacy flat mirror fields.</summary>
        public static BoneCoordCopy.Slot LegacySlot(float sx, float sy, float sz,
            float px, float py, float pz, float rx, float ry, float rz, float length)
        {
            var s = new BoneCoordCopy.Slot();
            s.ScaleX = sx; s.ScaleY = sy; s.ScaleZ = sz;
            s.PosX = px; s.PosY = py; s.PosZ = pz;
            s.RotX = rx; s.RotY = ry; s.RotZ = rz;
            s.Length = length;
            return s;
        }

        /// <summary>Slots to write. <paramref name="perCoordinate"/> null means "legacy": exactly
        /// one slot (<paramref name="legacySlot"/>), i.e. coordinate 0 only.</summary>
        public static BoneCoordCopy.Slot[] SlotsOf(BoneCoordValue[] perCoordinate, BoneCoordCopy.Slot legacySlot)
        {
            if (object.ReferenceEquals(perCoordinate, null))
                return object.ReferenceEquals(legacySlot, null)
                    ? new BoneCoordCopy.Slot[0]
                    : new[] { legacySlot };
            var slots = new BoneCoordCopy.Slot[perCoordinate.Length];
            for (int i = 0; i < perCoordinate.Length; i++)
            {
                BoneCoordValue v = perCoordinate[i];
                if (object.ReferenceEquals(v, null)) { slots[i] = null; continue; }
                var s = new BoneCoordCopy.Slot();
                s.ScaleX = v.ScaleX; s.ScaleY = v.ScaleY; s.ScaleZ = v.ScaleZ;
                s.PosX = v.PosX; s.PosY = v.PosY; s.PosZ = v.PosZ;
                s.RotX = v.RotX; s.RotY = v.RotY; s.RotZ = v.RotZ;
                s.Length = v.Length;
                slots[i] = s;
            }
            return slots;
        }

        /// <summary>How many outfit slots an entry covers. A legacy entry covers slot 0 only, so
        /// this returns 1 (not 7) for it — which is what the summary line reports to the user and
        /// what the clear path uses to decide which slots it may reset.</summary>
        public static int Coverage(BoneCoordValue[] perCoordinate)
        {
            if (object.ReferenceEquals(perCoordinate, null)) return 1;
            int n = 0;
            for (int i = 0; i < perCoordinate.Length; i++)
                if (!object.ReferenceEquals(perCoordinate[i], null)) n++;
            return n;
        }

        /// <summary>Which live slots this entry may clear: only the ones it holds data for.</summary>
        public static bool[] CoveredSlots(BoneCoordValue[] perCoordinate, int slotCount)
        {
            var covered = new bool[slotCount < 0 ? 0 : slotCount];
            if (object.ReferenceEquals(perCoordinate, null))
            {
                if (covered.Length > 0) covered[0] = true;   // legacy: coordinate 0 only
                return covered;
            }
            for (int i = 0; i < covered.Length && i < perCoordinate.Length; i++)
                covered[i] = !object.ReferenceEquals(perCoordinate[i], null);
            return covered;
        }

        /// <summary>True when any slot of the stored array carries a non-default value. Used to
        /// decide whether a captured bone is worth storing at all.</summary>
        public static bool HasAnyData(BoneCoordValue[] perCoordinate)
        {
            if (object.ReferenceEquals(perCoordinate, null)) return false;
            for (int i = 0; i < perCoordinate.Length; i++)
            {
                BoneCoordValue v = perCoordinate[i];
                if (object.ReferenceEquals(v, null)) continue;
                if (v.ScaleX != 1f || v.ScaleY != 1f || v.ScaleZ != 1f) return true;
                if (v.PosX != 0f || v.PosY != 0f || v.PosZ != 0f) return true;
                if (v.RotX != 0f || v.RotY != 0f || v.RotZ != 0f) return true;
                if (v.Length != 1f) return true;
            }
            return false;
        }
    }
}
