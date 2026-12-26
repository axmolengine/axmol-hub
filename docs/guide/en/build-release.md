# Build & release

Build targets depend on your host operating system, CPU architecture, and the Axmol engine version locked by your project.

## Supported target matrix

| Host OS | Available targets | Notes |
| --- | --- | --- |
| **Windows** | Desktop: `windows-x64`, `windows-arm64` *(v3+)*, `uwp-x64`<br>Android: `android-arm64`, `android-armv7`, `android-x64`<br>WebAssembly: `wasm32`, `wasm64` *(v3+)* | `windows-arm64` can be cross-built on an `x64` host, but running it locally requires an `arm64` host. UWP / Xbox support is limited. |
| **macOS** | Desktop: `macos-arm64`, `macos-x64`<br>Apple mobile: `ios-arm64`, `ios-simulator-arm64`, `ios-simulator-x64`, `tvos-arm64`, `tvos-simulator-arm64`, `tvos-simulator-x64`<br>Android: `android-arm64`, `android-armv7`, `android-x64`<br>WebAssembly: `wasm32`, `wasm64` *(v3+)* | Apple targets require Xcode. Signing and device deployment require platform tools and certificates. |
| **Linux** | Desktop: `linux-x64` *(on x64)*, `linux-arm64` *(on arm64, v3+)*<br>Android: `android-arm64`, `android-armv7`, `android-x64`<br>WebAssembly: `wasm32`, `wasm64` *(v3+)* | Linux desktop targets do not cross-compile across architectures. |

*(v3+)* targets require an Axmol engine with major version 3 or newer.

## Debug, Release, and build arguments

- Choose **Debug** or **Release** beside the target picker before building.
- Switching targets resets the build status because each target writes its own output.
- You can optionally enable advanced build parameters in project settings when you need extra CMake/CLI arguments.
- Build and run logs are shown in-app; click any recognized compiler diagnostic path to open the file.

## Android device deployment

To run an APK on a connected Android device:

1. Enable **USB debugging** on the device and connect it via USB.
2. Approve Hub's debugging authorization prompt on the device screen.
3. Explicitly select the target device serial in Hub before running.

## Android release signing

Open **Android release settings** on your project page (or continue after choosing **Android** and **Release** in the build dialog).

![Android release settings](assets/images/android-release.png)

1. Set the official **Application ID**, **versionCode** (increment for each store update), and **versionName**.
2. Choose an existing **JKS** or **PKCS12** keystore, or click **Create keystore** to generate an RSA 2048-bit JKS (default validity: 10,000 days; existing files are never overwritten).
3. Enter the **Key alias**, **Keystore password**, and **Key password** (leave blank to reuse the keystore password), then click **Verify and save**.
4. Build **Release** to produce signed `app-release.apk` and `app-release.aab` artifacts, kept separate from Debug outputs.

### Credentials and config storage

- Non-password settings are stored per project in `.axmol-hub.android-release.json` (gitignored).
- Passwords stay in memory for the current Hub session only and are re-entered after restart. They are never written to project files, Gradle files, or command-line arguments.

!!! warning "Back up your keystore and passwords"
    Store your keystore and passwords separately in a safe place — future app updates must be signed with the appropriate key.

### Release verification

- Release builds optimize native code and disable `debuggable` on the APK.
- Hub verifies the APK package name/version, APK/AAB certificate SHA-256, resources, signatures, and 16 KB alignment before marking the build successful.
- AAB signing is normalized automatically and checked for package and streaming compatibility. Rebuild after changing signing settings or keystores.

### CLI signing

The Hub CLI reuses `.axmol-hub.android-release.json` and reads passwords from environment variables for the current invocation:

- `HUB_ANDROID_STORE_PASSWORD`
- `HUB_ANDROID_KEY_PASSWORD`

Do not commit passwords into scripts or pass them directly as command-line arguments.

### Store distribution

- **Google Play** — upload the signed **AAB** using an upload key and configure Play App Signing in Play Console.
- **Direct distribution** — distribute the signed **APK**.

See the [official Android app signing documentation](https://developer.android.com/studio/publish/app-signing) for store requirements.

## WebAssembly and Apple platforms

- **WebAssembly** — `wasm32` is available on Axmol v2 and v3; `wasm64` requires Axmol v3+. Install the Wasm toolchain on the **Toolchains** page before building.
- **iOS / tvOS** — build and run on macOS with Xcode installed. Simulators can be run directly; physical device deployment and App Store distribution require Apple signing certificates and provisioning profiles managed through Xcode.
