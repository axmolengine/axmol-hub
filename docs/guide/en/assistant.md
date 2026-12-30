# AI assistant

The AI assistant in Axmol Hub is a **general-purpose programming and debugging assistant**. It works on any folder or repository — not just Axmol projects — and adds Axmol engine awareness (API index, project context, and locked toolchain details) when you are working on an Axmol project.

To show the assistant in the sidebar, select **Workbench+** (default) or **General AI** using the **sidebar view switcher**.

![AI assistant in Plan mode](assets/images/ai-plan.png)

## Conversation modes

Pick a mode from the composer toolbar:

| Mode | Purpose |
| --- | --- |
| **Ask** | Q&A, code explanation, and discussion with read-only codebase and Git inspection (`git_read`, plus optional web search/fetch) when a workspace is attached — without editing files or entering a plan workflow. |
| **Plan** | Read-only codebase investigation that produces an actionable plan with a task checklist to review in the inspector before changing code. |
| **Agent** | Default mode. Read and edit files, run commands, and iterate on compiler or test errors. |
| **Goal** | Long-running task continuation. Keeps going across turns with backoff retries, no-progress detection, pause/resume, and optional token or continuation budgets. |

!!! tip "Empty sessions are reused"
    Opening a new chat reuses an existing empty session instead of stacking blank rows in the sidebar. A workspace header remains visible even if all of its conversations are removed, so you can start a new chat with **＋** or repair its path.

![AI assistant in Ask mode](assets/images/ai-ask.png)

## Sessions & composer tools

| Feature | How it works |
| --- | --- |
| **Session handoff** | Summarize a long conversation into a fresh session starting from turn 1 (labeled **Continued from …**) via the session `⋯` menu (**Summarize into new session**), or click **Summarize and continue in a new session** next to the notice when hitting a model provider's turn limit. Not supported for group chats or external ACP agents (switch to a built-in model first for ACP). |
| **Subagents (helpers)** | Enable under **Settings → Tool permission**. Spawned helpers stay out of the left sidebar in a collapsible panel above the parent composer and show a **Back to parent** badge when opened. **Max spawned helpers per turn** (1–10, default 3; up to 3 running at once, rest queued) applies to helpers only and does not block manual main sessions. |
| **Composer screenshots** | Open the composer attachment menu's **Screenshot** submenu to choose **Capture region…** or **Capture window…**, and toggle **Hide main window while capturing** to capture content behind Hub. |
| **Transcript selection & quit guard** | Assistant transcript blocks support direct text selection and copy. Quitting Hub while sessions are running or workspace files have unsaved edits prompts for confirmation first. |
| **Quick actions** | Completed assistant replies can include one-click suggested follow-ups or deterministic local Git actions (**Commit**, **Push**, or **Commit & Push**). |

## Group chat

Any regular workspace session can be upgraded in place into a multi-model group chat, reusing the same workspace, transcript, approval cards, and inspector:

- **Create & manage**: Click `···` in the top-right title bar of a session to open the **right-edge slide-out drawer**, then choose **+ Add** to invite additional models or roles (up to 8 members). Removing members down to 1 automatically returns the session to a normal 1-on-1 chat.
- **Permissions & roles**: The session workflow mode (`Ask` / `Plan` / `Agent`) is chosen from the composer toolbar for the whole group chat, separate from each member's permissions (**Read-only** or **Read & Write**). Each member has its own display name, model (with searchable picker), **reasoning effort**, **permissions**, and optional role guidance. Use the **Builder / Reviewer / Planner** presets for quick setup (**Builder** defaults to `Read & Write`; **Reviewer** and **Planner** default to `Read-only`). In **Plan** mode, approving a group plan lets you choose which **Read & Write** member executes it (**Execute with**).
- **`@` mentions & auto-relay**: Type `@` in the composer to pick `@member` or `@All` (`@all`). Messages without an `@` mention go to the default responder (switchable from the bottom model chip). When **Auto-relay** is enabled, a member can hand off a follow-up by mentioning another `@member` (up to 4 hops; `@all` in AI replies never broadcasts).
- **Provider Pool in group chat**: Toggle **Provider Pool** directly in the right-edge drawer so members bound to pooled channels automatically fail over to healthy backups for the same model.
- **Automatic parallel vs. serial execution**: Read-only turns (`Ask` / `Plan` or all `Read-only` members) without network approval run **in parallel** against a shared snapshot (up to 4 concurrent overall and 2 per provider; ACP pool candidates are excluded during parallel waves). Turns involving `Read & Write` execution in `Agent` mode, external ACP agents, or network approval run **serially** with a live queue label to avoid workspace write conflicts and approval ambiguity.

![Multi-model group chat](assets/images/ai-group-chat.png)

## Approval modes and safeguards

Control how much the assistant can do without asking, either globally in **Settings → Tool permission → Default approval mode** or per session from the composer:

| Mode | Behavior |
| --- | --- |
| **Ask for approval** | Default. Every action except read-only queries asks first, including shell commands. |
| **Auto-approve** | Workspace file edits, commands inside the workspace, and local Git writes (`git add`, `git commit`) proceed automatically. Out-of-workspace access, sensitive edits (environment or editor config), `git push`, and destructive commands still ask. |
| **Full access** | Stops asking for ordinary permissions. Workspace boundaries and the non-waivable safeguards below still apply. |

!!! warning "Always asks in every mode"
    - Destructive build or cache cleanup (for example `rm -rf build`, `git clean`, `dotnet clean`, `cmake -U`).
    - Clarifying questions from the assistant (so "Full access" never answers a decision on your behalf).
    - Outbound network actions (web search, page fetch, and opening public web pages) when **Require approval for network access** is enabled in **Settings → Tool permission** and the URL is not on your **Trusted network domain allowlist**.

### Trust grants

- Approval cards can offer **Always allow** for a tool or a specific Git write operation (for example, `git push`). You can review and revoke grants under **Settings → Tool permission → What it stops asking about**.
- Blanket grants never bypass out-of-workspace, sensitive-edit, destructive cleanup, or network-approval checks.
- When a session needs to access an extra directory, you can grant read-only or read-write access for that session and revoke it from the workspace menu at any time.

## Inspector column

The right-hand inspector column keeps reviews alongside your chat without covering the composer:

- **Plan** — view and review the current session's plan checklist generated in Plan mode (external ACP agents can also update plan tasks via workspace MCP).
- **Changes** — inspect per-turn file diffs (including structured tool diffs captured from external ACP agents for review and undo), compare branches or tags, stage or discard changes, and browse commits; see [Git operations](#git-operations) for details.
- **Built-in editor** — open and edit workspace text files directly, or expand the inspector to fill the window. In the workspace file tree, **New File**, **New Folder**, and **Rename** edit inline. Unsupported non-text or binary files automatically fall back to opening in the system default application.

Pending approval cards, plan reviews, and prompts appear **above** the composer so text you are typing is never covered or lost.

![Built-in code editor in the inspector](assets/images/code-editor.png)

## Git operations { #git-operations }

### In the Changes inspector

- **Branches & tags** — use the searchable **Checkout to** palette to switch local or remote branches and tags, **Create new branch…**, **Create new branch from…**, or **Checkout detached…**, and compare diffs across branches or tags.
- **Stage & discard** — stage or unstage individual files (or **Unstage all**), or use **Discard changes** (untracked files are moved to the system recycle bin / trash) with confirmation.
- **Commit & undo** — the Git menu provides a unified **Commit…** entry (with **Pull** ordered above it). The commit flyout supports a commit title, an optional multi-line description, and a **Stage all** checkbox in the footer row when nothing is staged yet. Use **Undo last commit (Soft)** to roll back the latest unpushed local commit while keeping its changes staged.
- **Commit history** — switch to the **History** scope in the Changes inspector (or choose **Git → Commit History**) to browse a paginated, virtualized commit graph. Filter by message, SHA, `author:`, branch/tag, or first-parent only; inspect commit details with a List/Tree diff toggle; copy SHA or message; create a branch from a commit; checkout detached; or compare a commit with the working tree.
- **Remote actions** — open the **Remote** submenu to **Fetch** updates, or copy or open a remote URL.

![Git commit history](assets/images/git-history.png)

### AI-assisted Git & approvals

- Local writes (`git add`, `git commit`) are treated separately from remote or destructive operations.
- Remote writes (`git push`) and destructive commands (`git reset --hard`, `git clean`) ask for confirmation under **Ask for approval** and **Auto-approve**.

![AI-assisted Git operations](assets/images/ai-git-ops.png)

## Agent skills

Skills are reusable `SKILL.md` instruction folders (with optional read-only supporting text files) that the assistant loads on demand when relevant:

- **Built-in general skills** — automatically available in every workspace:
  - `lean-review` — lean review of the current `git diff`: blocking bugs, bloat, missed reuse, and over-defensive code.
- **Built-in Axmol skills** — automatically available inside Axmol workspaces:
  - `axmol-v3-migration` — v2 LTS → v3 architecture and API migration.
  - `axmol-sprite-shader` — Sprite and custom shaders (v2 GLSL vs v3 HLSL).
  - `axmol-lua-input` — Lua bindings and input/event migration.
  - `axmol-build-cmake` — Build, CMake, and cross-platform Axmol CLI workflows.
- **Global skills** — stored under `ai/skills/` in your Hub data directory and managed in **Settings → Skills**. Search installed and built-in skills, click **Install** to install from a GitHub repository (`owner/repo`), subfolder, `.zip`, or `SKILL.md` HTTPS link (**Install from URL…**) with pre-install `SKILL.md` and script-file review (only instructions and reference files are copied; scripts are never auto-run and archive symlinks are skipped), or import a local folder (**Import folder…**) or ZIP archive (**Import .zip…**); open the skills directory, toggle individual skills on or off, or delete installed skills (moved to the system recycle bin / trash).
- **Precedence** — if an installed global skill shares an ID with a built-in skill, the installed version takes precedence and the built-in entry is marked **Overridden**.

![Agent skills in Settings](assets/images/settings-skills.png)

## Model providers, routing, and speed

Open **Settings → Model providers** to manage endpoints and API keys. Clicking **Add provider** opens the built-in catalog:

![Model providers in Settings](assets/images/settings-providers.png)

| Preset | Authentication |
| --- | --- |
| **OrcaRouter** *(preconfigured on fresh install)* | API key or OAuth |
| **OpenAI** | ChatGPT sign-in (OAuth for Codex plan) or API key *(defaults to Responses API)* |
| **Anthropic (Claude)** | API key (Claude Console) |
| **OpenRouter** | OAuth or API key |
| **Google Gemini** | API key *(Google sign-in where available)* |
| **DeepSeek** | API key |
| **Xiaomi MiMo** / **Xiaomi MiMo Token Plan (CN)** | API key |
| **Antigravity CLI (ACP)** | Local CLI (no Hub key required) |
| **GitHub Copilot CLI (ACP)** | Local CLI (no Hub key required) |
| **Codex CLI (ACP)** | Local CLI via `codex-acp` (no Hub key required) |
| **CodeBuddy / WorkBuddy (ACP)** / **CN (ACP)** | Local CLI (no Hub key required) |
| **Qoder CLI (ACP)** | Local CLI (no Hub key required) |
| **Ollama (local)** | Local endpoint (no key required) |

!!! note "Local ACP CLI authentication"
    External ACP CLI agents reuse each CLI's own local login, so Hub never stores their credentials. Authenticated ACP providers show **Disconnect** (which signs out via the CLI when supported, or disconnects locally in Hub without signing out your terminal CLI). If a prompt fails with a `401` authentication error, Hub marks the provider as needing authentication so you can click **Authenticate** on that provider card in **Settings → Model providers** (or sign in again in the CLI) to recover.

### Custom providers

You can also add a custom provider: enter its base URL, pick the **Wire API** its endpoint supports (**OpenAI Chat Completions**, **OpenAI Responses**, **Anthropic Messages**, or **Google Gemini**), and add an API key if needed (leave blank when no auth is required). You can also add **custom ACP CLI providers** by specifying the executable command along with optional ACP args, login args, auth method ID, and JSON environment variables. Each session chooses its own model independently from the composer model selector; Hub automatically compacts earlier history when approaching the context limit.

### Provider Pool (automatic failover)

When you have multiple channels configured for the same model (for example, several API hosts or separate quota accounts), **Provider Pool** adds automatic failover and speed-aware routing:

- **Configure & prioritize**: Click **Add to Pool** on any ready provider card under **Settings → Model providers** (or open **Settings → Provider Pool** from the top summary strip) to reorder failover priority, choose a routing strategy (**Priority order** or **Fastest throughput first** / `tok/s`), toggle the default for new sessions, and inspect live channel health, cooldowns, and cross-provider model coverage. Measured throughput (`tok/s`) and first-token latency (TTFT) metrics persist across restarts (TTFT displays in `ms` under 1s and in `s` at or above 1s). Ready external ACP CLI agents can also join the pool (including launch/exit failover and speed telemetry; ACP candidates are excluded during parallel group-chat waves).
- **Per-session toggle & aggregated model picker**: Open the composer's model settings popup to toggle **Provider Pool** for the current session (click the **Provider Pool** pill to jump straight to Settings). When enabled, the inline searchable model picker groups matching pooled models into unified entries with live availability badges (for example, `2/3 available`).
- **Pre-output failover & cooldown**: If a channel fails with `429` rate limits, `5xx` errors, timeouts, quota exhaustion, network errors, or unexpected ACP agent exits before any text or tool call is emitted, Hub places that channel on cooldown and switches automatically to the next healthy candidate. Explicitly choosing a provider outside the pool keeps requests direct.

![Provider Pool in Settings](assets/images/settings-provider-pool.png)

### Routing, speed, and thinking display

- **Routing** — defaults to **Manual** (Hub uses the model and reasoning tier you picked). Switching a session to **Auto** lets Hub choose per request within the **Max auto effort** ceiling configured in Settings.
- **Speed tier** — set a default (**Default**, **Flex**, **Fast**, or **Ultrafast**) in **Settings → Tool permission → Default speed tier** or override it per session in the composer. **Fast** and **Ultrafast** carry higher cost; subtasks do not inherit **Ultrafast**.
- **Thinking display** — **Show the model's thinking** (under **Settings → Appearance**) is on by default (display only; turning it off hides reasoning text without changing token usage or replay).

## Web search and page fetch

- **Web search** is enabled by default under **Settings → Tool permission**. Hub uses the active model provider's hosted search when available, and otherwise falls back to built-in local search providers (keyless when supported, or with your own API key).
- **Page fetch** (**Let the assistant read web pages** under **Settings → Tool permission**) is toggled separately for reading public `https://` pages.

See [Network, web search, and privacy](settings.md#network-privacy) for the local search failover order, response limits, domain allowlist, and outbound privacy rules.

!!! warning "Metered services"
    Some model-hosted search endpoints and web fetch/search providers may charge per request. Disable **Allow web search** or **Let the assistant read web pages** in Settings if you do not want outbound requests or charges.
