# Axmol Hub 多 Agent 群聊设计（单会话 MVP）

- **状态**：MVP 已落地
- **日期**：2026-12-15
- **适用范围**：`AxmolHub.Core`、`AxmolHub`

## 1. 核心理念

将群聊直接设计为**普通工作区任务会话（`Conversation`）的能力扩展**，而非另起一套存储、侧栏分组与独立聊天视图：

- **同一会话，同一存储**：`Conversation` 增加可选 `Members`、`DefaultMemberId`、`GroupAutoRelay` 字段；`Members.Count >= 2` 时即为群聊，仍存放在 `sessions/{id}.json`，归属原工作区，100% 复用既有消息流、审批卡（`DecisionHost`）、Inspector（`Changes` / `Plan` / `Files`）、文件撤销、附件与图片、回复引用、会话内查找、置顶、归档、删除与全局搜索。
- **微信式渐进交互**：任何 1 对 1 普通任务会话点击标题栏右上角 `···` 按钮，即可打开右侧轻量成员面板，点击虚线 `+ 添加` 邀请其他模型/角色，原会话就地升级为群聊；移出至仅剩 1 名成员时自动还原为普通 1 对 1 会话。
- **串行接力执行**：当用户 `@A @B`、`@所有人` 或成员自动接力时，由 `ChatExecutionCoordinator` 通过内存队列按顺序依次执行，天然避免同工作区并发写冲突。

## 2. 数据与规则边界

- **`Conversation` / `ChatMember` / `ChatTurn`**（`src/AxmolHub.Core/Conversation.cs`）：
  - `ChatMember` 保存成员 `Id`、`DisplayName`、`ProviderId`、`ModelName`、`Mode`、`ReasoningEffort`、`RolePrompt` 以及成员独立的 `AcpSessionId` / `AcpSyncedMessageCount`。
  - `ChatTurn` 增加可选 `SpeakerMemberId` / `SpeakerName` 快照，确保成员改名或移出后历史发言归属依然可读。
  - `ConversationSummary` 增加 `MemberCount`，`ConversationStore` 索引 Schema 升级为 `2` 自动重建旧索引。
- **`GroupChatRules`**（`src/AxmolHub.Core/GroupChatRules.cs`）：
  - `@` 提及解析（跳过代码块与行内代码、按名称长度降序边界匹配、支持 `@所有人` / `@all`）。
  - 用户目标路由（无 `@` 时默认唤醒 `DefaultMemberId`）与受限自动接力（忽略 AI 回复中的 `@所有人`、禁止自唤醒、单条用户消息每成员最多被唤醒一次、最多 4 跳、单跳最多 2 目标）。
  - 跨 Provider 历史投影（`ProjectHistoryForMember`）：保留当前成员自己的工具调用与思维链，将其他成员的公开回复投影为 `[SpeakerName]: ...` 上下文并剥离异构工具调用 / `ClaudeThinking` / `ThoughtSignature`。

## 3. 界面与交互

- **标题栏 `···` 与右侧面板**（`MainWindow.axaml`、`Views/ChatDetailsDrawer.axaml(.cs)`）：
  - 1 对 1 显示当前模型头像与虚线 `+ 添加`；群聊显示成员头像网格、`+ 添加`、`− 移出`、可编辑 `群聊名称`（即 `Conversation.Title`）与 `自动接力` 开关。
  - 添加/编辑成员在同一个弹出面板内切换视图完成（模型、名称、Ask/Plan/Agent 模式、可选职责提示与快捷填充），不额外弹出重型模态表单。
- **复用 `ChatPanel`**：
  - 助手消息与流式气泡顶部显示紧凑头像 + 成员名称；审批卡标题标注 `@成员名`。
  - 输入框键入 `@` 自动弹出轻型补全弹窗（支持方向键、`Enter`/`Tab`、`Esc`）；底部模型芯片切换为默认回复成员快捷菜单。
  - 侧栏仍在原工作区行中显示，仅在标题右侧附轻量 `· N` 成员数提示。
