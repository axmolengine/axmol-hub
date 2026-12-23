# AI assistant

The AI assistant in Axmol Hub is a **general-purpose programming and debugging assistant**. It works on any folder or repository — not just Axmol projects — and adds Axmol engine awareness (API index, project context, and locked toolchain details) when you are working on an Axmol project.

To show the assistant in the sidebar, select **Workbench+** (default) or **General AI** using the **sidebar view switcher**.

![AI assistant in Plan mode](assets/images/ai-plan.png)

## Conversation modes

Pick a mode from the composer toolbar:

| Mode | Purpose |
| --- | --- |
| **Ask** | Read files, answer questions, and explain code without making edits. |
| **Plan** | Investigate the codebase and return an actionable plan with a checklist (`## Implementation tasks`) for review in the inspector before changing code. |
| **Agent** | Default mode. Read and edit files, run commands, and iterate on compiler or test errors. |
| **Goal** | Long-running task continuation. Keeps going across turns with backoff retries, no-progress detection, pause/resume, and optional token or continuation budgets. |

!!! tip "Empty sessions are reused"
    Opening a new chat reuses an existing empty session instead of stacking blank rows in the sidebar. A workspace header remains visible even if all of its conversations are removed, so you can start a new chat with **＋** or repair its path.

![AI assistant in Ask mode](assets/images/ai-ask.png)

## Approval modes and safeguards

Control how much the assistant can do without asking, either globally in **Settings → Tool permission → Default approval mode** or per session from the composer:

| Mode | Behavior |
| --- | --- |
| **Ask for approval** | Default. Every action except read-only queries asks first, including shell commands. |
| **Auto-approve** | Workspace file edits, commands inside the workspace, and local Git writes (`git add`, `git commit`) proceed automatically. Out-of-workspace access, sensitive edits (environment or editor config), `git push`, and destructive commands still ask. |
| **Full access** | Stops asking for ordinary permissions. Workspace boundaries and the non-waivable safeguards below still apply. |

**Always asks in every mode:**

- Destructive build or cache cleanup (for example `rm -rf build`, `git clean`, `dotnet clean`, `cmake -U`).
- Clarifying questions from the assistant (so "Full access" never answers a decision on your behalf).
- Outbound network tool calls (`web_fetch`, `web_search`, public `browser_open`) when **Require approval for network access** is enabled in **Settings → Tool permission** and the URL is not on your **Trusted network domain allowlist**.

**Trust grants:**

- Approval cards can offer **Always allow** for a tool or a Git write verb (for example, `git push`). You can review and revoke grants under **Settings → Tool permission → What it stops asking about**.
- Blanket grants never bypass out-of-workspace, sensitive-edit, destructive cleanup, or network-approval checks.
- When a session needs to access an extra directory, you can grant read-only or read-write access for that session and revoke it from the workspace menu at any time.

## Inspector column

The right-hand inspector column keeps reviews alongside your chat without covering the composer:

- **Plan** — view and review the current session's plan checklist generated in Plan mode.
- **Changes** — inspect per-turn file diffs, compare branches, or inspect individual and unpushed commits.
- **Built-in editor** — open and edit workspace text files directly, or expand the inspector to fill the window.

Pending approval cards, plan reviews, and steer drafts appear **above** the composer so text you are typing is never covered or lost.

![Built-in code editor in the inspector](assets/images/code-editor.png)

## Git operations

You can ask the assistant to review diffs, stage and commit changes, inspect branches, or push.

- Local writes (`git add`, `git commit`) are treated separately from remote or destructive operations.
- Remote writes (`git push`) and destructive commands (`git reset --hard`, `git clean`) ask for confirmation under **Ask for approval** and **Auto-approve**.

![AI-assisted Git operations](assets/images/ai-git-ops.png)

## Model providers, routing, and speed

Open **Settings → Model providers** to manage endpoints and API keys. Clicking **Add provider** opens the built-in catalog:

| Preset | Authentication |
| --- | --- |
| **OrcaRouter** *(seeded on fresh install)* | API key or OAuth |
| **OpenAI** | ChatGPT sign-in (OAuth for Codex plan) or API key |
| **Anthropic (Claude)** | API key (Claude Console) |
| **OpenRouter** | OAuth or API key |
| **Google Gemini** | API key |
| **DeepSeek** | API key |
| **Xiaomi MiMo** / **Xiaomi MiMo Token Plan (CN)** | API key |
| **GitHub Copilot** | OAuth or API key |
| **Antigravity CLI (ACP)** | Local CLI (no Hub key required) |
| **Ollama (local)** | Local endpoint (no key required) |

You can also add a custom provider: enter its base URL, pick the **Wire API** its endpoint supports (**OpenAI Chat Completions**, **OpenAI Responses**, **Anthropic Messages**, or **Google Gemini**), and add an API key if needed (leave blank when no auth is required). Each session chooses its own model independently from the composer chip; the model's context window is shown and used for automatic compaction.

- **Routing** — defaults to **Manual** (Hub uses the model and reasoning tier you picked). Switching a session to **Auto** lets Hub choose per request within the **Max auto effort** ceiling configured in Settings.
- **Speed tier** — set a default (**Default**, **Flex**, **Fast**, or **Ultrafast**) in **Settings → Tool permission → Default speed tier** or override it per session in the composer. **Fast** and **Ultrafast** carry higher cost; subtasks do not inherit **Ultrafast**.
- **Thinking display** — **Show the model's thinking** (under **Settings → Appearance**) is on by default (display only; turning it off hides reasoning text without changing token usage or replay).

## Web search and page fetch

- **Web search** is enabled by default under **Settings → Tool permission**. When available, Hub uses the active model provider's hosted search service; otherwise it routes through built-in local search providers with automatic failover (**Tavily → Exa → TinyFish → Parallel**).
- You can pick a specific **Local search provider** and add optional API keys in **Settings → Tool permission** (saved in secure storage). Keyless mode works out of the box when supported.
- **Page fetch** (**Let the assistant read web pages** under **Settings → Tool permission**) is controlled separately, restricted to public `https://` URLs, limited to a **5 MiB** response body (up to 20,000 extracted characters and 3 redirects), and strips scripts and styles before returning text.

!!! warning "Metered services"
    Some model-hosted search endpoints and web fetch/search providers may charge per request. Disable **Allow web search** or **Let the assistant read web pages** in Settings if you do not want outbound requests or charges.
