# Getting started

This page walks through installing Axmol Hub, completing initial setup, and running your first build.

## Install Axmol Hub

Download the installer for your platform from [axmol.dev](https://axmol.dev/hub/) or [GitHub Releases](https://github.com/axmolengine/axmol-hub/releases).

=== "Windows"

    Run `axmol-hub-<version>-win-<arch>.exe` (available for `x64` and `arm64`).

    - The installer bundles the .NET runtime, so you do not need to install .NET separately.
    - Engines and development toolchains are downloaded later only when you need them.
    - Unsigned or test builds may trigger a Windows SmartScreen prompt.

=== "macOS"

    Open `axmol-hub-<version>-osx-<arch>.dmg` (Apple silicon `arm64` or Intel `x64`) and drag **Axmol Hub.app** into **Applications**.

    Official releases since `v0.39.7` are signed with an Apple Developer ID certificate (`Simdsoft Limited`) and notarized by Apple.

    !!! note "Local or unsigned builds only"
        If Gatekeeper blocks a local or unsigned test build, remove the quarantine attribute before opening it:

        ```sh
        # Before opening an unsigned disk image
        sudo xattr -r -d com.apple.quarantine ~/Downloads/axmol-hub-*-osx-*.dmg

        # Or after copying an unsigned app to Applications
        sudo xattr -r -d com.apple.quarantine "/Applications/Axmol Hub.app"
        ```

=== "Linux"

    Download `axmol-hub-linux-<arch>.AppImage` (`x64` or `arm64`), make it executable, and launch it:

    ```sh
    chmod +x axmol-hub-linux-x64.AppImage
    ./axmol-hub-linux-x64.AppImage
    ```

    The AppImage filename has no version segment so you can keep launching the same path after updates. Releases include `.sha256` checksums; when a detached GPG signature (`*.AppImage.asc`) is published alongside it, verify it with:

    ```sh
    gpg --verify axmol-hub-linux-x64.AppImage.asc axmol-hub-linux-x64.AppImage
    ```

## First-run setup

1. **Sidebar view** — use the **sidebar view switcher** to choose **Workbench** (Projects, Engines, Toolchains), **Workbench+** (default — adds the AI assistant), or **General AI** (AI assistant only).
2. Open **Settings** from the sidebar gear button or the bottom menu:
   - **Settings → Appearance** — choose **English** or **简体中文**, and select **Follow system**, **Light**, or **Dark** theme.
   - **Settings → Storage and projects** — confirm **Hub data directory** (new installs default to `~/.axmolhub`) and **Default project directory**. Credentials and registrations stay in your platform user directory; see [Settings & data](settings.md#storage-layout).
   - **Settings → Model providers** *(optional)* — to use the AI assistant, pick a built-in preset (such as OrcaRouter, OpenAI, Anthropic, OpenRouter, Google Gemini, DeepSeek, GitHub Copilot, or Ollama) or add a custom endpoint and choose its **Wire API**, then sign in or paste an API key.

## Install an engine and prepare tools

1. Open the **Engines** page.
2. Install an official release (or import an existing local Axmol checkout). Choose a download source (**GitHub**, **AtomGit mirror**, or **Custom**) if needed.
3. Open the **Toolchains** page, select your detection target, and verify components.
4. Run engine setup from Hub to install missing engine tools. Hub delegates setup to the engine's CLI without modifying your global `PATH`, `AX_ROOT`, or Git configuration.

See [Engines & toolchains](engines-toolchains.md) for platform prerequisites such as PowerShell 7 on Windows and Xcode on macOS.

## Create and run your first project

![Create a new project](assets/images/proj-new.png)

1. Open the **Projects** page and click **New project** (or **Add existing project** to register an existing project directory).
2. Enter a project name, pick a location, select an installed engine version, and choose **C++** or **C++ + Lua**.
   - Each project stays locked to the engine version it was created with.
3. Select a target platform (for example, your current desktop target) and a build configuration (**Debug** or **Release**).
4. Click **Build**, then **Run**. Build and run output appears in the in-app log view; click any file path in a compiler diagnostic to open it.

For mobile, WebAssembly, and release signing details, continue to [Build & release](build-release.md).
