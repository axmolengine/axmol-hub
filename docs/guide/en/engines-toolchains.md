# Engines & toolchains

Axmol Hub manages multiple Axmol engine installations side by side and delegates toolchain setup and builds to each engine's own CLI.

## Installing engines

![Axmol engine management](assets/images/engine-management.png)

Open the **Engines** page to browse available versions under three tabs:

- **Official releases** — stable and LTS releases recommended for production projects.
- **Pre-releases** — preview builds such as beta releases.
- **Archive** — older releases kept for maintaining existing projects.

Use the **Source** selector (also configurable in **Settings → Engine download source**) to choose where engine packages are downloaded from:

- **GitHub (official)** — default official release assets.
- **AtomGit (mirror)** — mirror option for faster downloads where GitHub is slow or unreliable.
- **Custom** — your own HTTPS organization base URL.

This download source affects **engine installation packages only**. It does not change the engine's internal dependency mirror configuration.

## Importing a local engine

If you already have an Axmol checkout on disk, click **Import engine** on the **Engines** page and select the engine root directory. Hub registers it alongside downloaded engines without moving your files.

## Independent installs and version locking

- Each engine version installs into its own directory inside Hub's data storage.
- Every project keeps the exact engine version it was created with, so upgrading or installing a newer engine never silently changes an existing project.
- To uninstall an engine that is still referenced by projects, remove those projects from Hub's **Projects** list first. Removing a project from the list keeps your project files on disk.

## Preparing toolchains

![Development toolchain verification](assets/images/toolchain-verify.png)

Open the **Toolchains** page:

1. Select a **Detection target** (for example, desktop, Android, or WebAssembly).
2. Review which required components are detected and which are missing.
3. Run engine setup from Hub to install missing components, and optionally enable the **Android** or **Wasm** cross-compilation toolchains.

Hub invokes the engine's CLI with `-hub`, so it **does not** modify your global `PATH`, `AX_ROOT`, or Git configuration.

## Platform prerequisites

=== "Windows"

    - **PowerShell 7** is required before running engine setup. If it is missing, Hub prompts you to install it first.
    - Running engine setup on Windows may update the current user's PowerShell execution policy and request administrator elevation when installing tools.
    - **Prebuilt engine libraries** are supported for Windows build targets only. To use them, build engine libraries on the **Engines** page for the matching target and configuration (`Debug` or `Release`), then enable prebuilt libraries in your project settings.

=== "macOS"

    - Install **Xcode** and its command-line tools for macOS, iOS, and tvOS builds.
    - Android and WebAssembly toolchains can be prepared through engine setup.

=== "Linux"

    - Build tools must match your host CPU architecture (`x64` builds `linux-x64`; `arm64` builds `linux-arm64` on Axmol v3+). Linux cross-compilation across architectures is not supported.
    - Android and WebAssembly toolchains can be prepared through engine setup.
