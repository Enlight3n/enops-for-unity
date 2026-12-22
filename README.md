# EnOps for Unity (`com.enlighten.enops`)

**English** | **[简体中文](README.zh-CN.md)** · **[Full AI & Command Reference (`REFERENCE.md`)](REFERENCE.md)** · **[Architecture (`ARCHITECTURE.md`)](ARCHITECTURE.md)**

[![Unity](https://img.shields.io/badge/Unity-2022.3%20LTS%20%7C%20Unity%206-000000?logo=unity)](package.json)
[![Editor-Only](https://img.shields.io/badge/Footprint-100%25%20Editor--Only%20(0%20Runtime%20Bytes)-2ea44f)](Editor/Enlighten.EnOps.Editor.asmdef)
[![Zero-Daemon](https://img.shields.io/badge/Architecture-Batch--Native%20%7C%20Zero%20Daemon-0969da)](ARCHITECTURE.md)

**EnOps for Unity** is a **Batch-Native**, zero-daemon, 100% Editor-only AI automation engine, progressive CLI/MCP bridge (`enops`), and declarative hierarchy engine (`GameObjectOps`) for **Unity 2022.3 LTS** and **Unity 6**.

Instead of forcing AI agents into 15 slow, expensive command-by-command turns—or bloating every prompt with 60+ MCP tool schemas—EnOps executes **entire multi-step plans (`1..N` commands) in a single atomic transaction**, backed by `< 2ms` Domain Reload startup, pre-compiled zero-reflection dispatch, and automatic rollback across both live Scenes and newly created assets.

---

## Table of Contents & Repository Index

- [1. One-Prompt Install & Skill Self-Injection (Give This to Your AI)](#1-one-prompt-install--skill-self-injection-give-this-to-your-ai)
- [2. Why EnOps? (vs. Unity Official CLI & Traditional Unity MCPs)](#2-why-enops-vs-unity-official-cli--traditional-unity-mcps)
- [3. Manual Quick Start & MCP Setup](#3-manual-quick-start--mcp-setup)
- [4. Batch-Native Execution & Atomic Rollback](#4-batch-native-execution--atomic-rollback)
- [5. Declarative `GameObjectOps` & `TargetUri` Addressing](#5-declarative-gameobjectops--targeturi-addressing)
- [6. Two-Tier AI Indexing & 25 Command Groups (107 Commands)](#6-two-tier-ai-indexing--25-command-groups-107-commands)
- [7. Extending EnOps in 5 Lines of C#](#7-extending-enops-in-5-lines-of-c)
- [8. Copyright & Disclaimer](#8-copyright--disclaimer)

| Document / Skill Index | Purpose |
| --- | --- |
| **[`Skills~/enops/SKILL.md`](Skills~/enops/SKILL.md)** | Always-on lightweight AI routing skill (`< 800` tokens): enforces Batch-First execution & progressive `< 2ms` local discovery |
| **[`Skills~/gameobject-ops/SKILL.md`](Skills~/gameobject-ops/SKILL.md)** | Declarative `<Create>` / `<Patch>` XML & `TargetUri` quick-reference skill for AI agents |
| **[`REFERENCE.md`](REFERENCE.md)** | **Complete single-file AI & developer dictionary**: all 107 exact command signatures, `TargetUri` rules, XML presets, exit codes, MCP schemas, and C# APIs |
| **[`ARCHITECTURE.md`](ARCHITECTURE.md)** | Deep-dive kernel design: `< 2ms` bootstrap, 4-branch file-backed cross-reload Tickets, wire protocol, and host rollback semantics |

---

## 1. One-Prompt Install & Skill Self-Injection (Give This to Your AI)

You don't need to install or configure EnOps by hand. Copy and paste the prompt below into **any AI coding agent** working on your Unity project—it will install the UPM package, register the `enops` CLI, and **inject the bundled skills into its own skill/rule system**:

```text
Install "EnOps for Unity" into this Unity project and inject its bundled skills into your own agent skill/rule configuration:

1. Add `"com.enlighten.enops": "https://github.com/Enlight3n/enops-for-unity.git"` to `dependencies` in `Packages/manifest.json`.
2. Once Unity resolves the package (or after launching the project via Unity Editor), locate the resolved package directory under `Library/PackageCache/com.enlighten.enops@*` (or `Packages/com.enlighten.enops`):
   - Run `<UnityDotnet> Library/EnOps/Bin/enops.dll --project <ProjectRoot> install` (or open `Window -> EnOps -> Open Console -> Install enops to PATH`) so `enops` is available globally; if you support MCP, you may also connect `enops mcp --project <ProjectRoot>`.
3. Read `<PackageDir>/Skills~/enops/SKILL.md` and `<PackageDir>/Skills~/gameobject-ops/SKILL.md` (and note `<PackageDir>/REFERENCE.md` as the full on-demand dictionary of all 107 commands and XML grammar).
4. Copy or register both skills (`enops` and `gameobject-ops`) into your own persistent skills / rules directory for this workspace (or global agent config), and strictly follow the Batch-Native workflow (`enops "<step1>" "<step2>" ...`) from now on.
```

---

## 2. Why EnOps? (vs. Unity Official CLI & Traditional Unity MCPs)

In LLM-driven Unity workflows, **the dominant bottleneck is LLM turns and context window cost**, followed by Domain Reload stalls and Editor main-thread freezes (modal dialogs, Safe Mode, unfocused PlayMode).

| Dimension | EnOps for Unity (`enops`) | Unity Official CLI (`unity` + `com.unity.pipeline`) | Traditional Community Unity MCPs |
| --- | --- | --- | --- |
| **Primary Execution Unit** | **Batch-Native (`1..N` steps per call)** — `"s1" "s2"`, `::`, `@plan.enops`, and 3-tool `unity_batch` MCP | Single-command default (`job batch` bolted on separately) | 40–80 separate single-action MCP tools |
| **Mid-Batch Failure Safety** | **Two-Phase `< 0.1ms` preflight** (0 steps run on arg/gate error) + **single `UndoGroup` & newly-created-asset auto-rollback** | Partial mutations remain in scene/disk on mid-sequence failure | Partial mutations pollute scene; AI spends extra turns cleaning up |
| **Hierarchy & Serialized Data** | **Unified declarative `GameObjectOps` (`ops apply / set / inspect / schema`)** across `scene:`, `.prefab`, `stage:`, `play:`, `importer:`, `settings:` + Prefab Variants, 16 `RectTransform` presets, `builtin:`, `LayerMask`, `[SerializeReference]` | Split across `gameobject`, `component`, `prefab`, settings commands | Chatty N-call chains (`create_go` -> `add_comp` -> `set_prop` × 30) |
| **Context Token Cost** | **`< 800` tokens** (`SKILL.md` + `< 2ms` offline `enops find` / `<group> -h` against local `catalog.json`; MCP exposes **only 3 tools** and inlines captured PNGs directly in `unity_batch`) | Multi-step `--help` discovery across subcommands | **8,000–25,000+ tokens** injected on every conversation turn |
| **External Runtime / Daemon** | **Zero** — self-builds `enops.dll` using Unity's own bundled `.NET 6 + Roslyn 4.3`; direct `127.0.0.1` Editor listener | External standalone `unity` CLI binary installation & version management | Requires Node.js / Python / external `.NET SDK` or background daemon |
| **Domain Reload Overhead** | **`< 2ms` `[InitializeOnLoad]`** — zero `Assets/` scan, zero `FileSystemWatcher`, `< 1ms` C++ `TypeCache`, pre-compiled `Expression` invokers, single-`SerializedObject` `SetMany` | Varies by pipeline package hooks | Frequent multi-second reflection scans or socket drop hangs on reload |
| **Safe Mode, Modal Dialogs & Unfocused PlayMode** | Offline Safe Mode `Editor.log` `error CS####` extraction; out-of-process Win32 `#32770` modal detection & button clicking (even before packages load); automatic 60Hz unfocused PlayMode keep-alive + zero-polling `state wait` | Limited recovery when Editor main thread is blocked by native modal dialogs before package init | Deadlocks or times out whenever Unity pops a modal dialog or loses focus |

### Measured Performance (Unity 2022.3 LTS, Live Editor)

| Operation | Measured Latency |
| --- | --- |
| `[InitializeOnLoad]` Domain Reload listener startup | **`< 2.0 ms`** |
| Offline progressive command lookup (`enops -h` / `enops find`) | **`< 2.0 ms`** (zero Editor round-trip) |
| Batch Phase 1 full-plan argument & gate preflight | **`< 0.1 ms`** |
| `ops apply` single-node live Scene creation / 5-field `ops set` (`SetMany`) | **`0.80 ms`** / **`3.33 ms`** (in-Editor kernel) |
| 3-step orient batch (`editor snapshot :: scene list :: console status`) | **`4.42 ms`** total across all 3 steps |
| Warm `enops shell --ndjson` stream (50 sequential commands) | **`~1.4 ms / frame`** (`227 ms` total incl. `.NET` startup) |
| `capture game` with headless `ScreenSpaceOverlay` UGUI compositing + pixel `--probe` | **`17.6 ms`** |

---

## 3. Manual Quick Start & MCP Setup

### Step 1 — Install Single UPM Package
In Unity Editor: **`Window -> Package Manager -> + -> Add package from git URL...`**
```text
https://github.com/Enlight3n/enops-for-unity.git
```
*(Both `Enlighten.GameObjectOps.Editor` L0 and `Enlighten.EnOps.Editor` L1 live inside this single package and compile strictly for `"Editor"`—`0` bytes in Player builds.)*

### Step 2 — Add `enops` to `PATH`
Open **`Window -> EnOps -> Open Console`** and click **`Install enops to PATH`**.

### Step 3 — Connect via CLI + Skills (Recommended) or MCP
- **CLI + Skills (Lowest Token Cost)**: Copy [`Skills~/enops/SKILL.md`](Skills~/enops/SKILL.md) and [`Skills~/gameobject-ops/SKILL.md`](Skills~/gameobject-ops/SKILL.md) into your AI agent's skills directory (or click **Copy AI Rule** in `Window -> EnOps -> Open Console`).
- **Stdio MCP Server (3 Batch-Native Tools: `unity_find`, `unity_batch`, `unity_eval`)**:
  ```json
  {
    "mcpServers": {
      "enops": {
        "command": "enops",
        "args": ["mcp", "--project", "E:/Projects/MyUnityGame"]
      }
    }
  }
  ```

---

## 4. Batch-Native Execution & Atomic Rollback

Every `enops` call is a batch plan. Submit all known steps of an operation together:

```bash
# 1. Quoted multi-step transaction (1 TCP frame, 1 UndoGroup, 1 Ctrl+Z in Editor)
enops \
  "mat create Assets/Art/Hero.mat Standard _Color=#2E7DFF _Glossiness=0.8" \
  "ops apply scene:/ --file hero.xml" \
  "ops set /World/Hero#Rigidbody m_Mass=5.5 m_Drag=0.4 m_UseGravity=true" \
  "prefab save Assets/Prefabs/Hero.prefab /World/Hero" \
  "prefab audit Assets/Prefabs/Hero.prefab" \
  "capture scene --target /World/Hero --out Library/EnOps/hero.png"

# 2. Unquoted '::' inline chain (works identically in PowerShell, CMD, Bash, Zsh)
enops editor snapshot :: scene list :: console status

# 3. Cross-compile & cross-PlayMode verification in ONE call (or 'enops @verify.enops')
enops \
  "editor sync" \
  "editor play" \
  "state wait UnityEngine.Time frameCount --op changed" \
  "ugui click play:/Canvas/BtnStart" \
  "capture game --out Library/EnOps/play.png --probe 160,90" \
  "editor stop"
```

- **If Step 5 has a syntax/flag/gate error**: Phase 1 rejects the batch in `< 0.1ms` with **`0` steps executed**.
- **If Step 5 fails at runtime (e.g. target path typo)**: Phase 2 automatically reverts Steps 1–4 via `Undo.RevertAllDownToGroup` **and deletes newly created disk assets** from Steps 1–4, leaving a completely clean worktree so the AI can fix Step 5 and resubmit the exact same batch.

---

## 5. Declarative `GameObjectOps` & `TargetUri` Addressing

One `TargetUri` syntax addresses every Unity data carrier:
- **Live Scene**: `scene:/` (root), `/World/Hero#CapsuleCollider`, `scene:Main/Canvas`
- **Prefab Asset (isolated preview)**: `Assets/UI/HUD.prefab`, `Assets/UI/HUD.prefab#Header/Title#Text`
- **Open PrefabStage / PlayMode Runtime**: `stage:/Panel/BtnOk`, `play:/DontDestroyOnLoad/AudioMgr`
- **AssetImporter / ProjectSettings / Built-in**: `importer:Assets/UI/bg.png`, `settings:time`, `builtin:UISprite`

Build or patch entire UI/3D hierarchies—including **Prefab Variants (`base="..."`)**, **16 `RectTransform` anchor presets + `padding`**, **`@id` symbolic references**, **`LayerMask` names (`"Default|UI"`)**, and **polymorphic `[SerializeReference]` trees**—in one atomic XML payload:

```xml
<Create base="Assets/UI/BaseWindow.prefab">
  <Node id="panel" name="QuestPanel" anchor="stretch" padding="20,20,20,20">
    <Component type="UnityEngine.UI.Image" m_Sprite="builtin:Background" m_Color="#18202CEE" />
    <Node id="claimBtn" name="BtnClaim">
      <RectTransform preset="bottom-right" pos="-24,24" width="220" height="56" />
      <Component type="UnityEngine.UI.Image" m_Sprite="builtin:UISprite" m_Color="#2E7DFF" m_RaycastTarget="true" />
      <Component type="UnityEngine.UI.Button" m_TargetGraphic="@claimBtn#Image" />
    </Node>
  </Node>
</Create>
```

---

## 6. Two-Tier AI Indexing & 25 Command Groups (107 Commands)

To maximize capability coverage while keeping everyday prompt overhead near zero, EnOps splits its documentation index into two tiers:
1. **Tier 1 — Lightweight Routing Skills ([`Skills~/enops/SKILL.md`](Skills~/enops/SKILL.md))**: Kept in active AI context (`< 800` tokens); lists all 25 groups and queries exact 1-line signatures locally via `enops <group> -h`, `enops find <kw>`, and `enops ops schema <Type>` in `< 2ms`.
2. **Tier 2 — Complete Single-File Reference ([`REFERENCE.md`](REFERENCE.md))**: Full offline dictionary of all 107 commands, XML presets, and schemas for human browsing or web-based LLMs.

| Domain | Groups & Key Capabilities (Full Signatures in [`REFERENCE.md`](REFERENCE.md)) |
| --- | --- |
| **Hierarchy & Data** | `ops` (4): `apply` (`<Create>/<Patch>`), `set` (`SetMany`), `inspect`, `schema` |
| **Scenes & Prefabs** | `scene` (5): `list/open/save/new/find` · `prefab` (9): `instantiate/save/variant/overrides/apply/revert/unpack/audit/stage` |
| **Materials & Shaders** | `mat` (4): `create/info/set/clean` (strips stale `m_SavedProperties`) · `shader` (1): `info` (properties & compiler error lines) |
| **Animation & Timeline** | `anim` (4): `info/clip/controller/play` · `timeline` (4): `info/create/add-track/add-clip` (zero hard asmdef coupling) |
| **Assets & Packages** | `asset` (12): `find/info/deps/refs/create/import/mkdir/move/copy/delete/export-pkg/import-pkg` · `pkg` (3): `list/add/remove` |
| **World, Bake & Terrain** | `bake` (3): `light/navmesh/status` · `terrain` (5): `info/sample/snapshot/restore/sculpt` (binary `.tsnap` rollback) |
| **UI & Visual Capture** | `ugui` (5): `canvases/tree/click/input/raycast` · `uitk` (2): `tree/click` · `capture` (3): `game` (Overlay UI + `--probe`), `scene` (`--target`), `window` |
| **Editor, Docs & Profiling** | `editor` (19): `status/instances/open/close/oneshot/snapshot/sync/save/play/stop/pause/step/auto-tick/menu/select/undo/redo/defines/perf` · `docs` (2): `api/url` · `console` (3): `status/get --since/clear` · `profiler` (3): `stats/memory/frames` |
| **Escape Hatches, CI & Dialogs** | `state` (4): `get/set/call/wait` · `script` (3): `eval/run/recompile` · `shell` (1) · `dialog` (2): `list/click` · `ticket` (2) · `test` (1) · `build` (3): `target/scenes/run` |

---

## 7. Extending EnOps in 5 Lines of C# (& Optional Package Guard)

Reference `"Enlighten.EnOps.Editor"` in any Editor `.asmdef` and annotate a static method with `[CliCommand]`. EnOps pre-compiles a zero-reflection `Expression` invoker and exports it into `catalog.json` automatically:

```csharp
#if ENLIGHTEN_ENOPS
using EnOps;

internal static class CustomProjectCommands
{
    [CliCommand("nav audit", Summary = "Verify all active level portals are linked")]
    public static CliResult AuditPortals([Arg(Pos = 0)] string sceneFilter = "Assets/Scenes")
        => CliResult.Success($"Audited portals under '{sceneFilter}'.");
}
#endif
```
*(Need only the C# declarative XML/Prefab builder without CLI commands? Reference `"Enlighten.GameObjectOps.Editor"` alone and call `GameObjectOps.OpsEngine.Apply` / `InstantiateFile` directly.)*

### Safe Optional Dependency (`ENLIGHTEN_ENOPS`)
To keep your project or shared framework compiling cleanly even when `com.enlighten.enops` is not installed in `Packages/manifest.json`, add `versionDefines` to **your project's Editor `.asmdef`** (never write `ENLIGHTEN_ENOPS` into `ProjectSettings.asset`, which leaves a dead symbol behind if the package is removed):

```json
{
  "name": "MyGame.EnOps.Editor",
  "includePlatforms": ["Editor"],
  "references": [
    "Enlighten.GameObjectOps.Editor",
    "Enlighten.EnOps.Editor"
  ],
  "versionDefines": [
    {
      "name": "com.enlighten.enops",
      "expression": "",
      "define": "ENLIGHTEN_ENOPS"
    }
  ],
  "defineConstraints": ["ENLIGHTEN_ENOPS"]
}
```
- **Dedicated extension `.asmdef` (recommended)**: Keep `"defineConstraints": ["ENLIGHTEN_ENOPS"]` (also works inside an `Assets/Editor/EnOps/` subfolder of legacy non-`.asmdef` projects) — Unity skips the entire assembly when the package is absent, requiring zero `#if` directives in `.cs` files.
- **Shared business `.asmdef`**: Omit `defineConstraints` and guard `using GameObjectOps;` / `using EnOps;` and call sites with `#if ENLIGHTEN_ENOPS ... #endif` (Unity automatically ignores unresolved `.asmdef` references).
- **Fixed Assembly GUIDs** (when `"useGUIDs": true`): `Enlighten.GameObjectOps.Editor` = `GUID:d76a1f4b886dbf14fbf6bd1e596bdc3f`, `Enlighten.EnOps.Editor` = `GUID:5c7b391947501f54ead67d31d61ff073`.

---

## 8. Copyright & Disclaimer

Copyright (c) 2026 Enlighten. All rights reserved.

This project is currently under active development and no open-source license is granted at this stage.

This is an independent project by Enlighten and is not affiliated with, endorsed by, or sponsored by Unity Technologies. "Unity" is a trademark or registered trademark of Unity Technologies or its affiliates.
