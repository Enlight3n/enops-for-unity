---
name: enops
description: Batch-Native Unity Editor automation engine (25 orthogonal groups, 107 commands), Two-Phase pre-validated single-UndoGroup atomic batch execution, MCP unity_batch, CI oneshot, and unified GameObjectOps.
---
# EnOps for Unity (`enops`) — Mandatory Batch-First Workflow

> **MANDATORY RULE FOR AI AGENTS**: `enops` is a **Batch-Native** engine. **NEVER** submit commands one-by-one across separate LLM turns when steps can be planned together. Plan your full sequence (`Orient` -> `Batch Act + Verify`) and submit all steps in **ONE batch invocation** (`enops "<step1>" "<step2>" ...`, `enops <s1> :: <s2> ...`, `enops @plan.enops`, or MCP `unity_batch` with `steps: [...]`).

## 1. Batch-Native Submission Forms (All EditMode Batches Are Atomic by Default)
- **Quoted multi-step plan (recommended for 2–10 steps, zero temp files)**:
  ```bash
  enops \
    "mat create Assets/UI/Btn.mat Standard _Color=#2E7DFF" \
    "ops apply scene:/ --file hud.xml" \
    "ops set /Hud/Btn#Image m_Material=Assets/UI/Btn.mat" \
    "prefab save Assets/UI/Hud.prefab /Hud" \
    "prefab audit Assets/UI/Hud.prefab" \
    "capture game --out Library/EnOps/hud.png --probe 160,90"
  ```
- **Inline `::` chain (shell-safe across PowerShell, CMD, Bash, Zsh)**:
  `enops editor snapshot :: scene list :: console status`
- **Plan script file or piped stdin (for 10+ steps or cross-PlayMode verification pipelines; plain 1-cmd-per-line with `#` comments, no JSON boilerplate needed)**:
  `enops @verify.enops`  *(or pipe multiline script directly into `enops`)*
- **Transaction Guarantees**:
  1. **Phase 1 Preflight (`< 0.1ms`)**: Every step's command name, argument types, `--yes` gate, and Edit/Play mode are pre-bound *before* Step 1 executes. Any typo in Step 10 rejects the batch with **0 steps executed**.
  2. **Phase 2 Atomic Rollback**: Consecutive EditMode steps run inside a **single `UndoGroup`** and track newly created disk assets. Success collapses into 1 `Ctrl+Z`; failure at Step K automatically rolls back Steps `1..K-1` (both live Scene/Stage edits and newly created assets) so you can fix Step K and resubmit the batch verbatim. (Pass `--no-atomic` or `--continue-on-error` only when partial execution is desired.)
  3. **Auto Cross-Reload & Cross-PlayMode Segmentation**: Plans mixing EditMode mutations, `editor sync`, `editor play`, `state wait`, PlayMode UI interactions, `capture game`, and `editor stop` are automatically segmented across Tickets in one single call.

## 2. Progressive Command Discovery (Local `<2ms`, Zero Editor Round-Trip)
- List all 25 orthogonal groups (107 commands): `enops -h`
- List single-line signatures in a group: `enops <group> -h`
- Fuzzy search commands: `enops find <keyword>`
- Full offline reference manual (all 107 command signatures, `TargetUri` table, XML grammar & MCP schemas, read on demand only when needed): `../../REFERENCE.md` (and XML quick examples in `../gameobject-ops/SKILL.md`)
- Groups: `ops` (4) | `scene` (5) | `prefab` (9) | `mat` (4) | `shader` (1) | `anim` (4) | `timeline` (4) | `asset` (12) | `editor` (19) | `pkg` (3) | `docs` (2) | `console` (3) | `profiler` (3) | `bake` (3) | `ugui` (5) | `uitk` (2) | `terrain` (5) | `capture` (3) | `script` (3) | `state` (4) | `shell` (1) | `dialog` (2) | `ticket` (2) | `test` (1) | `build` (3)

## 3. Standard 2-Turn AI Loop
1. **Turn 1 — Batch Orient**:
   `enops "editor snapshot" "console status" "ops schema CapsuleCollider"`
   *(Offline / Safe Mode recovery works automatically via `enops status`, extracting `error CS####` from `Editor.log`; modal dialogs via `enops dialog list` -> `enops dialog click <button>`.)*
2. **Turn 2 — Batch Mutate + Audit + Visual/PlayMode Verify**:
   - Use `ops apply <targetUri> --file <xml>` for hierarchy `<Create>` / `<Patch>` (supports `<Create base="...">` Variants, `builtin:...`, `LayerMask`, `[SerializeReference]`, 16 `RectTransform` presets + `padding`, `@id`/`$id`) and `ops set <targetUri> key=val` across `scene:`, `.prefab`, `stage:`, `play:`, `importer:`, `settings:`.
   - Combine mutations + verification in one batch, e.g. PlayMode end-to-end verification in a single call:
     ```bash
     enops \
       "editor sync" \
       "editor play" \
       "state wait UnityEngine.Time frameCount --op changed" \
       "ugui click play:/Canvas/BtnStart" \
       "capture game --out Library/EnOps/play.png --probe 160,90" \
       "editor stop"
     ```

## 4. Writing Project C# Extensions (`ENLIGHTEN_ENOPS` Guard Rule)
Whenever adding C# files in a Unity project that reference `using EnOps;` (`[CliCommand]`) or `using GameObjectOps;`, guard against `com.enlighten.enops` removal via `.asmdef` `versionDefines` (NEVER add `ENLIGHTEN_ENOPS` to `ProjectSettings.asset`):
- Add `"versionDefines": [{ "name": "com.enlighten.enops", "expression": "", "define": "ENLIGHTEN_ENOPS" }]` to the consumer Editor `.asmdef` (references: `"Enlighten.EnOps.Editor"` / `GUID:5c7b391947501f54ead67d31d61ff073`, `"Enlighten.GameObjectOps.Editor"` / `GUID:d76a1f4b886dbf14fbf6bd1e596bdc3f`).
- Either place extension scripts in a dedicated Editor `.asmdef` with `"defineConstraints": ["ENLIGHTEN_ENOPS"]`, or wrap `using` directives and call sites in `#if ENLIGHTEN_ENOPS ... #endif`.
