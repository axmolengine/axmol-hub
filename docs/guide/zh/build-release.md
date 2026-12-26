# 构建与发布

可用的构建目标取决于你当前使用的操作系统、CPU 架构以及项目锁定的 Axmol 引擎主版本。

## 宿主与目标平台矩阵

| 宿主系统 | 支持的目标平台 | 说明 |
| --- | --- | --- |
| **Windows** | 桌面：`windows-x64`、`windows-arm64` *（v3+）*、`uwp-x64`<br>Android：`android-arm64`、`android-armv7`、`android-x64`<br>WebAssembly：`wasm32`、`wasm64` *（v3+）* | `x64` 宿主可交叉编译 `windows-arm64`，但本地运行需要 `arm64` 宿主。UWP / Xbox 支持有限。 |
| **macOS** | 桌面：`macos-arm64`、`macos-x64`<br>Apple 移动：`ios-arm64`、`ios-simulator-arm64`、`ios-simulator-x64`、`tvos-arm64`、`tvos-simulator-arm64`、`tvos-simulator-x64`<br>Android：`android-arm64`、`android-armv7`、`android-x64`<br>WebAssembly：`wasm32`、`wasm64` *（v3+）* | Apple 目标需要 Xcode；签名和真机部署需要相应平台工具与证书。 |
| **Linux** | 桌面：`linux-x64` *（x64 宿主）*、`linux-arm64` *（arm64 宿主，v3+）*<br>Android：`android-arm64`、`android-armv7`、`android-x64`<br>WebAssembly：`wasm32`、`wasm64` *（v3+）* | Linux 桌面目标不支持跨架构交叉编译。 |

标注 *（v3+）* 的目标需要 Axmol 3 及以上版本的引擎。

## Debug、Release 与高级参数

- 构建前在目标选择器旁切换 **Debug** 或 **Release**。
- 切换目标平台会重置构建状态，因为不同目标的输出彼此独立。
- 需要额外 CMake / CLI 参数时，可在项目设置中启用高级构建参数。
- 构建与运行日志在应用内显示，点击日志中识别到的文件路径即可直接打开。

## Android 真机运行

在连接的 Android 设备上运行 APK：

1. 在设备上开启 **USB 调试** 并通过 USB 连接电脑。
2. 在设备弹窗中允许 Hub 的调试授权。
3. 在 Hub 中明确选择要运行的设备序列号后再启动。

## Android 发行签名

在项目页打开 **Android 发行设置**，或在构建窗口选择 **Android** 和 **Release** 后继续。

![Android 发行设置](assets/images/android-release.png)

1. 设置正式**应用包名（Application ID）**、**版本代码（versionCode，每次商店更新递增）**和**版本名称（versionName）**。
2. 选择已有 **JKS** / **PKCS12** 密钥库，或点击**新建密钥库**创建 RSA 2048 位 JKS（默认有效期 10000 天；不会覆盖已有文件）。
3. 输入**密钥别名**、**密钥库密码**和**私钥密码**（留空时与密钥库密码相同），点击**验证并保存**。
4. 构建 **Release**，生成签名的 `app-release.apk` 和 `app-release.aab`。发行输出与 Debug 隔离。

### 凭据与配置存放

- 非密码配置保存在项目的 `.axmol-hub.android-release.json` 中，已由 Git 忽略。
- 密码仅在当前会话内存中保留，重启 Hub 后需要重新输入；不会写入项目配置、Gradle 文件或命令行参数。

!!! warning "单独备份密钥库与密码"
    请将密钥库与密码单独妥善备份：后续更新已发布应用必须使用相应的签名密钥。

### Release 校验

- Release 原生代码使用优化构建，APK 会关闭 `debuggable`。
- Hub 会核对 APK 包名/版本、APK/AAB 证书 SHA-256、资源、签名与 16 KB 对齐后才记录构建成功。
- AAB 签名会经过规范化处理，并检查打包与流式安装兼容性。更换发行配置或密钥库后必须重新构建。

### CLI 签名

Hub CLI 复用同一份 `.axmol-hub.android-release.json`，并从以下环境变量读取本次签名密码：

- `HUB_ANDROID_STORE_PASSWORD`
- `HUB_ANDROID_KEY_PASSWORD`

请勿将密码写入已提交的脚本或直接作为命令行参数传入。

### 商店分发

- **Google Play**：使用上传密钥签署 **AAB**，并在 Play Console 中配置 Play App Signing。
- **自行分发**：直接分发签名的 **APK**。

商店签名规范可参考 [Android 官方应用签名说明](https://developer.android.com/studio/publish/app-signing)。

## WebAssembly 与 Apple 平台

- **WebAssembly**：`wasm32` 支持 Axmol v2 与 v3，`wasm64` 需要 Axmol v3+。构建前请先在**工具链**页准备 Wasm 工具链。
- **iOS / tvOS**：需在安装了 Xcode 的 macOS 上构建和运行。模拟器可直接运行；真机部署与 App Store 发布需在 Xcode 中配置签名证书和描述文件。
