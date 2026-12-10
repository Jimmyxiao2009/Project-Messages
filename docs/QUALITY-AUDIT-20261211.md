# Project Messages 质量审计与修复记录（2026-12-11）

## 1. 基线与范围

- 仓库：`https://github.com/Jimmyxiao2009/Project-Messages`
- 修复分支：`fix/quality-audit-20261211`
- 基线合并提交：`5bf8eaf4ecee7c5edf176f7bd891621ce344d1e2`
- 选择 `codex/yanshuai-arm-build-check-20261127` 为 ARM/Python 打包基线，合入 `reboot/mega-integration` 的 Mega 与核心修复；没有修改 `main`，没有修改 Mega 仓库。
- 审计覆盖 Core、Platform、UI、Agent、Provider、配置/JSON、原生桥接、测试、CI 与文档。功能判断以实际调用链为准，不以页面或类是否存在为准。

## 2. 已修复缺陷

| 级别 | 缺陷与根因 | 修复 |
| --- | --- | --- |
| P0 | 工具总开关和逐项开关被 `ToolRegistry.Resolve` 忽略，关闭工具仍发送 24 个定义 | 恢复档案总开关、Enabled 白名单、会话禁用列表和脚本开关过滤；执行层只使用本次 `AvailableTools` |
| P0 | 会话权限/Effort 写回整个 Profile；切详情页会重置权限 | 新增会话持久化覆盖字段；只在真正切换档案/会话时复位；会话授权 scope 隔离 |
| P0 | 历史“始终允许”可绕过当前只读档位；工作区修改对外部授权目录也免批 | 只读判断前移；授权键加入 `ProfileId:ConversationId`；外部 `_folders` 写入仍审批 |
| P0 | 审批只有布尔值，无法区分单次与持久授权 | 新增 `PermissionChoice`，UI 提供“仅本次 / 始终允许 / 拒绝” |
| P0 | Python 初始化失败后调用会再次 Initialize/Finalize 的 `PyUwpSelfTest`，可能直接 fail-fast | 删除失败后自检；只保留首次错误；新增 PE Machine 预检，拒绝 x86/x64 错误加载 |
| P0 | Python 工作目录/包目录解析异常可能逃逸；空 localSite 可能形成错误路径 | 转为可读 `ScriptResult.Fail`；空路径回退；包工具增加脚本开关门控 |
| P0 | 选择 Tavily 后仍进入旧内置 Bing 搜索；大量选项未进入请求 | 新增统一 `ISearchProvider`、Factory、结构化结果和四个独立 Provider；Tavily 全选项接入且绝不跨源回退 |
| P0 | MCP 配置、工具发现与 Agent 注册表脱节 | 新增动态 `McpToolAdapter`；会话级服务器选择进入运行时；Schema 进入 ToolRegistry；复用 Session；404 会话失效自动重连一次 |
| P1 | Skills 只返回提示词，Mode 没有真正执行 | 技能按需激活/停用；目录只暴露名称描述；`prefix/system/replace` 进入真实 PromptAssembler；运行结束自动退出 |
| P1 | 全局记忆开关、RAG TopK/MinScore、数量上限未完全参与运行时 | 设置接入 MemoryService；关闭 RAG 零嵌入请求；关键词/向量融合；数量上限实际裁剪；近期会话引用接入 |
| P1 | OpenAI Responses 缺失；Anthropic/Gemini 推理签名续轮丢失 | 新增 Responses Provider；持久化并回传 Anthropic signature、Gemini thoughtSignature、Responses reasoning item |
| P1 | 群聊只列成员名，实际发送没有使用发言人决策 | 发言人决策进入真实请求；成员人设/系统提示词进入群提示块 |
| P1 | 全局搜索只返回会话级结果，无法定位命中消息 | 工作区版本化缓存；消息级 MessageId/Index；命中摘要；UI 可滚动定位 |
| P1 | 停止生成会清空排队消息 | 保留 `_queuedTurns`，停止后继续处理 |
| P1 | 图片工具结果可能插在 tool results 中间，破坏 Provider 续接 | 所有 tool result 连续落库后统一追加图片消息 |
| P1 | 附件加入失败可能留下孤儿文件 | 当前附件写入失败时清理；已成功加入的附件不误删 |
| P1 | 回复提示音只有设置项，没有执行路径 | 增加轻量 WAV 与 MediaElement 播放；设置关闭时零播放 |
| P1 | 网页抓取可访问本机/内网，自动重定向可绕过 SSRF 检查 | 请求前解析并拒绝私网/loopback；禁止自动重定向；4MB 响应上限 |
| P2 | 搜索地址按源保存不完整，旧 BaseUrl 可能串到新 Provider | 旧地址迁移到当前源；新源缺省不再继承其他源地址 |

## 3. Python 运行时调查结论

已核对 AlterGate `v0.1.0.1-20261101`（commit `20486fa`）的原生实现：

- ABI 要求所有 `PyUwpRuntime_*` 调用都在同一个专用引擎线程上。
- `PyUwpSelfTest` 内部确实会执行一次完整 `Py_InitializeFromConfig` + `Py_Finalize`。
- 仓库现有历史中，`b4a10e9` 已包含“Initialize 失败后调用 SelfTest”的路径；该提交没有可追溯父提交，因此无法把引入时间进一步定位到更早提交。
- `15c89d2` 对运行时只增加包目录注入，不是崩溃路径的引入点；`fc1011e` 只改 CI/ARM 校验。
- 没有崩溃 dump、W10M 设备或可复现脚本，因此不能声称已证明用户设备上的具体崩溃栈。本次修复的是已确认的高风险 ABI 调用顺序和错误架构加载路径。

仍需真机验证：首次 Initialize、连续短脚本、纯 Python 长循环停止、阻塞原生调用返回后的恢复、重复执行、退出/重启、内存峰值。当前 ABI 没有强制中断阻塞原生调用的入口；包装层只能协作式停止，超时后会标记引擎忙，调用返回再恢复。

## 4. 架构变化

- 搜索：`Core/Search` 独立 Provider 层；内置工具只负责参数、调用和结果格式化。
- MCP：每次 Agent 运行创建 scoped registry；服务端工具包装为普通 `ITool`，不污染全局默认注册表。
- Skills：工具激活状态位于本次运行的 `ToolContext`，PromptAssembler 每轮重新读取。
- 权限：执行档位 + 会话 scope + 单次/持久选择；UI 与实际执行使用同一 `PermissionService`。
- Provider：Responses 独立协议；签名/推理状态进入消息持久化，工具续轮不再丢元数据。
- 搜索索引：Workspace 数据版本驱动会话正文缓存；消息级命中不改变现有会话 JSON 格式。

## 5. Mega 当前契约核验

核验对象为本地 `MegaApp-Ecosystem` 当前 `reboot/platform-v2` 代码，没有修改该仓库。

| 能力 | 当前代码契约 | Messages 现状 |
| --- | --- | --- |
| OAuth | `/api/v2/oauth/authorize`、`/token`、`/revoke`、`/userinfo`；支持 `profile.read`、`offline_access` | 已实现 PKCE S256、state、回调校验、PasswordVault/ISecretStore、刷新与撤销 |
| Health | `/health/live`、`/health/ready` | 历史 `/health` 不存在，不能直接套用 |
| Messaging | `/api/v1/conversations`；`/api/v2/social/conversations`；messages/read | 仅有账号与固定分享，没有 Messaging 客户端适配 |
| Activity | `/api/v2/presence`、`/api/v2/activities/live`、`/api/v2/activities/events`、`/api/v2/activity/timeline` | 未接入 |
| Content/Cards | `/api/v2/content`、`/api/v2/shares`、`/api/v2/cards/{appId}/{cardTypeId}` | 未接入 |
| Notifications | `/api/v1/notifications` | 未接入 |
| Media | `/api/v1/media` | 未接入 |
| Realtime | `/api/v1/ws` | 未接入 |
| 历史 AI Gateway | 当前 Server 代码没有 `/v1/models`、`/v1/chat/completions`、`/v1/approvals/resolve` | 不得按历史路由实现 |

接入方案边界：Messages 应新增独立的 Mega 适配层，使用服务端返回的稳定 ID 映射本地会话；工具审批必须映射到本地 `PermissionService`，不能信任请求体自报权限；流式、语音连续性、快捷/普通会话隔离需要 Mega 先提供明确 AI Gateway/Realtime 契约。当前不能声称完整 Mega 接入已完成。

## 6. 验证证据

- Core 测试：`433 / 433` 通过（最终复跑结果见交付回复）。
- Provider/MCP/搜索/Python 协议/权限/会话设置/群聊/记忆/迁移均有 Mock 或本地 HTTP 回归。
- ARM Release + .NET Native + AlterGate Python 载荷构建通过。
- APPX 静态检查：`ProcessorArchitecture=arm`、`MinVersion=10.0.14393.0`、`python-uwp.dll` 与 `z.dll` 均为 PE `0x01C4`、`Lib` 2026 个文件。
- 构建产物：`src/Yanshuai.Messages/AppPackages/Yanshuai.Messages_1.3.17.2_ARM_Test/Yanshuai.Messages_1.3.17.2_ARM.appx`。

复现命令：

```powershell
env -u Version -u Ice-Version dotnet run --project tests/CoreTests/CoreTests.csproj -c Release
env -u Version -u Ice-Version MSYS2_ARG_CONV_EXCL="*" "C:/BT2017/MSBuild/15.0/Bin/MSBuild.exe" src/Yanshuai.Messages/Yanshuai.Messages.csproj /restore /t:Rebuild /v:minimal /p:Configuration=Release /p:Platform=ARM /p:AppxBundle=Never /p:AppxPackageSigningEnabled=false "/p:PyUwpRuntimeDir=<runtime>"
```

## 7. 尚未解决或未实测

- 没有 W10M/ARM 真机：Python 实际执行、UWP 挂起/恢复、低内存、SD 卡、触控、OAuth 回调、分享、提示音均未真机验收。
- 没有真实 Tavily/Bing/DuckDuckGo/SearXNG/MCP/Provider Key：仅证明 Mock 请求/响应/错误链，不证明用户服务可用。
- OpenAI Responses、Anthropic/Gemini 签名续轮未对真实服务联调。
- Mega Messaging/Activity/Content/Cards/Notifications/Media/Realtime 适配未实现；完整 Mega 接入未完成。
- TCC 设备端 C 扩展编译与缓存未接入；原生 Python 扩展仍不可用。
- 并行审批/追问在 UI 仍串行呈现；长会话仅验证分页与消息定位，未做真机内存/帧率基准。
- 179 屏视觉对照、320/360/430 宽度、软键盘/旋转未逐项验收。
