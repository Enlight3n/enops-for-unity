# EnOps for Unity (`com.enlighten.enops`)

**[English](README.md)** | **简体中文** · **[全量 AI 与命令速查索引 (`REFERENCE.md`)](REFERENCE.md)** · **[架构设计 (`ARCHITECTURE.md`)](ARCHITECTURE.md)**

[![Unity](https://img.shields.io/badge/Unity-2022.3%20LTS%20%7C%20Unity%206-000000?logo=unity)](package.json)
[![Editor-Only](https://img.shields.io/badge/体积侵入-100%25%20Editor--Only%20(运行时%200%20Byte)-2ea44f)](Editor/Enlighten.EnOps.Editor.asmdef)
[![Zero-Daemon](https://img.shields.io/badge/架构-Batch--Native%20%7C%20零守护进程-0969da)](ARCHITECTURE.md)

**EnOps for Unity** 是面向 **Unity 2022.3 LTS** 与 **Unity 6** 的**原生批处理优先（Batch-Native）**、零后台守护进程（Zero-Daemon）、100% Editor-Only 的 AI 编辑器自动化内核、渐进式 CLI/MCP 桥（`enops`）与声明式层级引擎（`GameObjectOps`）。

它彻底抛弃了“一轮对话发一条命令”的高延迟高计费模式，以及传统 Unity MCP 往每轮上下文硬塞 60+ 个工具定义的臃肿做法——将 **1..N 步完整操作计划作为唯一一等公民**，在单次主线程帧内完成两阶段预检、单 `UndoGroup` 执行与跨场景/新建资产的自动原子回滚。

---

## 目录与仓库文档索引

- [1. 一句话交由 AI 自动安装并自注入 Skill（直接复制给你的 AI）](#1-一句话交由-ai-自动安装并自注入-skill直接复制给你的-ai)
- [2. 为什么选 EnOps？（对比 Unity 官方原生 CLI 与传统 MCP）](#2-为什么选-enops对比-unity-官方原生-cli-与传统-mcp)
- [3. 手动快速上手与 MCP 接入](#3-手动快速上手与-mcp-接入)
- [4. 原生批处理（Batch-Native）与两阶段原子回滚](#4-原生批处理batch-native与两阶段原子回滚)
- [5. 声明式 `GameObjectOps` 与统一 `TargetUri` 寻址](#5-声明式-gameobjectops-与统一-targeturi-寻址)
- [6. 双层 AI 索引架构与 25 组正交命令总览（107 条）](#6-双层-ai-索引架构与-25-组正交命令总览107-条)
- [7. 5 行 C# 零反射扩展项目专属命令](#7-5-行-c-零反射扩展项目专属命令)
- [8. 版权与商标声明](#8-版权与商标声明)

| 仓内文件与索引入口 | 用途说明 |
| --- | --- |
| **[`Skills~/enops/SKILL.md`](Skills~/enops/SKILL.md)** | AI 常驻轻量路由索引卡（`< 800` Tokens）：锁定必选批处理工作流与 `< 2ms` 本地渐进查命令 |
| **[`Skills~/gameobject-ops/SKILL.md`](Skills~/gameobject-ops/SKILL.md)** | AI 声明式 `<Create>` / `<Patch>` XML 与 `TargetUri` 语法速查 Skill |
| **[`REFERENCE.md`](REFERENCE.md)** | **单文件全量 AI 与开发者速查字典**：完整收录全部 25 组 107 条命令精确签名、`TargetUri` 全表、XML 语法糖、退出码、MCP Schema 与 C# API |
| **[`ARCHITECTURE.md`](ARCHITECTURE.md)** | 内核设计详解：`< 2ms` 零扫描域重载、四分支文件级跨重载 Ticket、线协议与载体回滚契约 |

---

## 1. 一句话交由 AI 自动安装并自注入 Skill（直接复制给你的 AI）

无需手动配置。把下面这段话直接发给正在维护你 Unity 工程的**任意 AI 编程助手**，它会自行完成包安装、`enops` 命令注册，并**把包内自带的 Skill 注入到它自己的技能/规则配置中**：

```text
请为当前 Unity 工程安装 "EnOps for Unity"，并将包内自带的 Skills 注入到你自身的技能/规则配置中：

1. 在工程 `Packages/manifest.json` 的 `dependencies` 中加入：
   `"com.enlighten.enops": "https://github.com/Enlight3n/enops-for-unity.git"`
2. Unity 解析完包后（或拉起编辑器后），在 `Library/PackageCache/com.enlighten.enops@*`（或本地 `Packages/com.enlighten.enops`）定位包目录：
   - 执行 `<Unity自带dotnet> Library/EnOps/Bin/enops.dll --project <工程根目录> install` 将 `enops` 注册到全局 PATH；若你支持 MCP，也可按需接入 `enops mcp --project <工程根目录>`。
3. 读取包目录下的 `Skills~/enops/SKILL.md` 与 `Skills~/gameobject-ops/SKILL.md`（并记住同级 `REFERENCE.md` 是包含全部 107 条命令与 XML 细节的按需全量速查字典）。
4. 将 `enops` 与 `gameobject-ops` 两个 Skill 复制或注册到你当前智能体可持久生效的 Skills / Rules 目录中，此后所有 Unity 操控严格遵循 Batch-Native 原生批处理方式（`enops "<步骤1>" "<步骤2>" ...`）一次成批提交。
```

---

## 2. 为什么选 EnOps？（对比 Unity 官方原生 CLI 与传统 MCP）

在 AI 驱动 Unity 开发时，**最大的成本与耗时不在编辑器执行的那几毫秒，而在大模型的对话轮次（Turn）与每轮重复计费的上下文 Token**，其次是 Domain Reload 扫描卡顿与主线程弹窗死锁。

| 对比维度 | EnOps for Unity (`enops`) | Unity 官方原生 CLI (`unity` + `com.unity.pipeline`) | 传统社区 Unity MCP 插件 |
| --- | --- | --- | --- |
| **一等执行单元** | **原生批处理（Batch-Native，每次调用即 `1..N` 步计划）** — 支持 `"s1" "s2"`、`::`、`@plan.enops` 及必填 `steps[]` 的 `unity_batch` MCP | 默认单命令交互（`job batch` 作为附属子命令单独存在） | 暴露 40~80 个碎粒度单步 MCP 工具，天然诱导一轮调一步 |
| **中途失败恢复** | **Phase 1 `< 0.1ms` 全步预校验**（任一步写错参数 0 执行拦截）+ **Phase 2 单 `UndoGroup` 与新建磁盘资产自动清理回滚** | 中途报错时前序修改残留在场景或磁盘中 | 留下半成品脏场景，AI 需额外消耗多轮对话清理现场 |
| **层级与序列化数据** | **统一声明式 `GameObjectOps`（`ops apply / set / inspect / schema`）** 通吃 `scene: / .prefab / stage: / play: / importer: / settings:`，原生支持 Prefab Variant、16 种 `RectTransform` 锚点、`builtin:`、`LayerMask`、`[SerializeReference]` | 拆散在 `gameobject`、`component`、`prefab`、配置等多套命令中 | 搭一个 30 节点界面要连发几十次 `create` / `add` / `set` |
| **模型上下文开销** | **常驻 `< 800` Tokens**（轻索引卡 + `< 2ms` 本地读 `catalog.json` 渐进检索；MCP **仅 3 个工具**，且 `unity_batch` 自动把截图以图片块内联传回） | 需逐组调 `--help` 拼接命令 | 每轮对话固定消耗 **8,000 ~ 25,000+ Tokens** 工具描述 |
| **外部依赖与守护进程** | **零外部依赖、零 Daemon** — 直接用 Unity 自带 `.NET 6 + Roslyn 4.3` 自举编译 `enops.dll`，编辑器直连 `127.0.0.1` | 需额外部署和管理匹配的外部 `unity` CLI 二进制 | 依赖 Node.js / Python / 外部 `.NET SDK` 或后台常驻桥接进程 |
| **Domain Reload 开销** | **`< 2ms` `[InitializeOnLoad]`** — 零 `Assets/` 扫描、零 `FileSystemWatcher`、`< 1ms` C++ `TypeCache`、预编译 `Expression` 零反射委托、单 `SerializedObject` `SetMany` | 随管线扩展包钩子浮动 | 常见重载后数秒全程序集反射卡顿或断连挂起 |
| **Safe Mode、弹窗与失焦防冻** | 离线直抽 Safe Mode `Editor.log` `error CS####` 行号；进程外 Win32 `#32770` 原生模态框探测与代点（启动期未加载包前亦可解围）；`editor play` 自动 60Hz 后台保活 + `state wait` 服务端条件等待 | 主线程被启动期或保存类原生模态框阻塞时恢复受限 | 遇到原生弹窗或编辑器切后台失焦即超时卡死 |

### 实机测得耗时基线（Unity 2022.3 LTS）

| 操作项 | 实测耗时 |
| --- | --- |
| `[InitializeOnLoad]` 域重载监听初始化 | **`< 2.0 ms`** |
| 本地离线渐进查命令（`enops -h` / `enops find`） | **`< 2.0 ms`**（不连编辑器） |
| 批次 Phase 1 全步参数与门禁预校验 | **`< 0.1 ms`** |
| `ops apply` 活场景单节点建树 / `ops set` 单次写入 5 个组件字段（`SetMany`） | **`0.80 ms`** / **`3.33 ms`**（内核耗时） |
| 3 步只读探测批次（`editor snapshot :: scene list :: console status`） | **`4.42 ms`**（3 步合计） |
| 温热 `enops shell --ndjson` 流（连续执行 50 条命令） | **`~1.4 ms / 帧`**（含 `.NET` 启动总计 `227 ms`） |
| `capture game`（含 `ScreenSpaceOverlay` UGUI 离线合成 + `--probe` 像素取色） | **`17.6 ms`** |

---

## 3. 手动快速上手与 MCP 接入

1. **单 URL 一键安装**：打开 Unity `Window -> Package Manager -> + -> Add package from git URL...` 填入：
   ```text
   https://github.com/Enlight3n/enops-for-unity.git
   ```
   *(包内同时包含零外部依赖的 L0 `Enlighten.GameObjectOps.Editor` 与 L1 `Enlighten.EnOps.Editor`，均严格限定 `"Editor"` 平台，打包运行时体积为 `0 Byte`。)*
2. **注册全局命令**：打开 `Window -> EnOps -> Open Console`，点击 **`Install enops to PATH`**。
3. **接入 AI 助手**：
   - **CLI + Skill 模式（最省上下文，推荐）**：将 [`Skills~/enops/SKILL.md`](Skills~/enops/SKILL.md) 与 [`Skills~/gameobject-ops/SKILL.md`](Skills~/gameobject-ops/SKILL.md) 放入 AI 的 Skills 目录（或点击面板上的 **Copy AI Rule**）。
   - **MCP 模式（仅 3 个原生批处理工具：`unity_find`、`unity_batch`、`unity_eval`）**：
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

## 4. 原生批处理（Batch-Native）与两阶段原子回滚

每次调用 `enops` 都是在提交一份多步计划，把可预见的连续步骤一次性打包扔进去：

```bash
# 1. 多引号步骤事务（1 次 TCP 往返、单 UndoGroup，编辑器里按 1 次 Ctrl+Z 即可整批撤销）
enops \
  "mat create Assets/Art/Hero.mat Standard _Color=#2E7DFF _Glossiness=0.8" \
  "ops apply scene:/ --file hero.xml" \
  "ops set /World/Hero#Rigidbody m_Mass=5.5 m_Drag=0.4 m_UseGravity=true" \
  "prefab save Assets/Prefabs/Hero.prefab /World/Hero" \
  "prefab audit Assets/Prefabs/Hero.prefab" \
  "capture scene --target /World/Hero --out Library/EnOps/hero.png"

# 2. '::' 单行无大引号串联（PowerShell / CMD / Bash / Zsh 通吃）
enops editor snapshot :: scene list :: console status

# 3. 跨编译 + 进 PlayMode + 交互截图 + 退 PlayMode 一条命令直通（也可写进纯文本跑 'enops @verify.enops'）
enops \
  "editor sync" \
  "editor play" \
  "state wait UnityEngine.Time frameCount --op changed" \
  "ugui click play:/Canvas/BtnStart" \
  "capture game --out Library/EnOps/play.png --probe 160,90" \
  "editor stop"
```

- **第 5 步写错参数或漏 `--yes`**：Phase 1 在 `< 0.1ms` 内整批拦截，**第 1 步都不会执行**。
- **第 5 步运行期找不到对象报错**：Phase 2 自动执行 `Undo.RevertAllDownToGroup` **并一并删除本批次前 4 步刚新建的磁盘资产**，工程瞬间回到执行前干净状态，AI 修好第 5 步即可原样重交整批。

---

## 5. 声明式 `GameObjectOps` 与统一 `TargetUri` 寻址

一套 `TargetUri` 语法统一定位 Unity 所有数据载体：
- **活场景**：`scene:/`（场景根）、`/World/Hero#CapsuleCollider`、`scene:Main/Canvas`
- **Prefab 资产（预览场景隔离读写）**：`Assets/UI/HUD.prefab`、`Assets/UI/HUD.prefab#Header/Title#Text`
- **打开中的 PrefabStage / PlayMode 运行时**：`stage:/Panel/BtnOk`、`play:/DontDestroyOnLoad/AudioMgr`
- **导入器 / 工程设置 / 内置资源**：`importer:Assets/UI/bg.png`、`settings:time`、`builtin:UISprite`

一份 XML 原子事务即可完成 **Prefab Variant（`base="..."`）**、**16 种 `RectTransform` 锚点预设 + `padding`**、**`@id` 跨组件引用绑定**、**`LayerMask` 按名组合（`"Default|UI"`）** 与 **`[SerializeReference]` 多态树实例化**：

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

## 6. 双层 AI 索引架构与 25 组正交命令总览（107 条）

为了既让 AI **100% 掌握全部能力不漏调**，又**不把一万 Token 的全量手册每轮硬塞进上下文烧钱**，EnOps 采用双层索引设计：
1. **第一层 — 常驻轻路由索引（[`Skills~/enops/SKILL.md`](Skills~/enops/SKILL.md)）**：注入给 AI 日常常驻（仅 `< 800` Tokens），包含全 25 组能力地图，需要用哪组时本地 `< 2ms` 执行 `enops <group> -h`、`enops find <关键词>` 或 `enops ops schema <Type>` 即刻拿精准签名。
2. **第二层 — 单文件全量速查字典（[`REFERENCE.md`](REFERENCE.md)）**：把全部 107 条命令签名、`TargetUri`、XML 全语法与 MCP Schema 汇集在一份单文件字典中，供人类翻阅、离线检索或直接喂给纯网页端大模型。

| 领域分类 | 命令组与核心能力索引（全部 107 条精确参数签名见 [`REFERENCE.md`](REFERENCE.md)） |
| --- | --- |
| **层级与序列化核** | `ops` (4)：`apply` (`<Create>/<Patch>`)、`set` (`SetMany`)、`inspect`、`schema` |
| **场景与 Prefab** | `scene` (5)：`list/open/save/new/find` · `prefab` (9)：`instantiate/save/variant/overrides/apply/revert/unpack/audit/stage` |
| **材质与 Shader** | `mat` (4)：`create/info/set/clean`（清理废弃 `m_SavedProperties`） · `shader` (1)：`info`（属性表与编译报错精确行号） |
| **动画与 Timeline** | `anim` (4)：`info/clip/controller/play` · `timeline` (4)：`info/create/add-track/add-clip`（零硬程序集耦合） |
| **资产与 UPM 包** | `asset` (12)：`find/info/deps/refs/create/import/mkdir/move/copy/delete/export-pkg/import-pkg` · `pkg` (3)：`list/add/remove` |
| **烘焙与地形雕塑** | `bake` (3)：`light/navmesh/status` · `terrain` (5)：`info/sample/snapshot/restore/sculpt`（二进制 `.tsnap` 秒级快照回滚） |
| **UI 与视觉截图** | `ugui` (5)：`canvases/tree/click/input/raycast` · `uitk` (2)：`tree/click` · `capture` (3)：`game`（含 Overlay UI 与 `--probe`）、`scene`（`--target` 自动取景）、`window` |
| **编辑器、文档与性能** | `editor` (19)：`status/instances/open/close/oneshot/snapshot/sync/save/play/stop/pause/step/auto-tick/menu/select/undo/redo/defines/perf` · `docs` (2)：`api/url` · `console` (3)：`status/get --since/clear` · `profiler` (3)：`stats/memory/frames` |
| **反射逃生舱、测试与打包** | `state` (4)：`get/set/call/wait` · `script` (3)：`eval/run/recompile` · `shell` (1) · `dialog` (2)：`list/click` · `ticket` (2) · `test` (1) · `build` (3)：`target/scenes/run` |

---

## 7. 5 行 C# 零反射扩展专属命令（含可选包宏保护）

在业务工程任意 Editor `.asmdef` 中引用 `"Enlighten.EnOps.Editor"`，给静态方法标上 `[CliCommand]`，下次域重载即自动预编译为强类型 `Expression` 委托并导出到 `catalog.json`：

```csharp
#if ENLIGHTEN_ENOPS
using EnOps;

internal static class CustomProjectCommands
{
    [CliCommand("nav audit", Summary = "校验当前关卡所有传送门连接完整性")]
    public static CliResult AuditPortals([Arg(Pos = 0)] string sceneFilter = "Assets/Scenes")
        => CliResult.Success($"已完成 '{sceneFilter}' 传送门校验。");
}
#endif
```
*(若业务编辑器工具只需调用纯 C# 声明式 XML 建树引擎而无需扩展 CLI 命令，可在 `.asmdef` 中仅引用 `"Enlighten.GameObjectOps.Editor"`，直接调用 `GameObjectOps.OpsEngine.Apply` / `InstantiateFile`。)*

### 业务工程可选依赖与条件编译（`ENLIGHTEN_ENOPS`）
若业务工程或共享框架在未安装 `com.enlighten.enops` 时仍需保留 `using GameObjectOps;` / `using EnOps;` 代码且正常通过编译，请在**业务侧 Editor `.asmdef`** 中配置 `versionDefines`（严禁把 `ENLIGHTEN_ENOPS` 写入 `ProjectSettings.asset` 全局宏，否则移除包后会残留死宏导致编译报错）：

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
- **独立扩展目录 `.asmdef`（推荐，同样适用于无 `.asmdef` 老工程的 `Assets/Editor/EnOps/` 子目录）**：保留 `"defineConstraints": ["ENLIGHTEN_ENOPS"]`，未安装该包时 Unity 自动整包跳过编译，`.cs` 代码无需写任何 `#if`。
- **与现有业务共用 `.asmdef`**：去掉 `defineConstraints`，在 `.cs` 中用 `#if ENLIGHTEN_ENOPS ... #endif` 包裹 `using GameObjectOps;` / `using EnOps;` 及调用处（Unity 会自动忽略未安装的 `.asmdef` 引用）。
- **程序集固定 GUID**（开启 `"useGUIDs": true` 时）：`Enlighten.GameObjectOps.Editor` = `GUID:d76a1f4b886dbf14fbf6bd1e596bdc3f`，`Enlighten.EnOps.Editor` = `GUID:5c7b391947501f54ead67d31d61ff073`。

---

## 8. 版权与商标声明

Copyright (c) 2026 Enlighten. 保留一切权利（All Rights Reserved）。

当前项目仍处于快速迭代演进阶段，暂不对外授予开源许可证。

本项目为 Enlighten 独立研发项目，与 Unity Technologies 无隶属、背书或赞助关系。“Unity” 是 Unity Technologies 或其关联公司的商标或注册商标。
