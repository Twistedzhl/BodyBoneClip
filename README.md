# BB Clip — Body / Bones / Materials Clipboard for Koikatsu

**English** · [简体中文](README.zh-CN.md)

A BepInEx plugin for **Koikatsu / CharaStudio** that captures one character's *sliders, ABMX bones, colors and MaterialEditor data* into a reusable library, and applies them to another character — in Maker or in Studio. The whole UI is **bilingual (Chinese / English, Chinese by default)** since v1.3.0.

![BB Clip in CharaStudio — Chinese UI](docs/img/bbclip_zh.png)

---

## Why it exists

Copying one character onto another used to take **three plugins and three windows** — a body clipboard, an ABMX bone clipboard and a material clipboard. You would open the body window, apply, close it, open the bone window, apply, then do materials. BB Clip merges all of that into **one window, one snapshot, one apply**.

It does not force you to "all or nothing" either: the tick boxes let you apply a single part on its own (a character's legs are already great — take only those), or **combine** several passes, e.g. sliders from one snapshot and bones from another.

---

## Contents

| | |
|---|---|
| [Why it exists](#why-it-exists) | three plugins, three windows → one |
| [Features](#features) | what the plugin copies, and how the tick boxes behave |
| [Screenshots](#screenshots) | Chinese UI, English UI, rule reference |
| [Install](#install) | requirements and where the files go |
| [Usage](#usage) | window, groups, data types, snapshots, XML, sliders |
| [**Before you change body data**](#before-you-change-body-data-read-this-first) | **the three traps the body-data work hit — read before touching sliders / bust / ids** |
| [Bilingual UI](#bilingual-ui-v130) | language switch and where it is stored |
| [Build from source](#build-from-source) | the DLLs you must supply yourself |
| [Tests](#tests) | offline suites and the in-game suite |
| [Known limitations](#known-limitations) | honest list |
| [Changelog](#changelog) | 1.3.3 and earlier milestones |

---

## Features

**Pick exactly what travels.** Content is grouped the same way the game's own panels are:

| Section | Groups |
|---|---|
| Shape | Head · Upper body (torso, arms) · Waist/hips · Legs · Mouth · Bust · Height · Head size · Other |
| Colors | Head colors · Body colors |
| Materials | Main · Eyes · Face · Other |

Ticked = captured **and** replaced. Unticked = the target is not touched at all (not even cleared).

The regions were narrowed by actual use: the body does not need to be sliced finer than the areas that are edited independently, so what is left are the main regions the game itself exposes (torso, waist/hips, legs, bust, height, head size), plus head/mouth/colors/materials. Each group also has its own live slider pair where that makes sense — see below.

**Two data types, orthogonal to the groups:**

- `sliders (body)` — shape sliders, colors, skin details, bust physics (the numbers inside `ChaFileBody` / `ChaFileFace`)
- `bones` — ABMX modifiers (scale / position / rotation / length, per outfit coordinate)

Sliders only reproduces the old *Body Clip* workflow; bones only reproduces the old *ABMX Clip*; both (the default) replaces them together. A data type that is **not** ticked is neither cleared nor written.

Because the two are separate, **mixing is possible**: apply a body-only snapshot, then a bones-only snapshot on top of it (or the other way round) — the second pass leaves the first one's data alone.

**Full apply (off by default).** Off: inside the selection only the bones the snapshot really holds are replaced — bones the snapshot never mentions keep their values (an old or partial snapshot must not silently delete somebody's modded bones). On: the selection matches the snapshot exactly, so bones the snapshot lacks are reset to default.

In other words: **incremental = compose** (stack data from several characters), **full = 1:1 restore** (rebuild the character exactly as the snapshot holds it).

**Material handling with a texture policy.**

- `MainTex` / `overtex` — whether an apply writes the matching textures. Turn these off when the source and the target are different *kinds* of character: a **head-mod / custom-head card** and a normal card do not share the same texture layout, so copying textures across them breaks the face instead of improving it.
- `eye mainovertex` — whether the eye materials' own textures travel (**off by default**). In practice what people adjust on the eyes is brightness / parameters; copying the pupil and sclera textures across characters means wearing somebody else's eyes, so the textures stay put.
- **incremental** (default) vs **full replace** materials — incremental only replaces the MaterialEditor entries the snapshot actually carries and keeps the target's own edits/textures; full replace clears every ME edit of the selected materials first.

The incremental mode is not just "safer" — it is the only correct choice for cards that rely on their own `_AlphaMask` to prevent clipping: the target keeps its mask (and every other texture it already has an image for), and the snapshot only fills the gaps.

A backup is **always complete**: the switches above only decide what an apply writes.

**Reload after apply (on by default, ~1.5–2 s).** Koikatsu needs one full read before materials, derived textures and bones really take effect. The plugin saves the character to a temporary card (no PNG preview), reads it straight back and deletes it — the same as manually exporting and loading again.

It also cures a Studio-only symptom that is easy to mistake for a broken plugin: after an apply some bones end up **bound to nothing and cannot even be found in KKPE** — one reload makes them normal again (the J694 backup plugin shows exactly the same behaviour). Leave the auto reload on, or press `Reload` / 重读人物 whenever the screen looks stale.

**Live sliders for 身高 / 头部大小.** Both are single global numbers, so each gets a slider that writes through immediately. The **Default** button restores *the value the card was read with* (recorded at Maker card load / Studio scene load), not the game default 0.5 — after applying somebody else's data that is the only meaningful way back.

In Studio this also covers the "replace a character" case: pick a character, press Default, and the height / head size go back to **the scene card author's values**. The two sliders also re-read themselves when a character is replaced in place (they used to keep showing the previous character's numbers — fixed 2026-11-30).

**Bust and the Pushup mod.** If the target's outfit uses Pushup's **Advanced** pushup, that outfit stores its own copy of the whole bust shape and re-writes `shapeValueBody[4..13]` from it — so a bust apply would look like it did nothing. BB Clip syncs the snapshot's ten bust values into every outfit that is in Advanced mode (cfg `SyncPushupClothData`, on by default), and afterwards **reads the sliders back**: if they still differ (Pushup's firmness/lift/squeeze push-down is a designed feature, not a bug) the log says exactly that instead of staying silent.

**Snapshot library.**

- capture with an optional name (empty = automatic "character + time")
- apply / rename / delete (delete asks twice), clear all (asks twice)
- tick rows to export only those, or export everything
- human-readable **XML** import / export (MessagePack payload in CDATA, so a snapshot round-trips exactly)
- `Dump` writes every slider / bone / material of a snapshot to the BepInEx log
- atomic saves with a `.bak` fallback; a failed save rolls back the in-memory change instead of pretending to succeed

**Rule reference panel.** One collapsed toggle opens a ~300-line reference of exactly which slider indices, bone keywords and materials each group owns — generated from the same tables the engine uses, so it cannot drift from the implementation. Available in both languages.

It is also a **data reference**: the list is a genuine full enumeration (every body/face slider index with its name, every bone keyword rule, every material name), so the previous clipboards' "something is missing" feeling can be checked against it — and anyone writing a Koikatsu plugin can use the same tables instead of re-deriving them.

---

## Screenshots

Chinese UI (default):

![Chinese UI](docs/img/bbclip_zh.png)

English UI (click `English` at the top-left):

![English UI](docs/img/bbclip_en.png)

Rule reference, expanded (English):

![Rule reference in English](docs/img/bbclip_en_help.png)

---

## Install

Requirements:

- Koikatsu (HF patch tested: HF 4.2, Unity 5.6 / Mono .NET 3.5) with **BepInEx 5**
- **IllusionModdingAPI / KKAPI** (hard requirement — the window, the Maker sidebar entry and the Studio toolbar toggle are all KKAPI)
- Optional: **KKABMX** (bone capture/apply), **MaterialEditor** (material capture/apply). Detected at runtime; without them the rest of the plugin still works.

Copy `release/UnifiedCharacterClipboard.dll` to:

```
<game>/BepInEx/plugins/0914/UnifiedCharacterClipboard.dll
```

(any `plugins/**` subfolder works)

Created on first run:

```
<game>/BepInEx/config/com.kk.unified.clipboard.cfg     settings
<game>/UserData/UnifiedClipboard/clipboard.bin         snapshot library (+ .bak)
```

---

## Usage

**Open the window**

- Maker: sidebar toggle **Body Bone Clipboard**
- Studio: left toolbar icon **BB CLIP**
- Both: **F7** (configurable, `General/Hotkey`; set to `None` to disable)

**Capture** — select a character, optionally type a name, press **Backup current**. Capture always stores everything, whatever is ticked.

**Apply** — tick the groups you want replaced, then press **Apply** on a snapshot row. Unticked groups are not touched. The result line under the snapshot list states what was written and what had to be skipped, and why (e.g. "snapshot has no upper body; the target was left unchanged for those").

**Export / import** — `Export XML` writes the ticked rows (or everything when nothing is ticked) through a save-as dialog; `Import XML` merges a file and skips duplicates by `label + capture time`.

**Other buttons** — `Reload` forces the reload-after-apply cycle once, `Open folder` opens the library folder, `Dump` writes the last (or ticked) snapshot to the log, `Clear all` empties the library after a second confirmation.

---

## Bilingual UI (v1.3.0)

- **Chinese is the default.** The button at the top-left shows the language you will switch to: `English` in Chinese mode, `中文` in English mode.
- The choice is persisted to `BepInEx/config/com.kk.unified.clipboard.cfg` → `[General] Language = zh|en`, so it survives a restart.
- Everything that is chrome — labels, buttons, tooltips, feedback lines, the apply summary, the 300-line rule reference — is translated. Names that come from the rule tables (the 44 body sliders, bone keywords, material names such as `cf_m_hitomi_00`) stay in their original form in both languages, because they are game data and must match what the engine acts on.
- BepInEx log output stays in one language by design (it is diagnostic, not UI).

---

## Build from source

The repository contains source only; the third-party assemblies are **not** redistributed (they belong to the game / to BepInEx / to other mods). Create `BodyBoneClipboard/libs/` and copy these files there from your own install:

| File | Where it comes from |
|---|---|
| `BepInEx.dll`, `0Harmony.dll` | `BepInEx/core/` |
| `Assembly-CSharp.dll`, `Assembly-CSharp-firstpass.dll`, `UnityEngine.dll`, `UnityEngine.UI.dll` | `<game>/Koikatu_Data/Managed/` (CharaStudio uses the same assemblies) |
| `KKAPI.dll` | KKAPI (IllusionModdingAPI) release |
| `KKABMX.dll` | KKABMX release |
| `KK_MaterialEditor.dll` | MaterialEditor release |
| `MessagePack.dll` | shipped with the MaterialEditor / ME-based plugins |

Then:

```bash
dotnet build BodyBoneClipboard/BodyBoneClipboard.csproj -c Release
# -> BodyBoneClipboard/bin/Release/UnifiedCharacterClipboard.dll
```

Target framework is `net35` (Unity 5.6 / Mono), and the shared rule tables are compiled in from `Shared/ClipRules/` — one source of truth for the plugin, the help text and the tests.

---

## Tests

| Suite | What it covers | Result |
|---|---|---|
| `BodyBoneClipboard/tests/ClipGroupsTests` (`dotnet run -c Release`) | table-driven rules: group bits, bone keywords, material classification, help text ↔ tables, UI source invariants, slider baseline, reload hooks | **282 / 282** |
| `BodyBoneClipboard/test_body_split.py` | engine/UI source assertions: part ranges, material policy, texture switches, slider wiring, Pushup cloth sync | **114 / 114** |
| in-game bilingual acceptance (MCP, CharaStudio) | default language, cfg persistence, both help texts, capture + apply in both languages, library untouched | **42 / 42** |
| in-game bust regression (MCP, CharaStudio) | chest A → chest B apply: 10/10 sliders equal the snapshot with and without the post-apply reload, softness/weight too, idempotent, Pushup data in step | **10 / 10** |

The Python suite needs its console set to UTF-8 (`set PYTHONIOENCODING=utf-8`) because it prints Chinese test names.

---

## Before you change body data (read this first)

Three separate mechanisms can make a "perfectly written" body value look like it did nothing.
All three were found the hard way, each one *after* the previous fix looked complete:

| Mechanism | What you see | What is really happening | What a fix must do |
|---|---|---|---|
| **Pushup · Advanced outfit pushup** | Applying bust data changes nothing, while the log says 18 items written | The outfit stores its own full `BodyData`; `RecalculateBody` copies it over `shapeValueBody[4..13]` | Sync the snapshot into every `UseAdvanced` outfit, *then* recalculate, *then read the sliders back* |
| **Pushup · second dataset** | The ten sliders match, but **softness / weight** still belong to the old character | `MapBodyInfoToChaFile` also writes `bustSoftness` / `bustWeight` from `BaseData` / `LoadedBaseData` | Mirror those two as well, and make the self-check compare **every field the snapshot carries** (12, not 10) |
| **Mod list ids** | "Last session's nipple type is broken, this session's is fine" / “not selected” | Mods registering list entries number them **per session** (measured: 238 of 245 nipple ids moved between two launches while every name stayed) | Keep the entry **name**, re-resolve the id on apply, and log the mapping |

Two rules that follow from this:

1. **"I wrote it" is not "it took effect".** Read the value back after writing, and trust only a
   field-by-field comparison of the snapshot against the live character.
2. **Assert what the payload contains, not what you remember writing.** The bust test suite was 8/8
   green while the user still saw the bug, because it asserted the ten sliders and not the two
   physics values.

If you touch body data in this codebase, read `ChaListIds.cs`, `MirrorPushup*`, and
`ReportPushupOverride` before changing anything.

## Known limitations

- **No pixel-level acceptance.** The suites prove that the data and the coordinates are right, not that the rendered frame matches. Comparing renders would need a camera-based screenshot tool with aspect-mode restoration.
- **`Other` should be empty** for the base game: all 455 `cf_*` bones match one of the seven groups. A non-empty `Other` means modded or renamed bones — the keyword table can take another entry.
- **Eye textures are off by default** on purpose. Turning `eye mainovertex` on replaces the target's pupils/sclera with the snapshot's.
- **Material groups need MaterialEditor.** Without ME the material groups are silently skipped (the plugin logs it), and the slider/bone half still works.
- **Full replace materials cannot be undone** by MaterialEditor itself: it can remove an edit, not restore a texture it removed. Use incremental mode unless you really want the old behaviour.
- The window is IMGUI, defaults to 520×660, and is resizable; long snapshot names are elided in the row label.

---

## Changelog

### 1.3.3 — 2026-12-13
- **Fix: mod-provided texture picks were wrong / blank on the next launch.** The list entries a mod injects are re-numbered every time the game starts: the nipple list held the same 245 names before and after a restart, but 238 ids had moved (`Gal nipples` was 100019208, then 100019491, then 100019560 … seven launches, seven numbers; only the seven base entries 0–6 stayed). A snapshot that stored only the number therefore pointed at a different entry — or at nothing, which Maker shows as “not selected”.
- A snapshot now also remembers the entry **name** (and the list category it came from) for every mod-range id, and the apply re-resolves the current id from that name, logging `nipId 100019856 → 100019560 (Gal nipples)`. If the entry is really gone the original id is written and a warning says the mod is probably uninstalled.
- Covers the body texture ids (skin / detail / nipple / underhair / sunburn) and the 12 face texture ids (eyebrow, nose, eye white, highlights, eyelines, mole, lip line, head).
- Old snapshots keep working unchanged (the new fields are simply empty, so they fall back to the stored number).
- Verified on the user's install: a snapshot holding `nipId=100019856` (a previous launch's number) applies as `100019560`, which is where `Gal nipples` sat in that session; the log prints the mapping. The bust round trip A → B → B is bit-identical (`4=0.326 5=0.60 soft=0.10 weight=0.06`), and the in-game bust regression is 10/10.

### 1.3.2 — 2026-12-13
- **Fix: bust "softness / weight" (柔软度 / 重量) were still reverted.** Pushup writes those two `ChaFileBody` fields from its own `BaseData`/`LoadedBaseData` in `MapBodyInfoToChaFile`, so the ten sliders matched the snapshot while the two physics values kept the target card's numbers (measured: 0.6645 / 0.6419 instead of 0.1 / 0.06). The apply now mirrors them into both Pushup datasets (and into the outfit data) and the self-check compares them as well.
- Nipple *type* (`乳首の種類`) showing “not selected” in Maker is **not** a write failure: the id is written verbatim (`nipId=100111398`), but the mod that owns that id is not installed in the current game. The plugin now logs an info line for game-mod ids (≥ 100000000) saying exactly that.

### 1.3.1 — 2026-12-13
- **Fix: applying bust data looked like a no-op.** Pushup's per-outfit **Advanced** pushup keeps its own copy of the whole bust shape and rewrites `shapeValueBody[4..13]` from it (measured: write 0.73 → `RecalculateBody` → read back 0.76, while `BaseData` stayed 0.73). The apply now syncs the snapshot's ten bust values into every outfit in Advanced mode (new cfg `SyncPushupClothData`, default on), and re-reads the sliders afterwards: an exact match is logged, a remaining difference is explained (Pushup's firmness/lift/squeeze push-down is by design) instead of failing silently.
- Regression: `Tools/BBClipTest/e2e_bust.py` (capture different chest → apply with and without reload → 10/10 sliders equal the snapshot, idempotent, Pushup `BaseData` in step).

### 1.3.0 — 2026-12-13
- **Bilingual UI**: Chinese default, `English` / `中文` switch at the top-left, persisted to `General/Language`.
- Both help references (Chinese and English) are generated from the same rule tables; the English one prints identifiers (`whiteBaseColor`) instead of Chinese glosses.
- Apply summaries, notes and every feedback line are localized (e.g. `Wrote 12, skipped 2` vs `写入 12 项，跳过 2 项`).
- Row layout re-measured for English labels (Apply / Rename / Delete / Confirm?); no more clipped or wrapped controls.
- Window title now carries the version (`BB Clip v1.3.0`).

### 1.2.0 — 2026-11-14
- Per-snapshot **data types** (`sliders (body)` / `bones`), independent **eye mainovertex** switch, retired the legacy "parameter-only" UI row (config key still read), `Dump` button, snapshot export ticks + select all.

### Earlier milestones
- **2026-11-30** — the two live sliders remember the value the card was read with ("Default"), survive in-place character replacement (revision counter + throttled polling).
- **2026-11-29** — full apply data, incremental vs full material replace, reload-after-apply.
- **2026-10-31 / 11-14** — texture copy policy (MainTex / overtex / eye), material groups split into Main / Eyes / Face / Other.
- **2026-10-25 / 10-27** — body parts split into head / upper torso / waist-hips / legs / height / head size, capture-always-everything, one-click apply.

---

## Credits

Built for Koikatsu modding on top of **BepInEx 5**, **IllusionModdingAPI (KKAPI)**, **KKABMX** and **MaterialEditor**. Those projects are not bundled here.

No license file is included yet — add one before distributing binaries beyond personal use.
