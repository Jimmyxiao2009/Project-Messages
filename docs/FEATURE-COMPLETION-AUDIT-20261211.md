# Project Messages — 功能完备性复审与开发验收清单

日期：2026-12-11
审计基线：`a2a15b9cd2abd5a16d23c45579644c7348557495`，分支 `fix/quality-audit-20261211`。主要源码复查基于 `4eecabfff695ea39603084fdd569aa15a02f20a5`；两者之间仅有 ARM CI 工作流改动，已核对。
前置记录：`docs/QUALITY-AUDIT-20261211.md`、`HANDOFF.txt`、`docs/MEGA-INTEGRATION.md`。
性质：独立静态源码复审与下一轮开发要求；没有重新执行构建、测试或真机运行。上一轮报告的 433/433 与 ARM AOT 构建通过是历史报告，不是本轮独立验证结果。

## 0. 任务定义：Feature Completion，而不是再次做表面 Bug Fix

前轮修复确实增加了独立搜索 Provider、动态 MCP、会话设置、权限隔离、Responses、记忆配置与消息定位等能力。保留这些有效成果，不应推倒重来。但当前产品仍存在明显的功能断层、错误统计、运行时回归和简陋管理页面。

**本文件是起点，不是范围上限。开发 Agent 必须自行发现本文件未列出的缺陷、缺失功能、历史回归、设计与实现不一致，并持续修复。** 不允许仅把下列条目逐项打勾即宣布完成。不能把“有 UI”“有配置字段”“有实现类”“编译成功”“测试全绿”等同于用户实际功能可用。

证据分类：
- C：静态源码可确认的行为或缺陷；仍需回归测试。
- R：高风险路径，需要构造复现或设备验证；不得宣称已复现。
- F：当前实现不足，属于产品完备性需求；不是所有 F 都是原设计承诺的 Bug。
- H：历史报告或旧基线问题，需确认当前是否仍存在。
优先级 P0：核心可用性、安全、数据一致性；P1：核心功能完备与性能；P2：交互和外围能力完善。以下行号指上述源码基线，修改后可能移动。路径前缀默认为 src/Yanshuai.Messages/。

## 1. 环境、基线与保护现有工作（P0）

1. 首先 fetch 所有分支、检查 HEAD、未提交文件、远端新提交与实际 release/CI。使用最新修复分支继续，不覆盖其他 Agent 的工作，不强推 main。
2. 先配置现有项目真实构建环境，验证 SDK、MSBuild、.NET Native、NuGet、ARM 依赖及 AlterGate 版本；记录磁盘余量，复用缓存，避免无意义重复安装。若环境无法编译 UWP，则先运行 Core 测试并明确限制，不伪造 ARM 验收。
3. 保持原 APPX Package Identity、签名升级路径、MinVersion 14393、ARM32 支持与已有数据；不擅自重置工作区。不要把密钥、证书私钥或用户内容写入日志、测试 fixture 或提交。
4. 对照 docs/设计稿.md、design/w10m、UI-HANDOFF、NATIVE-PAGE-COVERAGE、历史版本与全部实际源码。建立页面/入口/用户任务/调用链矩阵；过期设计与新增需求需标记，不盲目恢复废弃设计。
5. 以真实 UI → handler → 状态/配置 → Core → Provider/Platform → 持久化 → UI 反馈为验收路径。记录证据与缺口，不能只做 grep/TODO 扫描。

## 2. P0 首轮阻断项

### PY-01 [C] ARMNT 运行时被新增 PE 检查拒绝
- Core/Scripting/NativeLibraryInspector.cs: HasCompatibleMachine 返回 machine == 0x01C0 || machine == 0xAA64。
- Platform/PyUwpScriptRuntime.cs: IsAvailable / RuntimeDllPresent（约 300–320）直接依赖该检查。
- 前轮报告明确打包 python-uwp.dll 和 z.dll 为 0x01C4（ARMNT），而当前检查不接受 0x01C4。测试 PythonRuntimeProtocolTests.cs 只覆盖 0x01C0、0xAA64、x86/x64，没有覆盖实际 ARMNT 载荷。
- 修复：按**实际宿主进程架构**及目标运行时 ABI 判断兼容性，不能简单放行所有 ARM DLL；校验真实打包产物和依赖。区分坏文件、架构不符、缺 DLL、初始化失败。
- 验收：真实 DLL PE 头 fixture、ARMNT 正例、宿主架构交叉拒绝；ARM 包静态载荷检查必须与运行时检查共用规则；实机首次初始化、print、异常、连续运行、取消、超时、包 import、重启。未有设备时标 NOT VERIFIED，不能声称用户崩溃已修复。
- [H/R] 前轮已移除初始化失败后重复 SelfTest 的高风险路径，保留修复；继续检查线程生命周期、队列竞态、阻塞原生调用、内存、ABI、日志。不可通过关闭 Python 或静默降级掩盖故障。TCC/native extension 如未接入，明确边界，勿假装支持。

### PERM-01 [C/R] 旧 MCP 调用可能绕开新动态工具权限
- Core/Permissions/PermissionService.cs: SensitiveTools.IsSensitive（约 22–51）匹配 mcp__ 前缀；旧 mcp_call 未在 Names 中。
- Core/Tools/BuiltinTools.cs: McpTool 仍存在；Core/Agent/ToolContracts.cs 与实际 scoped registry 需追踪旧入口是否可达。
- 修复：所有 MCP 调用通过同一授权策略；以 server/tool 稳定标识和当前会话作用域授权，未知副作用按敏感处理，禁止只读绕过。明确保留兼容入口或弃用迁移；不得让通用入口绕过被禁用工具。
- 验收：动态与旧入口、只读、历史授权、会话切换、单次授权、子代理继承、撤销、禁用工具均有真实调用路径测试。

### MEM-01 [C/R] 异步记忆串档案
- Core/ChatService.cs: 373、993–1050，ObserveMemoryExtractionAsync 启动后，ExtractMemoryAsync 在 await CompleteTextAsync 之后仍读取可变的 Conversation/Profile/Memory。
- 修复：任务创建时捕获不可变 profile/conversation/model/权限/记忆池标识和输入快照；并发写入使用同步与版本检查，处理删除、迁移、取消。全局开关和自动抽取策略应有明确作用域。
- 验收：延迟 Mock 响应期间切换档案/会话、删除、移动、修改设置，确认不会串写或覆盖新数据。

### CHAT-01 [C/R] 快捷操作与工具总开关断层
- Ui/MainPage.xaml:540–580，+ 仍使用旧 Flyout；MainPage.xaml.cs: PanelAttach_Click、Attach_Click、PickComposerAttachmentAsync，后者是否实际可达需核对最新 XAML。当前工作区文件入口不是快捷照片/文件完整体验。
- Ui/Pages/ConversationPages.cs: ChatSettingsPage 有 MCP/Skills/Python/禁用工具配置，但不等于聊天扩展菜单已完整。
- Core/Agent/ToolContracts.cs: Resolve 恢复 ToolsEnabled、白名单、ScriptEnabled；Ui/Pages/ProfilePages.cs、ToolPages.cs 缺乏对应完整档案级开关，旧档案关闭后可能无法便利恢复。
- 修复：把常用附件、照片、能力与模型/推理/权限作用域真正接到聊天界面；清晰显示跟随/覆盖/禁用状态；保存与实际请求一致，支持草稿和已有会话，不破坏旧设置。
- 验收：逐项从 UI 点击到真实效果；返回、重启、切换、取消、排队、附件导入失败清理。保留前轮停止不清空排队消息的有效修复，定义取消整队与取消当前轮的不同语义。

## 3. P1 模型能力目录与 Provider Center

### MODEL-01 [C] 过时的名称推断与冲突规则
Core/Providers/ModelMetadata.cs: Raw、Lookup；以子串长度+权重选择一条记录。-thinking、vision 等通用规则会覆盖准确型号；新模型落入错误家族窗口或 Unknown。示例 gemini-2.0-flash-thinking、llama-3.2-vision；不要将推导出的错误值当真实规格。
- 改为精确型号/版本/命名空间优先；家族猜测必须显式标记，不凭弱猜测禁用已知能力。支持自定义 alias。可选版本化外部目录（如 models.dev，核对实际 schema、许可、更新与离线缓存），不把第三方通用型号能力等同于用户实际端点能力。
- 模型能力按 Provider ID + 模型 ID + 具体协议/路由区分；同名模型经不同中转可不同。

### MODEL-02 [C] 元数据解析与来源错误
- Core/Providers/ProviderFactory.cs:255–340、ModelMetadata.ApplyOverride、ApiProfile.ResolveMetadata/ApplyModelList（Profiles.cs:60–90）。
- supported_parameters 存在但缺 tools/reasoning 就置 false，不能适用于不完整列表；区分协议明确否定、完整能力声明、部分数据和未知。现有测试 ProviderModelTests.cs 固化了部分假设，须修正测试依据，而非删除测试。
- 单一 Source/Origin 覆盖混合来源；字段级来源、更新时间、原始值、手动覆盖与实测状态应独立。空覆盖不能把推断字段伪标成手动/服务端。保留历史覆盖及刷新失败缓存。
- 价格仅转换为 PriceTier；保留真实原始计价单位、币种、输入/输出/缓存读写/推理/请求等费用字段及有效期，未知不能当免费。
- 扩展模型描述：输入与输出模态、聊天/Embedding/语音/图像生成等用途、工具/并行工具、结构化输出、支持参数、推理配置、上下文/输入/输出限制（语义不可混为一谈）。
- 校验服务端数据类型、非正数、畸形条目、重复模型、分页、网关自定义字段；保留失败诊断。不要用猜测价格填补未知。

### MODEL-03 [C] Gemini 列表与嵌入
- Core/Providers/ProviderFactory.cs: FetchGeminiAsync 单页；GeminiProvider.cs:647–697 未解析 outputTokenLimit，未正确记录窗口来源，过滤非 generateContent 模型。
- Platform/CloudEmbedder.cs:40–90 主要用“不是 Anthropic”判断可用，使用聊天/副手模型，并走 OpenAI 风格请求。
- 建立正确的分用途模型目录，处理 Gemini 分页、输出上限、支持方法与原生嵌入协议；独立选择嵌入模型、凭据、维度与索引版本。更换嵌入模型需安全重建索引；不要静默混用不同向量空间。
- 验收：多页、Embedding-only、图片/语音模型、空字段、显式否定、同名跨 Provider、切换模型不遗留上下文限制。

### MODEL-04 [F/C] 能力与实际请求、连接测试脱节
- Ui/Pages/ApiTestPage.cs、ProviderFactory.TestConnectionAsync: 只测试列表与“回复 ok”。
- AgentRunner.BuildChatRequest、ModelSelection、ChatService.SendAsync、PromptAssembler 需要统一使用最终 resolved capabilities。当前未知 Tools 允许发送，未知 Vision 的前置校验与实际装配可能不一致；追踪具体条件，禁止图片被静默丢弃。
- 增加独立可选的低成本探测：流式、工具调用及续轮、图片、结构化输出、推理档位、Embedding 等；提示请求可能收费，需用户主动执行，不默认批量打真实接口。超时/错误分类、TTFT、耗时、实际模型和原始元数据可查看（秘密脱敏）。
- UI 应按能力选择模型与参数，不让文本模型冒充 Embedding/TTS，不发已知不支持的参数；未知与失败明确呈现。保留对 OpenAI-compatible 网关的兼容性。推理档位按 Provider 与实际模型支持映射，不盲目套统一枚举。
- 验收：手动覆盖、服务端信息、实测结果冲突时明确优先级；完整请求 fixture 与 UI 状态联动；未知模型不会被过期家族规则武断限制。

## 4. P1 用量、计费、诊断与预算

### USAGE-01 [C] 当前只有会话级汇总文本日志
Ui/Pages/SettingsPages.cs:290–312 DiagnosticsPage usage 分支；Core/Diagnostics/TokenTechLog.cs:94–218；Core/ChatService.cs:351–482。
- 建立统一的请求级计量服务；不能仅在一轮聊天结束后统计。每次调用有稳定 request ID、turn/conversation/profile/provider/model、用途、协议、起止时间、状态、数据来源、费用计价快照；不记录正文或密钥。
- 主模型、工具续轮、收尾、子代理、标题、建议、记忆抽取、压缩预览与执行、翻译、Embedding、云 TTS、搜索及 API 测试均纳入各自适当的用量类别。工具和非 token 计费服务按其单位记录，不强行伪造 token。
- CompleteTextAsync (906–933) 当前直接丢弃 Usage；TranslationService、CloudEmbedder、其他独立 HTTP 路径也须追踪。子代理前轮已有部分汇总，避免重复计费，按真正请求的模型归属统计。

### USAGE-02 [C/R] Provider 用量不完整与错误聚合
- OpenAiProvider.BuildBody 未请求 stream_options.include_usage；应按兼容能力启用，明确安全回退，避免把已执行请求重复发送。
- ChatService.EstimateUsage 只在整轮 Total == 0 时取最后 20 条估算；多请求部分缺失会漏计。应按实际装配的每个请求估算，区分 reported/estimated/partial/unknown，不能把估算当真实账单。
- AnthropicProvider.ReadUsage:535–550，message_delta 按加法处理；核对原生协议累计语义，缓存创建未计入。OpenAI/Responses/Gemini 的推理、缓存读写和输入/输出包含关系需正确规范化，不重复加总。
- AgentRunner.RunAsync/HandleCancellationAsync 新建取消结果可能丢失此前请求用量；即使失败/取消也保留已知数据，未知记未知。并行聚合需线程安全。ModelCalls 不能直接等于工具循环轮次。
- 所有累计计数使用 long 或合理宽度；金额用 decimal、币种和明确单位。预算按请求真实用量与预估执行；不能把用户配置误称为服务端余额或实际发票。
- 验收：多轮工具调用、部分缺 usage、流式末尾 usage、缓存读写、推理 token、失败/取消、子代理并发、副手调用、重试、历史迁移、跨日与时区。检查原始协议 fixture 与最终汇总完全对账。

### USAGE-03 [F/C] 用量中心、存储与生命周期
- 提供全局/会话用量中心：今日/7天/30天/自定义、按模型/Provider/档案/用途、趋势、请求明细、缓存命中、真实/估算/未知标识、价格配置、预算、导出 CSV/JSON。
- TokenTechLog.AppendAsync 全文件读写，缺少可靠并发追加；实现低内存增量持久化、分页、索引、损坏恢复、取消及一致性。迁移旧日志不能重复计算或伪造缺失记录。
- WorkspaceOperations.MoveConversationAsync 约198–237 未迁移独立 tech JSONL；移动/删除/恢复/导出/备份需统一用量生命周期。消费历史与删除会话关系应有清晰政策，不因删除偷偷抹掉实际消费。
- API 调试中心提供实际请求诊断、TTFT、生成速度、HTTP 状态、错误原因、请求量、重试/超时；只读文本框不是完整交互。脱敏，禁止泄露 API Key、OAuth token 或提示词。
- 验收：历史数据迁移、请求去重、聚合对账、分页和长日志内存基准；界面展示与存储一致。

## 5. P1 上下文管理与 Agent 执行
- CTX-01 [C/F] Ui/Pages/ConversationPages.cs:158–180 当前统计全部消息文本，不等于实际下一轮上下文。Core/ContextCompressor.cs、PromptAssembler、ChatService、AgentRunner 的估算/装配/压缩需统一。
- 展示实际模型窗口、输入/输出预算、系统提示、历史、摘要、记忆、世界书、工具 Schema、附件/多模态等构成；区分估算与服务端报告；可查看本地实际装配预览且敏感信息不外传。压缩必须保持工具调用配对、消息顺序与原始记录；摘要失败、预览过期、窗口缩小要有明确反馈。压缩本身消耗也计量。
- TASK-01 [F/R] 单个 _sending 与临时队列不足以支撑完整任务管理。至少清晰展示当前任务/子代理/排队/工具审批/取消状态；明确前后台、挂起恢复和失败重试语义。多会话并发需结合 ARM 资源与隔离设计，不能为了多任务破坏共享 ChatService。
- 保留完整已实现的聊天、分支、重试、编辑、流式、草稿、附件；对每条入口进行操作测试。错误/取消/中途切换不能丢已写数据。

## 6. P1 搜索、MCP、Skills、Python 管理

### SEARCH-01 [C/F] 正文缓存非真正索引
Core/Storage/WorkspaceSearch.cs: RebuildConversationIndexAsync 全量载入正文、IndexOf、每会话5个命中、总100上限；Workspace.UpdateConversationIndexAsync 会 TouchData 导致重建。
- 实现适合 ARM32 的持久增量全文索引或有明确内存预算的等价方案，支持 CJK、相关性、命中高亮、消息定位、筛选、分页、取消、编辑/删除/移动/恢复增量更新；不必盲目引入大依赖。测首次/重复查询和新增一条消息后的峰值内存与耗时。
- 前轮消息级定位有效成果保留；验证长会话命中不会被分页截断。

### SEARCH-02 [C/F] 联网搜索配置与真实服务
- 前轮已新增 Tavily/Bing/DDG/SearXNG Provider；当前 SearchSettingsPage 有配置但没有独立连通测试。检查每源地址/密钥作用域（当前 SearchSettings.ApiKey 是单值）、切换时未保存编辑、请求深度/结果数/原文截断、真实参数和响应、错误、认证、限流、取消。
- Tavily 的具体设备故障尚无真实响应/日志证明，不能仅凭 mock 宣称已解决；按真实接口契约验证。不得暗中跨源降级；不得把一个服务的密钥发送给另一服务。注意自定义端点凭据与可信边界。
- 结构化引用、测试入口、结果预览、调用记录与费用/额度计量；网页读取的安全检查、大小和取消边界也须回归。

### MCP-02 [C/F] 动态工具仍丢失复杂 Schema
Core/Tools/McpToolAdapter.cs: DescribeParams 只保留第一层属性类型/描述/枚举/必填；构造参数 schemaJson 未使用；嵌套 object/array/items/$ref/oneOf 等约束未完整保留。
- 保留原始结构化 Schema，并按各 Provider 的支持子集适配；不能静默扁平化成错误参数。处理不兼容 schema 并给出可理解诊断。服务端工具名映射需符合 Provider 限制。
- 核对真正会话复用、Streamable HTTP/SSE 长连接/取消/会话失效、初始化、分页、通知和错误；不要把整流缓冲至结束当完整 SSE。OAuth/旧 SSE 等按目标范围实现或明确未支持。
- Ui/Pages/McpToolsPage.cs 当前主要为列表/Schema/刷新；提供连接状态、可控测试、实际工具调用历史、错误与延迟、会话选择和权限反馈。调用测试须提示可能有副作用并遵守权限。
- Skills 前轮接入激活/退出与 Prompt 模式，继续核对 prefix/system/replace、资源引用、作用域、子代理与取消，避免技能绕过安全约束。

### PY-02 [F] Python 环境管理
Ui/Pages/PackagePages.cs 当前仅导入 wheel、列包名、卸载。补充解释器版本、ABI、运行状态、测试控制台、运行历史、stdout/stderr、包版本、依赖检查、可信来源、升级/卸载/失败恢复；现有 PyPI 工具能力应能合理通过 UI 管理。
- UWP ARM 不支持的原生 wheel/扩展明确标记；不要承诺桌面 pip 完整兼容。限制资源消耗，区分协作式取消与不能强行中断的原生调用。验证真实解释器而非只检查生成脚本文本。

## 7. P1 记忆与数据管理
- MEM-02 [C] Ui/Pages/MemoryResourcePages.cs: MemoryMaintenancePage 全局入口调用 PlanPrune；MemoryService.cs:524–575 只处理 _profile.Items/MemoryScope.Profile。全局整理无效。修复为显式 scope、预览、并发版本校验与正确保存；整理不得误删未选池。
- MEM-03 [C/R/F] 检查全局总开关、档案开关、手动检索/提取、清理、向量索引重建与取消、访问统计、TopK/min score、上限。管理 UI 与自动运行配置必须一致；MemoryPage 当前字符串匹配与非虚拟化列表，改进过滤、检索调试、来源与分页。特别测试多个 MemoryService 对同一文件并发写入。
- DATA-01 [C/R] WorkspaceOperations.MoveConversationAsync 只复制附件/会话，遗漏独立用量日志及可能其他关联数据；中途失败可能留孤儿附件。RecycleConversationAsync 主要移动会话 JSON。建立引用感知的事务/回滚及恢复策略；检查全部关联索引、候选分支、附件、记忆来源、权限、日志与缓存。
- DATA-02 [F] StorageCleanupPage 明确不清理会话/附件/记忆；增加实际空间分析、可预览的孤儿附件垃圾回收（扫描活动会话、候选、回收区、共享引用，默认不误删）；展示大小与可恢复性。会话 JSON/Markdown 导出仅有路径或正文，应提供可移植附件包选项与安全导入验证。
- DATA-03 [R] 逐项测试备份、恢复、SD 卡迁移、授权目录、回收站、导入旧数据、断电/挂起/空间不足与部分失败；保持历史 APPX 升级和数据格式兼容。

## 8. P1/P2 全产品与真实设备验收（不限于上述）
- Provider：核验 OpenAI Chat/Responses、Anthropic/Gemini 签名续轮、多模态、参数、错误、分页、超时、取消、限流与中转兼容。前轮新增实现不等于真实服务验收。
- 群聊/角色：确认真实发言人、模型、角色提示、世界书、Regex、资源、会话历史及回复模式。角色名出现在 prompt 不必然等于多角色独立执行。
- 语音/翻译：核对模型选择、TTS、播放停止/暂停、缓存、失败回退、费用、语言与会话切换。
- UI：以现有 W10M 原生设计为准，避免将所有功能继续塞进通用只读文本框。检查 179 屏覆盖记录、320/360/430 宽度、触摸目标、软键盘、旋转、返回、长列表虚拟化、Markdown/数学/代码/图片、加载/空/失败/取消状态。区分原设计回归与新增改善（例如头像直接裁剪）。
- 性能：不能在老设备全量构建视觉树或把所有正文长期留内存；测试长对话、多个档案、大日志、搜索、Python、低内存，记录硬件与可重现基准。
- Mega：保留已合入 OAuth/PKCE、账号与固定分享的隐私边界、原 APPX identity。以当前 Mega 实际契约核验，不套历史 AI Gateway 路由。Messaging、Activity、Content/Cards、Notifications、Realtime 等未完成项记录为接口依赖/后续集成，不擅自修改 Mega 仓库或上传用户 AI 内容。本轮先把 Messages 基础能力做好。

## 9. 强制自主发现循环（最重要）

不要只执行上述清单。先建立全仓库文件清册与功能目录，将设计稿、历史发行版、README、HANDOFF、当前 UI 和 Core 实际行为逐项比对。特别寻找：
- 无入口的 handler、未接线设置、未消费字段、空实现、假成功、异常吞掉、错误降级。
- 只有单元测试的孤立逻辑、Mock 未覆盖的真实调用链、只验证字符串的“运行时测试”、为错误假设编写的测试。
- 数据作用域混乱、异步切换、并发覆盖、取消丢数据、权限绕过、凭据泄漏、生命周期遗漏、ARM/UWP API 不兼容。
- 设计稿存在但实际不可用的功能；新旧架构并存导致的功能丢失；产品必须有但当前只有低完成度页面的能力。
- 每轮修复后主动重新走用户路径、审查本轮 diff 与新风险，再决定下一轮，不得因初始清单完成而停止。

建立 docs/FEATURE-ACCEPTANCE-MATRIX.md，至少包含功能 ID、设计/现状、发现来源、严重级别、UI入口、调用链、根因、修复提交、测试证据、真机状态、剩余风险。每项状态区分 NOT STARTED / IN PROGRESS / STATIC VERIFIED / MOCK VERIFIED / BUILD VERIFIED / DEVICE VERIFIED / BLOCKED。新增发现独立编号；持续维护 docs/HANDOFF 或现有 HANDOFF.txt，记录后续可继续的精确位置。发现新的 P0/P1 应纳入当前迭代，不只是列为以后再做。

## 10. 交付门槛与执行顺序

A. 环境与基线 → 全功能盘点、历史回归、P0 复现与矩阵。
B. P0 立即修复 → ARM Python、MCP 权限、记忆并发、聊天入口；同时自主发现新的阻断项。
C. 模型目录、统一用量计量、上下文作为相互关联的基础设施推进 → 真实 Provider fixtures、管理 UI、数据迁移。
D. 搜索、扩展、记忆、数据、任务、Provider 管理与其他自主发现项 → 逐功能完善。
E. 全量回归、ARM32 Release/.NET Native、实际 APPX 载荷与签名/升级静态验证、真实服务与真机（有条件时），并进行独立的最终差异审计。

持续执行，不要只输出审计报告，不要每修一个小问题就等用户批准。每个可验证阶段以小而清晰的提交推送当前修复分支，保存 handoff。不得强推或直接合并 main。禁止通过删除功能、禁用测试、放宽断言、假数据或吞异常制造通过；真实协议改变时更新测试需说明依据。

完成标准：所有已确认 P0 解决，核心 P1 功能真实链路通过可执行验收；新增问题有处理及剩余风险记录；既有有效功能、旧数据及 Mega 隐私边界不退化；完整测试和 ARM 构建证据可复现。无法验证的实机、真实服务、原生扩展、完整 Mega 接入要明确列出 blocker，不得把它们标成完成。若某项大范围新增需求因当前平台/资源确需延期，记录具体约束、可用替代方案与验收边界，而不是无限重构或默默省略。

最终报告提供分支、commit SHA、实际修复、新发现、测试命令和结果、ARM 产物/身份/签名检查、未完成项、设备验证边界与 Mega 接入准备度。**任务目标是完整可用的产品，而不是让这个文件变成一排绿色勾号。**
