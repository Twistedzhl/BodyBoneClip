#pragma warning disable CS0619
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using BepInEx;
using BepInEx.Bootstrap;
using ClipRules;
using HarmonyLib;
using KK_Plugins.MaterialEditor;
using MaterialEditorAPI;
using ParadoxNotion.Serialization;
using UnityEngine;

namespace UnifiedClipboard
{
    /// <summary>
    /// MaterialEditor integration for the character's body/face materials.
    ///
    /// SCOPE: only the character's own body/face materials (objBody / objHead, ObjectType.Character).
    /// Clothes and accessories are deliberately out of scope (that is what the outfit clipboard
    /// plugins are for).  Since 2026-10-25 the materials are grouped so the user can restore
    /// them separately (MaterialGroups):
    ///   主要材质   cf_m_body / cf_m_face_00 / cf_m_tang / cf_m_tooth / cf_m_hitomi_00 / cf_m_sirome_00
    ///   脸部材质   cf_m_mayuge_00 / cf_m_eyeline_00_up / cf_m_eyeline_kage / cf_m_eyeline_down / cf_m_noseline_00
    ///   其他材质   everything else found on those two roots (tears / gag eyes / canines / hit mats ...)
    ///
    /// The hitomi material appears twice (Ohitomi_L02 / _R02) — matching by NAME covers both.
    ///
    /// WHY PRIVATE LISTS: ME's public copy API keys everything off the worn coordinate and
    /// cannot clear one material's edits in isolation. A real "full replace of these materials"
    /// therefore reads and writes ME's private edit containers directly, the same way the
    /// verified OutfitMeMaterials implementation does.
    ///
    /// Two field-level traps that cost real debugging time:
    ///   * TextureContainer.Data is a PROPERTY. Reading it with Traverse.Field always returned
    ///     null, so every captured texture lost its payload while keeping a TexID that pointed
    ///     into the previous character's dictionary.
    ///   * ME has NINE edit containers, not six. Name / Copy / Renderer were being dropped, so
    ///     renamed and ME-copied materials came back wrong.
    /// </summary>
    internal static class MaterialSupport
    {
        /// <summary>Every ME container that can carry a material edit.</summary>
        private static readonly string[] ContainerKeys =
        {
            "RendererPropertyList",
            "ProjectorPropertyList",
            "MaterialShaderList",
            "MaterialFloatPropertyList",
            "MaterialColorPropertyList",
            "MaterialTexturePropertyList",
            "MaterialKeywordPropertyList",
            "MaterialNamePropertyList",
            "MaterialCopyList"
        };

        private static BaseUnityPlugin _instance;
        private static bool _available;
        private static bool _initDone;

        /// <summary>
        /// Apply-time texture policy (2026-10-31, second iteration).
        ///
        /// The first version was one blanket switch ("skip MainTex AND overtex"). That is too
        /// coarse: a pupil (cf_m_hitomi_00) usually carries only parameter edits — its iris image
        /// is the character's own and should never travel — while a body skin MainTex may well be
        /// the whole point of carrying the snapshot over. So the policy is three independent
        /// layers, most specific wins:
        ///
        ///   1. <see cref="ParameterOnlyMaterials"/> — per material name: never touch its textures
        ///      (whatever the texture is). This is the pupil case.
        ///   2. <see cref="SkipMainTex"/> / <see cref="SkipOvertex"/> — global, per texture kind.
        ///   3. otherwise: copy.
        ///
        /// Default is "copy everything", because a backup must restore exactly what it saved.
        /// Capture is NEVER affected by any of this.
        /// </summary>
        internal static bool SkipMainTex;

        internal static bool SkipOvertex;

        /// <summary>Material names whose textures are never cleared or written on apply.
        /// OrdinalIgnoreCase: ME material names are compared case-insensitively elsewhere.
        ///
        /// Legacy layer (2026-10-31), read from config but no longer editable in the UI: the eye
        /// switch above covers the pupil/eye-white case that motivated it. Kept so an existing
        /// cfg keeps working, and so a hand-edited list can still express "this material's
        /// parameters only" for some other material.</summary>
        internal static readonly HashSet<string> ParameterOnlyMaterials =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>True when at least one texture could be skipped — the fast-path gate for the
        /// per-entry decision. Kept as one predicate so the two callers below cannot drift from
        /// <see cref="ShouldSkipTexture"/>.</summary>
        internal static bool AnyTextureSkip()
        {
            return !IncludeEyeSelfTextures || SkipMainTex || SkipOvertex
                || ParameterOnlyMaterials.Count > 0;
        }

        /// <summary>Both kinds at once — kept so one checkbox can drive the simple case, and so the
        /// existing tests/config keep meaning the same thing.</summary>
        internal static bool SkipOwnTextures
        {
            get { return SkipMainTex && SkipOvertex; }
            set { SkipMainTex = value; SkipOvertex = value; }
        }

        /// <summary>Default materials that only need their parameters carried over. The pupil is
        /// the canonical case: its iris image is the character's own, only the shader parameters
        /// (size / colour / highlight) are worth copying. The other eye material is left in the
        /// list as a commented default because some users do replace the eye-white texture.</summary>
        internal const string DefaultParameterOnly = "cf_m_hitomi_00";

        /// <summary>Comma-separated view for the UI text box.</summary>
        internal static string ParameterOnlyText = DefaultParameterOnly;

        /// <summary>Replace the whole list from a comma/space separated text box value.</summary>
        internal static void SetParameterOnlyText(string text)
        {
            ParameterOnlyText = text ?? "";
            ParameterOnlyMaterials.Clear();
            if (ParameterOnlyText.Length == 0) return;
            string[] parts = ParameterOnlyText.Split(new char[] { ',', ';', ' ', '	' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string n = parts[i].Trim();
                if (n.Length > 0) ParameterOnlyMaterials.Add(n);
            }
        }

        /// <summary>
        /// Whether the eye materials' own textures (MainTex / overtex1-3 of cf_m_hitomi_00 and
        /// cf_m_sirome_00) are carried over on an apply. Default false (2026-11-14): pupil and
        /// eye-white images belong to the character, so a transferred snapshot must not repaint
        /// the target's eyes. Tick it when the point of the transfer IS the eye texture.
        ///
        /// This is layer 0 of <see cref="ShouldSkipTexture"/> and supersedes the old
        /// ParameterOnlyMaterials default: that list named only hitomi, so an eye-white
        /// replacement could never be expressed. Capture is never affected.
        /// </summary>
        internal static bool IncludeEyeSelfTextures;

        /// <summary>
        /// Apply mode (2026-11-29).
        ///
        ///   false — 全量替换 (the historical behaviour): every ME edit of the selected material
        ///           groups is cleared first, then the snapshot is written back. Data the snapshot
        ///           does not carry (the target's own _AlphaMask texture edit, for example) is
        ///           destroyed.
        ///   true  — 增量合并 (default): only the entries the snapshot actually carries are
        ///           replaced, and a texture the target already has an image for is never
        ///           overwritten. The snapshot fills the gaps and leaves everything else alone.
        ///
        /// Why the default is the incremental form: ME cannot undo a texture replacement — removing
        /// the edit leaves the replacement on the live material and the pre-edit image is only
        /// restored from <see cref="_originalTextures"/> when THIS session cached it. So a full
        /// replace silently throws away the target's own texture edits, which is the reported
        /// "alphamask 丢失". Capture is never affected by this switch.
        /// </summary>
        internal static bool IncrementalMaterials;

        /// <summary>
        /// The single decision used by BOTH clear and write. Returns true when this texture entry
        /// must be left alone on the target.
        ///
        /// Layers, most specific first:
        ///   0. eye materials (hitomi / sirome) — their self-textures follow
        ///      <see cref="IncludeEyeSelfTextures"/> only.
        ///   1. <see cref="ParameterOnlyMaterials"/> — legacy per-material list, read-only now.
        ///   2. <see cref="SkipMainTex"/> / <see cref="SkipOvertex"/> — global per texture kind.
        ///
        /// materialName may be null (callers that only deal with the property); layer 0 and 1 are
        /// then skipped and the global layers still apply.
        /// </summary>
        internal static bool ShouldSkipTexture(string materialName, string property)
        {
            if (!string.IsNullOrEmpty(materialName)
                && MaterialGroups.IsSelfTexture(property)
                && MaterialGroups.IsEyeMaterial(materialName))
                return !IncludeEyeSelfTextures;
            if (!string.IsNullOrEmpty(materialName)
                && ParameterOnlyMaterials.Count > 0
                && ParameterOnlyMaterials.Contains(materialName))
                return true;
            return !MaterialGroups.AcceptsTexture(property, SkipMainTex, SkipOvertex);
        }

        /// <summary>Detect MaterialEditor once (lazy: ME may load after this plugin).</summary>
        internal static bool Available
        {
            get
            {
                if (_initDone) return _available;
                _initDone = true;
                try
                {
                    PluginInfo pi;
                    if (Chainloader.PluginInfos.TryGetValue("com.deathweasel.bepinex.materialeditor", out pi)
                        && !object.ReferenceEquals(pi, null) && !object.ReferenceEquals(pi.Instance, null))
                    {
                        _instance = pi.Instance;
                        _available = true;
                    }
                }
                catch { _available = false; }
                return _available;
            }
        }

        internal static MaterialEditorCharaController GetController(ChaControl cha)
        {
            if (object.ReferenceEquals(cha, null) || object.ReferenceEquals(cha.gameObject, null)) return null;
            try { return cha.gameObject.GetComponent<MaterialEditorCharaController>(); }
            catch { return null; }
        }

        // ==================================================================
        // capture
        // ==================================================================

        /// <summary>
        /// Capture the ME data of the materials in the selected groups that the character
        /// actually has. Materials that are absent, or present but carrying no ME edits, are
        /// reported through <paramref name="missing"/> (the tolerance rule: skip, never fail).
        ///
        /// "其他材质" is open-ended: it means every material on objBody/objHead that is not one
        /// of the eleven named ones. Enumerated from the live renderers, captured by name.
        /// </summary>
        internal static Dictionary<string, MaterialPayload> CaptureMaterials(ChaControl cha,
            int materialParts, out List<string> missing)
        {
            missing = new List<string>();
            Dictionary<string, MaterialPayload> result = new Dictionary<string, MaterialPayload>();
            if (object.ReferenceEquals(cha, null) || materialParts == 0) return result;

            Dictionary<string, Material> present = FindMaterials(cha);
            MaterialEditorCharaController ctrl = GetController(cha);

            if (object.ReferenceEquals(ctrl, null))
            {
                AddExpectedMissing(present, materialParts, missing);
                return result;
            }

            // Deterministic order: ME's payload ends up in an XML export and the store, and a
            // dictionary built from renderer order would make two captures of the same character
            // differ byte-wise for no reason.
            var names = new List<string>(present.Keys);
            names.Sort(StringComparer.Ordinal);

            for (int i = 0; i < names.Count; i++)
            {
                string name = names[i];
                int cls = MaterialGroups.Classify(name);
                if ((cls & materialParts) == 0) continue;

                MaterialPayload payload = CaptureOne(ctrl, name);
                if (object.ReferenceEquals(payload, null) || payload.IsEmpty)
                {
                    // nothing edited on this material — nothing to carry.  Only the named
                    // groups are worth reporting; "other" has no fixed expected list.
                    if (cls != MaterialGroups.PartOther) missing.Add(name);
                    continue;
                }
                result[name] = payload;
            }

            // Named groups: also report the canonical names the character does not have at all.
            if ((materialParts & MaterialGroups.PartMain) != 0)
                AddAbsent(MaterialGroups.MainNames, present, missing);
            if ((materialParts & MaterialGroups.PartFaceDetail) != 0)
                AddAbsent(MaterialGroups.FaceDetailNames, present, missing);
            return result;
        }

        private static void AddAbsent(string[] expected, Dictionary<string, Material> present, List<string> missing)
        {
            for (int i = 0; i < expected.Length; i++)
                if (!present.ContainsKey(expected[i]) && !missing.Contains(expected[i]))
                    missing.Add(expected[i]);
        }

        private static void AddExpectedMissing(Dictionary<string, Material> present, int parts, List<string> missing)
        {
            if ((parts & MaterialGroups.PartMain) != 0)
                for (int i = 0; i < MaterialGroups.MainNames.Length; i++)
                    missing.Add(MaterialGroups.MainNames[i]);
            if ((parts & MaterialGroups.PartFaceDetail) != 0)
                for (int i = 0; i < MaterialGroups.FaceDetailNames.Length; i++)
                    missing.Add(MaterialGroups.FaceDetailNames[i]);
            if ((parts & MaterialGroups.PartOther) != 0) missing.Add("(其他材质)");
        }

        /// <summary>Every body/face material on this character, keyed by ME's formatted name.</summary>
        internal static Dictionary<string, Material> FindMaterials(ChaControl cha)
        {
            var found = new Dictionary<string, Material>();
            if (object.ReferenceEquals(cha, null)) return found;
            ScanRoot(cha.objBody, found);
            ScanRoot(cha.objHead, found);
            return found;
        }

        // ==================================================================
        // shader availability (2026-10-31)
        // ==================================================================

        /// <summary>
        /// Is this shader present on THIS machine?
        ///
        /// Two sources have to be consulted, and checking only the first is wrong:
        ///   * MaterialEditorPluginBase.LoadedShaders — shaders registered by zipmods (KKUTS,
        ///     SkinPlus, …). This is what the reference implementation checks.
        ///   * Shader.Find — the game's own shaders ("Shader Forge/main_skin", …). These are NOT
        ///     in LoadedShaders, so a LoadedShaders-only check would reject every stock material
        ///     and turn a healthy apply into a total no-op.
        ///
        /// Results are cached per name: Shader.Find is not cheap and an apply can ask about the
        /// same shader for every material in the payload.
        /// </summary>
        private static readonly Dictionary<string, bool> _shaderAvailable = new Dictionary<string, bool>();

        // ==================================================================
        // 着色器映射（2026-12-29）：把快照里记的 shader 换成另一个（类 MEBS 的「更换着色器」）
        // ==================================================================

        /// <summary>from → to. Keys are matched case-insensitively (shader names are paths).</summary>
        private static readonly Dictionary<string, string> _shaderMap =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        internal static int ShaderMapCount { get { return _shaderMap.Count; } }

        /// <summary>The shader an apply will actually use for <paramref name="shaderName"/>: the
        /// mapped one when the map has an entry, otherwise the name itself.</summary>
        internal static string MapShader(string shaderName)
        {
            if (string.IsNullOrEmpty(shaderName) || _shaderMap.Count == 0) return shaderName;
            string mapped;
            return _shaderMap.TryGetValue(shaderName, out mapped) && !string.IsNullOrEmpty(mapped)
                ? mapped : shaderName;
        }

        /// <summary>
        /// Replace the map from its config text. One pair per line, "#" starts a comment:
        /// <code>
        /// Shader Forge/main_hair = xukmi/HairStandard
        /// Shader Forge/main_skin -&gt; xukmi/SkinStandard
        /// </code>
        /// Both "=" and "-&gt;" work; a pair with no target is ignored.
        /// </summary>
        internal static void SetShaderMapText(string text)
        {
            _shaderMap.Clear();
            if (!string.IsNullOrEmpty(text))
            {
                string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int sep = line.IndexOf("->", StringComparison.Ordinal);
                    int sepLen = 2;
                    if (sep < 0) { sep = line.IndexOf('='); sepLen = 1; }
                    if (sep <= 0 || sep >= line.Length - sepLen) continue;
                    string from = line.Substring(0, sep).Trim();
                    string to = line.Substring(sep + sepLen).Trim();
                    if (from.Length == 0 || to.Length == 0) continue;
                    _shaderMap[from] = to;
                }
            }
            // Availability is cached by bare name, so a mapping cannot invalidate it — but the
            // warnings logged while probing are worth re-emitting after a map change.
            _shaderAvailable.Clear();
            if (_shaderMap.Count > 0)
                UnifiedClipboardPlugin.LogInfo("[Unified] ShaderMap: " + _shaderMap.Count + " 条映射");
        }

        /// <summary>True when MaterialEditor itself knows this shader — <c>SetMaterialShader</c> only
        /// accepts shaders from its own LoadedShaders list, so a name that merely exists
        /// (Shader.Find on the game's built-ins, e.g. "Standard") is still unusable there.</summary>
        internal static bool IsKnownToMaterialEditor(string shaderName)
        {
            if (string.IsNullOrEmpty(shaderName)) return false;
            try
            {
                MaterialEditorPluginBase.ShaderData data;
                return MaterialEditorPluginBase.LoadedShaders.TryGetValue(shaderName, out data)
                    && !object.ReferenceEquals(data, null) && !object.ReferenceEquals(data.Shader, null);
            }
            catch { return false; }
        }

        /// <summary>
        /// The names MaterialEditor itself offers in its shader dropdown (2026-12-29): that UI walks
        /// <c>MaterialEditorPluginBase.XMLShaderProperties</c> (minus the synthetic "default"
        /// bookkeeping entry), so this is the same list — ME's own <c>LoadedShaders</c> names are
        /// merged in for safety. SortedDictionary order → alphabetical.
        /// </summary>
        internal static List<string> MaterialEditorShaderNames()
        {
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (KeyValuePair<string, Dictionary<string, MaterialEditorPluginBase.ShaderPropertyData>> kv
                         in MaterialEditorPluginBase.XMLShaderProperties)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Key == "default") continue;
                    if (seen.Add(kv.Key)) names.Add(kv.Key);
                }
            }
            catch { }
            try
            {
                foreach (KeyValuePair<string, MaterialEditorPluginBase.ShaderData> kv
                         in MaterialEditorPluginBase.LoadedShaders)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    if (seen.Add(kv.Key)) names.Add(kv.Key);
                }
            }
            catch { }
            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        internal static bool IsShaderAvailable(string shaderName)
        {
            if (string.IsNullOrEmpty(shaderName)) return true;   // no shader edit -> nothing to check
            bool known;
            if (_shaderAvailable.TryGetValue(shaderName, out known)) return known;

            bool ok = false;
            try
            {
                MaterialEditorPluginBase.ShaderData data;
                if (MaterialEditorPluginBase.LoadedShaders.TryGetValue(shaderName, out data)
                    && !object.ReferenceEquals(data, null) && !object.ReferenceEquals(data.Shader, null))
                    ok = true;
            }
            catch { }
            if (!ok)
            {
                try { ok = !object.ReferenceEquals(Shader.Find(shaderName), null); }
                catch { ok = false; }
            }
            _shaderAvailable[shaderName] = ok;
            if (!ok) UnifiedClipboardPlugin.LogWarning("[Unified] shader not available on this machine: " + shaderName);
            return ok;
        }

        /// <summary>
        /// Names of materials in this payload whose recorded shader is missing here.
        ///
        /// Callers must use this BEFORE clearing: an apply is "reset then write", so skipping a
        /// material only at write time would leave it reset to nothing — strictly worse than not
        /// touching it. The engine therefore computes this once, passes the same set to Clear and
        /// to Apply (the same "both sides share one predicate" rule as the material groups).
        /// </summary>
        internal static HashSet<string> MaterialsWithMissingShaders(Dictionary<string, MaterialPayload> payloads)
        {
            var blocked = new HashSet<string>();
            if (object.ReferenceEquals(payloads, null)) return blocked;
            foreach (KeyValuePair<string, MaterialPayload> kv in payloads)
            {
                string json;
                if (object.ReferenceEquals(kv.Value, null)) continue;
                if (!kv.Value.MeJson.TryGetValue("MaterialShaderList", out json) || string.IsNullOrEmpty(json)) continue;
                try
                {
                    Type t = typeof(MaterialEditorCharaController.MaterialShader);
                    IList list = JSONSerializer.Deserialize(typeof(List<>).MakeGenericType(t), json, null, null) as IList;
                    if (object.ReferenceEquals(list, null)) continue;
                    for (int i = 0; i < list.Count; i++)
                    {
                        MaterialEditorCharaController.MaterialShader s =
                            list[i] as MaterialEditorCharaController.MaterialShader;
                        if (object.ReferenceEquals(s, null)) continue;
                        // 2026-12-29: check the shader the apply will actually use — a mapping may
                        // point a missing shader at one this machine has.
                        string wanted = MapShader(s.ShaderName);
                        if (!IsShaderAvailable(wanted)) { blocked.Add(kv.Key); break; }
                        if (!string.Equals(wanted, s.ShaderName, StringComparison.Ordinal))
                            UnifiedClipboardPlugin.LogInfo("[Unified] shader 映射（存在性检查）: "
                                + s.ShaderName + " → " + wanted + "（材质 " + kv.Key + "）");
                    }
                }
                catch (Exception ex)
                {
                    UnifiedClipboardPlugin.LogWarning("[Unified] shader check failed for " + kv.Key + ": " + ex.Message);
                }
            }
            return blocked;
        }

        private static void ScanRoot(GameObject root, Dictionary<string, Material> into)
        {
            if (object.ReferenceEquals(root, null)) return;
            try
            {
                Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
                for (int r = 0; r < renderers.Length; r++)
                {
                    Renderer rend = renderers[r];
                    if (object.ReferenceEquals(rend, null)) continue;
                    Material[] mats;
                    try { mats = rend.materials; } catch { continue; }
                    if (object.ReferenceEquals(mats, null)) continue;
                    for (int m = 0; m < mats.Length; m++)
                    {
                        Material mat = mats[m];
                        if (object.ReferenceEquals(mat, null)) continue;
                        string name = FormatName(mat.name);
                        if (string.IsNullOrEmpty(name)) continue;
                        if (into.ContainsKey(name)) continue;   // hitomi has two instances; first wins
                        into[name] = mat;
                    }
                }
            }
            catch { }
        }

        /// <summary>Pull one material's Character-type edits + texture bytes out of ME.</summary>
        private static MaterialPayload CaptureOne(MaterialEditorCharaController ctrl, string materialName)
        {
            MaterialPayload payload = new MaterialPayload();
            try
            {
                for (int k = 0; k < ContainerKeys.Length; k++)
                {
                    string field = ContainerKeys[k];
                    object listObj = Traverse.Create(ctrl).Field(field).GetValue();
                    IList list = listObj as IList;
                    if (object.ReferenceEquals(list, null)) continue;

                    Type itemType = list.GetType().GetGenericArguments()[0];
                    IList matched = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(itemType));

                    for (int i = 0; i < list.Count; i++)
                    {
                        object item = JetPackShims.ListElementAt(list, i);
                        if (object.ReferenceEquals(item, null)) continue;
                        if (!IsCharacterMaterial(item, materialName)) continue;

                        object clone = JetPackShims.JsonClone(item);
                        if (object.ReferenceEquals(clone, null)) continue;
                        matched.Add(clone);

                        if (field == "MaterialTexturePropertyList") CaptureTexture(ctrl, clone, payload);
                    }

                    if (matched.Count > 0)
                        payload.MeJson[field] = JSONSerializer.Serialize(matched.GetType(), matched, false, null);
                }
            }
            catch (Exception ex) { UnifiedClipboardPlugin.LogWarning("[Unified] ME capture failed for " + materialName + ": " + ex.Message); }
            return payload;
        }

        /// <summary>Copy the bytes referenced by an entry's TexID into the payload.</summary>
        private static void CaptureTexture(MaterialEditorCharaController ctrl, object texEntry, MaterialPayload payload)
        {
            try
            {
                object texIdObj = Traverse.Create(texEntry).Field("TexID").GetValue();
                if (object.ReferenceEquals(texIdObj, null)) return;
                int texId = (int)texIdObj;
                if (payload.MeTextures.ContainsKey(texId)) return;

                object dict = Traverse.Create(ctrl).Field("TextureDictionary").GetValue();
                if (object.ReferenceEquals(dict, null)) return;
                object container = JetPackShims.DictTryGetValue(dict, texId);
                if (object.ReferenceEquals(container, null)) return;

                byte[] data = ReadTextureBytes(container);
                if (!object.ReferenceEquals(data, null) && data.Length > 0) payload.MeTextures[texId] = data;
            }
            catch { }
        }

        /// <summary>
        /// Bytes out of an ME TextureContainer. Data is a PROPERTY, not a field: reading it with
        /// Traverse.Field always returned null, so every captured texture edit lost its payload.
        /// </summary>
        private static byte[] ReadTextureBytes(object container)
        {
            if (object.ReferenceEquals(container, null)) return null;
            try
            {
                Traverse t = Traverse.Create(container);
                object data = t.Property("Data").GetValue();
                if (object.ReferenceEquals(data, null)) data = t.Field("Data").GetValue();   // older ME
                return data as byte[];
            }
            catch { return null; }
        }

        // ==================================================================
        // incremental-mode scope (2026-11-29)
        // ==================================================================
        //
        // The clear half must know which edits the write half will restore. Both sets are built
        // here, from the SAME payload, and handed to both halves — the file's oldest rule (clear
        // and write share one decision, see Accepts/ShouldSkipTexture) applies to this mode too:
        // whatever is cleared has to be written back, and whatever is not written back has to be
        // left alone.

        /// <summary>Identity of one ME entry, or null when the container is unknown (such an
        /// entry can never be matched to the payload, and the incremental mode keeps it rather
        /// than guessing).</summary>
        private static string EntryKeyOf(string container, object item)
        {
            string[] fields = MaterialGroups.EntryKeyFields(container);
            if (fields.Length == 0 || object.ReferenceEquals(item, null)) return null;
            try
            {
                Traverse t = Traverse.Create(item);
                string first = fields[0].Length == 0 ? "" : t.Field(fields[0]).GetValue<string>();
                string second = fields.Length > 1 && fields[1].Length > 0
                    ? t.Field(fields[1]).GetValue<string>() : "";
                return MaterialGroups.EntryKey(container, first, second);
            }
            catch { return null; }
        }

        /// <summary>
        /// Every entry the payload will write, as incremental-mode identities. The clear phase may
        /// only remove entries in this set; anything else is the target's own data.
        /// </summary>
        internal static HashSet<string> PayloadEntryKeys(MaterialEditorCharaController ctrl,
            Dictionary<string, MaterialPayload> payloads)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (object.ReferenceEquals(ctrl, null) || object.ReferenceEquals(payloads, null)) return keys;

            for (int k = 0; k < ContainerKeys.Length; k++)
            {
                string field = ContainerKeys[k];
                if (MaterialGroups.EntryKeyFields(field).Length == 0) continue;

                object listObj = Traverse.Create(ctrl).Field(field).GetValue();
                IList list = listObj as IList;
                if (object.ReferenceEquals(list, null)) continue;
                Type itemType = list.GetType().GetGenericArguments()[0];

                foreach (KeyValuePair<string, MaterialPayload> kv in payloads)
                {
                    MaterialPayload payload = kv.Value;
                    if (object.ReferenceEquals(payload, null)) continue;
                    string json;
                    if (!payload.MeJson.TryGetValue(field, out json) || string.IsNullOrEmpty(json)) continue;
                    try
                    {
                        IList restored = JSONSerializer.Deserialize(
                            typeof(List<>).MakeGenericType(itemType), json, null, null) as IList;
                        if (object.ReferenceEquals(restored, null)) continue;
                        for (int i = 0; i < restored.Count; i++)
                        {
                            string key = EntryKeyOf(field, JetPackShims.ListElementAt(restored, i));
                            if (!string.IsNullOrEmpty(key)) keys.Add(key);
                        }
                    }
                    catch (Exception ex)
                    {
                        UnifiedClipboardPlugin.LogWarning("[Unified] entry key read failed for "
                            + kv.Key + "/" + field + ": " + ex.Message);
                    }
                }
            }
            return keys;
        }

        /// <summary>
        /// Textures the TARGET already has an image for. In incremental mode they are neither
        /// cleared nor overwritten: 保留原始有的材质贴图 — the snapshot only fills what is missing.
        ///
        /// "Has an image" is read from ME's own list (an entry with a TexID), not from the live
        /// material: an ME entry is the persisted edit, while a live texture without one is just
        /// the game's default and should be replaced by the snapshot's.
        /// </summary>
        internal static HashSet<string> TargetOwnedTextures(MaterialEditorCharaController ctrl,
            Dictionary<string, MaterialPayload> payloads, HashSet<string> blocked)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (object.ReferenceEquals(ctrl, null) || object.ReferenceEquals(payloads, null)
                || payloads.Count == 0) return keys;
            try
            {
                object listObj = Traverse.Create(ctrl).Field(MaterialGroups.TextureContainer).GetValue();
                IList list = listObj as IList;
                if (object.ReferenceEquals(list, null)) return keys;

                // A TexID is only "an image the target has" while its bytes still resolve in ME's
                // dictionary. After a fresh card load (or anything that emptied the dictionary) the
                // entry is dangling: keeping it would render a missing texture, so let the snapshot
                // fill that property instead.
                object dict = Traverse.Create(ctrl).Field("TextureDictionary").GetValue();

                for (int i = 0; i < list.Count; i++)
                {
                    object item = JetPackShims.ListElementAt(list, i);
                    if (object.ReferenceEquals(item, null)) continue;
                    Traverse t = Traverse.Create(item);
                    object objType = t.Field("ObjectType").GetValue();
                    if (object.ReferenceEquals(objType, null) || objType.ToString() != "Character") continue;

                    string materialName = t.Field("MaterialName").GetValue<string>();
                    if (string.IsNullOrEmpty(materialName) || !payloads.ContainsKey(materialName)) continue;
                    if (!object.ReferenceEquals(blocked, null) && blocked.Contains(materialName)) continue;
                    object texIdObj = t.Field("TexID").GetValue();
                    if (object.ReferenceEquals(texIdObj, null)) continue;   // offset/scale only
                    if (!object.ReferenceEquals(dict, null)
                        && object.ReferenceEquals(JetPackShims.DictTryGetValue(dict, (int)texIdObj), null)) continue;

                    keys.Add(MaterialGroups.EntryKey(MaterialGroups.TextureContainer, materialName,
                        t.Field("Property").GetValue<string>()));
                }
            }
            catch (Exception ex) { UnifiedClipboardPlugin.LogWarning("[Unified] target texture scan failed: " + ex.Message); }
            return keys;
        }

        /// <summary>True when this texture property is one the target already has an image for
        /// (incremental mode only). Shared by the clear and the write side.</summary>
        private static bool IsPreservedTextureName(string materialName, string property, HashSet<string> preserved)
        {
            if (object.ReferenceEquals(preserved, null) || preserved.Count == 0) return false;
            return preserved.Contains(
                MaterialGroups.EntryKey(MaterialGroups.TextureContainer, materialName, property));
        }

        private static bool IsPreservedTexture(object texEntry, HashSet<string> preserved)
        {
            if (object.ReferenceEquals(preserved, null) || preserved.Count == 0) return false;
            try
            {
                Traverse t = Traverse.Create(texEntry);
                return IsPreservedTextureName(t.Field("MaterialName").GetValue<string>(),
                    t.Field("Property").GetValue<string>(), preserved);
            }
            catch { return false; }
        }

        // ==================================================================
        // clear (the "full replace" half)
        // ==================================================================

        // ---- original-texture cache (2026-10-31, "texture residue") ----
        //
        // ME cannot undo a texture replacement: RemoveMaterialTexture only clears the entry's TexID
        // from the edit list and leaves the replacement sitting on the live material. Verified on a
        // real character 2026-10-31: the texture ID did not change when the edit was removed, and a
        // following ChangeCoordinateTypeAndReload did not restore it either. So "clear then apply"
        // left the previous character's texture on screen with no edit describing it — an
        // invisible-but-present state that a card save would not even write out.
        //
        // Fix (same idea as the reference implementation): remember what was on the material BEFORE
        // we ever replace it, and put it back by hand when the edit is cleared. Keyed by the Material
        // instance, because that is what we actually restore onto.

        private static readonly Dictionary<Material, Dictionary<string, Texture>> _originalTextures =
            new Dictionary<Material, Dictionary<string, Texture>>();

        /// <summary>Remember what is on <paramref name="mat"/> right now. Never overwrites: the
        /// first value seen IS the original.</summary>
        private static void RecordOriginalTexture(Material mat, string property)
        {
            if (object.ReferenceEquals(mat, null) || string.IsNullOrEmpty(property)) return;
            try
            {
                if (!mat.HasProperty("_" + property)) return;
                Dictionary<string, Texture> props;
                if (!_originalTextures.TryGetValue(mat, out props))
                {
                    props = new Dictionary<string, Texture>();
                    _originalTextures[mat] = props;
                }
                if (!props.ContainsKey(property)) props[property] = mat.GetTexture("_" + property);
            }
            catch { }
        }

        /// <summary>Put the remembered original back on every live instance with this material name.
        /// Returns false when nothing was remembered (the texture was already edited before this
        /// session saw it) — the caller reports that, because only a reload can fix it then.</summary>
        private static bool RestoreOriginalTexture(ChaControl cha, Material mat, string materialName, string property)
        {
            if (object.ReferenceEquals(mat, null) || string.IsNullOrEmpty(property)) return false;
            Dictionary<string, Texture> props;
            if (!_originalTextures.TryGetValue(mat, out props)) return false;
            Texture tex;
            if (!props.TryGetValue(property, out tex)) return false;
            bool restored = false;
            try
            {
                // ME's own setters touch every instance carrying the name, so the restore must too.
                List<Material> all = AllMaterialsNamed(cha, materialName);
                for (int i = 0; i < all.Count; i++)
                {
                    if (!all[i].HasProperty("_" + property)) continue;
                    all[i].SetTexture("_" + property, tex);
                    restored = true;
                }
            }
            catch { }
            return restored;
        }

        /// <summary>Live material instances with this ME name, across the whole character.</summary>
        private static List<Material> AllMaterialsNamed(ChaControl cha, string materialName)
        {
            var list = new List<Material>();
            if (object.ReferenceEquals(cha, null) || object.ReferenceEquals(cha.gameObject, null)) return list;
            try
            {
                Renderer[] renderers = cha.gameObject.GetComponentsInChildren<Renderer>(true);
                for (int r = 0; r < renderers.Length; r++)
                {
                    Material[] mats = renderers[r].materials;
                    for (int m = 0; m < mats.Length; m++)
                    {
                        Material mat = mats[m];
                        if (object.ReferenceEquals(mat, null)) continue;
                        if (FormatName(mat.name) == materialName) list.Add(mat);
                    }
                }
            }
            catch { }
            return list;
        }

        /// <summary>Drop cache entries for destroyed materials (scene change / character delete).</summary>
        internal static void PruneTextureCache()
        {
            if (_originalTextures.Count == 0) return;
            var dead = new List<Material>();
            foreach (Material m in _originalTextures.Keys)
                if (object.ReferenceEquals(m, null)) dead.Add(m);
            for (int i = 0; i < dead.Count; i++) _originalTextures.Remove(dead[i]);
        }

        internal static int CachedTextureCount { get { return _originalTextures.Count; } }

        /// <summary>
        /// Remove every Character-type edit belonging to the selected material groups from all
        /// nine containers, so applying the payload is a replacement rather than a merge.
        /// Edits on materials outside the selection are left alone.
        /// </summary>
        internal static int ClearMaterials(ChaControl cha, int materialParts)
        {
            return ClearMaterials(cha, materialParts, null, null, null);
        }

        /// <summary>Same as above, but never touches the materials named in
        /// <paramref name="blocked"/> (those whose shader is missing on this machine).
        /// Skipping them on BOTH sides keeps a blocked material exactly as it was instead of
        /// resetting it and writing nothing back.</summary>
        internal static int ClearMaterials(ChaControl cha, int materialParts, HashSet<string> blocked)
        {
            return ClearMaterials(cha, materialParts, blocked, null, null);
        }

        /// <summary>
        /// Clear, narrowed by the incremental-mode scope (2026-11-29). Both sets come from the
        /// apply path's single scope builder and are used by the write side too:
        ///
        ///   * <paramref name="rewriteOnly"/> != null — only entries whose identity appears in the
        ///     payload are removed. Everything else is target-only data and stays. This is what
        ///     keeps a target's own _AlphaMask (or any other property the snapshot never carried).
        ///   * <paramref name="preservedTextures"/> — texture entries the target already has an
        ///     image for are kept even though the payload carries the same property.
        ///
        /// Both null = the historical full replace.
        /// </summary>
        internal static int ClearMaterials(ChaControl cha, int materialParts, HashSet<string> blocked,
            HashSet<string> rewriteOnly, HashSet<string> preservedTextures)
        {
            MaterialEditorCharaController ctrl = GetController(cha);
            if (object.ReferenceEquals(ctrl, null) || materialParts == 0) return 0;

            int removed = 0;
            try
            {
                for (int k = 0; k < ContainerKeys.Length; k++)
                {
                    string field = ContainerKeys[k];
                    object listObj = Traverse.Create(ctrl).Field(field).GetValue();
                    IList list = listObj as IList;
                    if (object.ReferenceEquals(list, null)) continue;

                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        object item = JetPackShims.ListElementAt(list, i);
                        if (object.ReferenceEquals(item, null)) continue;
                        if (!IsSelectedMaterial(item, materialParts)) continue;
                        if (IsBlockedMaterial(item, blocked)) continue;
                        // 角色自身贴图（MainTex/overtex）在开启「不复制」时既不清也不写，
                        // 与写入侧共用同一个谓词——否则会出现"清掉了但没写回"的半套用。
                        if (field == "MaterialTexturePropertyList" && !IsTextureAllowed(item)) continue;
                        // 增量：目标自己已经有这张贴图 → 保留，不覆盖也不删除。
                        if (field == "MaterialTexturePropertyList" && IsPreservedTexture(item, preservedTextures)) continue;
                        // 增量：快照里没有这条编辑 → 它是目标自己的数据，保留。
                        if (!object.ReferenceEquals(rewriteOnly, null))
                        {
                            string key = EntryKeyOf(field, item);
                            if (object.ReferenceEquals(key, null) || !rewriteOnly.Contains(key)) continue;
                        }

                        // Removing the edit does NOT put the original texture back (see the cache
                        // comment above). Restore it here, while we still know which material and
                        // property this entry described. Only entries that actually carried an
                        // image need this; offset/scale-only entries never touched the texture.
                        if (field == "MaterialTexturePropertyList")
                            RestoreTextureForEntry(cha, item);

                        list.RemoveAt(i);
                        removed++;
                    }
                }
            }
            catch (Exception ex) { UnifiedClipboardPlugin.LogWarning("[Unified] ME clear failed: " + ex.Message); }
            return removed;
        }

        // ==================================================================
        // apply
        // ==================================================================

        /// <summary>
        /// Write the payload's edits into ME's lists, then push them onto the live materials
        /// through ME's public setters so the change is visible immediately.
        /// Returns the number of edits written; materials the target does not have are reported
        /// through <paramref name="missing"/>.
        /// </summary>
        internal static int ApplyMaterials(ChaControl cha, Dictionary<string, MaterialPayload> payloads, out List<string> missing)
        {
            return ApplyMaterials(cha, payloads, null, out missing);
        }

        /// <summary>Same as above, skipping the materials in <paramref name="blocked"/>
        /// (shader missing here). The skipped names are reported through
        /// <paramref name="missingShaders"/> so the summary can say WHY nothing happened.</summary>
        internal static int ApplyMaterials(ChaControl cha, Dictionary<string, MaterialPayload> payloads,
            HashSet<string> blocked, out List<string> missing)
        {
            return ApplyMaterials(cha, payloads, blocked, out missing, null);
        }

        internal static int ApplyMaterials(ChaControl cha, Dictionary<string, MaterialPayload> payloads,
            HashSet<string> blocked, out List<string> missing, List<string> missingShaders)
        {
            return ApplyMaterials(cha, payloads, blocked, out missing, missingShaders, null);
        }

        /// <summary>
        /// <paramref name="preservedTextures"/> is the incremental-mode half of the write path
        /// (see <see cref="TargetOwnedTextures"/>): a property the target already has an image for
        /// is not written, matching the clear side that left it alone.
        /// </summary>
        internal static int ApplyMaterials(ChaControl cha, Dictionary<string, MaterialPayload> payloads,
            HashSet<string> blocked, out List<string> missing, List<string> missingShaders,
            HashSet<string> preservedTextures)
        {
            missing = new List<string>();
            if (object.ReferenceEquals(cha, null) || object.ReferenceEquals(payloads, null) || payloads.Count == 0) return 0;

            MaterialEditorCharaController ctrl = GetController(cha);
            if (object.ReferenceEquals(ctrl, null))
            {
                foreach (string k in payloads.Keys) missing.Add(k);
                return 0;
            }

            Dictionary<string, Material> present = FindMaterials(cha);
            GameObject root = cha.gameObject;   // ME resolves ObjectType.Character against the ChaControl
            int written = 0;

            foreach (KeyValuePair<string, MaterialPayload> kv in payloads)
            {
                string materialName = kv.Key;
                MaterialPayload payload = kv.Value;
                if (object.ReferenceEquals(payload, null)) continue;

                if (!object.ReferenceEquals(blocked, null) && blocked.Contains(materialName))
                {
                    // Shader missing here: neither clear nor write (see MaterialsWithMissingShaders).
                    if (!object.ReferenceEquals(missingShaders, null)) missingShaders.Add(materialName);
                    continue;
                }

                Material live;
                if (!present.TryGetValue(materialName, out live))
                {
                    missing.Add(materialName);   // tolerance rule: skip materials the target lacks
                    continue;
                }

                Dictionary<int, int> texIdMap = PushTextures(ctrl, payload, materialName, preservedTextures);

                // Restore the entries into ME's lists. The typed items collected here are reused
                // for the live pass — re-deserializing later would lose their concrete types.
                var plan = new LivePlan();
                for (int k = 0; k < ContainerKeys.Length; k++)
                {
                    string field = ContainerKeys[k];
                    string json;
                    if (!payload.MeJson.TryGetValue(field, out json) || string.IsNullOrEmpty(json)) continue;

                    object listObj = Traverse.Create(ctrl).Field(field).GetValue();
                    IList list = listObj as IList;
                    if (object.ReferenceEquals(list, null)) continue;

                    Type itemType = list.GetType().GetGenericArguments()[0];
                    IList restored = JSONSerializer.Deserialize(typeof(List<>).MakeGenericType(itemType), json, null, null) as IList;
                    if (object.ReferenceEquals(restored, null)) continue;

                    for (int i = 0; i < restored.Count; i++)
                    {
                        object item = JetPackShims.ListElementAt(restored, i);
                        if (object.ReferenceEquals(item, null)) continue;

                        Traverse t = Traverse.Create(item);
                        // Character edits are always keyed at coordinate 0 (ME's GetCoordinateIndex).
                        t.Field("CoordinateIndex").SetValue(0);

                        // 2026-12-29: shader map (类 MEBS「更换着色器」). Rewrite the entry's recorded
                        // shader BEFORE it goes into ME's list and onto the live material, so both
                        // halves (and any later reload) agree on the mapped shader.
                        if (field == "MaterialShaderList")
                        {
                            MaterialEditorCharaController.MaterialShader sh =
                                item as MaterialEditorCharaController.MaterialShader;
                            if (!object.ReferenceEquals(sh, null))
                            {
                                string mapped = MapShader(sh.ShaderName);
                                if (!string.Equals(mapped, sh.ShaderName, StringComparison.Ordinal))
                                {
                                    UnifiedClipboardPlugin.LogInfo("[Unified] shader 映射: " + sh.ShaderName
                                        + " → " + mapped + "（材质 " + materialName + "）");
                                    if (!IsKnownToMaterialEditor(mapped))
                                        UnifiedClipboardPlugin.LogWarning("[Unified] shader 映射目标不在 MaterialEditor 的 shader 列表里: "
                                            + mapped + "（ME 加载不到它，应用后材质仍然是原来的 shader）");
                                    sh.ShaderName = mapped;
                                }
                            }
                        }

                        // remember the original TexID before remapping, the live pass needs the bytes
                        byte[] bytes = null;
                        if (field == "MaterialTexturePropertyList")
                        {
                            // 角色自身贴图：与清除侧同一个谓词，两边都跳过才是"完全不碰"。
                            if (!IsTextureAllowed(item)) continue;
                            // 增量：目标已有这张贴图 → 清除侧保留了它，这里也不能写。
                            if (IsPreservedTexture(item, preservedTextures)) continue;
                            object texIdObj = t.Field("TexID").GetValue();
                            if (!object.ReferenceEquals(texIdObj, null)) payload.MeTextures.TryGetValue((int)texIdObj, out bytes);
                            RemapTexId(t, texIdMap);
                        }

                        plan.Add(field, item, bytes);
                        list.Add(item);
                        written++;
                    }
                }

                ApplyToLive(ctrl, mat: live, materialName: materialName, root: root, plan: plan,
                    preservedTextures: preservedTextures);
            }

            return written;
        }

        /// <summary>
        /// Copy this payload's texture bytes into ME's texture dictionary and return
        /// (old TexID -> new TexID).
        ///
        /// When <see cref="SkipOwnTextures"/> is on, TexIDs referenced ONLY by MainTex/overtex are
        /// not pushed at all: those bytes are the character's own artwork (up to 23 MB of the
        /// user's store), so copying them into memory to never use them is pure waste.
        /// </summary>
        private static Dictionary<int, int> PushTextures(MaterialEditorCharaController ctrl, MaterialPayload payload,
            string materialName, HashSet<string> preservedTextures)
        {
            Dictionary<int, int> map = new Dictionary<int, int>();
            bool anyPreserved = !object.ReferenceEquals(preservedTextures, null) && preservedTextures.Count > 0;
            bool anySkip = AnyTextureSkip() || anyPreserved;
            HashSet<int> needed = anySkip ? NeededTexIds(payload, materialName, preservedTextures) : null;
            foreach (KeyValuePair<int, byte[]> tex in payload.MeTextures)
            {
                if (object.ReferenceEquals(tex.Value, null) || tex.Value.Length == 0) continue;
                if (!object.ReferenceEquals(needed, null) && !needed.Contains(tex.Key)) continue;
                try
                {
                    object newId = Traverse.Create(ctrl).Method("SetAndGetTextureID", new object[] { tex.Value }).GetValue();
                    if (!object.ReferenceEquals(newId, null)) map[tex.Key] = (int)newId;
                }
                catch { }
            }
            return map;
        }

        /// <summary>TexIDs still referenced after dropping the self-texture entries (and, in
        /// incremental mode, the textures the target already has).</summary>
        private static HashSet<int> NeededTexIds(MaterialPayload payload, string materialName,
            HashSet<string> preservedTextures)
        {
            var set = new HashSet<int>();
            string json;
            if (!payload.MeJson.TryGetValue("MaterialTexturePropertyList", out json) || string.IsNullOrEmpty(json)) return set;
            try
            {
                Type t = typeof(MaterialEditorCharaController.MaterialTextureProperty);
                IList list = JSONSerializer.Deserialize(typeof(List<>).MakeGenericType(t), json, null, null) as IList;
                if (object.ReferenceEquals(list, null)) return set;
                for (int i = 0; i < list.Count; i++)
                {
                    MaterialEditorCharaController.MaterialTextureProperty p =
                        list[i] as MaterialEditorCharaController.MaterialTextureProperty;
                    if (object.ReferenceEquals(p, null)) continue;
                    if (ShouldSkipTexture(materialName, p.Property)) continue;
                    if (IsPreservedTextureName(materialName, p.Property, preservedTextures)) continue;
                    if (p.TexID.HasValue) set.Add(p.TexID.Value);
                }
            }
            catch { }
            return set;
        }

        // ==================================================================
        // 只改着色器（2026-12-29）：着色器映射的「单独应用」按钮
        // ==================================================================

        /// <summary>The shader this material's ME edit currently records (null when ME has no shader
        /// entry for it — then the live material's shader is the one in force).</summary>
        private static string MeRecordedShader(MaterialEditorCharaController ctrl, string materialName)
        {
            if (object.ReferenceEquals(ctrl, null)) return null;
            try
            {
                IList list = Traverse.Create(ctrl).Field("MaterialShaderList").GetValue() as IList;
                if (object.ReferenceEquals(list, null)) return null;
                for (int i = 0; i < list.Count; i++)
                {
                    MaterialEditorCharaController.MaterialShader s =
                        JetPackShims.ListElementAt(list, i) as MaterialEditorCharaController.MaterialShader;
                    if (object.ReferenceEquals(s, null)) continue;
                    if (s.ObjectType != MaterialEditorCharaController.ObjectType.Character) continue;
                    if (!string.Equals(s.MaterialName, materialName, StringComparison.Ordinal)) continue;
                    return s.ShaderName;
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// Apply ONLY the shader map to a character: no snapshot needed, nothing but the materials'
        /// shader is touched (no floats / colours / textures / sliders / bones).  Each material is
        /// looked at with the shader that is actually in force for it — ME's recorded edit when it
        /// has one, otherwise the live material's shader — and if the map renames it, the mapped
        /// name goes through MaterialEditor's own <c>SetMaterialShader</c> (which also records the
        /// edit, so it survives a reload).
        ///
        /// Returns how many materials were changed; <paramref name="notes"/> carries the reasons
        /// for anything that was skipped.
        /// </summary>
        internal static int ApplyShaderMapOnly(ChaControl cha, out List<string> notes)
        {
            notes = new List<string>();
            if (object.ReferenceEquals(cha, null)) return 0;
            if (_shaderMap.Count == 0)
            {
                notes.Add(Loc.T("着色器映射是空的（先选至少一条 from → to）",
                                "the shader map is empty (add at least one from → to pair)"));
                return 0;
            }

            Dictionary<string, Material> present = FindMaterials(cha);
            MaterialEditorCharaController ctrl = GetController(cha);
            GameObject root = cha.gameObject;
            int changed = 0;
            var names = new List<string>(present.Keys);
            names.Sort(StringComparer.Ordinal);
            for (int i = 0; i < names.Count; i++)
            {
                string materialName = names[i];
                Material mat = present[materialName];
                if (object.ReferenceEquals(mat, null)) continue;

                string liveName = null;
                try { liveName = object.ReferenceEquals(mat.shader, null) ? null : mat.shader.name; }
                catch { }
                string current = MeRecordedShader(ctrl, materialName);
                if (string.IsNullOrEmpty(current)) current = liveName;
                if (string.IsNullOrEmpty(current)) continue;

                string mapped = MapShader(current);
                if (string.Equals(mapped, current, StringComparison.Ordinal)) continue;
                if (!IsKnownToMaterialEditor(mapped))
                {
                    string why = materialName + ": " + mapped
                        + Loc.T(" 不在 MaterialEditor 的 shader 列表里，跳过",
                                " is not in MaterialEditor's shader list — skipped");
                    notes.Add(why);
                    UnifiedClipboardPlugin.LogWarning("[Unified] " + why);
                    continue;
                }

                if (!object.ReferenceEquals(ctrl, null))
                {
                    try
                    {
                        ctrl.SetMaterialShader(0, MaterialEditorCharaController.ObjectType.Character,
                            mat, mapped, root, true);
                        changed++;
                        UnifiedClipboardPlugin.LogInfo("[Unified] shader 映射(只改 shader): " + current
                            + " → " + mapped + "（材质 " + materialName + "）");
                    }
                    catch (Exception ex)
                    {
                        notes.Add(materialName + ": " + ex.Message);
                        UnifiedClipboardPlugin.LogWarning("[Unified] shader 映射失败 (" + materialName + "): " + ex.Message);
                    }
                }
                else
                {
                    // No MaterialEditor: change the live material only (nothing to persist it with).
                    try
                    {
                        Shader sh = Shader.Find(mapped);
                        if (object.ReferenceEquals(sh, null))
                        {
                            notes.Add(materialName + ": " + mapped + Loc.T(" 找不到这个 shader", " not found"));
                            continue;
                        }
                        mat.shader = sh;
                        changed++;
                        UnifiedClipboardPlugin.LogInfo("[Unified] shader 映射(只改 shader，无 ME): " + current
                            + " → " + mapped + "（材质 " + materialName + "）");
                    }
                    catch (Exception ex) { notes.Add(materialName + ": " + ex.Message); }
                }
            }
            return changed;
        }

        /// <summary>Typed entries queued for the live pass, grouped by their ME container.</summary>
        private sealed class LivePlan
        {
            internal readonly List<object> Shaders = new List<object>();
            internal readonly List<object> Floats = new List<object>();
            internal readonly List<object> Keywords = new List<object>();
            internal readonly List<object> Colors = new List<object>();
            internal readonly List<object> Textures = new List<object>();
            internal readonly List<object> Names = new List<object>();
            internal readonly List<object> Renderers = new List<object>();

            /// <summary>Texture entry -> captured bytes for that entry (null when it had no payload).</summary>
            internal readonly Dictionary<object, byte[]> TextureBytes = new Dictionary<object, byte[]>();

            internal void Add(string field, object item, byte[] bytes)
            {
                if (field == "MaterialShaderList") Shaders.Add(item);
                else if (field == "MaterialFloatPropertyList") Floats.Add(item);
                else if (field == "MaterialKeywordPropertyList") Keywords.Add(item);
                else if (field == "MaterialColorPropertyList") Colors.Add(item);
                else if (field == "MaterialTexturePropertyList")
                {
                    Textures.Add(item);
                    if (!object.ReferenceEquals(bytes, null)) TextureBytes[item] = bytes;
                }
                else if (field == "MaterialNamePropertyList") Names.Add(item);
                else if (field == "RendererPropertyList") Renderers.Add(item);
            }
        }

        /// <summary>Push one material's captured edits onto the live material via ME's public setters.</summary>
        private static void ApplyToLive(MaterialEditorCharaController ctrl, Material mat, string materialName,
            GameObject root, LivePlan plan, HashSet<string> preservedTextures)
        {
            if (object.ReferenceEquals(mat, null) || object.ReferenceEquals(plan, null)) return;
            const MaterialEditorCharaController.ObjectType T = MaterialEditorCharaController.ObjectType.Character;

            try
            {
                // renames first, so nothing else looks up a stale name
                for (int i = 0; i < plan.Names.Count; i++)
                {
                    MaterialEditorCharaController.MaterialNameProperty np =
                        plan.Names[i] as MaterialEditorCharaController.MaterialNameProperty;
                    if (object.ReferenceEquals(np, null)) continue;
                    try { MaterialAPI.SetName(root, np.Renderer, np.MaterialName, np.Value); } catch { }
                }

                for (int i = 0; i < plan.Shaders.Count; i++)
                {
                    MaterialEditorCharaController.MaterialShader ms =
                        plan.Shaders[i] as MaterialEditorCharaController.MaterialShader;
                    if (object.ReferenceEquals(ms, null)) continue;
                    try
                    {
                        ctrl.SetMaterialShader(0, T, mat, ms.ShaderName, root, true);
                        if (ms.RenderQueue.HasValue)
                            ctrl.SetMaterialShaderRenderQueue(0, T, mat, ms.RenderQueue.Value, root, true);
                    }
                    catch { }
                }

                for (int i = 0; i < plan.Floats.Count; i++)
                {
                    MaterialEditorCharaController.MaterialFloatProperty f =
                        plan.Floats[i] as MaterialEditorCharaController.MaterialFloatProperty;
                    if (object.ReferenceEquals(f, null)) continue;
                    try { ctrl.SetMaterialFloatProperty(0, T, mat, f.Property, ParseFloat(f.Value), root, true); }
                    catch { }
                }

                for (int i = 0; i < plan.Keywords.Count; i++)
                {
                    MaterialEditorCharaController.MaterialKeywordProperty k =
                        plan.Keywords[i] as MaterialEditorCharaController.MaterialKeywordProperty;
                    if (object.ReferenceEquals(k, null)) continue;
                    try { ctrl.SetMaterialKeywordProperty(0, T, mat, k.Property, k.Value, root, true); }
                    catch { }
                }

                for (int i = 0; i < plan.Colors.Count; i++)
                {
                    MaterialEditorCharaController.MaterialColorProperty c =
                        plan.Colors[i] as MaterialEditorCharaController.MaterialColorProperty;
                    if (object.ReferenceEquals(c, null)) continue;
                    try { ctrl.SetMaterialColorProperty(0, T, mat, c.Property, c.Value, root, true); }
                    catch { }
                }

                for (int i = 0; i < plan.Textures.Count; i++)
                {
                    MaterialEditorCharaController.MaterialTextureProperty t =
                        plan.Textures[i] as MaterialEditorCharaController.MaterialTextureProperty;
                    if (object.ReferenceEquals(t, null)) continue;
                    // 同上：这条已经在恢复进 ME 列表时被跳过，这里再挡一次保持两侧一致。
                    if (ShouldSkipTexture(materialName, t.Property)) continue;
                    // 增量：目标已有贴图，清除/写入两侧都跳过，live 侧同样不碰。
                    if (IsPreservedTextureName(materialName, t.Property, preservedTextures)) continue;
                    try
                    {
                        byte[] bytes;
                        if (plan.TextureBytes.TryGetValue(t, out bytes) && !object.ReferenceEquals(bytes, null) && bytes.Length > 0)
                        {
                            // Record BEFORE replacing: this is the last moment the original is
                            // visible. Must happen before the FIRST replacement of this property,
                            // otherwise the "original" we cache is already a replaced one.
                            RecordOriginalTexture(mat, t.Property);
                            ctrl.SetMaterialTexture(0, T, mat, t.Property, bytes, root);
                        }
                        if (t.Offset.HasValue)
                            ctrl.SetMaterialTextureOffset(0, T, mat, t.Property, t.Offset.Value, root, true);
                        if (t.Scale.HasValue)
                            ctrl.SetMaterialTextureScale(0, T, mat, t.Property, t.Scale.Value, root, true);
                    }
                    catch { }
                }

                for (int i = 0; i < plan.Renderers.Count; i++)
                {
                    MaterialEditorCharaController.RendererProperty rp =
                        plan.Renderers[i] as MaterialEditorCharaController.RendererProperty;
                    if (object.ReferenceEquals(rp, null)) continue;
                    if (rp.Property == MaterialAPI.RendererProperties.UpdateWhenOffscreen) continue;   // ME skips it too
                    try { MaterialAPI.SetRendererProperty(root, rp.RendererName, rp.Property, rp.Value); }
                    catch { }
                }
            }
            catch (Exception ex) { UnifiedClipboardPlugin.LogWarning("[Unified] live apply failed for " + materialName + ": " + ex.Message); }
        }

        // ==================================================================
        // helpers
        // ==================================================================

        /// <summary>True when the ME entry is a Character edit for the given material.</summary>
        private static bool IsCharacterMaterial(object item, string materialName)
        {
            try
            {
                Traverse t = Traverse.Create(item);
                object objType = t.Field("ObjectType").GetValue();
                if (object.ReferenceEquals(objType, null) || objType.ToString() != "Character") return false;
                return t.Field("MaterialName").GetValue<string>() == materialName;
            }
            catch { return false; }
        }

        /// <summary>True when the ME entry is a Character edit for one of the selected groups.</summary>
        private static bool IsSelectedMaterial(object item, int materialParts)
        {
            try
            {
                Traverse t = Traverse.Create(item);
                object objType = t.Field("ObjectType").GetValue();
                if (object.ReferenceEquals(objType, null) || objType.ToString() != "Character") return false;
                string name = t.Field("MaterialName").GetValue<string>();
                return MaterialGroups.Accepts(name, materialParts);
            }
            catch { return false; }
        }

        /// <summary>Restore the pre-edit texture for one about-to-be-removed texture entry.</summary>
        private static void RestoreTextureForEntry(ChaControl cha, object texEntry)
        {
            try
            {
                Traverse t = Traverse.Create(texEntry);
                object texIdObj = t.Field("TexID").GetValue();
                if (object.ReferenceEquals(texIdObj, null)) return;      // offset/scale only
                string materialName = t.Field("MaterialName").GetValue<string>();
                string property = t.Field("Property").GetValue<string>();
                if (string.IsNullOrEmpty(materialName) || string.IsNullOrEmpty(property)) return;

                List<Material> mats = AllMaterialsNamed(cha, materialName);
                for (int i = 0; i < mats.Count; i++)
                {
                    if (RestoreOriginalTexture(cha, mats[i], materialName, property)) return;
                }
            }
            catch { }
        }

        /// <summary>True when this ME entry belongs to a material whose shader is unavailable here.</summary>
        private static bool IsBlockedMaterial(object item, HashSet<string> blocked)
        {
            if (object.ReferenceEquals(blocked, null) || blocked.Count == 0) return false;
            try
            {
                string name = Traverse.Create(item).Field("MaterialName").GetValue<string>();
                return !string.IsNullOrEmpty(name) && blocked.Contains(name);
            }
            catch { return false; }
        }

        /// <summary>
        /// Whether this MaterialTextureProperty may be cleared/written on the current apply.
        /// Read through Traverse because the entry's concrete type belongs to ME.
        /// </summary>
        private static bool IsTextureAllowed(object texEntry)
        {
            if (!AnyTextureSkip()) return true;  // fast path
            try
            {
                Traverse t = Traverse.Create(texEntry);
                string prop = t.Field("Property").GetValue<string>();
                string mat = t.Field("MaterialName").GetValue<string>();
                return !ShouldSkipTexture(mat, prop);
            }
            catch { return true; }
        }
        private static void RemapTexId(Traverse texEntry, Dictionary<int, int> texIdMap)
        {
            try
            {
                object texIdObj = texEntry.Field("TexID").GetValue();
                if (object.ReferenceEquals(texIdObj, null)) return;
                int newId;
                if (texIdMap.TryGetValue((int)texIdObj, out newId)) texEntry.Field("TexID").SetValue(newId);
            }
            catch { }
        }

        /// <summary>ME's own material-name formatting (Extensions.NameFormatted).</summary>
        internal static string FormatName(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            return raw.Replace("(Instance)", "").Replace(" Instance", "").Trim();
        }

        private static float ParseFloat(string value)
        {
            float parsed;
            if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)) return parsed;
            return 0f;
        }

        /// <summary>Ask ME to re-apply its stored edits (the reload ME Clipboard's Refresh button uses).</summary>
        internal static void Reapply(MaterialEditorCharaController ctrl)
        {
            if (object.ReferenceEquals(ctrl, null)) return;
            try { ctrl.StartCoroutine(ctrl.LoadData(true, true, true, true)); }
            catch (Exception ex) { UnifiedClipboardPlugin.LogWarning("[Unified] ME reapply failed: " + ex.Message); }
        }
    }

    /// <summary>One material's captured MaterialEditor state.</summary>
    public class MaterialPayload
    {
        /// <summary>ME list field name -> JSON array of that list's entries.</summary>
        public Dictionary<string, string> MeJson = new Dictionary<string, string>();

        /// <summary>TexID -> raw texture bytes referenced by the captured entries.</summary>
        public Dictionary<int, byte[]> MeTextures = new Dictionary<int, byte[]>();

        public bool IsEmpty { get { return MeJson.Count == 0 && MeTextures.Count == 0; } }
    }
}
