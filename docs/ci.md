# 持续集成与打包

日期：2026-10-02
关联：`.github/workflows/build.yml`、`.github/workflows/dist.yml`、[installer/README.md](../installer/README.md)

> **后续变更（2026-10-03）**：本文 §2 落地记录里出现的 `module-manifest.json` 已改名 `recipe-manifest.json`、
> `EngineModules` 已改名 `PackagingRecipes`（模块概念整体移除）。历史叙述保留当时命名，不再逐字回改。

---

## 1. 两个 workflow 的分工

| workflow | 触发 | 目的 | 是否阻塞合并 |
| --- | --- | --- | --- |
| `build.yml` | push 到 `master`、PR、手动 | 验证（三平台构建健康度）+ 打包（版本标记提交，或手动触发） | **是** |
| `dist.yml` | build 完成后（`workflow_run`）、手动 | 三平台安装包合并发布到一个 release | 否（发布用） |

分开发的理由：安装包链路要下载固定版 Velopack CLI、发布自包含 App、再做真实安装/升级/卸载验收，属于发布动作；把它塞进每个 PR 会让 CI 变慢、变脆，而且失败信息（打包器、签名之类）与"代码是否可构建"无关。因此打包只在提交标题为 `ver: x.y.z`（也接受 `-beta` 后缀及 `(Preview)` 标记）时自动触发，普通提交只跑验证；手动一键发版则在 `Build` 的 `Run workflow` 里勾选 `publish`（`version` 可留空），打包完成后由 `Dist` 自动发布。

---

## 2. `build.yml` 的 `verify` job：三平台矩阵

矩阵为 `windows-latest` / `macos-latest` / `ubuntu-latest`，每个平台做五件事：

1. **构建 Core + CLI** —— 两者都是 `net8.0`，不含任何 Windows 专属 API（无 `Registry`、无 P/Invoke），全部跨平台差异走 `OperatingSystem.IsWindows()` 运行时分支，因此三平台都应编译通过。
2. **构建 Avalonia 版 GUI**（`src/AxmolHub/`）—— `net8.0`、无 `-windows` 目标框架，三平台同构，**没有 `if` 条件**。
3. **断言宿主检测** —— 见下节。
4. **发布自包含 CLI** 到对应 RID（`win-x64` / `osx-arm64` / `linux-x64`）。
5. **在目标宿主上真的执行一次刚发布的二进制** —— 交叉发布本身不构成证据，能跑才算。

### 已删除的步骤：上传 CLI 产物（2026-10-03）

矩阵里曾多出一步 `Upload CLI host`，把 `artifacts/cli/<rid>` 作为 artifact `cli-<rid>` 上传。现已删除，理由三条：

1. **没有消费方。** 发布链路的 App 产物由 `build.yml` 里的 `installer/Build.ps1` 自己发布，从不读 CI 的 CLI 产物；也没有"人工下载一份三平台 CLI 来用"的用法。
2. **它想证明的事已经由别处证明。** "自包含发布是否可用"由上面第 4、5 步回答（发布成功 + 在目标宿主真的跑起来）。artifact 只是把同一条结论再存一份 —— 下载回来仍然是"CI 当时是绿的"。
3. **不是零成本。** 三平台各上传一份几十 MB 的自包含产物，长期占 artifact 配额，过期前一直挂在 Actions 页面上。

注意删掉的只是上传：**第 4、5 步都保留**，交叉发布的产物仍要在目标宿主上执行一次才算通过。

Windows 额外做两件事：

1. 构建 WPF 版 `AxmolHub.App` 与 `AxmolHub.Checks`（只做编译验证，不启动 GUI —— 原无头截图步骤已去掉，理由见 §2.2）。这两个项目仍是 `net8.0-windows`，**P6 删除 WPF 版时这一步随之消失**。
2. 跑一次 `AxmolHub.Checks --check-cli-json`（见 §2.6）—— 这是**第一件真正进 CI 的行为断言**，因为它不需要引擎与工具链。

### 2.1 行为断言：宿主检测 + CLI JSON 契约

`Core` 里最早按操作系统分叉的逻辑是 `BuildTargets.Host`（密钥存储后端现在也按 OS 分叉，见 §2.7），而它直接决定 GUI 会告诉用户"哪些目标能在本机构建"。断言方式是跑 `AxmolHub.Cli targets`，然后检查每个目标的 `current=` 值：

| 宿主 | 必须为 `current=True` | 必须为 `current=False` |
| --- | --- | --- |
| Windows | `windows-x64`、`uwp-x64`、`android-*`、`wasm32` | `linux-x64`、`macos-*`、`ios-*` |
| macOS | `macos-arm64`、`macos-x64`、`ios-*`、`tvos-*`、`android-*`、`wasm32` | `windows-x64`、`uwp-x64`、`linux-x64` |
| Linux | `linux-x64`、`android-*`、`wasm32` | `windows-x64`、`uwp-x64`、`macos-*`、`ios-*` |

这套断言不依赖工具链、不依赖引擎源码、不依赖网络，是最早能**在三平台都**跑起来的行为检查，因此放在必跑路径上。（另两件行为断言：§2.6 的 CLI JSON 契约同样不依赖引擎，但受 `AxmolHub.Checks` 的 TFM 限制只能跑在 Windows；§2.7 的密钥存储则反过来拆成两件——契约断言进 Windows 的 Checks，三平台真机跑 App 的无头自检。）

> **实现细节**：`--json` 信封内部的换行现在是 LF（`CliContract.Encode` 过 `TextEol.ToLf`，三平台字节一致），但 `Console.WriteLine` 那一行的**结尾**仍是宿主换行符，human 模式（`targets`/`help`）更是不经 `Encode`。所以管道里的 `tr -d '\r'` 继续保留，`grep -E '...current=True$'` 才不会因行尾残留的 `\r` 匹配失败。这一条已在本机用 Git Bash 正反两向实测（错误宿主断言返回 1、正确宿主返回 0）。

### 2.2 GUI 只有一条线：Avalonia 走全矩阵

P2–P6 期间仓库里曾**同时存在两个 GUI 项目**，CI 里也对应两步（Avalonia 三平台无条件、WPF 仅 Windows 带 `if`）。**P6 删掉 WPF 版后只剩一步，那个 `if` 随之消失**——这正是"每推进一步删一个 `if`"的终态，而不是靠手改条件来达成：

```yaml
# 三平台，无条件；这是唯一的 GUI 构建步骤
- name: Build Avalonia app
  run: dotnet build src/AxmolHub/AxmolHub.csproj -c ${{ env.CONFIGURATION }}
```

`AxmolHub` 是 `net8.0`、不带 `-windows`，三平台同构。注意它是**纯编译**：Avalonia 的三个平台后端（`Avalonia.Win32` / `Avalonia.X11` / `Avalonia.Native`）都是被 `Avalonia.Desktop` 无条件拉进来的托管包，所以一次 `dotnet build` 就已覆盖三平台的编译面。**"能显示窗口"仍未被 CI 验证** —— 那需要 `xvfb-run`（Linux）之类的显示环境；在 CI 从未真实跑过之前不引入这类易红步骤。

仍带 `if: matrix.host == 'windows'` 的只有 **`AxmolHub.Checks`**（`net8.0-windows`，含 Core 里 Windows 特有的断言）与 `--check-cli-json`，两者都不涉及 GUI。

### 2.7 密钥存储：一件三平台真跑，一件只在 Windows 断

鉴权是按平台分叉的产品行为（`SecretStoreFactory` 决定 DPAPI / 密钥环 / 本机加密文件 / macOS 无档），而两处既有设施都覆盖不全：`AxmolHub.Checks` 是 `net8.0-windows`（Linux 分支跑不到），`--verify-shell` 要显示器（§2.2 已明确否决 xvfb）。所以拆成两件互补：

| 步骤 | 宿主 | 断什么 |
| --- | --- | --- |
| `Verify secret store on this host`<br>（`AxmolHub --check-secrets`） | 三平台 | **生产入口** `SecretStoreFactory.Create()`：写入 → 读回 → 篡改一字节必须读不出 → `credentials.json` 不含密钥 →（文件档）数据密钥 0600 且位置由 `HUB_SECRET_KEY_FILE` 决定 → Linux 上 `$BROWSER` 以 exec 方式被调用。末行输出 `backend=` 加档名（dpapi / encryptedfile / secret-service / none 四值之一），Linux job 额外钉住 `encryptedfile`；macOS 把"本平台暂无后端"当 PASS 分支，矩阵不为一个有意延后的项变红 |
| `Verify secret store contract`<br>（`--check-secret-store`） | Windows | 纯函数与注入式假传输：blob 的 AAD 绑定（provider id 改名即失效）、版本字节、**外来 DPAPI blob 的识别**、路径净化（`../../evil`、`/etc/passwd` 出不了 `ai/secrets`）、`ResolvePath` 优先级、后端选择表（含 macOS 无档）、OAuth `ReadCallback` 的 state 先于 code、`$BROWSER` 参数表 |
| `Verify macOS notification contract`<br>（`AxmolHub --check-macos-notifications`） | macOS | **生产入口**的 Objective-C 互操作：`_NSConcreteGlobalBlock` 可解析、按偏移 16 取到的 invoke 真的调用到、`UNUserNotificationCenter` delegate 的两个方法注册为 `v@:@@@?`、`willPresent` 交回 `List\|Banner`（24）、`UNNotificationDefaultActionIdentifier` 可解析、通知标识符只接受 32 位会话 id。不请求授权、不画通知；裸 dll 没有 bundle 身份时打印 `bundle=none bundled=no` 与 `SKIP`，ABI 断言仍照跑 |

`--check-secrets` 在 `Program.Main` 里**早于 Avalonia 启动**就返回（与 Velopack 回调同一条规矩），所以它既不需要 X11 也不开任何窗口——这正是它能进 Linux 矩阵而 `--verify-shell` 不能的原因。它只写临时目录，并把 `HUB_SECRET_KEY_FILE` 指进那个临时目录，因此不会碰用户的 data root 与 `~/.config`。`--check-macos-notifications` 走同一条无头路径：不请求授权、不写任何文件，只在进程里建 block 和 delegate 并读回呈现选项。

本机实测（2026-10-07）：Windows `backend=dpapi` 8 条 PASS；WSL2 Ubuntu-24.04 用框架依赖的 `linux-x64` 产物跑 `backend=encryptedfile` 12 条 PASS（含 0600 与浏览器启动两条只能在真 Unix 上断的）。GUI 侧另有 5 条中文断言，并已做过反向对照（让 DPAPI 也显示后端行 → 相关断言立刻 FAIL）。

> **仍未被覆盖的部分**：freedesktop 密钥环档需要一台真能提供 `org.freedesktop.secrets` 的桌面。GitHub runner 与本机 WSL2 都没有（`NameHasOwner` 实测 False），所以 A 档落地时只能靠假传输断言加一次 GNOME 手测；判定条件与手测清单见 [ADR-0003 §6](adr/0003-linux-secret-store.md)。

#### 无头 GUI 截图步骤已移除（2026-10-02）

原步骤在 Windows 上用 `--smoke` 启动 `AxmolHub.App.exe`（当时的产物名，现为 `AxmolHub.exe`），产出 `smoke.png` 并断言"退出码为 0 且 PNG 大于 8KB"，再把截图作为 artifact 上传。现已整段删除，理由三条：

1. **服务对象已消失。** 它验证的是 WPF 版 App，而这个项目已被 Avalonia 版整体取代并删除；macOS/Linux 上又根本跑不了，等于为一个死掉的平台独占项目长期维护一条独占步骤。
2. **它给出的绿灯容易被误读。** 断言只覆盖"进程能启动并退出 0"，而首帧的触发时机一变就可能截到空白窗口却照样通过（详见 [avalonia-migration-plan.md §3.5](avalonia-migration-plan.md)）。证据强度低于它看起来的样子。
3. **真正需要它的是安装验收，不是常规验证。** `installer/Test.ps1` 用 `--smoke` 验证安装后的自包含产物能否启动，可在维护者本机运行，也可由手动 Build 按需启用。

**`--smoke` 模式本身没有被删除**，Avalonia 版已按 §3.5 重做（`ContentRendered` 在 Avalonia 不存在，改挂 `Opened` + `DispatcherPriority.Loaded`），并补了一道"帧非空白"的断言。**是否把它加回三平台矩阵仍未决定** —— 需要常驻 headless harness，属待办。

一并交代随 WPF 删除的三个无人值守模式：`--smoke-run` / `--smoke-build` 由 `--verify-ops` 完整接管（后者真的执行操作、有断言、出报告）；`--smoke-all` 里"逐页截图"那一半改由 `--smoke-pages` 承担（四页 × 中英双语 = 8 张，并额外核对"不同内容的张数"，防止导航或切语言静默失效），"截构建进度 / 模块 / Android 发布三个对话框"那一半依赖真实设备与签名配置，无人值守下拿不到稳定画面，**不再复刻**。

### 2.3 为什么没有加 `.sln`

仓库没有解决方案文件，`dotnet build` 一次只能接一个 csproj。加一个 `.sln` 能让本地"一条命令构建全部"，但会让 CI 变差：`dotnet build Hub.sln` 在 macOS/Linux 上遇到 `net8.0-windows` 的 `AxmolHub.Checks` 会直接失败，反而失去按平台裁剪的能力。所以 CI 里保持逐项目显式构建，与 `installer/*.ps1` 现有风格一致。

（P6 删掉 WPF 后 GUI 项目本身已不再有平台限制，但 `AxmolHub.Checks` 仍是 `net8.0-windows`，所以这条结论不变。）

### 2.4 SDK 版本

CI 固定 `10.0.x`（`build.yml` 的 `DOTNET_SDK_VERSION`，`setup-dotnet` 解析到的补丁编译器 ≥ 4.14，能跑 Avalonia 生成器）。开发机**推荐**装 .NET 10 SDK（README 已说明：`net8.0` 目标框架下 Avalonia 12.2.0 的源生成器是按编译器 4.14 编译的，SDK 8 只有够新的补丁才满足，而 Ubuntu `apt install dotnet-sdk-8.0` 拿到的 8.0.1xx 只有编译器 4.8、源生成器不产出、报 `CS0103`；.NET 10 一定满足）。开发机装的是更高版本（例如只有 SDK 10）这本身是额外信号：能同时通过 10 与更高补丁说明没有依赖某个 SDK 补丁才有的行为。

**运行时地板是另一件事，而且已经声明。** `net8.0` 目标加上默认可滚前策略（`Minor`，不跨主版本）合起来是硬锁 8.0 运行时 —— 只有更高运行时的机器根本起不来（Ubuntu 26.04 起源里已无 `dotnet-runtime-8.0`；只装 `Microsoft.DotNet.SDK.10` 的 Windows 开发机同病）。`Directory.Build.props` 的 `RollForward=Major` 把它改成"地板 8.0"：装了 8.0 就按 8.0 跑，没装才退到最低的更高主版本。**CI runner 自带 8.0，所以 verify 矩阵实际跑的仍是 8.0 那条分支**；换成 `LatestMajor` 就会把它悄悄换成 10.0，这就是选 `Major` 的原因。`build.yml` 里另有一条 grep `"rollForward": "Major"` 的断言：它只防"属性被改名或挪走导致地板无声消失"，**证不了**真的能滚前 —— 后者只能在缺少 8.0 的机器上跑（2026-10-15 于 Ubuntu 26.04.1 实测，见 `docs/building-from-source.md` 的 Ubuntu 一节）。

### 2.5 action 版本策略

所有官方 action 取**浮动主版本标签**（`actions/checkout@v7`、`actions/setup-dotnet@v6`、`actions/cache@v6`、`actions/upload-artifact@v7`），不钉到补丁版本：安全修复与运行时不升级是拿不到补丁的，钉死反而会攒出一次大跨度升级。

需要注意的约束是**运行时**：这几个主版本都跑在 Node.js 24 上，要求 **Actions Runner ≥ 2.327.1**。GitHub 托管 runner 满足；若将来迁到自托管 runner，必须先升级 runner。历史上 Node.js 20 的 action 已于 2026-06 被强制移除 —— 这正是"浮动主版本 + 定期跟进"优于"长期钉死"的原因。

仓库**尚未配置 Dependabot**，action 与 NuGet 的版本更新目前靠人工检查。

### 2.6 CLI `--json` 契约进 CI（2026-10-02 新增）

```yaml
- name: Verify CLI JSON contract
  if: matrix.host == 'windows'
  shell: bash
  run: |
    dotnet run --project tests/AxmolHub.Checks -c ${{ env.CONFIGURATION }} -- \
      artifacts/checks --check-cli-json src/AxmolHub.Cli/bin/Release/net8.0/AxmolHub.Cli.dll
```

`--json` 是 Hub 对外契约的一部分（[cli-json-contract.md](cli-json-contract.md)），而它**唯一的失败模式**是"stdout 不再是恰好一份 JSON 文档"。这一条编译期测不到，纯形状断言（序列化后检查字段名）同样测不到——**开发过程中真的漏过一次**：`help` 分支忘了判 `asJson`，于是 stdout 变成"help 文本 + 信封"，任何严格解析器都会当场失败，而当时所有形状断言都是绿的。

因此这个模式的判据是**整段 stdout 必须能被 `JsonDocument.Parse` 吃下**，多一个字符都不行；解析失败时把 stdout 原文倒出来再失败。共 34 条断言，覆盖：

| 覆盖点 | 为什么值得断言 |
| --- | --- |
| `targets --json` 的信封（schema / command / ok / exitCode / data） | 契约的基线形状 |
| `--json targets` 与 `targets --json` **逐字节相同** | `--json` 声明为全局标志，位置无关必须成立 |
| 递归断言**没有任何 PascalCase 成员** | 命名策略一旦退回 `System.Text.Json` 的默认值，契约会静默地与文档分叉 |
| `help --json` 只出信封 | 就是上面那次真错的回归 |
| 不带 `--json` 时人读文本原样不动 | 防止 JSON 反向污染人读模式 |
| 失败仍然出 JSON（`ok:false` + `error.type/message`，无 `data`） | 契约的核心目的：消费方永远不必解析 stderr |
| `verify` 在组件缺失时 `ok:false` + `exitCode:2` 但 `data` 仍在 | 刻意的例外——"组件缺失"是数据不是异常 |
| 未知动词的失败信封 | 参数错误与运行时错误走同一条失败路径 |

**为什么只能放 Windows**：`AxmolHub.Checks` 是 `net8.0-windows`（它带一批 Windows 专属断言，例如 PowerShell 子进程与 vswhere 检测，见 §3）。**不是因为这个契约只在 Windows 成立** —— CLI 本身三平台都发布，契约三平台一致。想让它在三平台都跑，得把契约断言拆成一个主机无关的独立项目；在那之前，一个 Windows 上的绿灯好过零个。

**它是怎么被验证的**：本机实测 **34/34 通过**，并做了一次**负向对照** —— 故意把 `help` 的 `!asJson` 守卫去掉、重编译，检查确实在 `help --json writes exactly one parseable JSON document` 上失败并打印了 stdout 原文；恢复守卫后重跑回到 34/34。没有这一步，"34 条全绿"完全可能只是 34 条永不失败的断言。

**前置**：只需 `Build CLI` 那一步（三平台都跑）。`--check-cli-json` 自带 `return`，在触碰任何引擎/工具链逻辑之前就退出，所以在干净 runner 上可跑。它是**端到端**的：真的起 CLI 子进程、只看 stdout，不引用任何内存里的产品类型。

---

## 3. 为什么完整的行为检查**没有**进 CI

先划清范围，避免读成"什么都没进"：**34 条 CLI JSON 契约断言已经在 CI 里跑**（§2.6），因为它们不需要引擎与工具链。下面说的"没进 CI"指的是**剩下的 105 条** —— 也就是 `tests/AxmolHub.Checks` 的主流程。

`tests/AxmolHub.Checks` 不是单元测试套件，而是**维护者验收工具**，它需要：

- 一个已经准备好的 data root（引擎已安装、工具链已就位）；
- 真实的 Axmol 2.11.5 完整源码；
- 引擎树内的工具链（由引擎自己的 `setup.ps1` 装进 `<engine>/tools/external`）；
- 若干子模式（`--prepare-release-check`、`--check-release-receipt`、`--check-android-verification`、`--prepare-packaging` 等）彼此有先后依赖，要按顺序跑。

直接运行 `setup.ps1` 会写用户级 PATH / AX_ROOT；Hub 则传 `-hub`，只在 setup 进程设置 AX_ROOT / PATH，不写入用户环境或 shell profile。Windows 上 setup 仍可能持久化修改当前用户的 PowerShell 执行策略并请求提权。工具链下载是 GB 级，因此把它塞进托管 CI，只会得到一条长期红着的必跑项，或者一堆 `continue-on-error` —— 两种都会让 CI 失去意义。

**结论**：105 项主流程检查继续按 `README` 的方式在维护者机器上跑；CI 承担的是"三平台构建与跨平台行为"这一层，两者互补而非替代。真要把它接进 CI，前置条件是**把主机无关的断言从这套验收工具里分出来**，而不是想办法让 MSVC 装进 runner —— **§2.6 的 `--check-cli-json` 就是这条路走通的第一步**：它不是"让 CI 跑整套"，而是"把不依赖引擎的那一段切出来，做成自带 `return` 的独立模式"。同一个手法可以继续用于其余任何一段主机无关的断言。

`AxmolHub.Checks` 项目本身是 `net8.0-windows`，因为它带一批 Windows 专属断言（PowerShell 子进程、vswhere 探测 VS）。这也是它当前只能待在 Windows 矩阵里的原因之一。

#### 本机实跑发现的三处环境绑定（2026-10-02）

在此之前这套检查从未在本机跑到底过。实际跑一次后，**9 项前置断言全过**（含"通过真实 `axmol.ps1 new` 创建工程"这条，调用栈明确经过 P1 挪动后的 `src/AxmolHub.Core/Scripts/Invoke-Axmol.ps1`，**证明脚本挪位生效**），但随后的断言撞上三处**与被测代码无关、只与机器/目录有关**的绑定。三条都必须先解开，才谈得上"接 CI"：

1. **`Build PATH excludes D drive tools` 隐含"工作根不在 D 盘"**（**已于同日改写**，见下）。`Checks.exe` 的 `args[0]` 决定 `toolsRoot`，`BuildEnvironment` 把它拼进 `PATH`，于是断言 `!PATH.Any(p => p.StartsWith("D:"))` 在工作根位于 D: 时**必红**。注意 **GitHub 的 Windows runner 工作目录就是 `D:\a\<repo>\<repo>`** —— 这条若原样接进 CI，是一条当场必红的线。<br>改写方式：断言的原意是"**不继承宿主开发环境**"，而"不含 D 盘"只是它的一个代理判断。改为直接表达原意且与机器无关：**子环境 PATH 的每一项都必须能归到「受管工具根」或「操作系统目录」里**，归不进去的就是继承来的。另加一条反退化断言（受管目录确实在起作用），避免 PATH 为空时上一条空过。同一文件里 `wasmEnvironment["PATH"].Contains("D:")` 是同类问题，一并改写。
2. **`Real official CLI creates project and exact version lock` 把版本写死为 `2.11.5`**（**已于同日修正**：改为比对 `engine.Version`，见下）。当时本机唯一的完整引擎树是 **2.11.6**（`core/axmolver.h.in` 的 `AX_VERSION_PATCH = 6`），因此该断言在这台机器上无法通过，与代码改动无关。这也是"单引擎版本绑定"阻塞点的**活样本**：Hub 明明能为 2.11.6 创建工程、`ValidateEngine` 也放行，但 `module-manifest.json` 只有 2.11.5 一个 profile。
3. **经真实 `axmol.ps1 new` 创建工程会撞 MAX_PATH，这决定了检查套件能在哪个目录下跑**。目标路径
   `…\projects <guid>\HelloAxmol\proj.ios_mac\ios\targets\tvos\Images.xcassets\Brand Assets.brandassets\App Icon - App Store.imagestack\Middle.imagestacklayer\Content.imageset\Contents.json`
   实测 **260 字符**，`CopyDirectoryInfoItem` 抛 `DirectoryNotFoundException`。减去 guid(32) 与固定后缀(178)，**工作根的绝对路径必须 ≤ 49 字符**。成因是 Axmol 模板 iOS/tvOS 资产的嵌套深度，不是 Hub 的问题，但它是一条硬约束。

**结论仍不变**：这套检查的价值在"主机无关的断言"那一半。要接 CI，应先做一次"断言分拣"——把上面那类机器绑定断言改成显式注入（工作根、引擎版本从参数来），而不是让它们继续依赖开发机的盘符与目录深度。

#### A1 修复后重跑（同日）

解多引擎版本绑定时顺带修掉了全部三类机器绑定，重跑结果从 **9 项推进到 87 项**（断言总数由 102 增至 105）：

| 改动 | 效果 |
| --- | --- |
| 工程创建与状态持久化两条断言从写死 `"2.11.5"` 改为比对 `engine.Version` | 不再因本地引擎版本不同而失败。它们要测的是"版本锁定语义"，本来就不该钉住某个具体版本号 |
| 两条 PATH 断言（`BuildEnvironment` 与 WASM `CreateEnvironment`）从"不含 D 盘"改为"每一项都归入受管根或系统目录" + 反退化断言 | **在 D: 盘工作根下也通过**（实测 `leaked:` 为空、受管目录 5 条），即不再依赖仓库/工作根在哪块盘上 —— 这正是 CI 上 `D:\a\...` 需要的性质 |
| 新增 2 条配方断言（已声明版本通过 / 未声明版本拒绝） | 把"A1 解的是代码级绑定"这件事本身纳入回归 |
| `tests/AxmolHub.Checks.csproj` 增加 `manifests/*` 的 `Content` 复制 | 行为检查与三个 exe 现在看到**同一份部署布局**；此前 Checks 是唯一不部署清单的可执行项目，而 `PackagingRecipes` 从 `AppContext.BaseDirectory/manifests` 读验证边界 |

**现在停在哪里，以及为什么这是对的。** 修复后最先失败的是 `EngineModules.Plan(engine, ["android","web"])`（`Program.cs:505`），异常为 `No verified module profile for Axmol 2.11.6.` —— 即本地引擎树的版本在 `module-manifest.json` 里**没有 profile**。这是**刻意保留的失败关闭边界**，不是待修的 bug：解 A1 只把"**改代码**"那一半解掉了，为 2.11.6 / v3 建 profile 仍然需要有人真的在那个版本上验证过模块与打包配方。**没有为了让检查跑完而去添加 profile。**

**第 3 条（MAX_PATH）的性质与另两条不同**：它不是断言写法问题，而是 Axmol 模板 iOS/tvOS 资产的真实嵌套深度，只约束"工作根绝对路径要多短"。实测 `D:\dev\simdsoft\axmol-hub\artifacts\checks-d`（44 字符）已可跑通；49 字符时正好触到 260。CI 上 `D:\a\<repo>\<repo>` 很短，不构成问题，因此**不需要改写，只需要记录**。

**仍需注意**：`Check()` 是**失败即抛**，所以上面每一轮数字都是"走到第一个失败为止"，不是"总共只有这些断言失败"。要从"一次暴露一个失败"变成"一次暴露全部"，得改断言收集方式 —— 那是接 CI 之前更值得先做的一步。

---

## 4. 发布（`build.yml` + `dist.yml`）

2026-10-03 起改为两个 workflow，语义对齐 axslcc 的 `build` + `dist`（验证与打包合进 `build.yml`，旧的 `ci.yml` 与 `release-windows.yml` 已删）：

**`build.yml`**（`on: push` master + `pull_request` + `workflow_dispatch`）—— 单层平台 job（借鉴 1kiss 的单层思路，验证与打包复用同一台 runner）：

- `preflight`（`Preflight`）：用 `Resolve-ReleaseMetadata` 解析提交标题（`ver: x.y.z`）与手动触发参数（`publish`、`version`）并跑元数据单测，校验目标版本号与 `Directory.Build.props` 一致（不一致时在 preflight 阶段立即失败），输出 `should_package`、`should_publish` 与 `is_prerelease`（普通提交只验证、不打包）。需要打包时上传一个轻量 `release-meta` artifact（`version` / `isPrerelease` / `publish`），供 `Dist` 读取——打包时实际用了什么，发布就以它为准。
- `linux`（`Linux (x64)` / `Linux (arm64)`）、`osx-arm64`（`macOS (arm64)`）、`windows`（`Windows (x64)` / `Windows (arm64)`）：`needs: preflight`，任何提交都先执行本平台构建与行为校验（§2）；当 `should_package == 'true'` 时，在同一 runner 上继续执行打包与上传，不再重复拉代码、装 SDK 和编项目：
  1. `--prepare-packaging`：按 `installer/packaging-manifest.json` 准备固定版 Velopack CLI 与（Windows）NSIS 3.13 到 `cache/packaging-tools/`（支持经 `HUB_PACKAGING_TOOLS_DIR` 指向持久缓存目录），**不修改 PATH**。
  2. `installer/Publish.ps1 -Stage Build -Runtime <rid>`：`vpk download github` 拉回上一版（供 delta）→ `installer/Build.ps1 -NoClean` 发布自包含 App 并 `vpk pack`，产出安装器 / `.nupkg` / `releases.<channel>.json`，安装包改名为 `axmol-hub-<version>-<runtime>.<ext>` 并写 `.sha256`。版本号读自仓库根的 `Directory.Build.props`，脚本里没有第二份副本。
  3. Windows x64 的 `installer/Test.ps1 -Isolated` 默认跳过，包括自动 `ver:` 发版。需要时在 **Actions → Build → Run workflow** 勾选 `Run Windows x64 install, upgrade, and uninstall acceptance`（`windows_install_acceptance`）。它用一次性身份和相邻版本验证安装、升级、卸载及数据保留；勾选后，验收失败会使该次 Build 失败。
  4. `upload-artifact` 以 `compression-level: 0`（安装包与 `.nupkg` 本身已压缩）上传产物，artifact 名 = 平台目录名（`win-x64` 等），供 dist 的 `Publish-All.ps1` 按目录定位。
- `osx-x64`（`macOS (x64)`）：仅 `should_package == 'true'` 时运行，负责打包 macOS x64（普通提交已由 `osx-arm64` 覆盖 macOS 验证）。
- `win-signed`（`Windows (signed)`）：启用 `WINDOWS_SIGNED_RELEASES=true` 后，GitHub 托管的 `windows` job 仅保留验证与可选的 `x64` 安装验收；正式 Windows 双架构包由 `[self-hosted, simdsoft-win11]` 上的 `win-signed` 顺序构建、通过 `xstools.exe` 签名并验签上传（对 PR 与 fork 隔离）；`--prepare-packaging` 直接将固定版打包工具持久缓存在 `${{ runner.tool_cache }}/axmol-hub/packaging-tools`（内置回执校验，版本或 SHA-256 变更时自动刷新），打包步骤通过 `HUB_PACKAGING_TOOLS_DIR` 指向该目录。
- 并发与超时保护：顶层 `cancel-in-progress` 仅对 `pull_request` 开启，避免 `master` 连续推送打断正在签名中的发版任务；`win-signed` 额外配置 `win-token-sign-simdsoft-win11` 单并发锁与 `timeout-minutes: 90`。

**`dist.yml`**（`on: workflow_run` 监听 build + `workflow_dispatch`）：

5. 以完整 Git 历史检出目标提交，从 `Build` 的 `release-meta` artifact 读取**打包时实际用的** `version` / `isPrerelease` / `publish`，决定本次是否发布以及用哪个 `Build` `run_id`（`Dist` 不再自己推版本号）：
   - **`workflow_run`（自动触发）**：没有 `release-meta`（普通提交）或 `publish=false`（未勾选 `publish` 的手动 `Build`）则直接跳过；`publish=true` 则用该次 run 发布。`Build` 与 `Dist` 之间完全事件驱动，不存在轮询等待。
   - **`workflow_dispatch`（手动重发，无输入）**：取当前提交最近一次带平台产物的成功 `Build` run，用它的 `release-meta` 发布（`publish` 字段不参与判断，手动触发本身就是发布意图）。因此重发不需要重新打包，也不会出现“包是稳定版、Release 却标成 Pre-release”这类错位。
   - 两条路径都再校一次 `release-meta.version` 与 `Directory.Build.props` 一致（tag、资产名、feed 都跟它走，漂移会让更新静默失效）。
   - 解析规则与回归用例统一在 `installer/ReleaseMetadata.ps1` 与 `tests/ReleaseMetadata.Tests.ps1`：`Get-ProductVersion` 是读 `Directory.Build.props` 版本的唯一入口，`Get-ReleaseMetadata` 从原始提交信息（`%B`，避免 `%s` 首段折行问题）的首个非空行匹配 `ver:` 标记，`Resolve-ReleaseMetadata` 统一处理手动输入覆盖与版本一致性校验（供 `build.yml` preflight 使用）。
6. 用最近一个可达 tag（排除本次 `v<version>`，兼容重跑）到本次构建提交的 `git log` 生成英文发布日志；每项只包含短 SHA、提交链接和**提交标题**，正文一律不进日志（同因：%s 是首段不是首行，故按 `%B` 逐条输出，只保留形如 `<完整 SHA>\t<短 SHA>\t<标题>` 的记录起始行，其余行是该条提交的正文，直接丢弃），并附英文完整 compare 链接。首次发布没有旧 tag 时收集截至当前提交的全部历史。**`ver:` 开头的版本提交本身不进日志**：它是发布标记不是变更，且规范上只改 `Directory.Build.props` —— 只有当它真的只改这一个文件时才跳过，若夹带了别的文件则保留并打警告（否则实质改动会从日志里消失）。区间里全是纯版本提交时显示英文“无用户可见变更”说明，不会回填已过滤的提交。日志格式化与过滤统一放在 `installer/ReleaseMetadata.ps1`（与版本标记解析同一份脚本），回归用例见 `tests/ReleaseMetadata.Tests.ps1`。版本提交夹带 `Directory.Build.props` 之外的文件时，这条 warning 由同一个格式化函数给出，并列出夹带的文件——发布前只剩一处判断。
7. 使用 `gh run download` 按精确 `run_id` 下载该次 `Build` 上传的未过期平台产物（排除 `release-meta`；平台清单由下一步 `Publish-All.ps1` 统一维护）。
8. `installer/Publish-All.ps1`：逐平台裁剪 feed 只留本版 → 收集安装包 + sha256 + full/delta nupkg（`vpk` 原名带 `-<channel>-` 段，上传时改名为 `axmol-hub-<version>-<rid>-{full|delta}.nupkg`，**并同步改写 feed 的 `FileName`**）+ 按 channel（= 完整 RID）命名的 feed `releases.<rid>.json` → 启用 `WINDOWS_SIGNED_RELEASES=true` 时在上传前跨平台校验 Windows 安装包及 `full.nupkg` 内 6 个二进制均含时间戳 Authenticode 签名（及可选指纹）→ 新建 release 以 `--draft` 创建并上传，回读核对文件名/大小/状态/数量后再 `--draft=false` 公开。重跑已有 release 时用同一份日志更新正文。需要 `permissions: contents: write`、`actions: read` 与 `GH_TOKEN`。

产物平台对照：Windows `axmol-hub-<version>-win-x64.exe`、macOS `axmol-hub-<version>-osx-{arm64,x64}.pkg` 的资产名带版本段，Linux 是 `axmol-hub-linux-x64.AppImage`（**不带版本段** —— AppImage 是用户留下反复运行的文件，理由与规则见 `installer/README.md`）；主程序参数三平台统一用 `--mainExe`（`--exeName` 是 1.2.161 之后未发布的新名），取值随 GUI 程序集改名 —— 2026-10-08 起是 `AxmolHub` / `AxmolHub.exe`，此前是 `AxmolHub.App` / `AxmolHub.App.exe`。三个平台装进同一个 tag 的同一个 release。

**手动发版**（一键）：**Actions → Build → Run workflow**，选分支，勾选 **Publish a GitHub Release after packaging succeeds**（`publish`），`version` 可留空（默认用 `Directory.Build.props` 的 `Version`；填 `1.2.0 (Preview)` 会同时将安装包构建与 GitHub Release 标为 Pre-release）。`Build` 完成六平台打包后由 `workflow_run` 自动触发 `Dist` 发布；未勾选 `publish` 时手动 `Build` 只打包不发布，但仍会写入 `release-meta`。若当前提交已有成功的打包 `Build` run（例如 `Dist` 临时失败需重跑，或先手动打包验收后再发版），可直接跑 **Actions → Dist → Run workflow**（无输入）复用该次产物发布，无需重新打包。

---

## 5. 本机验证记录（2026-10-02）

> 下表是 **P6 删除 WPF 版之前**的记录，因此出现 `AxmolHub.App` / `AxmolHub.App.exe`。
> 2026-10-08 GUI 项目与产物再次改名（`AxmolHub.App` → `AxmolHub`），今天这些路径指向 `AxmolHub` / `AxmolHub.exe`，
> 下表按记录当时的名字保留；这是历史结果，不代表当前版本已通过安装验收。当前发布流程见 §4。

| 验证项 | 结果 |
| --- | --- |
| 三平台 CI 里的构建命令 | Windows 本地 `Build succeeded. 0 Warning 0 Error`（Core / Cli / App / Checks 四个项目） |
| 宿主检测断言脚本 | 正反双向通过（Windows 断言 exit 0，错误宿主断言 exit 1） |
| `--smoke` 无头截图 | exit 0，产出 53964 字节 PNG |
| Velopack 钩子拦截 | `AxmolHub.App.exe --veloapp-install 0.1.6` exit 0，**不弹 GUI**（自定义 `Main` 生效） |
| 默认每用户数据根 | 全新安装不带 `--data-root` 使用 `%USERPROFILE%\.axmolhub`；已有设置或旧数据目录保留原业务数据位置，所有安装的设置、引擎/项目登记、提供商与鉴权均在平台用户目录的 `AxmolHub` 下 |
| `--prepare-packaging` | `.nupkg` SHA-256 校验通过；`vpk` 1.2.161 装进 `cache/packaging-tools/vpk`，exit 0 |
| `installer/Build.ps1` | vpk 打包成功，产出 `Axmol.Hub-win-Setup.exe`（83,730,340 B，SHA-256 `2fe5efa9…`）、`Axmol.Hub-win-Portable.zip`（76,064,070 B，SHA-256 `ea864d58…`）、`Axmol.Hub-0.1.6-full.nupkg`、`releases.win.json` |
| `installer/Test.ps1 -Isolated` | **9 项断言全过**：静默安装、载荷完整、自包含启动、中文与空格路径、**真实升级 0.1.6 → 0.1.7 生效**、升级保留用户数据、卸载移除载荷、卸载移除注册项与快捷方式、卸载保留用户数据；`ResidualInstallDirectory=false` |
| 两份 workflow YAML | 结构校验通过 |

**尚未验证**：macOS / Linux 上的实际执行（本机是 Windows，只能靠静态核对确认无 Windows 专属 API；且非 Windows RID 目前有显式守卫）；**签名链路**（`vpk` 报 `No signing parameters provided, 464 file(s) will not be signed`，属预期 —— 凭据尚未申请到）；**增量包**（需要在发布目录里保留上一版产物）。

---

## 6. 原阻塞项：Inno Setup 的许可 —— 以换栈解决

**现象（2026-10-02 首次发现）**：固定版 Inno Setup 6.7.3 编译器在构建时打出 `Non-commercial use only`；但仓库内 `licenses/Inno-Setup.txt` 的文本写的是 "Permission is granted to anyone to use this software for any purpose, **including commercial applications**"。

**核实**：Inno Setup 6.7.3 的发布说明与官方下载页都明确写着 **"Using Inno Setup commercially? Please purchase a license."**，该要求自 6.7 起引入。仓库固定的正好是"开始要求商业许可"的那个版本，而第三方声明里放的是 6.7 之前的旧条款 —— 两者不一致。

**处置：打包栈整体换成 Velopack（MIT）**，而不是购买 Inno 商业许可。理由不只是许可：

| | Inno Setup | Velopack |
| --- | --- | --- |
| 许可 | 6.7 起商业使用需付费许可 | MIT |
| 平台 | Windows 独占 | Windows `Setup.exe` / macOS `.pkg` / Linux `.AppImage` |
| 自动更新 | 无 | 自带，更新源是静态文件（`releases.<channel>.json`） |
| 增量包 | 无 | 有（`-delta.nupkg`） |

换栈同时消除了"先在 Windows 付一次许可成本、再为 macOS/Linux 各引一套工具链"的重复决策，也移除了第三方声明里唯一一处**带商业许可条件**的组件 —— 这一点对 SignPath 的 OSS 签名申请是前置条件（其条款要求"所有组件都是无商业双许可的 OSI 许可"），见 [hub-development-plan.md §4 D5](hub-development-plan.md)。

**代价（已接受并记入 installer/README.md）**：Velopack 的 Windows 安装器是一键式的，没有安装目录选择页与安装语言选择；桌面快捷方式固定为不创建。另外它更新时整体替换安装目录下的 `current\`、卸载时删除整个安装目录，因此 **Hub 的设置与数据根必须移到安装目录之外**（`%LocalAppData%\AxmolHub\`）。

已删除：`installer/AxmolHub.iss`、`installer/compiler-manifest.json`、`installer/ChineseSimplified.isl`、`installer/Verify-CompilerSignature.ps1`、`licenses/Inno-Setup.txt`。
已新增：`installer/packaging-manifest.json`、`licenses/Velopack.txt`。
