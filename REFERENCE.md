# EnOps for Unity — Complete AI & Developer Reference Index (`v3.0.0`)

> **How AI Agents Should Use This Index**:
> - For everyday active context, load the ultra-compact routing skills [`Skills~/enops/SKILL.md`](Skills~/enops/SKILL.md) and [`Skills~/gameobject-ops/SKILL.md`](Skills~/gameobject-ops/SKILL.md) (`< 800` tokens) and query specific groups locally via `enops <group> -h` or `enops find <kw>` (`< 2ms`).
> - Consult or grep **this file (`REFERENCE.md`)** whenever you need a single-file dictionary of **every batch mode, `TargetUri` scheme, `GameObjectOps` XML tag/preset, all 25 groups / 107 command signatures, MCP tool schemas, and C# extension APIs**.

## Table of Contents
1. [Batch-Native Invocation & Exit Codes](#1-batch-native-invocation--exit-codes)
2. [`TargetUri` Unified Addressing Scheme](#2-targeturi-unified-addressing-scheme)
3. [`GameObjectOps` Declarative XML Grammar (`<Create>` & `<Patch>`)](#3-gameobjectops-declarative-xml-grammar-create--patch)
4. [Complete Command Catalog (25 Groups, 107 Commands)](#4-complete-command-catalog-25-groups-107-commands)
5. [MCP 3-Tool JSON Schemas (`enops mcp`)](#5-mcp-3-tool-json-schemas-enops-mcp)
6. [C# APIs (`GameObjectOps` L0 & Custom `[CliCommand]` L1)](#6-c-apis-gameobjectops-l0--custom-clicommand-l1)

---

## 1. Batch-Native Invocation & Exit Codes

Every `enops` invocation executes a **1..N step batch plan**:

```bash
# Form A: Quoted step array (recommended for 2..10 inline steps)
enops "<step 1>" "<step 2>" "<step 3>" [--no-atomic] [--continue-on-error] [--dry-run] [--yes] [--json] [--project <path>]

# Form B: Unquoted '::' inline chain (safe across PowerShell, CMD, Bash, Zsh)
enops <step 1> :: <step 2> :: <step 3> [--json]

# Form C: Plan file or piped multiline stdin (plain 1-command-per-line with '#' comments, '\' line continuation, or JSON {"steps":[...]})
enops @plan.enops [--dry-run] [--yes] [--json]
cat plan.enops | enops

# Form D: CI headless reuse-or-boot batch
enops oneshot "<step 1>" "<step 2>"
enops oneshot @ci_verify.enops
```

### Transaction Semantics
- **Phase 1 Preflight (`< 0.1ms`)**: Pre-validates all command names, typed arguments, `--yes` safety gates, and Edit/Play mode gates *before* Step 1 executes. Any invalid step rejects the entire batch with `0` steps executed.
- **Phase 2 Atomic Rollback (Default in EditMode)**: Consecutive EditMode mutations share one outer `UndoGroup` and `OnWillCreateAsset` tracker. Success collapses into **1 `Ctrl+Z` step**; failure at Step `K` automatically reverts Steps `1..K-1` (both Scene/Stage/Object edits and newly created disk assets).
- **Auto Cross-Reload Segmentation**: Plans containing reload/mode boundaries (`editor sync`, `editor play`, `editor stop`, `pkg add/remove`, `script recompile`, `state wait`) are automatically split into atomic in-domain batch segments bridged by file-backed Tickets.

### Process Exit Codes
| Exit Code | Meaning | Typical Error Codes |
| --- | --- | --- |
| `0` | All steps succeeded | — |
| `1` | Execution / assertion / gate failure | `not_found`, `gated`, `wrong_mode`, `compile_error`, `rolled_back`, `test_failed`, `build_failed`, `exception` |
| `2` | Unknown command or malformed argument | `unknown_command`, `invalid_arg` |
| `3` | Editor unavailable, Safe Mode, or timeout | `editor_not_running`, `editor_starting`, `safe_mode`, `reload_timeout`, `timeout` |
| `4` | Editor main thread blocked by native Win32 modal dialog | `blocked_by_dialog` (inspect/dismiss via `enops dialog list` / `enops dialog click <button>`) |

---

## 2. `TargetUri` Unified Addressing Scheme

One addressing syntax works identically across `ops apply`, `ops set`, `ops inspect`, `prefab *`, `state *`, `ugui *`, `anim *`, `timeline *`, and `capture scene --target`:

| Scheme / Pattern | Example | Target Host & Rollback Behavior |
| --- | --- | --- |
| `scene:/<Path>[#<Comp>]` or `/<Path>[#<Comp>]` | `scene:/` (scene root), `/World/Hero#Rigidbody`, `scene:Level1/Boss` | Live open Scene (`UndoGroup` atomic rollback) |
| `Assets/.../*.prefab[#<SubPath>][#<Comp>]` | `Assets/UI/HUD.prefab`, `Assets/UI/HUD.prefab#TopBar/Title#Text` | Isolated `LoadPrefabContents` preview scene (`SaveAsPrefabAsset` on commit; discarded cleanly on error) |
| `stage:/<Path>[#<Comp>]` | `stage:/Panel/BtnClose#Button` | Currently open Unity `PrefabStage` (`UndoGroup` atomic rollback) |
| `play:/<Path>[#<Comp>]` | `play:/Canvas/PlayBtn`, `play:/DontDestroyOnLoad/AudioMgr` | PlayMode runtime hierarchy (including `DontDestroyOnLoad`; non-persistent) |
| `importer:<AssetPath>` | `importer:Assets/Textures/icon.png` | `AssetImporter` (`TextureImporter`, `ModelImporter`, `AudioImporter`; JSON snapshot rollback + `SaveAndReimport`) |
| `settings:<Name>` | `settings:time`, `settings:physics`, `settings:quality`, `settings:player`, `settings:tags` | `ProjectSettings/*.asset` (JSON snapshot rollback; supports canonical keys like `fixedTimestep=0.02`) |
| `builtin:<ResourceName>` | `builtin:UISprite`, `builtin:Background`, `builtin:Default-Material`, `builtin:Cube`, `builtin:LegacyRuntime.ttf` | Built-in Unity meshes, UI sprites, default materials, and fonts |
| `guid:<AssetGuid>` / `gid:<GlobalObjectId>` | `guid:a1b2c3...`, `gid:GlobalObjectId_V1-2-...` | Rename-proof / reload-proof persistent object handle |

> Component selector `#<Comp>` accepts short type name (`#Rigidbody`), full name (`#UnityEngine.UI.Image`), or 0-based duplicate index (`#AudioSource[1]`).

---

## 3. `GameObjectOps` Declarative XML Grammar (`<Create>` & `<Patch>`)

### `<Create>` (New Subtree or Linked Prefab Variant)
```xml
<!-- Optional base="Assets/.../Base.prefab" creates a linked Unity Prefab Variant -->
<Create base="Assets/UI/BaseDialog.prefab">
  <Node id="root" name="ShopDialog" active="true" layer="UI" tag="Untagged" anchor="stretch" padding="24,24,24,24">
    <Component type="UnityEngine.UI.Image" m_Sprite="builtin:Background" m_Color="#141A24EE" />

    <!-- Child node with explicit <RectTransform> sugar and @id symbolic reference -->
    <Node id="buyBtn" name="BtnBuy">
      <RectTransform preset="bottom-right" pos="-32,32" width="220" height="56" pivot="1,0" />
      <Component type="UnityEngine.UI.Image" m_Sprite="builtin:UISprite" m_Color="#2E7DFF" m_RaycastTarget="true" />
      <Component type="UnityEngine.UI.Button" m_TargetGraphic="@buyBtn#Image" />
    </Node>

    <!-- Instantiate nested Prefab -->
    <Use prefab="Assets/UI/Common/CloseButton.prefab" name="BtnClose" anchor="top-right" pos="-16,-16" />

    <!-- Clone existing TargetUri template -->
    <Node from="scene:/Templates/ItemSlot" name="Slot0" pos="0,0,0" />
  </Node>
</Create>
```

### `<Patch>` (Mutate Existing Hierarchy or Prefab Asset)
```xml
<Patch>
  <Set target="BtnBuy#Image" m_Color="#38B26F" />
  <Add target="BtnBuy">
    <!-- Polymorphic [SerializeReference] single field & list instantiation -->
    <Component type="MyGame.InteractionHolder" m_IncludeLayers="Default|UI">
      <PrimaryAction refType="MyGame.PlaySfxAction" Volume="0.8" Clip="Assets/Audio/click.wav" />
      <FallbackActions>
        <Item refType="MyGame.LogAction" Message="Clicked" />
      </FallbackActions>
    </Component>
  </Add>
  <Rename target="BtnClose" name="HeaderClose" />
  <Move target="HeaderClose" parent="." index="0" />
  <Remove target="ObsoleteNode" />
  <Remove target="BtnBuy#AudioSource" />
</Patch>
```

### Value & Layout Sugar Quick Table
- **16 `RectTransform` Presets** (`anchor="..."` or `<RectTransform preset="...">`):
  `stretch`, `center`, `top`, `bottom`, `left`, `right`, `top-left`, `top-right`, `bottom-left`, `bottom-right`, `top-stretch`, `bottom-stretch`, `left-stretch`, `right-stretch`, `h-stretch`, `v-stretch`, or raw 4-float `"minX,minY,maxX,maxY"`.
- **Layout Attributes**: `pos="x,y[,z]"`, `rot="x,y,z"` (or `euler="x,y,z"`), `scale="x,y,z"`, `size="w,h"`, `width="w"`, `height="h"`, `padding="left,bottom,right,top"`, `pivot="x,y"`.
- **Primitive Meshes**: `<Node primitive="Cube|Sphere|Capsule|Cylinder|Plane|Quad" ... />`.
- **Value Formats**:
  - Vectors / Rect / Bounds: `"1.5,-2,4"`, `"0,0,1920,1080"`
  - Color: `"#RRGGBB"`, `"#RRGGBBAA"`, or `"r,g,b[,a]"` (`0..1`)
  - Enum: Name (`"ScreenSpaceOverlay"`) or flags (`"A|B"`) or integer
  - LayerMask: `"Default|UI"`, `"Everything"`, `"Nothing"`, or integer bitmask
  - AnimationCurve: `"0:0, 0.5:1.2, 1:0"`
  - Symbolic Cross-Reference: `"@nodeId"`, `"@nodeId#ComponentType"`, or `"$nodeId#ComponentType"`

---

## 4. Complete Command Catalog (25 Groups, 107 Commands)

> Badges: `[ticket]` = crosses Domain Reload / PlayMode via file ticket automatically; `[--yes]` = high side-effect gate requiring `--yes` (supports `--dry-run`).

### `ops` (4) — Unified Hierarchy & Serialized Data
- `enops ops apply <target> [--xml <str>] [--file <str>]` — Execute declarative `<Create>` or `<Patch>` XML transaction on any `TargetUri`
- `enops ops set <target> [key=val...]` — Assign `key=value` properties on any `TargetUri` (`scene:`, `.prefab`, `stage:`, `play:`, `importer:`, `settings:`) in one `SerializedObject` flush
- `enops ops inspect <target> [--depth <int>] [--props] [--filter <str>]` — Export structured read-only tree or serialized properties
- `enops ops schema [type]` — Return XML grammar & host rollback table, or list serializable fields & enum values for `[type]`

### `scene` (5) — Scene Lifecycle & Search
- `enops scene list` — List all currently loaded scenes
- `enops scene open <path> [--additive]` — Open a scene asset in Single or Additive mode
- `enops scene save [path]` — Save active scene or save to a specified `.unity` path
- `enops scene new [path] [--empty]` — Create a new scene (defaultGameObjects or empty)
- `enops scene find [query] [--tag <str>] [--limit <int>]` — Search GameObjects in loaded scenes by name substring or tag

### `prefab` (9) — Prefab & Stage Lifecycle
- `enops prefab instantiate <asset-path> [--parent <TargetUri>] [--name <str>] [--pos <str>]` — Instantiate a Prefab asset into the active scene
- `enops prefab save <asset-path> <target>` — Save a scene GameObject subtree as a `.prefab` asset and connect the instance
- `enops prefab variant <variant-path> <base-prefab-path>` — Create a linked Prefab Variant asset from a base `.prefab`
- `enops prefab overrides <target>` — List property modifications, added/removed components, and added child objects on a Prefab instance
- `enops prefab apply <target>` — Apply all overrides on a Prefab instance back to its source asset
- `enops prefab revert <target>` — Revert all overrides on a Prefab instance
- `enops prefab unpack <target> [--outermost]` — Unpack a Prefab instance in the scene
- `enops prefab audit [target]` — Scan a `.prefab` asset or loaded scenes for `MissingScripts` and broken `ObjectReferences`
- `enops prefab stage [path] [--close] [--discard]` — Inspect, open (`<path>`), or cleanly save/discard & close (`--close [--discard]`) Unity `PrefabStage`

### `mat` (4) & `shader` (1) — Materials & Shaders
- `enops mat create <path> <shader> [key=val...]` — Create a `.mat` asset with a target Shader and initial `prop=val` pairs
- `enops mat info <target>` — Inspect Material shader, `renderQueue`, keywords, and typed property values
- `enops mat set <target> [--shader <str>] [--queue <int>] [--kw-on <str>] [--kw-off <str>] [key=val...]` — Set Material shader, `renderQueue`, keywords, textures, `_ST` scale/offset, colors, floats, vectors
- `enops mat clean <target>` — Strip stale serialized `m_SavedProperties` (`m_TexEnvs/m_Floats/m_Ints/m_Colors`) no longer declared by current Shader
- `enops shader info [name-or-path] [--errors-only]` — Inspect Shader properties & exact compiler error lines, or omit path to scan entire project for broken Shaders

### `anim` (4) & `timeline` (4) — Animation & Playables
- `enops anim info <target>` — Inspect an `AnimationClip`, `AnimatorController`, or scene `Animator`
- `enops anim clip <path> [--create] [--fps <num>] [--loop <str>] [--curve <str>]` — Create or edit an `AnimationClip` (`.anim`) with float keyframe curves (`relPath#Type.prop=t0:v0,t1:v1`)
- `enops anim controller <path> [--create] [--add-param <str>] [--add-state <str>] [--set-clip <str>] [--default-state <str>] [--add-trans <str>]` — Create or edit an `AnimatorController`
- `enops anim play <target> [state] [--layer <int>] [--normalized-time <num>] [key=val...]` — Drive a live `Animator` state and parameters in PlayMode
- `enops timeline info <target>` — Inspect a scene `PlayableDirector` or `.playable` `TimelineAsset` (tracks, clips, duration, bindings)
- `enops timeline create <path> [--fps <num>]` — Create a `.playable` `TimelineAsset` (requires `com.unity.timeline`)
- `enops timeline add-track <timeline-path> <track-type> [--name <str>]` — Add a track (`AnimationTrack`, `AudioTrack`, `ActivationTrack`, `ControlTrack`, etc.)
- `enops timeline add-clip <timeline-path> <track-name> [--asset <str>] [--start <num>] [--duration <num>] [--name <str>]` — Schedule a clip onto a named Timeline track

### `asset` (12) — AssetDatabase & `.unitypackage`
- `enops asset find [filter] [--folder <str>] [--limit <int>]` — Search `AssetDatabase` using Unity filter syntax (`t:Material Hero`)
- `enops asset info <path>` — Inspect asset GUID, main type, and file metadata
- `enops asset deps <path> [--recursive]` — List assets that the target asset depends on
- `enops asset refs <path> [--folder <str>] [--limit <int>]` — Reverse dependency lookup: find all assets referencing `<path>`
- `enops asset create <path> <type> [key=val...]` — Create a `ScriptableObject` or `RenderTexture` asset with initial properties
- `enops asset import <path>` — Import or reimport a specific asset path without full project refresh
- `enops asset mkdir <path>` — Create folder hierarchy inside `Assets/`
- `enops asset move <source> <dest>` — Move or rename an asset preserving its `.meta` GUID and references
- `enops asset copy <source> <dest>` — Duplicate an asset to a new path
- `enops asset delete <path>` `[--yes]` — Delete an asset (supports `--dry-run`)
- `enops asset export-pkg <out-path> <asset-paths> [--no-deps]` — Export comma/pipe-separated `Assets/...` paths to `.unitypackage`
- `enops asset import-pkg <package-path>` `[ticket,--yes]` — Silently import a `.unitypackage` archive

### `editor` (19), `pkg` (3) & `docs` (2) — Process, Lifecycle, Packages & API Docs
- `enops status [--until-ready]` / `enops editor status` — Live Editor state, or offline Safe Mode `Editor.log` `error CS####` extraction
- `enops editor instances` — List all running Unity Editor processes on this machine (including Safe Mode & blocking modal status)
- `enops editor open [--batch] [--no-wait]` — Launch matching Unity Editor version for project and wait until ready
- `enops editor close [--force]` `[--yes]` — Gracefully close or force-terminate running Unity Editor for this project by PID
- `enops oneshot "<step1>" "<step2>"... | oneshot @<plan> | oneshot --execute-method <M>` — Reuse live Editor if open, or cold-boot headless `-batchmode -enops`, run batch plan, and exit
- `enops editor snapshot` — One-screen orientation snapshot (loaded scenes, render pipeline, cameras, selection, recent errors)
- `enops editor sync` `[ticket]` — Refresh modified assets and wait via ticket if script compilation triggers
- `enops editor save` — Save all dirty disk Scenes (safely skipping untitled scenes) and flush `AssetDatabase`
- `enops editor play [--no-keep-alive] [--hz <int>]` `[ticket]` — Enter PlayMode (auto-enables 60Hz unfocused background keep-alive)
- `enops editor stop` — Exit PlayMode and restore original `Application.runInBackground`
- `enops editor pause [state]` — Toggle or set PlayMode pause state
- `enops editor step` — Advance a single frame in PlayMode
- `enops editor auto-tick [state] [--hz <int>]` — Toggle 60Hz background Editor loop pulsing
- `enops editor menu <menu-path>` — Execute a Unity Editor menu item by path
- `enops editor select <target>` — Set Editor active selection by `TargetUri`
- `enops editor undo` / `enops editor redo` — Trigger Unity Editor Undo / Redo
- `enops editor defines [--add <str>] [--remove <str>]` — Inspect, add, or remove Scripting Define Symbols
- `enops editor perf [--top <int>]` — Inspect slow commands (`> 50ms`) recorded in `Library/EnOps/perf.ndjson`
- `enops pkg list [filter]` — List registered UPM packages (name, version, source, `resolvedPath`)
- `enops pkg add <identifier>` `[ticket,--yes]` — Install/update UPM package by registry ID, version, Git URL, or `file:` path
- `enops pkg remove <package-name>` `[ticket,--yes]` — Remove an installed UPM package
- `enops docs api <type-or-query> [--member <str>] [--limit <int>]` — Offline reflection lookup of exact version-matched C# signatures & enum values in loaded assemblies
- `enops docs url [topic] [--pkg <str>] [--manual]` — Resolve version-matched `docs.unity3d.com` URL and local UPM `Documentation~/*.md` files

### `console` (3) & `profiler` (3) — Diagnostics & Performance
- `enops console status` — Read monotonic log `cursor` and error/warning counts (zero side-effects)
- `enops console get [--level <str>] [--count <int>] [--grep <str>] [--since <int>] [--stack] [--frames <int>]` — Read buffered logs or clean delta `--since <cursor>`
- `enops console clear` — Clear buffered logs and Unity Console window
- `enops profiler stats` — Read DrawCalls, Batches, SetPass, Tris, Verts, and Mono/Native/GFX memory
- `enops profiler memory [--type <str>] [--top <int>]` — Rank loaded Unity objects by runtime memory footprint (`Texture2D`, `Mesh`, `AudioClip`, etc.)
- `enops profiler frames [--count <int>]` — Sample `N` live PlayMode frames and compute avg/P95/max frame time, FPS, peak batches, and GC delta

### `bake` (3) & `terrain` (5) — Lighting, NavMesh & Terrain
- `enops bake status` — Report active Lightmapping, StaticOcclusionCulling, and NavMesh build progress
- `enops bake light [--sync] [--cancel] [--clear]` — Start async/sync lightmap bake, cancel, or clear baked data
- `enops bake navmesh [--clear]` — Build or clear NavMesh across `NavMeshSurface` components or legacy `NavMeshBuilder`
- `enops terrain info [target]` — Inspect Terrain dimensions, heightmap/alphamap resolution, layers, and tree counts
- `enops terrain sample <xz> [--target <str>] [--radius <num>] [--grid <int>]` — Sample world height, slope, normal, and splat layer weights
- `enops terrain snapshot [target] [--id <str>] [--list] [--delete <str>]` — Save/list/delete fast binary `.tsnap` heightmap & alphamap snapshots
- `enops terrain restore <id> [target]` — Roll back Terrain heightmap & alphamap from a saved snapshot ID
- `enops terrain sculpt <xz> [--op <str>] [--radius <num>] [--height <num>] [--target <str>]` — Cosine-falloff circular brush (`raise`, `set`, `smooth`)

### `ugui` (5), `uitk` (2) & `capture` (3) — UI Automation & Visual Verification
- `enops ugui canvases` — List all UGUI Canvases in loaded scenes
- `enops ugui tree [root] [--depth <int>]` — Export compact UGUI `RectTransform` layout & interactive widget tree
- `enops ugui click <target>` — Invoke `Button.onClick` (EditMode) or `EventSystem` `pointerClickHandler` (PlayMode)
- `enops ugui input <target> <value>` — Drive PlayMode `InputField`, `TMP_InputField`, `Toggle`, `Slider`, `Scrollbar`, `Dropdown`, or `ScrollRect` and fire runtime callbacks
- `enops ugui raycast <screen-pos>` — Raycast `EventSystem.current` at screen pixel `x,y` to inspect UI hit order and blockers
- `enops uitk tree [target-or-window] [--depth <int>]` — Export UI Toolkit `VisualElement` hierarchy for a scene `UIDocument` or `EditorWindow`
- `enops uitk click <target-or-window> <query>` — Click/toggle a UI Toolkit element by `#name`, `.class`, or text label
- `enops capture game [--out <str>] [--width <int>] [--height <int>] [--probe <str>] [--camera <str>] [--no-ui]` — Render Game camera **including `ScreenSpaceOverlay` UGUI** to PNG with optional `--probe x,y` hex pixel readback
- `enops capture scene [--out <str>] [--width <int>] [--height <int>] [--pos <str>] [--look-at <str>] [--target <str>] [--fov <num>] [--ortho <num>] [--probe <str>]` — Render SceneView with automatic `--target <TargetUri>` bounds framing
- `enops capture window [window] [--out <str>]` — Capture any open Unity `EditorWindow` to PNG (or omit `window` to list open windows)

### `state` (4), `script` (3), `shell` (1), `dialog` (2), `ticket` (2), `test` (1) & `build` (3)
- `enops state get <target-or-type> <member>` — Read any serialized property or reflected instance/static field or property
- `enops state set <target-or-type> [member] [value] [key=val...]` — Write serialized or reflected instance/static members
- `enops state call <target-or-type> <method-name> [--args <str,>]` — Zero-compile static or instance method invocation
- `enops state wait <target-or-type> <member> [--op <str>] [--val <str>] [--wait-ms <int>]` — Server-side per-frame condition waiter (`changed`, `eq`, `ne`, `gt`, `lt`, `contains`)
- `enops script eval <code> [--internals]` — Out-of-process Roslyn 4.3 compilation (`eval-cache`) + main-thread execution (`--internals` bypasses `internal` visibility)
- `enops script run <file.cs> [--args <json>] [--internals]` — Compile & execute a `.cs` script file (`public static class __Eval { public static Task<object> Run(IDictionary<string,string> args) }`)
- `enops script recompile` `[ticket]` — Force full Unity script compilation and await completion via ticket
- `enops shell [--ndjson] [--json]` — Warm persistent-process REPL or NDJSON stream (`{"id":"1","steps":[...]}`) at `~1.4ms` per frame
- `enops dialog list` / `enops dialog click <button>` — Out-of-process Win32 `#32770` blocking modal dialog detector & button clicker
- `enops ticket get <ticket-id>` / `enops ticket wait <ticket-id>` — Direct file-based cross-reload ticket reader & waiter
- `enops test run [mode] [--filter <str>]` `[--yes]` — Run `EditMode` or `PlayMode` NUnit tests via `TestRunnerApi`
- `enops build target [platform]` `[ticket]` — Read active `BuildTarget` or switch platform (switching requires `--yes`)
- `enops build scenes [--add <str>] [--remove <str>] [--enable <str>] [--disable <str>] [--clear]` — Manage `EditorBuildSettings.scenes`
- `enops build run [--out <str>] [--target <str>] [--development]` `[--yes]` — Execute `BuildPipeline.BuildPlayer`

---

## 5. MCP 3-Tool JSON Schemas (`enops mcp`)

Start stdio MCP bridge: `enops mcp --project <UnityProjectRoot>`

1. **`unity_find`** — `{ "keyword": "terrain" }` -> Compact 1-line command signatures (`< 2ms`, reads local `catalog.json`).
2. **`unity_batch`** — `{ "steps": ["ops apply scene:/ --file level.xml", "capture scene --target /World"], "atomic": true, "dryRun": false, "yes": false }` -> Executes full batch plan; automatically embeds any `.png` produced by `capture` steps as native MCP `image/png` content blocks alongside structured JSON output.
3. **`unity_eval`** — `{ "code": "return UnityEditor.EditorApplication.applicationPath;", "internals": true }` -> Resident warm Roslyn 4.3 C# evaluation.

---

## 6. C# APIs (`GameObjectOps` L0 & Custom `[CliCommand]` L1)

### Pure C# L0 Engine (`asmdef` reference: `"Enlighten.GameObjectOps.Editor"`, `using GameObjectOps;`)
```csharp
OpsApplyResult res = OpsEngine.Apply(TargetUri.Parse("scene:/"), xmlString);
OpsEngine.Set(TargetUri.Parse("/Hero#Rigidbody"), new Dictionary<string, string> { ["m_Mass"] = "5", ["m_Drag"] = "0.5" });
GameObject uiRoot = OpsEngine.InstantiateFile("Assets/Templates/LoginView.xml", canvasTransform);
object tree = Inspector.Export(TargetUri.Parse("Assets/UI/HUD.prefab"), new InspectOptions { MaxDepth = 4, IncludeProperties = true });
```

### Zero-Reflection Custom CLI Command (`asmdef` reference: `"Enlighten.EnOps.Editor"`, `using EnOps;`)
```csharp
internal static class MyStudioCommands
{
    [CliCommand("level validate", Mutates = false, PlayMode = PlayModeGate.Edit, Summary = "Validate spawn points in active level")]
    public static CliResult ValidateSpawnPoints([Arg(Pos = 0)] int minSpawns = 4)
    {
        int count = UnityEngine.GameObject.FindGameObjectsWithTag("Respawn").Length;
        return count >= minSpawns
            ? CliResult.Success($"Valid: {count} spawn points.")
            : CliResult.Fail("validation_failed", $"Expected >= {minSpawns} spawn points, found {count}.");
    }
}
```
*(Automatically compiled into a typed `Expression` delegate and exported to `Library/EnOps/catalog.json` on next Domain Reload—zero manual registration.)*

### Optional Dependency & Conditional Compilation (`ENLIGHTEN_ENOPS`)
When writing project/framework C# code referencing `using GameObjectOps;` or `using EnOps;` that must continue compiling if `com.enlighten.enops` is uninstalled, configure `versionDefines` on the **consumer's Editor `.asmdef`** (never write `ENLIGHTEN_ENOPS` into `ProjectSettings/ProjectSettings.asset`):

- **Standard Define Symbol**: `ENLIGHTEN_ENOPS` (triggered via `"versionDefines": [{ "name": "com.enlighten.enops", "expression": "", "define": "ENLIGHTEN_ENOPS" }]`)
- **Assembly Names & Fixed GUIDs**:
  - `Enlighten.GameObjectOps.Editor` (`GUID:d76a1f4b886dbf14fbf6bd1e596bdc3f`) — L0 `GameObjectOps` namespace
  - `Enlighten.EnOps.Editor` (`GUID:5c7b391947501f54ead67d31d61ff073`) — L1 `EnOps` namespace (`[CliCommand]`, `[Arg]`, `CliResult`)
- **Two Consumer Patterns**:
  1. **Dedicated Extension `.asmdef`** (recommended, also works in `Assets/Editor/EnOps/*.asmdef` for non-`.asmdef` projects): Add `versionDefines` + `"defineConstraints": ["ENLIGHTEN_ENOPS"]` — entire assembly skips compilation automatically when `com.enlighten.enops` is absent (zero `#if` needed).
  2. **Shared Consumer `.asmdef`**: Add `versionDefines` (Unity ignores unresolved `.asmdef` references) and wrap `using GameObjectOps;` / `using EnOps;` and call sites in `#if ENLIGHTEN_ENOPS ... #endif`.
