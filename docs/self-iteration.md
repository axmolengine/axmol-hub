# Host-Supervised Self-Iteration (`--drive`)

In DEBUG builds, Axmol Hub supports a host-supervised verification loop using `--drive <script.json>`.
Because `--drive` bypasses the single-instance broker (`DeepLinkActivationBroker`), a stable host Hub can
build and run an isolated candidate process alongside itself without risking self-bricking or polluting
active conversations.

## Standard Loop

1. **Build an isolated candidate** (on macOS, override the dev bundle path with an **absolute** path so
   MSBuild does not resolve it under `src/AxmolHub/` and `RemoveDir` does not touch a running dev host's `.app`):
   ```sh
   dotnet run --project src/AxmolHub \
     -p:HubMacDevBundleDir="$(pwd)/tmp/self-iter/app/Axmol Hub.app" -- \
     --data-root ./tmp/self-iter/data \
     --isolated-auth \
     --drive ./tmp/self-iter/script.json
   ```
   On Apple Silicon macOS, use `/opt/homebrew/bin/dotnet`.
2. **Inspect structured output** written to `<out>/drive.result.json` (alongside `drive.evidence.txt` and any
   screenshots):
   - `ok`, `exitCode`, `dataRoot`, `shots`, `distinctShots`, `failedStep`, `error`, `crashLogTail`.
   - `crashLogTail` automatically captures the newest `crash-*.log` under `<dataRoot>/logs` created during
     the run (up to 4,000 characters).
3. **Fix and retry** from the host session until `ok` is `true` and screenshots look right.

## AI-Assistant Drive Verbs

In addition to existing UI verbs (`navigate`, `click`, `type`, `wait`, `resize`, `screenshot`, etc.),
`DriveRunner` supports:

- `send`: `{"do":"send","text":"...","mode":"Ask|Plan|Agent"}` — navigates to Assistant, optionally switches
  mode, fills `InputBox`, and clicks `SendButton`.
- `wait-idle`: `{"do":"wait-idle","ms":30000,"stop_on_approval":true}` — waits until `ActiveSessionCount == 0`
  (or a pending approval/plan card appears).
- `assert-text`: `{"do":"assert-text","contains":"...","absent":false}` — checks visible `TextBlock`, `TextBox`,
  and string `ContentControl` text.
- `assert-session`: `{"do":"assert-session","min_messages":2,"max_messages":10,"mode":"Agent","goal_state":"Complete","has_pending_approval":false,"last_reply_contains":"..."}` — asserts active conversation state.
- `dump-state`: `{"do":"dump-state","file":"state.json"}` — writes active session and toast state JSON to `<out>`.

Root-level options: `"out"` (output directory), `"keep_open"` (keep window open on pass), and `"timeout_s"`
(5–600, default 300).
