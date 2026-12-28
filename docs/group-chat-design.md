# Axmol Hub 多 Agent 群聊设计（单会话 MVP）

- **状态**：已落地（含只读波次自动并行）
- **日期**：2026-12-27
- **适用范围**：`AxmolHub.Core`、`AxmolHub`

## 1. 核心理念

将群聊直接设计为**普通工作区任务会话（`Conversation`）的能力扩展**，而非另起一套存储、侧栏分组与独立聊天视图：

- **同一会话，同一存储**：`Conversation` 增加可选 `Members`、`DefaultMemberId`、`GroupAutoRelay` 字段；`Members.Count >= 2` 时即为群聊，仍存放在 `sessions/{id}.json`，归属原工作区，100% 复用既有消息流、审批卡（`DecisionHost`）、Inspector（`Changes` / `Plan` / `Files`）、文件撤销、附件与图片、回复引用、会话内查找、置顶、归档、删除与全局搜索。
- **微信式渐进交互**：任何 1 对 1 普通任务会话点击标题栏右上角 `···` 按钮，即可打开右侧轻量成员面板，点击虚线 `+ 添加` 邀请其他模型/角色，原会话就地升级为群聊；移出至仅剩 1 名成员时自动还原为普通 1 对 1 会话。
- **自动分流执行（只读并行、写操作串行）**：当用户 `@A @B`、`@所有人` 或同跳自动接力命中多名成员时，由 `ChatExecutionCoordinator.Group.cs` 统一调度：
  - 若所有可执行成员均为只读模式（`Ask` 或 `Plan`）、非 ACP 且未开启联网审批，波次自动并行执行——基于波次前冻结的历史快照独立盲答（全局并发上限 4、单 Provider 上限 2），只读工具调用在成员局部缓冲，完成后按成员原子落盘工具配对、回复与费用；
  - 若包含 `Agent` 成员、ACP 代理或开启了联网审批，自动走内存串行队列，避免同工作区并发写冲突与审批归属歧义。运行槽满或处于压缩/摘要续建期间时保留队列，经 `_wakeQueue` 恢复。

## 2. 数据与规则边界

- **`Conversation` / `ChatMember` / `ChatTurn`**（`src/AxmolHub.Core/Conversation.cs`）：
  - `ChatMember` 保存成员 `Id`、`DisplayName`、`ProviderId`、`ModelName`、`Mode`、`ReasoningEffort`、`RolePrompt` 以及成员独立的 `AcpSessionId` / `AcpSyncedMessageCount`。
  - `ChatTurn` 增加可选 `SpeakerMemberId` / `SpeakerName` 快照，确保成员改名或移出后历史发言归属依然可读。
  - `ConversationSummary` 增加 `MemberCount`，`ConversationStore` 索引 Schema 升级为 `2` 自动重建旧索引。
- **`GroupChatRules`**（`src/AxmolHub.Core/GroupChatRules.cs`）：
  - `@` 提及解析（跳过代码块与行内代码、按名称长度降序边界匹配、支持 `@所有人` / `@all`）。
  - 用户目标路由（无 `@` 时默认唤醒 `DefaultMemberId`）与受限自动接力（忽略 AI 回复中的 `@所有人`、禁止自唤醒、单条用户消息触发的接力链中每成员最多自动回复两次、最多 4 跳、单跳最多 2 目标）。
  - 并行准入规则（`CanRunParallelWave`）：与 `ChatModes.Normalize` 共用规范化口径，仅当目标数 ≥ 2、未开启联网审批、成员均为 `Ask`/`Plan` 且非 ACP 时放行并行。
  - 跨 Provider 历史投影（`ProjectHistoryForMember`）：保留当前成员自己的工具调用与思维链（并按 `SpeakerMemberId` 隔离工具结果，避免跨 Provider 同 `ToolCallId` 串扰），将其他成员的公开回复投影为 `[SpeakerName]: ...` 上下文并剥离异构工具调用 / `ClaudeThinking` / `ThoughtSignature`。
- **`ChatExecutionCoordinator.Group.cs` & `ChatTools.IsParallelGroupAllowed`**（`src/AxmolHub/Services/`）：
  - 并行成员复用 `StreamSegmentAsync` / `StreamAsync` 主流式管道（通过 `ParallelMemberContext` / `ParallelStreamSink` 传入成员上下文与缓冲槽），避免维护平行执行与重试恢复逻辑。
  - `ChatTools.IsParallelGroupAllowed` 作为声明过滤与并行门控的单一事实源：仅放行只读工作区工具与无需审批的联网工具，屏蔽 `spawn_session`。
  - 启动并行波次时冻结成员快照（`FreezeMember`）；运行中移出成员导致 2→1 退化时，由 `CollapseSingleMemberGroup` 延迟到当前流结束时收口，避免打断仍在执行的剩余成员。

## 3. 界面与交互

- **标题栏 `···` 与右侧抽拉面板**（`MainWindow.axaml`、`MainWindow.ChatDetails.cs`、`Views/ChatDetailsDrawer.axaml(.cs)`）：
  - 1 对 1 显示当前模型头像与虚线 `+ 添加`；群聊显示成员头像网格、`+ 添加`、`− 移出`、可编辑 `群聊名称`（即 `Conversation.Title`）与 `自动接力` 开关。
  - 面板采用微信式右侧抽拉抽屉，固定从聊天区域右边界（`ShellRoot` 第 1 列）滑出并与之对齐，不与 `···` 按钮对齐；展开 Inspector 时被裁剪在聊天区与分割线之内。
  - 添加/编辑成员在同一个抽屉视图内切换完成（模型、名称、Ask/Plan/Agent 模式、可选职责提示与快捷填充，其中「审查」预设默认 `Plan` 只读模式），打开编辑器时自动将当前选中模型滚入可视区，不额外弹出重型模态表单。
- **复用 `ChatPanel`**：
  - 助手消息与流式气泡顶部显示紧凑头像 + 成员名称；审批卡标题标注 `@成员名`。
  - 并行波次在流式尾部渲染紧凑多成员实时状态列表（头像 + `@成员名` + 阶段状态 + 独立计时），任一成员完成后状态行移除并立即落地为正式消息行。
  - 输入框键入 `@` 自动弹出轻型补全弹窗（支持方向键、`Enter`/`Tab`、`Esc`）；底部模型芯片切换为默认回复成员快捷菜单。
  - 侧栏仍在原工作区行中显示，仅在标题右侧附轻量 `· N` 成员数提示。
