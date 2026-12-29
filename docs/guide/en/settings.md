# Settings & data

Open **Settings** from the sidebar gear icon or the bottom menu to configure interface preferences, AI assistant options, and workbench defaults.

## Interface options

- **Sidebar view switcher** — switch between **Workbench** (Projects, Engines, Toolchains), **Workbench+** (default — Projects, Engines, Toolchains, and AI assistant), and **General AI** (AI assistant only). Switching layouts does not change your sessions or assistant capabilities.
- **Language** — switch between **English** and **简体中文** immediately from **Settings → Appearance** or the bottom menu's **Appearance → Language** submenu.
- **Theme** — **Follow system**, **Light**, or **Dark**, also available from **Appearance → Theme**.
- **Elevated privilege badge** — when Hub runs as Administrator (Windows) or `root` (macOS/Linux), the title bar displays an **ADMIN** / **ROOT** badge warning that commands and child processes inherit elevated privileges (click it to open **About**).

### Grouped Settings navigation

| Group | Categories |
| --- | --- |
| **General** | **Appearance**, **Software update** |
| **AI Assistant** | **Model providers**, **Provider Pool**, **Tool permission** *(includes **macOS system permissions** on macOS)*, **Skills**, **Archived sessions** |
| **Workbench** | **Engine download source**, **Storage and projects**, **Code editor** |

![Settings panel with grouped navigation](assets/images/settings-providers.png)

## Storage layout

Hub separates movable data from your platform user/authentication directory:

| Purpose | Default location | Notes |
| --- | --- | --- |
| **Data root** | `~/.axmolhub` *(new installs)* | Holds installed engines, chat sessions, plans, durable global & workspace memory (`ai/memory/` — never written into user workspaces), skills (`ai/skills/`), and logs. Existing installs keep their previous default path. |
| **User & auth directory** | Windows: `%LocalAppData%\AxmolHub`<br>macOS: `~/Library/Application Support/AxmolHub`<br>Linux: `~/.local/share/AxmolHub` | Fixed per platform and independent of the data root. Stores settings, provider/engine/project configurations, and secure credentials. |

When you change the data directory in Settings, Hub does **not** delete original data; global credentials, providers, and engine/project configurations are preserved.

## Network, web search, and privacy { #network-privacy }

- **No telemetry** — Hub collects no telemetry; logs remain on your machine.
- **Expected outbound connections**:
  - Configured AI providers (for sign-in, model lists, and requests).
  - Engine and toolchain download sources you selected (and metadata).
  - When refreshing a custom provider's model list, Hub periodically fetches a public default model list from `axmol.dev` without sending your credentials or configuration.
  - Web search and page fetch when enabled.
- **Local web search provider** — select **Auto (failover)** (**Tavily → Exa → TinyFish → Parallel**) or a single provider, and optionally save a personal API key in secure storage. Keyless mode works out of the box when supported.
- **Page fetch** — toggled separately via **Let the assistant read web pages**. Restricted to public `https://` URLs, capped at a **5 MiB** response body (up to **20,000** extracted characters and **3** redirects), with scripts and styles stripped before text extraction.
- **Require approval for network access** — off by default. When enabled, outbound network tool calls require explicit approval in every approval mode (including Auto and Full), except fetches matching your editable **Trusted network domain allowlist**.

## Logs

Hub writes session logs to `logs/hub-*.log` inside the data root.

- Click **Open logs** in Hub to open the log folder or inspect recent entries.
- When reporting an issue, redact personal paths, device serials, API keys, and tokens before sharing logs.

## Updates and uninstalling

Manage updates under **Settings → Software update**:

- **Update channel** — choose **Stable** or **Preview** (includes pre-releases).
- **Auto-download updates** — enabled by default. Hub downloads updates in the background, but **restarting to apply an update is always a manual action** from **Settings → Software update** or the status bar.
- **Manual check** — use **Check for updates** in the bottom menu.
- **Uninstalling** — removes the application binaries while preserving your data root, credentials, and project files.
