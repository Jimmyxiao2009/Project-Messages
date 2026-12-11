# Project Messages — Feature Acceptance Matrix

日期：2026-12-11
分支：`fix/quality-audit-20261211`
任务：Feature Completion（第二轮全面工程整改）

状态枚举：`NOT STARTED` / `IN PROGRESS` / `STATIC VERIFIED` / `MOCK VERIFIED` / `BUILD VERIFIED` / `DEVICE VERIFIED` / `BLOCKED`。

> 本矩阵只记录可核验证据。Mock、Core 测试、桌面构建不等于真机或真实服务验收。提交列在该项完成验证后填写。

| ID | 功能 / 缺陷 | 设计 / 现状 | 来源 | 级别 | UI 入口 | 实际调用链 | 根因 / 风险 | 修复提交 | 测试证据 | 真机状态 | 剩余风险 | 状态 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| PY-01 | ARMNT Python 运行时被 PE 预检拒绝 | 设计要求 ARM32 PyUwp 可用；当前仅接受 `0x01C0`/`0xAA64`，实际载荷为 `0x01C4` | FEATURE-COMPLETION §2 | P0 | 工具 → run_python / 脚本运行时 | `RuntimeDllPresent → PythonRuntimePayload → NativeLibraryInspector → P/Invoke` | 预检未按宿主架构与 ARMNT ABI 判断，真实 ARM 包会误报不可用 | `099a002` | Core `445/445`；真实 runtime 与 ARM APPX 共享校验均通过（ARMNT DLL 2、Lib 2026）；ARM Release/.NET Native 构建通过 | NOT VERIFIED | 无 W10M 设备，首次 Initialize/取消/阻塞调用仍未验 | BUILD VERIFIED |
| PERM-01 | 旧 `mcp_call` 绕过动态 MCP 权限 | 设计要求所有 MCP 调用统一授权；当前仅 `mcp__*` 敏感 | FEATURE-COMPLETION §2 | P0 | 会话审批 / 权限记录 | `AgentRunner → PermissionService → McpTool/McpToolAdapter` | 旧通用入口不在敏感集合，且权限键未包含稳定 server/tool 身份 | `099a002` | Core `445/445`；旧入口拒绝时零网络请求；只读/历史授权/会话隔离/参数哈希测试通过 | NOT VERIFIED | MCP 真实服务副作用未验 | MOCK VERIFIED |
| MEM-01 | 异步记忆抽取串档案/会话 | 设计要求档案隔离；当前后台任务 await 后继续读取可变 `Profile/Conversation/Memory` | FEATURE-COMPLETION §2 | P0 | 聊天完成 → 后台抽取 | `SendAsync → CaptureMemoryExtractionSnapshot → CompleteTextAsync → Memory.Merge/Save` | 未捕获不可变快照，切换/删除/设置变化可能串写或覆盖 | `099a002` | Core `445/445`；延迟 Mock 下切换/删除/移动/策略变化测试通过；两实例并发保存合并通过 | NOT VERIFIED | 真实嵌入与 W10M 内存/生命周期未验 | MOCK VERIFIED |
| CHAT-01 | 聊天扩展菜单与工具总开关断层 | 设计要求附件、模型、推理、权限、MCP、Skills、Python 从聊天真实生效；当前 `+` 仍是旧 Flyout | FEATURE-COMPLETION §2 | P0 | 会话输入框 `+` / 顶栏模型 | `MainPage → Conversation.ToolsEnabledOverride/ScriptEnabledOverride/DisabledTools → ChatService → Registry` | 常用能力入口不完整，档案关闭后恢复入口不足 | `099a002` | Core `445/445`；会话工具开关进入真实请求且不发送 tools；ARM Release/.NET Native 构建通过 | NOT VERIFIED | 桌面可点击验证，真机键盘/返回待验 | BUILD VERIFIED |
| MODEL-01 | 模型能力名称推断与冲突规则 | 设计要求精确型号优先、家族猜测显式标记；当前长子串+权重覆盖 | FEATURE-COMPLETION §3 | P1 | 模型详情 / 选择器 | `ProviderFactory → ModelMetadataTable → ApiProfile.ResolveMetadata` | 通用 `-thinking`/`vision` 规则可覆盖准确型号，新模型落错家族 | `1a2a57c` | Core `456/456`；新增准确型号、日期后缀、最长窗口反例测试通过 | N/A | 第三方目录与真实端点能力未验 | MOCK VERIFIED |
| MODEL-02 | 元数据来源、部分声明与价格 | 设计要求字段级来源、三态能力、原始计价；当前单一 Source/PriceTier | FEATURE-COMPLETION §3 | P1 | 模型详情 | `ApplyModelList/ApplyOverride → ResolveMetadata` | 不完整 `supported_parameters` 被当否定，空覆盖伪标来源，价格单位丢失 | `1a2a57c` | `supported_parameters` 缺项保持未知/内置值；字段来源摘要与多来源合并测试通过 | N/A | models.dev 外部目录未接入 | MOCK VERIFIED |
| MODEL-03 | Gemini 分页、输出上限与嵌入 | 设计要求分用途目录与原生嵌入；当前 Gemini 单页，CloudEmbedder 主要按非 Anthropic 猜测 | FEATURE-COMPLETION §3 | P1 | Provider 模型 / 记忆索引 | `FetchGeminiAsync → GeminiProvider → CloudEmbedder` | 非 generateContent 模型过滤、分页、outputTokenLimit、嵌入协议不完整 | `9250f04` | Gemini outputTokenLimit/inputModalities 与 nextPageToken 分页去重测试通过；普通对话模型不再误发 embeddings；ARM 构建通过 | N/A | 真实 Gemini 原生嵌入服务未验 | BUILD VERIFIED |
| MODEL-04 | 能力与连接测试/实际请求脱节 | 设计要求可选低成本探测与实际 resolved capabilities 统一；当前只列表+回复 ok | FEATURE-COMPLETION §3 | P1 | API 测试 / 模型详情 | `ApiTestPage → TestConnectionAsync → AgentRunner.BuildChatRequest` | 未知能力、工具/图片/结构化输出探测与 UI 状态未闭环 |  | 待补请求 fixture 与手动探测测试 | N/A | 真实 API 可能收费，未执行 | NOT STARTED |
| USAGE-01 | 请求级统一计量缺失 | 设计要求每次模型/工具调用有稳定 request ID 与用途；当前仅会话级汇总 | FEATURE-COMPLETION §4 | P1 | 用量中心 / 诊断 | `Provider → ChatService → TokenTechLog` | 独立副手调用丢 Usage，工具/搜索/Embedding 未按单位计量 | `1a2a57c` | 主/工具/子代理/副手请求 ID 与 UsageRecords 测试通过；副手 usage 不再丢弃 | N/A | 搜索/Embedding 非 token 单位计量与真实账单未验 | MOCK VERIFIED |
| USAGE-02 | Provider 用量聚合不完整 | 设计要求 reported/estimated/partial/unknown；当前 Total==0 才估算最后 20 条 | FEATURE-COMPLETION §4 | P1 | 用量页 | `OpenAI/Anthropic/Gemini → UsageInfo → AgentRunner → ChatService` | 多请求部分缺失漏计，缓存/推理/取消聚合不完整，宽度不足 | `1a2a57c` | 四 Provider 流式末尾 usage 上报；请求级主对话汇总；无 usage 估算测试通过 | N/A | 各真实 Provider 语义未联调 | MOCK VERIFIED |
| USAGE-03 | 用量中心与日志生命周期 | 设计要求全局/会话筛选、趋势、明细、导出与迁移；当前文本日志弹窗 | FEATURE-COMPLETION §4 | P1 | 我的 → 用量 / 诊断 | `TokenTechLog → WorkspaceOperations → DiagnosticsPage` | 全文件读写、并发追加、移动/删除/恢复未统一，UI 只读 | `1a2a57c` | JSONL 真追加；主/副手汇总区分；移动/回收日志测试通过；ARM 构建通过 | N/A | 长日志 ARM 内存基准未测 | BUILD VERIFIED |
| CTX-01 | 上下文统计与实际装配不一致 | 设计要求展示真实窗口构成；当前统计全部消息文本 | FEATURE-COMPLETION §5 | P1 | 上下文页 / 提示词预览 | `ContextCompressor + PromptAssembler + ChatService + AgentRunner` | 估算、装配、压缩三套口径，工具 Schema/附件/多模态未完整计入 | `1a2a57c` | 窗口统一走 ModelMetadata 最长匹配；UI 与压缩共用 GetContextLimit；裁剪不保留孤立 tool_calls 测试通过 | N/A | 工具 Schema/多模态真实 token 与真机性能未测 | MOCK VERIFIED |
| TASK-01 | 任务/子代理/排队状态管理 | 设计要求清晰任务状态与取消语义；当前单 `_sending`+临时队列 | FEATURE-COMPLETION §5 | P1 | 会话运行条 / 会话列表 | `MainPage → ChatService → AgentRunner` | 多会话并发、挂起恢复、失败重试与子代理状态不足 |  | 待补队列/取消/切换测试 | N/A | ARM 资源约束需设计 | NOT STARTED |
| SEARCH-01 | 正文缓存非真正增量索引 | 设计要求 CJK、相关性、分页、增量更新与内存预算；当前全量载入+IndexOf | FEATURE-COMPLETION §6 | P1 | 全局搜索 | `WorkspaceSearch → Workspace → GlobalSearchPage` | 每次重建全量正文，每会话 5 命中/总 100 上限，更新 TouchData | `1a2a57c` | 缓存按会话文件 mtime 增量复用；外部直接写入失效测试通过；消息/记忆循环支持取消 | N/A | 仍非 ARM 内存预算内的倒排/分页索引 | MOCK VERIFIED |
| SEARCH-02 | 联网搜索配置与真实服务验收 | 设计要求每源独立密钥/端点、测试入口、结果预览与调用记录；当前单 ApiKey | FEATURE-COMPLETION §6 | P1 | 联网搜索设置 | `SearchSettingsPage → SearchProviderFactory → Provider` | 未保存编辑、密钥作用域、真实参数/错误/限流/取消与费用未闭环 | `9250f04` | 设置页新增当前源实测；SearchTrackedAsync 记录请求 ID/HTTP 次数/耗时/结果数/错误码，不存查询正文与密钥；四源 Mock 回归通过 | NOT VERIFIED | 无真实 Key/服务；仍为全局单密钥，尚未拆成每源独立密钥 | MOCK VERIFIED |
| MCP-02 | 动态工具复杂 Schema 丢失 | 设计要求保留 object/array/items/$ref/oneOf 等；当前仅一层类型/枚举 | FEATURE-COMPLETION §6 | P1 | MCP 工具清单 / 调用历史 | `McpClient → McpToolAdapter → ToolSchema → Provider` | 原始 schemaJson 未使用，嵌套约束被扁平化 | `1a2a57c` | 原始 inputSchema 进入 OpenAI/Anthropic/Gemini/Responses 四种工具定义；oneOf/items/additionalProperties fixture 通过 | NOT VERIFIED | 真实 MCP 服务未验 | MOCK VERIFIED |
| PY-02 | Python 环境管理页面 | 设计要求版本/ABI/状态/控制台/历史/包管理；当前仅导入、列表、卸载 | FEATURE-COMPLETION §6 | P1 | Python 包页面 | `PackagePages → PythonWheelStore/PyUwpScriptRuntime` | 缺运行状态、自检、stdout/stderr 历史与失败恢复 | 待提交 | IScriptRuntime.GetStatus 暴露初始化/忙碌/完成次数/退出码/错误/耗时；Python 页新增运行时状态与真实自检输出；状态快照测试通过 | NOT VERIFIED | W10M ARM 真机未验；尚无常驻控制台与完整执行历史 | BUILD VERIFIED |
| MEM-02 | 全局记忆整理无效 | 设计要求显式 scope 预览与保存；当前全局入口调用只处理 `_profile` 的 PlanPrune | FEATURE-COMPLETION §7 | P1 | 全局记忆池 → 整理 | `MemoryMaintenancePage → MemoryService.PlanPrune/ApplyPrune` | scope 硬编码 Profile，全局整理无效或误删 | `1a2a57c` | PlanPrune/ApplyPrune/CleanupStale 显式 scope；全局整理不碰档案池测试通过；索引重建同时保存全局池 | N/A | 多实例并发仍需处理 | MOCK VERIFIED |
| MEM-03 | 记忆开关、检索调试与并发 | 设计要求管理 UI 与自动运行一致、多实例并发安全；当前字符串列表 | FEATURE-COMPLETION §7 | P1 | 记忆页 / 索引状态 | `MemoryService → CloudEmbedder → MemoryFile` | 全局开关、TopK/MinScore 已部分接线；并发写与检索可见性不足 |  | 已有记忆设置测试 | N/A | 真实嵌入服务未验 | NOT STARTED |
| DATA-01 | 移动/删除会话遗漏关联数据 | 设计要求引用感知事务；当前主要复制会话 JSON/附件 | FEATURE-COMPLETION §7 | P1 | 会话移动 / 回收区 | `WorkspaceOperations → Workspace → TokenTechLog/索引/附件` | 独立用量日志、候选、索引与缓存未统一迁移，失败可留孤儿 | `1a2a57c` | 移动同步迁移技术日志，回收同步清理日志；回归测试通过 | N/A | 候选/索引仍内嵌会话；断电/空间不足未验 | MOCK VERIFIED |
| DATA-02 | 空间清理与可移植导出 | 设计要求孤儿附件 GC、空间分析、附件包导入验证；当前明确不清会话/附件 | FEATURE-COMPLETION §7 | P1 | 存储空间 / 导出 | `StorageStats → StorageCleanupPage → BackupService` | 缺真实空间分析、孤儿扫描与附件便携包 |  | 已有存储统计/备份测试 | N/A | 设备存储与 SD 卡未验 | NOT STARTED |
| DATA-03 | 备份/恢复/迁移设备边界 | 设计要求旧数据、SD 卡、部分失败与挂起兼容；当前 Core 有事务恢复 | FEATURE-COMPLETION §7 | P1 | 备份恢复 / 迁移 | `BackupService → UwpFileStore → Workspace` | 真机授权、断电、空间不足、旧格式未完整验收 |  | 已有备份/恢复/迁移 Mock | NOT VERIFIED | W10M 设备未验 | NOT STARTED |
| UI-01 | W10M 179 屏与 320/360/430 交互 | 设计要求原生 W10M 语言、返回/键盘/旋转/虚拟化；当前仅静态覆盖表 | FEATURE-COMPLETION §8 | P2 | 全部页面 | `MainPage/DetailPage/PageTypeRegistry` | 未逐屏视觉/触控验收，部分页面仍只读文本框 |  | 构建与页面注册检查 | NOT VERIFIED | 无真机 | NOT STARTED |
| PERF-01 | 长会话/大日志/Python ARM 性能 | 设计要求虚拟化、分页、增量与低内存；当前部分全量投影 | FEATURE-COMPLETION §8 | P1 | 会话/搜索/诊断 | `Timeline → MainPage.Navigation → WorkspaceSearch` | 首屏投影整条会话、Markdown 反复重排、日志全文件读写 |  | 待补长会话基准与内存测试 | N/A | 无目标设备 | NOT STARTED |
| MEGA-01 | Mega 生态适配边界 | 设计要求保留 OAuth/固定分享隐私边界；Messaging/Activity/Content/Notifications/Media/Realtime 未接入 | QUALITY-AUDIT / MEGA-INTEGRATION | P1 | 我的 → 互联 | `MegaAccountClient → UwpSecrets/UwpMegaBrowserLauncher` | 当前 Mega 无明确 AI Gateway/Realtime 契约，不能臆造路由 |  | 已有 OAuth/PKCE/隐私 Core 测试 | NOT VERIFIED | 完整 Mega 接入 BLOCKED 于外部契约 | BLOCKED |

## 自主发现记录

| ID | 发现 | 证据 | 级别 | 状态 | 下一步 |
| --- | --- | --- | --- | --- | --- |
| AUTO-001 | `NativeLibraryInspector` 只按 DLL 自身架构放行，无法表达“ARM32 宿主接受 ARMNT” | `Core/Scripting/NativeLibraryInspector.cs:27` | P0 | BUILD VERIFIED | 已引入宿主架构参数、精确 ABI 校验与共享载荷检查；真实 runtime/APPX 均通过 |
| AUTO-002 | `MemoryService` 的全局记忆维度/Embedder 变更未像档案池一样校验，可能混用向量空间 | `MemoryService.LoadGlobalAsync` 未检查 Dimensions/EmbedderId | P1 | MOCK VERIFIED | 已补全局向量空间校验；错误维度清除向量、保留文本测试通过 |
| AUTO-003 | `FileListTool` 通过读取文本计算文件大小，二进制/大文件会全量读入且大小不准确 | `BuiltinTools.cs:92-95` | P1 | MOCK VERIFIED | 已增加 IFileStore.GetLengthAsync，UWP/内存/桌面/挂载实现均按字节查询；二进制 fixture 通过 |
| AUTO-004 | `CompleteTextAsync` 丢弃所有副手 Usage，标题/建议/翻译/压缩/记忆抽取无法计量 | `ChatService.cs:906-933` | P1 | MOCK VERIFIED | 已增加请求 ID/UsageRecords 与副手 usage 记录；流式/无 usage/主副手汇总测试通过 |
