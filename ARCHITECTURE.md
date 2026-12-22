# EnOps for Unity (`com.enlighten.enops`) 框架设计

> [!NOTE]
> 核心约束：**无常驻 Daemon 守护进程**；纯 Editor-Only 隔离（零运行时残留）；单 UPM 包一键安装 + 包内双 `.asmdef` 单向分层。
> 运行时基线：依托 Unity 2022.3 LTS 与 Unity 6 自带的 `.NET 6` 运行时与 `Roslyn 4.3`（无需独立 apphost）。

## 1. 总体结构：单包双程序集、两个进程

```mermaid
flowchart LR
  subgraph P1["enops 进程（.NET 6，Unity 自带运行时）"]
    C["CLI / shell 模式<br/>瞬时或温热长连接"]
    M["MCP 模式<br/>随 AI 会话常驻"]
    RC["Roslyn 编译器<br/>（Unity 自带 4.3）"]
    DW["Win32 弹窗探测与代点"]
  end
  subgraph P2["Unity 编辑器进程（Mono 域）"]
    L["Listener<br/>127.0.0.1 TcpListener"]
    Q["MainThreadQueue<br/>主线程派发"]
    K["命令内核（L1 EnOps）<br/>注册 / 绑定 / 中间件"]
    G["GameObjectOps（L0）"]
    L --> Q --> K --> G
  end
  C -- "帧协议 + token" --> L
  M -- "帧协议 + token" --> L
  C -. "读 endpoint.json / catalog.json" .- F[("Library/EnOps/")]
  K -. "写" .- F
```

| 分层（同属 `com.enlighten.enops`） | 程序集 / 目录 | 职责 | 依赖 |
| --- | --- | --- | --- |
| **L0 声明式层级与序列化底座** | `Enlighten.GameObjectOps.Editor`（`Editor/GameObjectOps/`） | 寻址（`TargetUri` / `builtin:`）、类型缓存、序列化赋值（含 `LayerMask` 与 `[SerializeReference]`）、四类载体宿主、XML `<Create>/<Patch>`（含 Prefab Variant 与 `RectTransform` 语法糖）、结构化检视 | 无（可供业务编辑器程序集单独引用） |
| **L1 编辑器内核与 CLI/MCP 桥** | `Enlighten.EnOps.Editor`（`Editor/`） + `Tools~/EnOps` 源码 | 监听、主线程派发、命令注册、中间件、26 组正交命令、`enops` 客户端自举构建与 MCP | L0；`com.unity.nuget.newtonsoft-json`（MIT） |

**核心原则**：
- 编辑器里只做"执行"。
- 等待、重试、弹窗处理、Safe Mode 离线诊断、动态编译、MCP 都放在 `enops` 进程。
- 编辑器卡死、未完成加载或正在重载时，`enops` 仍然能判断状态并给出明确结果。

## 2. 编辑器内核

### 2.1 启动（`[InitializeOnLoad]`，要求 < 2ms）
1. 如果是 `AssetImportWorker` 子进程，或是 batchmode 且没有 `-enops` 参数，直接返回。
2. 从 `SessionState`（跨域重载保留、编辑器退出时清空）中读取 `token` 和上次使用的 `port`。没有就新生成。
3. 在后台线程监听 `127.0.0.1:port`。端口被占用时改用随机端口。
4. 写入 `Library/EnOps/endpoint.json`（零反射手动拼装 JSON，避免触发 Newtonsoft 冷启动开销）：
   ```json
   { "proto": 1, "pid": 1234, "port": 51234, "token": "…", "state": "ready",
     "epoch": 7, "unity": "2022.3.x", "catalogHash": "…" }
   ```
5. 主线程空闲时异步执行：程序集哈希变化后才重新导出 `catalog.json` 和 `refs.txt`（引用程序集路径列表，给客户端编译脚本用），并校验自举构建 `Library/EnOps/Bin/enops.dll`。

### 2.2 域重载生命周期
| 时机 | 行为 |
| --- | --- |
| `beforeAssemblyReload` | 把 `endpoint.json` 的 `state` 写成 `reloading`，`epoch+1`；把未完成的 ticket 落盘；关闭监听 |
| 重载完成（`[InitializeOnLoad]`） | 按 2.1 用**同一端口和 token** 重新监听，**先结算落盘的重载 ticket**，再把 `state` 改回 `ready` |
| `EditorApplication.quitting` | 删除 `endpoint.json` |

**取票制（ticket）跨重载**：凡是**可能**触发重载的命令（`editor sync`、`editor play`、`script recompile`、`pkg add/remove`、`build target`）按下面的分支处理，保证每条路径都会结束：

| 分支 | 判定 | 结果 |
| --- | --- | --- |
| 没有触发编译 | `Refresh()` 之后的 2 个编辑器 tick 内，既没有收到 `compilationStarted`，`isCompiling` 也为 false | **不开票**，直接同步返回（只读 `isCompiling` 一次不可靠，编译可能延后一帧才开始） |
| 编译失败 | `compilationFinished`（整批编译结束）时，汇总的诊断里有 Error | **当场**把报错写入 ticket，并标记为 done（编译失败时 Unity 不会重载） |
| 编译成功 | 整批编译结束且无 Error | 先写入 warning，由新域的 `[InitializeOnLoad]` 标记为 done |
| 进入 PlayMode | `playModeStateChanged == EnteredPlayMode` | 标记为 done；如果关闭了 Enter Play Mode 时的域重载，也走这条路径 |

- 诊断由 `assemblyCompilationFinished` 逐个程序集累积，是否完成以 `compilationFinished` 为准，避免多 asmdef 工程编完第一个程序集就误判。
- 客户端轮询时**直接读本地文件** `Library/EnOps/tickets/<id>.json`，不走 TCP，因此不受重载瞬间端口断开的影响。
- **所有运行期文件**（`endpoint.json`、tickets、catalog）一律先写 `.tmp`，再用 `File.Replace` / `File.Move` 原子替换，避免读到写了一半的文件。

### 2.3 主线程派发与失焦保活
- 监听线程收到帧后，校验 token 并解析，放入 `ConcurrentQueue`，然后**唤醒主线程**：反射调用 `EditorApplication.SignalTick`，失败时退回 `QueuePlayerLoopUpdate`。
- 主线程在 `EditorApplication.update` 里排空队列。每帧限定时间片（默认 8ms），超出的命令留到下一帧执行。
- `editor play` 自动开启后台 60Hz 保活线程并记录/恢复 `Application.runInBackground`，确保编辑器失焦在后台时 `Time.frameCount`、协程与物理帧持续推进。
- 命令声明 `Thread = Any` 时，直接在监听线程执行，例如 `ping`。

### 2.4 命令模型
```csharp
[CliCommand("ops set", Mutates = true, Summary = "Set serialized properties on any TargetUri with rollback")]
static CliResult Set(
    CliContext ctx,
    [Arg(Pos = 0, Summary = "TargetUri (e.g. /Hero#CapsuleCollider or importer:Assets/bg.png)")] TargetUri target)
```
- **注册**：通过 `TypeCache.GetMethodsWithAttribute<CliCommandAttribute>()` 发现命令。外部业务工程只需在 asmdef 里引用 `Enlighten.EnOps.Editor`，再标上 `[CliCommand]` 即可，是强类型方案，零运行期热路径反射。
- **元数据**：`Mutates`（是否写操作）、`Thread`（Main/Any）、`Reload`（是否会触发重载，走取票制）、`PlayMode`（Edit/Play/Any）、`Gate`（高副作用命令，必须显式加 `--yes`，如 test/build/delete/close）。
- **参数绑定**：客户端一律传字符串，服务端按参数类型解析。解析器复用 L0 的 `ValueParser`，使 CLI 与 XML 的值语法完全一致。
- **返回**：`CliResult` 包含 `data`（结构化结果）、`summary`（一行人类可读摘要）和可选的 `artifacts`（文件路径，如截图）。

### 2.5 中间件（三层，从外到内）
1. **Perf**：用单调时钟计时，超过 50ms 记入 `perf.ndjson`（追加写入）。
2. **Diagnostics**：维护单调递增日志游标 `cursor`，截取本次命令执行窗口内新增的 Console 错误、异常和编译错误，附在回包里。
3. **Undo**：`Mutates` 命令自动开启 UndoGroup，异常时执行 `RevertAllDownToGroup`，成功时合并成一步并标记 dirty。各载体的回滚能力见 4.3。

> 弹窗检测**不放在编辑器内**。主线程被弹窗卡死时，编辑器内任何中间件都不会执行，所以检测在 `enops` 客户端完成，见 3.3。

## 3. `enops` 客户端

### 3.1 构建与分发
- **源码位置**：`Tools~/EnOps/*.cs`。
- **编辑器内编译**：编辑器首次加载时，用 Unity 自带的 `dotnet.exe + DotNetSdkRoslyn/csc.dll` 编译出 `Library/EnOps/Bin/enops.dll`，以源码哈希作为缓存键。
- **全局安装**：`Window -> EnOps -> Open Console` 里的 Install 按钮把 `enops.dll` 复制到 `%LOCALAPPDATA%\enops\<ver>\`，并生成 `enops.cmd`（Windows）或 `enops` 脚本（macOS/Linux），注册到用户 PATH。
- **版本握手**：每次请求都带 `proto` 版本号。版本不一致时，编辑器返回 `proto_mismatch`，并提示重新安装。

### 3.2 工程发现、连接与 Safe Mode 离线降级
1. 先看 `--project <path>`，没有就从当前目录向上查找 `Library/EnOps/endpoint.json` 或 `Assets + ProjectSettings`。
2. `endpoint.json` 缺失或失效时，`enops status` / `instances` 自动回退解析 `Library/EditorInstance.json` 与 `Logs/Editor.log`，即使工程因编译错误卡在 **Safe Mode** 也能直接提取精确 `error CS####` 行号。
3. 按 `state` 处理：
   - `ready` 时直接连接（`enops shell` 模式下复用单条长连接 TCP Socket，单命令往返约 `1.4ms`）。
   - `reloading` 时每 100ms 重读 `endpoint.json`，直到 `epoch` 变化且 `state=ready`，默认最多等 120 秒，可用 `--wait` 调整。

### 3.3 弹窗处理（Windows）
- 请求发出后超过 `T`（默认 3 秒）未收到回包时，枚举属于该 Unity PID（含 `EditorInstance.json` 解析出的启动期 PID）的可见顶层窗口。
- 同时满足 **`#32770` 类名**和 **owner 窗口被禁用（`!IsWindowEnabled(owner)`）** 两个条件，才判定为真正的模态框，排除非模态浮窗的误判。判定为模态框后停止等待，返回 `blocked_by_dialog`，附带标题、正文和按钮列表。
- `enops dialog list` 和 `enops dialog click "Ignore"` 由客户端直接通过 Win32 完成，兼容启动期 `"Enter Safe Mode?"` 弹窗。

### 3.4 动态脚本（`script eval/run`）
1. **先查缓存**：用 `SHA-256(源码 + refsHash + flags)` 查 `Library/EnOps/eval-cache/<hash>.pe`。命中时直接发送 PE，**完全不加载 Roslyn**。
   - 未命中时，才懒加载 Unity 自带的 Roslyn 4.3 编译，并把结果落盘。
   - 语法错误在客户端直接返回行列号，不打扰编辑器。
2. 编辑器端执行 `Assembly.Load(bytes)`，调用 `__Eval.Run(ctx)`，以源码哈希缓存委托。程序集在下一次域重载时自然释放。
3. 支持 `--internals`：自动注入 `[assembly: IgnoresAccessChecksTo(...)]` 并开启 `MetadataImportOptions.All`。

### 3.5 原生批处理引擎（Batch-Native）与温热管道（`enops shell`）
- **一切调用皆批次（`1..N` 步）**：CLI 原生支持多引号步骤参数（`enops "<s1>" "<s2>"`）、`::` 单行串联（`enops s1 :: s2`）、`@plan.enops` 纯文本/JSON 计划文件与标准输入多行脚本，无需额外的 `flow` 或 `batch` 子命令。
- **两阶段原子事务（`BatchExecutor`）**：
  1. **Phase 1 全步预绑定（`< 0.1ms`）**：在第 1 步执行前一次性完成全部步骤的命令查找、门禁、Edit/Play 模式与强类型参数解析，任一步语法错误即整批零副作用拦截。
  2. **Phase 2 单帧单 `UndoGroup` + 新建资产追踪回滚**：同域 EditMode 步骤在 1 次 TCP 往返内共用外层 `UndoGroup` 与 `AssetModificationProcessor.OnWillCreateAsset` 追踪器；全成合并为 1 步 `Ctrl+Z`，中途失败自动 `RevertAllDownToGroup` 并清理本批次新建磁盘资产。
- **跨重载自动分段**：批次中夹有 `editor sync`、`editor play/stop`、`pkg add/remove` 等边界步骤时，客户端自动将前段同域步骤打包为单帧批次，跨过 Ticket 等待后继续发后段批次。
- `enops shell [--ndjson] [--json]`：驻留单 `.NET` 进程并复用池化 TCP 连接（NDJSON 帧同样支持 `steps: [...]` 批次数组）。

### 3.6 输出
- 默认输出紧凑文本：一行摘要，后接必要数据和诊断增量。
- `--json` 输出完整回包，供脚本和 AI 解析。
- 进程退出码：`0` 成功；`1` 命令失败；`2` 参数错误；`3` 编辑器不可用（未运行、Safe Mode、超时）；`4` 被弹窗阻塞。

### 3.7 JSON 库
- 编辑器侧使用 `com.unity.nuget.newtonsoft-json`。
- `enops` 侧使用 .NET 6 自带的 `System.Text.Json`，安装时只需复制 `enops.dll` 一个文件。

### 3.8 MCP（`enops mcp` — 批处理原生三工具契约）
通过 stdio 仅提供 3 个正交工具，通过必填 `steps: string[]` 从 Schema 层强制 AI 一次性提交多步计划：

| 工具 | 作用 |
| --- | --- |
| `unity_find` | 按关键词检索命令，返回单行签名（读本地 `catalog.json`，`< 2ms`） |
| `unity_batch` | 执行 `1..N` 步有序 `steps: string[]` 批次计划（默认单 `UndoGroup` 原子回滚，自动跨重载/PlayMode，并自动将批次中任意 `capture` 步骤产出的 PNG 作为 `image/png` 内联回传） |
| `unity_eval` | 执行 C# 片段（常驻 Roslyn 4.3 + `eval-cache`） |

## 4. GameObjectOps（L0）

### 4.1 对外 API（纯 C#，供 EnOps CLI、EnFrame 和菜单工具共用）
```csharp
TargetUri.Parse("scene:/Canvas/HUD");                 // 寻址
ObjectResolver.Resolve(uri) -> ResolvedTarget         // Object + Host + Kind
ValueParser.TryParse(Type, string, out object, out _) // "0,1,0" "#FF5500" "builtin:UISprite" "@id"
SerializedWriter.Set(Object, "m_Color", string)       // 统一赋值核（含 LayerMask）
OpsEngine.Apply(TargetUri, string xml, OpsOptions)    // <Create>/<Patch> 事务
Inspector.Export(TargetUri, InspectOptions)           // 结构化只读导出
```

### 4.2 TargetUri 语法
| 前缀 | 示例 | 指向 |
| --- | --- | --- |
| （资产路径） | `Assets/UI/HUD.prefab` | 资产，可带 `#Child/Path` 定位子节点 |
| `builtin:` | `builtin:UISprite`、`builtin:Cube` | Unity 内置精灵、材质、字体与基础 Mesh |
| `scene:` | `scene:/`、`scene:/World/Boss` | 活场景根节点或子节点，可指定场景名 |
| `stage:` | `stage:/Panel` | 当前打开的 PrefabStage |
| `play:` | `play:/DontDestroyOnLoad/AudioMgr` | PlayMode 运行时节点 |
| `importer:` | `importer:Assets/UI/bg.png` | 资产导入器 |
| `settings:` | `settings:physics` | `ProjectSettings/*.asset` |
| `guid:` / `gid:` | `gid:GlobalObjectId_V1-…` | 跨重载稳定的句柄 |

### 4.3 载体回滚能力
| 载体 | 回滚 | 提交 |
| --- | --- | --- |
| `.prefab` 资产 | `LoadPrefabContents` 预览场景隔离，失败时直接卸载丢弃 | `SaveAsPrefabAsset` |
| 活场景 / stage | UndoGroup + `RevertAllDownToGroup` | 标记 dirty，不自动保存 |
| play | **不可回滚**，失败时返回已执行的步骤 | 不落盘 |
| importer / settings | 修改前 JSON 快照，失败时还原字段 | `SaveAndReimport` / 保存 asset |
| AssetDatabase 增删移 | **不可回滚**，执行前校验，支持 `--dry-run` | 直接执行 |

## 5. 线协议

**帧格式**：`[4B 小端 length][UTF-8 JSON]`。一个连接可以串行发送多个请求。

```json
// 请求
{ "id": 1, "token": "…", "proto": 1, "cmd": "ops set",
  "args": { "_": ["/World/Hero#CapsuleCollider"], "__kv": { "m_Height": "2" } },
  "opts": { "timeoutMs": 30000, "dryRun": false } }

// 响应
{ "id": 1, "ok": true, "summary": "Set 1 property on CapsuleCollider.",
  "data": { "target": "scene:/World/Hero#CapsuleCollider" }, "diag": { "errors": [], "logs": [] },
  "ms": 0.4, "pending": null }
```

## 6. 命令语法与正交命令集

**语法（原生批处理优先）**：`enops "<step1>" "<step2>" ...` 或 `enops <s1> :: <s2> ...` 或 `enops @<plan.enops>`
- 帮助是三级渐进的：`enops -h` 列出组名；`enops <group> -h` 列出单行签名；`enops find <关键词>` 全局检索。三者都读本地 `catalog.json`，不连编辑器。

**正交命令集（25 组 107 条：原生批处理上升为顶层协议，层级与序列化数据读写统一收口至 `ops`，各组零重叠）**：

| 组 | 命令 |
| --- | --- |
| `ops` | apply（`<Create>/<Patch>` 整树事务，含 `base="..."` 变体、`builtin:`、`LayerMask`、`[SerializeReference]`、16 种 `RectTransform` 锚点与 `padding`）、set（任意 `TargetUri` 单行赋值与回滚）、inspect（结构/属性只读导出）、schema（语法表或指定类型的序列化字段表） |
| `scene` | list、open、save、new、find |
| `prefab` | instantiate、save、variant、overrides、apply、revert、unpack、audit（扫 MissingScript 与断链引用）、stage（打开/无弹窗保存关闭 `stage:/`） |
| `mat` / `shader` | `mat`: create、info、set（Float/Color/Vector/Int/Texture/`_ST`/Keywords/RenderQueue）、clean（剔除废弃 `m_SavedProperties`）；`shader`: info（属性签名与编译错误精确行号 / 全工程坏 Shader 扫描） |
| `anim` / `timeline` | `anim`: info、controller、clip、play；`timeline`: info（`PlayableDirector` / `.playable`）、create、add-track、add-clip（零硬依赖动态适配） |
| `profiler` | stats（渲染批次/三角面与 Mono/Native/GFX 内存）、memory（已加载对象运行时内存排行）、frames（PlayMode 连续采样 N 帧统计均值/P95 耗时与 GC 增量） |
| `bake` / `terrain` | `bake`: light、navmesh、status；`terrain`: info、sample（高度/坡度/法线/图层权重）、snapshot（二进制高度/图层快照）、restore（快照回滚）、sculpt（圆形笔刷隆起/削平/平滑） |
| `asset` | find、info、deps、refs（反向引用查询）、create（`ScriptableObject` / `RenderTexture`）、export-pkg / import-pkg（`.unitypackage` 打包与静默导入）、import、mkdir、move、copy、delete（gated） |
| `editor` / `pkg` / `docs` | `editor`: status（含离线 Safe Mode `Editor.log` `error CS####` 诊断与 `--until-ready`）、instances、open、close（gated）、oneshot（已开复用，未开冷启跑完即退）、snapshot、save、sync（取票）、play（自动后台 60Hz 保活防冻）/stop/pause/step、auto-tick、menu、select、undo/redo、defines、perf；`pkg`: list、add（取票）、remove（取票）；`docs`: api（当前程序集精确重载自省）、url（版本对齐 URL 与本地 `Documentation~`） |
| `console` | status（无损读取当前游标与错误计数）、get（支持 `--since <cursor>` 纯净增量与 `--stack` 堆栈）、clear |
| `ugui` / `uitk` | `ugui`: canvases、tree、click、raycast、input（PlayMode 下驱动交互控件触发业务回调）；`uitk`: tree（导出 `UIDocument` 或 `EditorWindow` 的 `VisualElement` 树）、click |
| `capture` | game（默认离线合成 `ScreenSpaceOverlay` UI，支持 `--camera` / `--probe`）、scene（支持 `--target` 包围盒自动对焦取景）、window（截取任意 `EditorWindow`） |
| `script` | eval、run、recompile（取票） |
| `state` | get、set、call（C# 反射直达静态成员或方法）、wait（服务端每帧监测条件达成，消灭客户端轮询） |
| `shell` | 温热长连接 REPL / `--ndjson` 管道（支持单命令帧与 `steps[]` 批次帧，单帧约 `1.4ms`） |
| `dialog` / `ticket` | `dialog`: list、click（客户端 Win32 本地执行，兼容启动期与 Safe Mode 弹窗）；`ticket`: get、wait（客户端本地直读） |
| `test` / `build` | `test`: run（gated）；`build`: target（查询或取票切换目标平台）、scenes（管理 `EditorBuildSettings.scenes`）、run（gated） |

## 7. 目录树

```text
com.enlighten.enops/
├── package.json  README.md  README.zh-CN.md  REFERENCE.md  ARCHITECTURE.md
├── Skills~/
│   ├── enops/SKILL.md                   # CLI 组名 + 渐进检索用法 + 高频闭环范例
│   └── gameobject-ops/SKILL.md          # <Create>/<Patch> XML 声明式语法与 TargetUri 速查
├── Tools~/EnOps/                        # .NET 6 客户端源码（由编辑器自举编译为 enops.dll）
│   ├── Program.cs  BatchRunner.cs  Endpoint.cs  Connection.cs  Framing.cs
│   ├── EditorProcessManager.cs  ShellRunner.cs
│   ├── ReloadWaiter.cs  TicketPoller.cs
│   ├── Help/CatalogReader.cs
│   ├── Script/RoslynCompiler.cs  EvalCache.cs
│   ├── Dialog/IDialogBackend.cs  Win32DialogBackend.cs
│   ├── Output/TextFormatter.cs
│   └── Mcp/McpServer.cs
├── Editor/
│   ├── GameObjectOps/  (Enlighten.GameObjectOps.Editor.asmdef, rootNamespace GameObjectOps, L0 零依赖)
│   │   ├── Addressing/   TargetUri.cs  ObjectResolver.cs
│   │   ├── Values/       TypeCache.cs  ValueParser.cs  SerializedWriter.cs
│   │   ├── Hosts/        IHierarchyHost.cs  PrefabAssetHost.cs  LiveSceneHost.cs  StageHost.cs  PlayHost.cs
│   │   ├── Ops/          OpsXmlParser.cs  OpsAst.cs  OpsExecutor.cs  ReferenceBinder.cs  OpsEngine.cs
│   │   └── Inspection/   Inspector.cs
│   ├── Enlighten.EnOps.Editor.asmdef    # L1 (rootNamespace EnOps → refs Enlighten.GameObjectOps.Editor)
│   ├── Bootstrap/   CliBootstrap.cs  EnOpsBuilder.cs  EndpointFile.cs
│   ├── Transport/   Listener.cs  Framing.cs  Auth.cs
│   ├── Kernel/      MainThreadQueue.cs  BatchExecutor.cs  Wake.cs  Registry.cs  Binder.cs  Tickets.cs  CatalogExporter.cs
│   ├── Middleware/  ICliMiddleware.cs  PerfMiddleware.cs  DiagnosticsMiddleware.cs  UndoMiddleware.cs
│   ├── Api/         CliCommandAttribute.cs  ArgAttribute.cs  CliResult.cs  CliContext.cs
│   ├── Script/      EvalExecutor.cs
│   ├── Commands/    Animation/ Asset/ Bake/ Capture/ Editor/ Material/ Ops/ Prefab/ Profiler/ Scene/ Script/ State/ Terrain/ Test/ Ugui/ Uitk/
│   └── UI/          EnOpsWindow.cs
└── Tests/Editor/    (Enlighten.EnOps.Editor.Tests.asmdef → EnOpsKernelTests.cs + LiveSceneRollbackTests.cs)
```
