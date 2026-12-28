# Build, CMake, and Cross-Platform Axmol CLI

**Default build workflow:** Run `axmol -v` as the only CLI availability check, and confirm the reported version (and revision when pinned) matches the project's locked engine. Select the target using the guidance below, then run `axmol` from the Axmol project with that engine. Always omit `-p` when building for the host platform; specify `-p <target>` only when targeting a different platform. For supported host/target combinations, Axmol's `1k/1kiss.ps1` finds or provisions managed build dependencies as needed, including Android JDK/SDK/NDK and Wasm emsdk. Do not preflight `pwsh`, `emcc`, `cmake`, or `ninja` on PATH or treat their absence as a build blocker for a requested target. `axmol -v` only checks that the CLI runs; it does not validate the target or system prerequisites such as Xcode. If the CLI or build fails, diagnose the specific component named in the error. On non-code compile, link, or environment errors, stop and report the error instead of retrying with lowered `-j` or bypassing `axmol` with raw `cmake --build ... /m:<n> /p:CL_MPCount=<n>`.

Use the project's actual engine checkout, never another installed version. Honor the project's locked target when it is required for verification. Confirm the engine version from `<core>/axmolver.h.in` (`core/` in v2, `axmol/` in v3) and verify which tree `CMakeLists.txt` + `cmake/modules/AXGameEngineSetup.cmake` select: standard templates prefer an embedded `axmol/` directory when present, otherwise the invoking engine/environment (`AX_ROOT`).

Keep checks narrow: read the project's `CMakeLists.txt`, `cmake/modules/AXGameEngineSetup.cmake`, `cmake/modules/AXGameSourceSetup.cmake`, and targeted sections of `cmake/Modules/AXBuildHelpers.cmake` or `CMakeOptions.md`. Use `axmol_api_query` only if build errors implicate engine APIs.

## Choosing a build target

- **macOS general verification:** For Axmol engine or project development, prefer `axmol -p wasm` when the checkout supports Wasm and an existing toolchain record confirms Emscripten is usable. Use existing toolchain status (`toolchain_status`); do not probe `emcc` on PATH. This preference does not override a required validation target.
- **Wasm preview & runtime verification:** After `axmol -p wasm` succeeds, open the built workspace HTML (for example `build_wasm/bin/<target>/<target>.html`) directly with `browser_open` (`serve=true`, or omit `serve` when the sibling `.wasm` sits beside the `.html` — Hub auto-serves it over its built-in loopback HTTP preview server with `application/wasm` MIME, COOP/COEP headers for pthreads/`SharedArrayBuffer`, and `Cache-Control: no-store`). Do **not** launch `emrun` or `python -m http.server` for normal Wasm preview; use `run_command(background=true, ready_port=...)` + `background_process` only when a custom dev server or `emrun`-specific bridge is genuinely required. Then verify with `browser_read` (console + DOM), `browser_act` (canvas `click`/`drag`/`wheel`/`hover`/`press_key`), and `browser_screenshot`.
- **macOS native approval:** If the checkout does not support Wasm, Emscripten is unavailable or its status is unknown, the Wasm build fails, or Wasm cannot verify native behavior such as Metal or AppKit, explain why. Do not automatically fall back to a native build; get the user's explicit approval before running a native build.
- **Native build default:** When a native build is needed and authorized, prefer `axmol -O0`. Use a different configuration if the user or project requires it. On macOS, use a separate CMake build directory and a separate Xcode DerivedData directory; do not reuse or clear the user's regular Xcode build directories or caches. `-O0` selects Debug; it does not isolate caches. If you cannot isolate both directories, leave native verification pending and explain why.

## Core Build Rules (v2 LTS & v3)

1. **PowerShell CLI (never Python)**
   - The `axmol` CLI (`tools/cmdline/axmol.ps1`) is implemented in PowerShell. Do not invoke `axmol` workflows via Python.
   - Common commands (verified against `1k/1kiss.ps1` and `tools/cmdline/`):
     - `axmol new <Name> -l <cpp|lua> -p <pkg>` (optional `-d <parentDir>`)
     - `axmol [-p <osx|win32|winuwp|linux|android|ios|tvos|wasm|wasm64>] [-a <arm64|x64|armv7>] [-sdk simulator] [-O0|-O1|-O2|-O3] [-c|-configOnly] [-forceConfig] [-xc '-DFOO=ON,-DBAR=OFF'] [-d <projectDir>]`
     - `axmol run [-p <platform>] [-a <arch>] [-O0|-O1|-O2|-O3] [-d <projectDir>]`
     - v3 Lua bindings regeneration (from engine root): `./tools/cmdline/axmol genbindings`
   - When developing the engine, build projects under its `tests/` directory as targets from the engine root (e.g., `axmol -O0 -t unit-tests`), not as standalone projects with `-d tests/unit-tests` or by running the CLI from a test subdirectory.
   - **Critical flag traps**:
     - `-c` is short for `-configOnly` (configure CMake without compiling) — **NOT** the build configuration.
     - Build configuration uses `-O<n>` (`-O0`=Debug, `-O1`=MinSizeRel, `-O2`=RelWithDebInfo, `-O3`=Release); omitting `-O` defaults to `RelWithDebInfo`.
     - `-xc` takes **one** single comma-separated string argument (e.g. `-xc '-DAX_ENABLE_VR=ON,-DAX_PREBUILT_DIR=build'`); never pass multiple space-separated tokens after `-xc`.

2. **When `-forceConfig` is mandatory**
   - Adding new C++ source files (when globbed by `AXGameSourceSetup.cmake`) or new custom shaders under `app_shaders_dir` (`Source/shaders` in v2, `Source/Shaders` in v3) requires re-running CMake configure (`-forceConfig` in `axmol`, or explicit `cmake -S . -B <build>`).
   - Incremental `axmol` without reconfigure skips newly added shaders, producing missing `Resources/axslc/custom/...` runtime failures even though C++ compilation succeeds.

3. **Shader build & packaging rules**
   - Trace `app_shaders_dir` in `<engine>/cmake/Modules/AXBuildHelpers.cmake` to confirm directory case (`shaders` vs `Shaders`), shader extension (`.fsh`/`.vsh` in v2 GLSL vs `_fs.hlsl`/`_vs.hlsl` in v3 HLSL), and output resource key (`custom/<name>`).
   - Project source assets live in `Content/` (not `Resources/`); `Resources/` only appears in packaged build outputs (e.g., `.app/Contents/Resources/axslc/custom/...` on macOS).
   - Verify both shader compiler (`axslcc`) exit status and that the compiled output is packaged into the app's resources directory (e.g., `.app/Contents/Resources/axslc/custom/...` on macOS).

4. **CMake options & v3 RHI backends**
   - Read `<engine>/CMakeOptions.md` directly (use `fs_grep` for the specific option) rather than guessing flag names.
   - In v3, RHI backend selection uses `-DAX_RENDER_API=auto|gl|mtl|d3d11|d3d12|vk` (or semicolon-separated multiple backends such as `-DAX_RENDER_API=vk;gl`); `-DAX_CORE_PROFILE=TRUE` strips deprecated APIs for upgrade checks; `-DAX_PREBUILT_DIR=<dir>` links prebuilt engine libraries.

5. **Common cross-platform pitfalls**
   - **Encoding**: Use LF line endings and **no UTF-8 BOM** on `.h`/`.cpp`/`.json` files; BOM breaks Linux GCC precompiled headers (`#pragma once` + `.gch`).
   - **macOS re-signing**: Modifying or rebuilding resources inside an `.app` bundle can invalidate ad-hoc signatures; check codesign output if launch fails after resource changes.
   - **Embedded vs external engine**: Never edit files inside a protected engine installation when fixing a project; confine project fixes to the project's `CMakeLists.txt`, `cmake/modules/`, `Source/`, or `Content/`.

**Verify:** cite exact `file:line` from the project's `CMakeLists.txt` and matched engine's `cmake/Modules/AXBuildHelpers.cmake` / `CMakeOptions.md`. When execution is allowed, run the exact `axmol` command (with `-forceConfig` if files/shaders were added) and confirm both exit code and packaged outputs; report unverified steps explicitly.
