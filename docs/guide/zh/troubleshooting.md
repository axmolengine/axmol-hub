# 常见问题与排错

下表汇总了安装、登录、工具链与构建过程中最常见的问题和处理方法。

## 常见问题

| 现象 | 原因与解决办法 |
| --- | --- |
| **登录或点击链接时无法自动打开浏览器** | 复制 Hub 提示的手动链接到浏览器打开。Linux 上请确认 `$BROWSER`、`xdg-open` 或 `gio open` 可用且指向有效的浏览器。 |
| **Linux / 无桌面环境提示安全密钥存储不可用** | 未检测到可用密钥服务时会出现该提示。无密钥模式的本地搜索仍可使用；如需安全保存 API 密钥，请在带密钥环的桌面会话中运行，或检查用户存储目录权限。 |
| **Windows 引擎 setup 提示缺少 PowerShell 7 或请求提权** | 先点击提示安装 **PowerShell 7**，再重新运行引擎 setup。执行过程中可能会修改当前用户的 PowerShell 执行策略，并在安装工具时请求管理员授权。 |
| **工具链校验提示缺少组件** | 在**工具链**页选定目标后执行引擎 setup。macOS 需安装 Xcode 及命令行工具；Windows 桌面目标需安装 Visual Studio 的 C++ 构建工具。 |
| **检测不到 Android 设备或启动失败** | 确认已开启 USB 调试并在手机上允许 Hub 的调试授权，同时在 Hub 中显式选中设备序列号。具体 `adb` 报错可通过**打开日志**查看。 |
| **修改签名配置后 Android Release 构建失败** | 重新打开 **Android 发行设置**，点击**验证并保存**后重新构建 Release，并确认当前会话已重新输入密码。 |
| **macOS 拦截、Windows SmartScreen 或 AppImage 无法运行** | 自 `v0.39.7` 起官方 macOS 包已公证；仅本地或未签名包需移除 `com.apple.quarantine`（见[快速入门](getting-started.md#install-axmol-hub)）。Windows 未签名包可能提示 SmartScreen。Linux 请先 `chmod +x` 赋予 AppImage 执行权限，并按发行版要求准备 FUSE 支持。 |
| **精简 Linux 上中文显示为方框** | Hub 冷启动默认为英文以保证可读。切换为**简体中文**前，请先安装系统 CJK 字体包。 |
| **Windows 创建项目时报路径过长（`MAX_PATH`）** | 模板中的 iOS/tvOS 资源目录层级较深，容易触及 Windows 260 字符限制。请改用更短的项目目录（例如 `C:\dev\axmol`）。 |

## 反馈问题

如果问题不在上表中，请前往 [GitHub Issues](https://github.com/axmolengine/axmol-hub/issues) 提交报告，并尽量提供：

- **Hub 版本**（见**关于**对话框或**设置**）
- **Axmol 引擎版本**（如涉及项目或构建）
- **操作系统与 CPU 架构**（Windows / macOS / Linux，`x64` / `arm64`）
- **目标平台与构建配置**（`Debug` / `Release`）
- **复现步骤**，以及预期行为和实际结果
- **相关日志片段**（来自**打开日志**）

!!! warning "提交前请脱敏"
    粘贴日志或截图前，请隐去个人路径、设备序列号、API 密钥、OAuth 令牌和密钥库密码。
