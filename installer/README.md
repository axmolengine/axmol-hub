# 安装包

更新链路与跨平台载荷由 [Velopack](https://velopack.io) 的 `vpk` 打包器生成：Windows 由 `vpk --noInst` 生成更新包并签名载荷（打包后移除未使用的 `Portable.zip`），再由固定版本 NSIS 3.13 直接将已签名的 Velopack 布局打成单个 `.exe` 安装向导（支持首次安装自选目录）；macOS 由 `vpk --noInst` 出更新包并打包 `.dmg`；Linux 出 `.AppImage`。本地 Windows 打包默认输出 `AxmolHub.exe`；发布流水线使用带版本和 RID 的文件名，见下。

## 前置：准备固定版本的打包工具

`vpk`（全平台）与 NSIS 3.13 工具包（仅 Windows）都不装到 PATH、也不复用系统已装工具，而是按 `installer/packaging-manifest.json` 锁定的版本与 SHA-256 装进工作区：

```powershell
dotnet run --project tests/AxmolHub.Checks -- cache/packaging-tools --prepare-packaging
```

该命令先校验 `vpk` `.nupkg` 的 SHA-256 并从本地源安装到 `cache/packaging-tools/vpk/`；在 Windows 上同时校验 `cache/packaging-tools/cache/nsis-3.13-bundle.zip`（可通过 `--nsis-archive <路径>`、`HUB_NSIS_ARCHIVE`，或在 CI 中配置受控的 `HUB_NSIS_ARCHIVE_URL` / `vars.NSIS_ARCHIVE_URL` 提供，均走同一 SHA-256 校验，不解析 SourceForge 倒计时页）并解压到 `cache/packaging-tools/nsis/`。

## 构建与验收

```powershell
./installer/Build.ps1
./installer/Test.ps1 -Isolated
```

输出到 `artifacts/releases/win-x64/`：

| 文件 | 用途 |
| --- | --- |
| `AxmolHub.exe` | 本地打包的 NSIS 安装器（**自定义名**，支持首次安装选目录），含 SHA-256；CI 发布时改为 `axmol-hub-<version>-<runtime>.exe` |
| `dev.axmol.hubapp-<version>-<runtime>-full.nupkg` / `-delta.nupkg` | 自更新载荷（打包器产出名；上传时改名为 `axmol-hub-…`，见下） |
| `releases.<runtime>.json` | 更新索引，自动更新的唯一入口 |
| `assets.<channel>.json` / `RELEASES-<channel>` | vpk 内部用（`vpk upload` 的清单 / Squirrel 迁移），不上传 |

**文件名的两套规则**（都由 `vpk` 派生）：

- 安装包：名字规则只写在 `installer/AssetNames.ps1` 一处 —— `Build.ps1` 用它改名，`Publish.ps1` 与 `Publish-All.ps1` 按同一个名字找回文件，规则各拼一遍就是"改了一处、发布 job 在另一处红"。Windows 本地 `Build.ps1` 默认把 `vpk` 产出的 `{packId}{-channel}-Setup.exe` 改名为 `AxmolHub.exe`，发布时改为 `axmol-hub-<version>-<runtime>.exe`；macOS 一律 `axmol-hub-<version>-<runtime>.pkg`。**Linux 不带版本段**，恒为 `axmol-hub-linux-x64.AppImage`：AppImage 不是装完即弃的安装器，而是用户留下并反复运行的那个文件，名字一变每次发布都得重发链接、书签和脚本。版本仍可从标题栏（`Axmol Hub v0.8.3`）、桌面入口的 `X-AppImage-Version` 与随包 `.sha256` 三处任一确认。
- 更新载荷：`vpk` 产出 `{packId}-<version>{-channel}-{full|delta}.nupkg`，`Publish-All.ps1` 上传时把它改名为与既有 release 命名一致的 `axmol-hub-<version>-<runtime>-{full|delta}.nupkg`，**并同步改写 feed 里的 `FileName`** —— 否则客户端按 feed 找不到包。公开资产前缀由 `assetPrefix` 固定，因此修改安装身份不会改变安装包或更新载荷的既有名称。
- Windows 包内主程序固定为 `current\AxmolHub.exe`（与程序集同名；2026-10-08 之前叫 `AxmolHub.App.exe`，旧名只留在 MuiCache 的清理名单里）；Velopack 稳定启动器为 `Axmol Hub.exe`，位于安装根目录 `%LocalAppData%\dev.axmol.hubapp\`，桌面与开始菜单快捷方式均为 `Axmol Hub.lnk`。这三样都由 vpk 按 `--packTitle`（`Axmol Hub`）原生生成 —— 安装器 exe 的 ProductName / FileDescription 同样取自 `--packTitle` —— 安装后不再改名。用户下载的 Setup 本地名为 `AxmolHub.exe`，位于安装目录之外。

其中 `{-channel}` 段：`vpk` **只在 Windows 且 channel 恰为平台默认值 `win` 时省略**，其余一律带 `-<channel>`（macOS 出 `-osx-…`、Linux 出 `-linux-…`）。本项目 channel = **完整 RID**（`win-x64` / `osx-arm64` / `osx-x64` / `linux-x64`，见 `Build.ps1`），因 `win-x64 ≠ win`，**四个平台（含 Windows）的 nupkg 都带 `-<rid>-` 段**。feed 名同理 = `releases.<rid>.json`。

版本号只有**一个来源**：仓库根的 `Directory.Build.props`（五个项目共用）。`Build.ps1` 读它，不再有散落的手工副本。

`Build.ps1` 按 RID 参数化（`-Runtime win-x64|linux-x64|osx-arm64|osx-x64`），脚本本身不区分平台，**没有平台守卫**：四个平台都在各自原生 runner 上出包（Windows `Setup.exe` / macOS `.pkg` / Linux `.AppImage`）。P6 之后 App 是跨平台实现（Avalonia / `net8.0`），Core、Cli 与 App 都能为每个宿主构建；**签名 / 公证尚未接入**，因此产物目前都是未签名状态。

## Linux Wayland helper

Linux 原生 runner 构建前安装 `gcc pkg-config libglib2.0-dev libpipewire-0.3-dev libspa-0.2-dev`。
`dotnet build/publish` 自动构建并携带 `axmolhub-portal-helper`，仅动态链接系统 GIO/PipeWire；
不打包 PipeWire、SPA 插件或 Portal 服务。Windows/macOS 输出不带 helper；Linux 发布要求原生 Linux runner。
运行时需要桌面提供 RemoteDesktop、ScreenCast WINDOW 源及 PipeWire，缺少能力时明确拒绝，不回退到全局注入。
详细授权边界和待验收项见 `docs/computer-use.md`。

## 官网安装链接

Hub 注册 `axmolhub:` 自定义 URI Scheme。官网可用以下链接请求安装清单中**精确匹配**的 Axmol 版本：

```text
axmolhub://install?version=2.11.5&source=atomgit
```

`version` 必须是 Hub 当前引擎目录中可安装的版本；`source` 必须是 `github`、`atomgit` 或 `custom`。`custom` 使用用户已在 Hub 设置中配置的 HTTPS 下载源，官网链接不能传入下载 URL。来源仅对此次安装生效，不会覆盖 Hub 的默认下载源。安装仍使用引擎清单里的文件摘要校验；未配置的自定义源、无效链接或不可用版本会明确报错，不会静默改装其他版本。

Windows 安装时为当前用户注册协议，应用启动时刷新，卸载时移除；每次安装或更新后也会尝试从当前用户的 MuiCache 中清理当前 Axmol Hub 安装目录对应的缓存值，不影响其他路径，且不需要管理员权限。Linux 在 Hub 首次启动时写入当前用户的 desktop handler；macOS 安装包将 `axmolhub` 写入 Hub app bundle 的 `CFBundleURLTypes`。官网应同时保留各平台 Hub 安装包的回退链接：用户尚未安装 Hub、浏览器拒绝唤起或唤起超时时，提示其安装/打开 Hub 后重试。网站需把版本和来源作为 URL 参数编码，且不要在链接中加入自定义镜像地址。

`Test.ps1 -Isolated` 用一次性 `packId`、程序名与安装目录打包两个相邻版本（`x` 与 `x+1`），验证：

1. 静默安装到含中文与空格的路径
2. 安装载荷完整（自包含 Hub、清单、许可文件都在 `current\` 下）
3. 装好的自包含版能无头启动
4. **跨版本升级后用户设置与数据仍在**
5. 卸载移除应用载荷、开始菜单快捷方式、卸载注册项与 `axmolhub:` 协议注册，**但保留用户数据**

结果写在 `artifacts/install-checks/<本次>/result.json`。不带 `-Isolated` 时要求机器上没有既有的 Hub 安装。

## 用户数据放在安装目录之外

这不是风格问题，是 Velopack 的硬约束：**更新会整体替换安装目录下的 `current\`，卸载会删除整个安装目录**。所以设置与数据根都在每用户目录下：

| 内容 | 位置 |
| --- | --- |
| 安装目录（Velopack 管理） | `%LocalAppData%\dev.axmol.hubapp\` |
| 设置、引擎/项目登记、提供商与鉴权文件 | `%LocalAppData%\AxmolHub\` |
| 新安装默认业务数据根 | `%USERPROFILE%\.axmolhub\`（旧安装保留原业务数据位置；鉴权独立迁移） |

引擎与工具链是 GB 级的，因此放 `LocalApplicationData` 而不是漫游 `AppData`。`--data-root` 与 `--preferences` 仍可覆盖，验收测试正是靠它们把数据指到工作区内。

`packId`（`dev.axmol.hubapp`）是安装与更新身份，必须跨版本保持不变，Velopack 才会将后续安装识别为现有应用的更新；公开下载资产前缀则由独立的 `assetPrefix`（`axmol-hub`）控制。设置与鉴权文件目录仍为 `%LocalAppData%\AxmolHub\`；新安装的业务数据默认在 `%USERPROFILE%\.axmolhub\`，旧安装的业务数据不迁移，鉴权一次性复制到固定用户目录，原文件不删除。两者均独立于 Velopack 会整体替换或删除的安装目录。

这次将已发布应用身份从 `Axmol.Hub` 切换为 `dev.axmol.hubapp`，Velopack 会把它视为另一个应用，旧安装不会被原位升级；安装前建议先从 Windows“已安装的应用”中卸载旧版。卸载旧版不会删除 `%LocalAppData%\AxmolHub\` 用户数据。此后必须保持 `dev.axmol.hubapp` 不变；`assetPrefix=axmol-hub` 继续保证公开下载资产名不变。

## Windows 安装目录与更新策略

- **首次安装可选目录，升级沿用原目录。** 首次安装默认 `%LocalAppData%\dev.axmol.hubapp`，无需管理员权限，可在向导中选择当前用户可写的专用目录（点击浏览选择父目录如 `D:\Apps` 时自动补全 `\Axmol Hub`）。检测到已有安装时读取 `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\dev.axmol.hubapp` 的 `InstallLocation` 原位升级，跳过目录页，不支持跨目录迁移。
- **目录安全校验（交互与静默一致）。** 因为卸载仍由 `Update.exe --uninstall` 负责并会清理整个安装目录，NSIS 在安装前会拒绝盘符根目录、网络路径、符号链接/目录联接、系统及用户根目录、Hub 用户数据目录（`%LocalAppData%\AxmolHub`、`%USERPROFILE%\.axmolhub` 及其父目录）、无写入权限目录以及非空的非 Hub 目录。静默安装继续兼容 `-s` / `--silent`、`-t` / `--installto` 以及原生 `/S` / `/D=`。
- **桌面与开始菜单快捷方式均创建**（`Axmol Hub.lnk`，指向 `current\AxmolHub.exe`，与 Velopack 1.3 约定一致），卸载与后续应用内更新均由 `Update.exe` 托管。全新 NSIS 安装后首次应用内更新会下载 full 包写入 `packages\`，从第二次更新起恢复使用 delta 增量包（与 macOS `.dmg` 一致）。
- **安装语言随系统区域自动选择**（英文 / 简体中文）；应用内界面语言仍由应用设置决定（冷启动默认 `en-US`，见 `HubTexts.DefaultLanguage`）。安装向导的最终用户许可协议以 `installer/eula/eula-*.md` 为唯一源文件，Windows 打包时由纯 PowerShell 脚本 `installer/Build-Eula.ps1` 自动生成临时 RTF 并经 `/DEULA_DIR` 嵌入 NSIS。
- **没有 MSVC/工具链相关行为变化**：安装包仍然只含自包含 Hub、清单与许可文件，不捆绑引擎、工具链、Debug CRT 或用户设置。

## 发布到 GitHub Release

发布分两个 workflow，语义与 axslcc 的 `build` + `dist` 一致：

1. **`build.yml`** —— `on: push`（master）+ `pull_request` + `workflow_dispatch`。单层平台 job 结构：
   - `preflight`（`Preflight`）：解析提交标题与手动触发参数（`publish`、`version`）并跑发布元数据单测，校验目标版本号与 `Directory.Build.props` 一致，输出 `should_package` / `should_publish` / `is_prerelease`。需要打包时上传轻量 `release-meta` artifact（`version` / `isPrerelease` / `publish`），供 `Dist` 直接读取打包时实际用的版本与预发布标记。
   - `linux` / `osx-arm64` / `windows`：在 GitHub 托管 runner 上验证代码正确性（编译、宿主判定、CLI JSON 契约、下载契约），**任何提交都跑**；**当提交标题为 `ver: x.y.z`、`ver: x.y.z-beta`、`ver: x.y.z (Preview)` 或手动触发时**，在同一 runner 上继续 `Publish.ps1 -Stage Build` 并以 `compression-level: 0` 上传产物（普通提交跳过打包）。`osx-x64` 与启用签名后的 `win-signed`（`[self-hosted, simdsoft-win11]`）仅在发版或手动触发时运行。Windows x64 的 `Test.ps1 -Isolated` 默认不跑（包括自动发版）；需要时，在 **Actions → Build → Run workflow** 勾选 `Run Windows x64 install, upgrade, and uninstall acceptance`。勾选后，验收失败会使该次 Build 失败。
2. **`dist.yml`** —— `on: workflow_run`（监听 build 完成）+ `workflow_dispatch`。`workflow_run` 触发时以完整 Git 历史检出该次构建提交，读取 `release-meta` artifact：没有它或 `publish=false` 就跳过（覆盖普通提交与未勾选 `publish` 的手动 `Build`）；手动触发（无输入）时取当前提交最近一次带平台产物的成功 `Build` run，用它的 `release-meta` 重发。`0.y.z`、带 `-beta` 等预发布后缀、或 `(Preview)` 标记的 release 会在 GitHub 标记为 Pre-release。`(Preview)` 仅为发布标记，不进入产品版本、tag 或产物名。从最近一个可达 tag 到本次提交生成英文逐提交发布日志（每条只取提交标题即信息首行，正文不进日志；**`ver:` 开头且只改 `Directory.Build.props` 的提交不进日志**，夹带其他文件时仍保留并警告；区间内全是纯版本提交时给出英文“无用户可见变更”说明，不回填版本提交），再下载三平台产物，用 `Publish-All.ps1` 合并上传到一个 release。tag 明确创建在本次构建 SHA 上；重跑已有 release 时会刷新同一份发布日志及 Pre-release 状态。

日常发版：只把版本号修改写进 `Directory.Build.props`，提交标题写 `ver: x.y.z`（如 `ver: 0.19.0`），push 到 master。预览版可使用 `ver: x.y.z (Preview)`；`0.y.z` 或 `-beta` 版本也自动作为预发布版。没有上述版本标记的普通提交只验证、不打包、不发布。旧的 `Version ...`、`misc: Version ...` 和 `release: ...` 格式不再触发发版。启用 `WINDOWS_SIGNED_RELEASES=true` 后，Windows 产物通过 `simdsoft-win11` 上的 `xstools.exe` 自动签名，`Dist` 仍自动校验六平台产物并发布。

手动发版是一键的：**Actions → Build → Run workflow**，勾选 **Publish a GitHub Release after packaging succeeds**（`publish`），`version` 可以留空（默认用 `Directory.Build.props` 的 `Version`；填 `1.2.0` / `v1.2.0` / `1.2.0 (Preview)` 均可，填写 ` (Preview)` 会同时将构建与 Release 标为 Pre-release；格式不对或与 `Directory.Build.props` 不一致时在 preflight 阶段即失败）。六平台打包成功后由 `workflow_run` 自动触发 `Dist` 合并发布；不勾选 `publish` 时手动跑 Build 只打包不发布（仍写入 `release-meta`）。若当前提交已有成功的打包 Build run，也可直接跑 **Actions → Dist → Run workflow**（无输入）用那次产物重发，版本与 Pre-release 标记都以那次打包的 `release-meta` 为准。

Hub 的默认提交摘要前缀为 `feat:, fix:, docs:, misc:, ver:`；原先的默认四项配置会自动升级，已保存的自定义前缀保持不变。在工作区菜单中打开「Git 更改」，先暂存要提交的内容，再输入标题并提交。手动输入的标题不受前缀限制，只要求单行、不超过 120 字符。提交不会修改 `Directory.Build.props` 或自动推送；需要发布到当前分支的上游时，选择「推送」或「提交并推送」。

安装版在设置页的「软件更新」中可选择 Stable（默认）或 Preview；Preview 会纳入 GitHub Pre-release。预发布构建始终使用 Preview 更新流，并在左侧 `Axmol Hub` 标题旁显示主题自适应的黄色 `Preview` 标记。

六个 RID 的产物装进**同一个 tag 的同一个 release**：

| 平台 | runner | 安装器 | 主程序参数 |
| --- | --- | --- | --- |
| Windows x64 / arm64 | `windows-latest` / `windows-11-arm`；启用 `WINDOWS_SIGNED_RELEASES=true` 后由自托管 `[self-hosted, simdsoft-win11]` 单 job 完成构建、签名与验签 | `axmol-hub-<v>-win-{x64,arm64}.exe` | `--mainExe` |
| macOS arm64 / x64 | `macos-15`（按 RID 发布） | `axmol-hub-<v>-osx-{arm64,x64}.pkg` | `--mainExe` |
| Linux x64 / arm64 | `ubuntu-24.04` / `ubuntu-24.04-arm` | `axmol-hub-linux-{x64,arm64}.AppImage`（**不带版本段**，理由见上） | `--mainExe` |

Linux 那一行有两个只有把 AppImage 解开才看得见的细节（`unsquashfs` 在这份文件上找不到 superblock，因为它是 runtime + squashfs 拼接；用 `./xxx.AppImage --appimage-extract`）。其一，`--icon` 给的那张 PNG 被 vpk 一次写成三份：AppDir 根的 `dev.axmol.hubapp.png`、`.DirIcon`、以及 `usr/share/icons/hicolor/scalable/apps/dev.axmol.hubapp.png` —— 所以 `--icon` 的尺寸直接决定这三处的观感，1254 原图在这里毫无收益。其二，生成的 `dev.axmol.hubapp.desktop` 里 `Exec=` 取 `--mainExe`，而 `Icon=` 与 `StartupWMClass=` 都取 **packId**（`dev.axmol.hubapp`），与窗口真实的 WM_CLASS（`axmol-hub`，见 `Services/LinuxDesktopIdentity`）不是一个字符串；Velopack 的运行时库在 Linux 上既不装菜单也不铺图标（`src/lib-csharp` 只有 locator，shell 链接那套是 Windows 专属），所以**桌面匹配不能指望 AppDir 里这份** —— 生效的是 App 每次启动自己写的 `~/.local/share/applications/axmol-hub.desktop`。副作用：若宿主装了 AppImageLauncher 一类集成工具，它会把 AppDir 那份也注册进去，"显示应用"里于是出现两个 Axmol Hub 图块，只有 `StartupWMClass` 对得上的那个会跟着窗口高亮。

单平台调试仍可用 `Publish.ps1`：

```powershell
./installer/Publish.ps1 -Stage Build -Runtime win-x64     # 拉上一版 + 打包（产出 delta）
./installer/Publish.ps1 -Stage Upload -Runtime win-x64
```

多平台合并上传由 `Publish-All.ps1`（由 `dist.yml` 调用）承担，需要 `GH_TOKEN`（CI 里是 `GITHUB_TOKEN`）。

**`releases.<channel>.json` 必须先裁剪再上传。** `GithubSource` 会把最近 10 个 release 各自的 feed 合并，然后到**该 feed 所属的 release** 里按文件名找 nupkg。`vpk download` 会把上一版的条目带进新 feed，但上一版的 nupkg 在旧 release 里 —— 不裁剪，更新检查会直接抛错。裁剪规则是只留 `Version == 当前版本` 的条目。一个 tag 下每个平台一个 channel（= 完整 RID），feed 名 `releases.<rid>.json`（`releases.win-x64.json` / `releases.osx-arm64.json` / `releases.osx-x64.json` / `releases.linux-x64.json`）天然唯一、无需额外后缀；nupkg 名也带 `-<rid>-` 段并与 feed 引用保持同步。

**tag 必须与 `Directory.Build.props` 的版本一致**（`v0.2.1` ↔ `0.2.1`）。feed、nupkg 名、安装包名都带版本号，而 release 页是按 tag 组织的，两者漂移会静默地让更新对不上。

上传后会回读资产清单核对文件名、大小和上传状态。签名流程在 draft 阶段核对，通过后才公开；差分是否实际被客户端使用仍须按下节验收。

**保留策略尚未实现。** `gh release upload` 只控制这一次传什么，历史 release 的资产不会自己消失。每版三平台合计远超单平台 190 MB，仓库存储软限制 1 GB，很快会需要「删旧 release 资产」的步骤。

## 增量包

`Publish.ps1 -Stage Build` 从空输出目录开始（重试可用 `-OutputDir` 指定新目录）。预发布构建给 `vpk download github` 加 `--pre`，允许选择 Pre-release 基包；稳定版只看正式发布。基包由 `vpk` 对照 feed 校验摘要，脚本再检查包 ID、RID、channel 和版本。只有没有可用的上一版时才允许只生成 full；下载失败、摘要校验失败或已有基包却未生成 delta 都会停止打包。

macOS 验收：先确认新 release 有该 RID 的 full、delta，且 `releases.<rid>.json` 中两者均指向同一 release 的真实资产。从 `.pkg` 全新安装通常没有本地 full 基包，第一次应用内更新可能全量下载。先完成一次应用内升级，再从有基包的安装升级到下一版；在 Velopack 日志确认请求了 `-delta.nupkg`、没有回退到 full，并重启确认版本与用户数据。

## Windows USB Token 自动化签名发布（`xstools.exe` + `simdsoft-win11`）

Windows 代码签名与验签统一使用 [xstools.exe](../docs/xstools.md)（不依赖 `signtool.exe`）。在 GitHub 仓库变量 `WINDOWS_SIGNED_RELEASES=true` 启用后，`build.yml` 在 `[self-hosted, simdsoft-win11]` 上通过单个 `win-signed` job（显示名 `Windows (signed)`）顺序完成 `win-x64` 与 `win-arm64` 构建、打包、签名与验签，再由 `dist.yml` 跨平台校验并自动发布：

1. `simdsoft-win11` 预装 `.NET 10 SDK`（不依赖 Visual Studio）、`PowerShell 7 (pwsh)`、`Git`、USB Token 驱动，并将 `xstools.exe` 放在 `PATH`（如 `System32`）；GitHub Actions Runner 需 ≥ `2.327.1`。固定版 `vpk` 与 `NSIS` 通过 `HUB_PACKAGING_TOOLS_DIR` 持久缓存在 `${{ runner.tool_cache }}/axmol-hub/packaging-tools`（首次运行自动落盘，后续凭 `.hub-install.json` 校验直接复用，工具版本或 SHA-256 变更时自动更新）。
2. `win-signed` 顺序对 `win-x64`、`win-arm64` 执行 `Publish.ps1 -Stage Build`：`vpk pack` 通过 `--signTemplate` + `--signParallel 1` + `--signExclude` 原生签名每架构 6 个内部 PE（`AxmolHub.exe`、`AxmolHub.dll`、`AxmolHub.Core.dll`、`AxmolHub.Agent.dll`、`Axmol Hub_ExecutionStub.exe`、`Squirrel.exe`，跳过第三方与裁剪后的 .NET BCL DLL）并产出 `full.nupkg` / `delta.nupkg` / `releases.<rid>.json`；NSIS 编译外层安装包后由 `xstools.exe -sign` 签名、写 `.sha256`，并立即以 `Get-AuthenticodeSignature` + `xstools.exe -verify` 校验全部 7 个文件后以 `compression-level: 0` 上传 `win-x64` 与 `win-arm64`。
3. `dist.yml` 按精确 `run_id` 下载六个平台产物；启用 `WINDOWS_SIGNED_RELEASES=true` 时，在 `ubuntu-24.04` 上通过 .NET `PEReader`/`SignedCms` 再次校验 Windows 安装包与 `full.nupkg` 内 6 个文件均包含嵌入式 Authenticode 签名、时间戳（及可选证书指纹匹配），全部通过后以 draft → 上传回读校验 → 公开的顺序原子发布。

### GitHub 变量配置（可配在 `axmolengine` 组织级或仓库级）

| 类型 | 名称 | 是否必填 | 说明 |
| --- | --- | --- | --- |
| Variable（仓库开关） | `WINDOWS_SIGNED_RELEASES` | 切换时设 `true` | 未设置或非 `true` 时（含 fork），走 GitHub 托管无签名构建 |
| Variable | `WIN_SIGN_CONTAINER` | 容器模式必填 | `certutil -user -store My` 中的私钥容器名（如 `p11#...`） |
| Variable | `WIN_SIGN_THUMBPRINT` | 推荐（指纹模式必填） | 40 位证书 SHA-1 指纹；容器模式下用于双端验签核对，单独配置时切为 `/sha1` 签名 |

固定约定：`xstools.exe` 直接从 `PATH` 解析，CSP 固定为 `eToken Base Cryptographic Provider`，RFC 3161 时间戳服务器固定为 `http://timestamp.digicert.com`。

安全策略：GitHub **不存储任何 USB Token PIN**。每次发版前需人工在 `simdsoft-win11` 上确认 Token 已插入并手动解锁（如 `xstools.exe -unlock`）以复用会话缓存。`win-signed` 设单并发锁、`timeout-minutes: 90`、`compression-level: 0` 且不对失败的 `xstools.exe -sign` 自动重试，避免误触发锁卡或超时中断上传。

### 切换演练

**干跑验收**：配置好上述变量并设 `WINDOWS_SIGNED_RELEASES=true` 后，在非 `ver:` 提交上手动触发 **Actions → Build → Run workflow**。确认 `win-signed` 绿灯、`dist.yml` 因非版本提交跳过发布，下载产物核对数字签名与时间戳并在真机覆盖安装旧无签名版确认升级正常，再推下一条 `ver:` 提交自动正式发版。

## Linux GPG 签名发布

Linux 发布产物（`axmol-hub-linux-x64.AppImage` / `axmol-hub-linux-arm64.AppImage`）支持生成分离式 ASCII-armored GPG 签名（`*.AppImage.asc`），在 `build.yml` 的 `linux` job 中随包生成并立即验签，随 Release 一并上传；`dist.yml` 会自动带上并校验。

1. **生成专用发布密钥**（写入 `/tmp/axmol-hub-gpg`，不触碰本机 `~/.gnupg` 或仓库）：

```powershell
pwsh installer/New-LinuxSigningKey.ps1
```

默认生成 Ed25519 签名专用密钥（可选 `-KeyType rsa4096`），输出私钥 `.sec.asc`、Base64 私钥 `.sec.asc.b64`、公钥 `.pub.asc` 和吊销证书 `.rev.asc`。将私钥与吊销证书离线备份后删除 `/tmp/axmol-hub-gpg`。

2. **配置 GitHub Repository Secrets**（未配置前 CI 自动跳过签名，不影响 PR 或本地开发构建）：
   - `LINUX_GPG_PRIVATE_KEY_BASE64`：`axmol-hub-linux-signing.sec.asc.b64` 的内容
   - `LINUX_GPG_PASSPHRASE`：私钥口令（通过 stdin 传入 `gpg --passphrase-fd 0`，不进入命令行或 `GITHUB_ENV`）
   - `LINUX_GPG_KEY_ID`（可选）：40 位十六进制指纹

3. **发布公钥并启用强校验**：
   - 将生成的公钥提交到 `installer/axmol-hub-linux-signing.pub.asc` 后，`Publish-All.ps1`（存在 `gpg` 时）在上传前会使用干净临时密钥环二次校验 `linux-x64` / `linux-arm64` 的 `.AppImage.asc`。
   - 验收通过后，可在 GitHub Actions 仓库变量中设置 `LINUX_GPG_SIGNED_RELEASES=true`，此后缺少私钥 Secret 或任一 Linux 架构缺少 `.AppImage.asc` 都会阻止打包或发布。

4. **用户验签**：

```sh
gpg --import axmol-hub-linux-signing.pub.asc
gpg --verify axmol-hub-linux-x64.AppImage.asc axmol-hub-linux-x64.AppImage
```

本地验证签名可使用 `pwsh installer/Test-LinuxPackageSignature.ps1 -PackagePath <AppImage> -PublicKeyPath <pub.asc> -ExpectedFingerprint <FPR>`。

## 其他平台代码签名
- **macOS**：Gatekeeper 只认 Apple 签发的 Developer ID + 公证，`.app` / `.pkg` / `.dmg` 没有免费 OSS 签名通路。macOS 通道接入时只有两条路：Apple Developer Program，或在下载页给出 `xattr -r -d com.apple.quarantine` 的指引。
- **macOS 本地开发**：`Sign-DevBuild.ps1` 用本机已有身份签开发产物，让钥串授权跨构建沿用（背景见 [building-from-source.md](../docs/building-from-source.md#macos-开发构建钥串提示与本地签名)）。
- **Linux**：见上节「Linux GPG 签名发布」；当前 AppImage 通过随包发布的 `.AppImage.asc` 提供来源与完整性校验。

`Build-Hosts.ps1` 发布各宿主的自包含 CLI；`Build-Icon.ps1` 从源 PNG 一次生成 16–256 像素多尺寸 ICO **与 256 / 512 两档单尺寸 PNG**（Linux 用：512 交给 `vpk` 的 `--icon`，256 随载荷走、给窗口图标与图标主题）。修改图标后先重跑这个脚本再构建应用；脚本用 System.Drawing，**只能在 Windows 上跑**。
