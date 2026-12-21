# Troubleshooting & feedback

Use this table to resolve common setup, authentication, and build issues.

## Common issues

| Symptom | Cause & fix |
| --- | --- |
| **Browser does not open during sign-in or when clicking links** | Copy and open the manual link shown by Hub in your browser. On Linux, check that `$BROWSER`, `xdg-open`, or `gio open` is available and points to a working browser. |
| **Secure secret storage unavailable (Linux / headless)** | Hub falls back when no desktop secret service is available. Keyless local web search still works; if you need to store API keys securely, run inside a desktop session with a keyring or check permissions on your user storage directory. |
| **Windows engine setup asks for PowerShell 7 or elevation** | Click the prompt to install **PowerShell 7**, then re-run engine setup. Setup may update the current user's PowerShell execution policy and ask for administrator approval to install tools. |
| **Toolchain verification reports missing components** | Select the intended target on the **Toolchains** page and run engine setup from Hub. On macOS, install Xcode and command-line tools; on Windows, ensure Visual Studio C++ build tools are installed for desktop targets. |
| **Android device is missing or launch fails** | Enable USB debugging, accept Hub's authorization prompt on the device, and explicitly choose the device serial in Hub. Check **Open logs** for the exact `adb` error. |
| **Android Release build fails after changing signing config** | Open **Android release settings**, click **Verify and save** again, and run a full Release rebuild. Confirm passwords were entered for the current session. |
| **Gatekeeper, SmartScreen, or AppImage launch issues** | Official macOS releases since `v0.39.7` are notarized; for local/unsigned builds only, remove `com.apple.quarantine` (see [Getting started](getting-started.md#install-axmol-hub)). On Windows, unsigned builds may show SmartScreen. On Linux, run `chmod +x` on the AppImage and ensure FUSE support is installed if required by your distro. |
| **Boxes or missing glyphs on minimal Linux** | Hub starts in English by default so the UI stays readable. Install a CJK font package before switching the interface language to **简体中文**. |
| **Windows path length (`MAX_PATH`) errors creating a project** | Deeply nested iOS/tvOS template assets can exceed Windows' 260-character path limit. Choose a shorter default project directory path (for example `C:\dev\axmol`). |

## Windows installer exit codes { #windows-installer-exit-codes }

The Windows installer (`axmol-hub-<version>-win-<arch>.exe`) supports silent per-user installation (`/S`, `-s`, or `--silent`) and returns the following exit codes:

| Exit code | Meaning | Resolution |
| --- | --- | --- |
| `0` | Installation succeeded. | No action needed. |
| `1` | Installation was canceled by the user. | Re-run the installer when ready. |
| `2` | Architecture mismatch, cross-directory upgrade mismatch, or invalid/unwritable install directory. | Download the installer matching your CPU architecture (`x64` or `arm64`), upgrade in place (or uninstall the existing copy first), and choose an empty, user-writable local folder outside reserved system or Hub data directories. |
| `3` | `AxmolHub.exe` in the target folder is still running and locked. | Close Axmol Hub and run the installer again. |
| `4` | Post-install registration (`--veloapp-install`) could not be started. | Check antivirus exclusions and folder permissions, then re-run the installer. |
| Other non-zero | Post-install registration returned a non-zero exit code. | Check permissions and local logs, then re-run the installer or report the exit code below. |

## Reporting an issue

If the problem is not listed above, [open an issue on GitHub](https://github.com/axmolengine/axmol-hub/issues) and include:

- **Hub version** (shown in **About** or **Settings**)
- **Axmol engine version** (if project- or build-related)
- **Operating system and CPU architecture** (Windows / macOS / Linux, `x64` / `arm64`)
- **Target platform and configuration** (`Debug` / `Release`)
- **Steps to reproduce** and the expected vs. actual behavior
- **Relevant log excerpts** from **Open logs**

!!! warning "Redact private information"
    Before pasting logs or screenshots, remove personal paths, device serials, API keys, OAuth tokens, and keystore passwords.
