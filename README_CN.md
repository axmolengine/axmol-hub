# Axmol Hub

<img src="src/AxmolHub/Assets/hub-icon.png" alt="Axmol Hub 图标" width="96" />

[English](README.md) | [简体中文](README_CN.md) · [AtomGit 镜像](https://atomgit.com/simdsoft/axmol-hub)

Axmol Hub 是一款支持 Windows、Linux 和 macOS 的桌面应用。你可以用内置的通用 AI 编程助手查看和修改代码、执行命令，也可以管理 Axmol 引擎、项目和工具链，构建 C++ 和 Lua 游戏与应用。

[![Powered by OrcaRouter](https://img.shields.io/badge/Powered_by-OrcaRouter-2563eb)](https://www.orcarouter.ai/ref/ref_e3b6a1445aa97ab3c359)
[![微软应用商店](https://img.shields.io/badge/%E5%BE%AE%E8%BD%AF%E5%BA%94%E7%94%A8%E5%95%86%E5%BA%97-Windows-0078d4)](https://apps.microsoft.com/store/detail/XP88J29CRL4W7G)
[![联想应用商店](https://img.shields.io/badge/%E8%81%94%E6%83%B3%E5%BA%94%E7%94%A8%E5%95%86%E5%BA%97-Windows-e2231a)](https://lestore.lenovo.com/detail/L123606)

![项目列表](docs/images/proj-list.png)

![AI 助手计划模式](docs/images/ai-plan.png)

<details>
<summary>更多截图</summary>

### 提问

![AI 助手提问模式](docs/images/ai-ask.png)

### Git 操作

![AI 辅助 Git 操作](docs/images/ai-git-ops.png)

### Git 提交历史

![Git 提交历史](docs/images/git-history.png)

### 多角色群聊

![多角色群聊](docs/images/ai-group-chat.png)

### 提供商池

![设置中的提供商池](docs/images/settings-provider-pool.png)

### 创建项目

![新建项目设置](docs/images/proj-new.png)

### 引擎管理

![Axmol 引擎管理](docs/images/engine-management.png)

### 工具链验证

![开发工具链验证](docs/images/toolchain-verify.png)

### Android 发布

![Android 发布构建](docs/images/android-release.png)

### 内置代码编辑器

![用于手动编辑文件的内置代码编辑器](docs/images/code-editor.png)

</details>

## 核心功能

- **AI 助手** — 可查看工作区、编辑文件和执行命令，不限于 Axmol 项目。支持提问、计划和代理模式、多角色群聊、提供商池自动故障转移，并提供操作审批和工作区保护。
- **引擎与项目** — 下载或导入 Axmol 引擎，创建 C++ 或 C++ + Lua 项目。
- **构建与工具链** — 检查并准备开发工具，再通过 Axmol CLI 构建、运行和部署项目。
- **设置与日志** — 配置模型提供商、语言、目录和编辑器，在应用内查看构建和运行日志。

项目可面向桌面、Android、WebAssembly 和 Apple 移动平台，具体取决于运行 Hub 的操作系统和所用的引擎版本。对 UWP 和 Xbox 的支持有限。签名和部署到设备都需要相应平台的工具。

## 快速开始

前往 [Releases](https://github.com/axmolengine/axmol-hub/releases) 页面下载所需版本，Windows 用户也可直接从[微软应用商店](https://apps.microsoft.com/store/detail/XP88J29CRL4W7G)或[联想应用商店](https://lestore.lenovo.com/detail/L123606)安装。Windows 安装包自带 .NET 运行时，引擎和开发工具按需下载。

1. 在**设置**中选择数据目录、项目目录和语言。如果要使用 AI 助手，请先配置模型提供商。
2. 安装引擎，并在**工具链**页面准备开发工具。
3. 创建 C++ 或 C++ + Lua 项目，选择目标平台和构建配置，然后构建、运行。

部署到 Android 设备前，请先授权设备并指定设备序列号。Release 构建使用项目的[签名密钥](docs/android-release-signing.md)。Hub 不修改全局环境变量或 Git 配置。在 Windows 上，初始化引擎时可能会修改当前用户的 PowerShell 执行策略。安装工具时，系统可能会提示你授予管理员权限。

## 从源码构建

安装 **.NET 10 SDK**，然后在仓库根目录执行：

```sh
dotnet build src/AxmolHub/AxmolHub.csproj -c Release
dotnet run --project src/AxmolHub -- --data-root ./data
```

Hub 使用 C# 和 Avalonia 开发，目标框架为 `net8.0`，也支持更新版本的 .NET 运行时。`--data-root ./data` 会将开发会话数据保存在仓库内，但模型提供商的配置和凭据仍保存在当前用户的存储目录中。环境要求、源码布局、验证步骤和打包方法见[构建指南](docs/building-from-source.md)。

## 文档与反馈

- [使用手册](https://axmol.dev/zh/hub/docs/)
- [CLI JSON 契约](docs/cli-json-contract.md)
- [由 Axmol CLI 管理工具链和构建](docs/adr/0002-toolchain-and-build-delegated-to-engine-cmdline.md)
- [CI 与 SDK / 运行时策略](docs/ci.md)
- [报告问题](https://github.com/axmolengine/axmol-hub/issues) — 请附上 Hub 和引擎版本、操作系统、目标平台、构建配置、复现步骤及相关日志，并隐去含有个人信息的路径、设备序列号和凭据。

## 隐私

Hub 不收集遥测数据，日志只保存在本机。Hub 会向你配置的模型提供商发送请求，用于登录、获取模型列表和调用模型。Hub 也会下载引擎和工具链的元数据，以及你选中的文件。刷新自定义提供商的模型目录时，Hub 会定期从 `axmol.dev` 获取公开的默认模型 ID 清单，不会向官网发送提供商凭据或目录内容。

网页搜索默认开启。Hub 优先使用适用的模型提供商搜索服务；没有可用的提供商搜索服务时，会通过设置中可配置的内置第三方搜索服务进行检索（支持自动轮换及选填个人 API Key）。部分搜索和网页抓取服务可能按请求收费。网页抓取可单独开关，只能访问公开的 HTTPS 地址。响应体大小上限见设置，抓取时会移除脚本和样式。

## 代码签名

自 v0.39.7 开始，官方发布的 macOS 版本已使用 Apple Developer ID 证书（`Simdsoft Limited`）签名并通过 Apple 公证；自 v0.99.0 起改为 `.dmg` 镜像分发，打开后将 `Axmol Hub.app` 拖入 `Applications` 即可安装。Windows 未签名版本可能显示 SmartScreen 提示。Linux AppImage 支持随 `.sha256` 校验文件一并发布分离式 GPG 签名（`*.AppImage.asc`），如当前版本包含 `.asc` 文件，可使用 `gpg --verify axmol-hub-linux-<arch>.AppImage.asc axmol-hub-linux-<arch>.AppImage` 校验。[@halx99](https://github.com/halx99) 负责提交、审阅和批准。

若使用的是本地构建或未公证的 macOS 测试包且被 Gatekeeper 拦截，可先移除隔离属性：

```sh
# 打开未公证的镜像之前
sudo xattr -r -d com.apple.quarantine ~/Downloads/axmol-hub-*-osx-*.dmg

# 或安装后若仍被拦截启动
sudo xattr -r -d com.apple.quarantine "/Applications/Axmol Hub.app"
```

## 许可证

[MIT](LICENSE)。第三方文件和工具保留各自的许可证，详见[第三方声明](THIRD_PARTY_NOTICES.md)。
