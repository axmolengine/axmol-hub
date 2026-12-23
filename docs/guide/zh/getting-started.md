# 快速入门

本页介绍如何安装 Axmol Hub、完成首次设置并运行第一个项目。

## 安装 Axmol Hub { #install-axmol-hub }

前往 [axmol.dev](https://axmol.dev/zh/hub/) 或 [GitHub Releases](https://github.com/axmolengine/axmol-hub/releases) 下载对应平台的安装包。

=== "Windows"

    运行 `axmol-hub-<version>-win-<arch>.exe`（提供 `x64` 和 `arm64` 版本）。

    - 安装包已自带 .NET 运行时，无需单独安装。
    - 引擎和开发工具链会在你需要时按需下载。
    - 未签名或测试构建可能会触发 Windows SmartScreen 提示。

=== "macOS"

    打开 `axmol-hub-<version>-osx-<arch>.dmg`（Apple 芯片 `arm64` 或 Intel `x64`），将 **Axmol Hub.app** 拖入 **Applications（应用程序）**。

    自 `v0.39.7` 起，官方发布包已使用 Apple Developer ID 证书（`Simdsoft Limited`）签名并通过 Apple 公证。

    !!! note "仅限本地或未签名构建"
        如果 Gatekeeper 拦截了本地构建或未公证的测试包，请先移除隔离属性：

        ```sh
        # 打开未公证镜像之前
        sudo xattr -r -d com.apple.quarantine ~/Downloads/axmol-hub-*-osx-*.dmg

        # 或拖入 Applications 后仍被拦截
        sudo xattr -r -d com.apple.quarantine "/Applications/Axmol Hub.app"
        ```

=== "Linux"

    下载 `axmol-hub-linux-<arch>.AppImage`（`x64` 或 `arm64`），赋予执行权限后运行：

    ```sh
    chmod +x axmol-hub-linux-x64.AppImage
    ./axmol-hub-linux-x64.AppImage
    ```

    AppImage 文件名不含版本号，方便更新后继续沿用同一路径运行。发布包同时提供 `.sha256` 校验文件；若附带分离式 GPG 签名（`*.AppImage.asc`），可使用以下命令校验：

    ```sh
    gpg --verify axmol-hub-linux-x64.AppImage.asc axmol-hub-linux-x64.AppImage
    ```

## 首次设置

1. **侧栏视图**：通过侧栏视图切换器在三种布局间切换：**工作台**（仅项目、引擎、工具链）、**工作台+**（默认，额外包含 AI 助手）和**通用 AI**（仅显示 AI 助手）。
2. 点击侧边栏齿轮按钮或左下角菜单打开**设置**：
   - **设置 → 外观**：选择 **简体中文** 或 **English**，主题可选**跟随系统**、**浅色**或**深色**。
   - **设置 → 存储与项目**：确认 **Hub 数据目录**（全新安装默认 `~/.axmolhub`）与**默认项目目录**。凭据和登记信息始终放在各平台固定的用户目录中，详见[设置与数据](settings.md#storage-layout)。
   - **设置 → 模型提供商** *（可选）*：如需使用 AI 助手，从内置预设添加（如 OrcaRouter、OpenAI、Anthropic、OpenRouter、Google Gemini、DeepSeek、GitHub Copilot 或 Ollama），或添加自定义端点并选择其 **API 协议**，然后登录或填入 API 密钥。

## 安装引擎与准备工具链

1. 打开**引擎**页。
2. 安装官方正式版引擎（或导入本地已有的 Axmol 源码目录）。如需加速下载，可切换下载源（**GitHub 官方**、**AtomGit 镜像**或**自定义**）。
3. 打开**工具链**页，选择要检测的目标平台并校验组件。
4. 在 Hub 内执行引擎环境准备（setup）。Hub 会调用引擎自带的 CLI 完成准备，不会修改全局 `PATH`、`AX_ROOT` 或 Git 配置。

Windows 的 PowerShell 7 要求、macOS 的 Xcode 等平台前置条件见[引擎与工具链](engines-toolchains.md)。

## 创建并运行第一个项目

![新建项目](assets/images/proj-new.png)

1. 打开**项目**页，点击**新建项目**（或点击**添加已有项目**登记现有目录）。
2. 填写项目名称、保存位置，选择已安装的引擎版本，以及 **C++** 或 **C++ + Lua** 模板。
   - 项目创建后会始终锁定当时的引擎版本。
3. 选择目标平台（例如当前桌面平台）和构建配置（**Debug** 或 **Release**）。
4. 点击**构建**，完成后点击**运行**。构建与运行输出会显示在应用内日志视图中，点击编译诊断中的文件路径可直接打开对应文件。

关于移动端、WebAssembly 与发行签名的说明，请继续阅读[构建与发布](build-release.md)。
