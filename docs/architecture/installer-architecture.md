# Windows Installer Architecture / Spike

- 日期：2026-09-12
- 状态：2026-12-30 已实现双目录向导并通过本地 Test 打包与自检。独立 Windows 用户 / VM 生命周期矩阵待验收。
- 基线：Velopack NuGet / vpk **1.2.0**，包 ID `FinalCheck.App`。

## 正式产品契约与当前差距

根据 [校准 PRD](../PRD/PRD-v0.1.0.md) 第 58.1、63.13、64 章，Stage B 安装向导仍是 **v0.1.0 Beta 前发布阻断项**。当前分支按用户要求先接入共用脚本验证，未改变工作流或放宽现场验收要求。

首次安装必须显示完整安装目录，提供“浏览”和修改入口，用户确认后才写入。推荐目录可以继续是 `%LocalAppData%\FinalCheck.App`，但不得无交互直接采用；允许本机可写目录，例如 `D:\Applications\Final Check`、`E:\Programs\Final Check`。安装路径与 DataRoot 分开选择，禁止任一业务数据根目录与安装根目录重叠。

Test / Prerelease / Stable 使用同一目录选择、现有实例检测和验证代码，仅版本/channel 不同。同一用户的同一 `FinalCheck.App` 不提供多目录 side-by-side 安装。已有实例的覆盖安装/升级显示并沿用实际安装位置，不重新采用默认 C 盘路径；更换已安装程序目录不是本阶段功能。卸载只处理经确认的实际安装根目录、该实例快捷方式和注册信息，保留独立 DataRoot 与 bootstrap。

`scripts/build-windows-package.ps1` 的 Test / Prerelease / Stable 分支共用 `vpk pack` 后的包装步骤。`scripts/InstallerResources.cs` 写入 RT_VERSION、ICO 图组与 DPI 清单，系统 Framework64 `csc.exe` 编译 `tools/FinalCheck.Installer`。公开 Setup 只带一份原生载荷，Portable、full nupkg、feed 与上传清单命名规则保持原状。

## 1.2.0 能力调查

调查同时核对本机固定版本 `dotnet tool run vpk -- pack --help` 与上游 `1.2.0` 源码；tag commit 为 `f2edcbcafb81da5b3c884aaea330e225ad91d8b6`。在线文档可能先于稳定版本更新，不能只凭当前文档推断固定版本行为。

| 机制 | 已确认能力 | 对本需求的结论 |
|---|---|---|
| 原生 `Setup.exe` | one-click；`--installto <DIR>` 把安装根目录传给官方安装器 | 支持指定路径，不提供用户目录选择向导，不能单独验收 |
| `vpk pack --msi --instLocation ...` | 可生成 MSI，PerUser / PerMachine / Either 表达安装范围 | Either 的范围选择不是任意目录浏览；现有项目未生成 MSI |
| MSI `VELOPACK_INSTALLDIR` | 1.2.0 模板声明 Secure property，设置 `INSTALLFOLDER`，UI / execute 分支可接收指定目录 | 是 MSI 属性，不是环境变量驱动的产品 UI，也不适用于原生 Setup 的同名参数 |
| MSI Browse dialog | 模板包含 `BrowseDlg` 资源和校验事件；正常 Welcome / Scope → VerifyReady 导航未提供启动 Browse 的按钮 | 源码审查不能证明存在可达的目录选择页面；不能以资源存在假称功能可用，仍需实际 UI Spike |
| `WindowsVelopackLocator` | 从当前进程、父目录 `Update.exe`、`current/sq.version` 定位 `RootAppDir` | 自定义根目录具备技术基础；更新必须使用此实际根目录，不能重新拼默认目录 |
| 官方安装/注册 | 官方安装器依 locator 创建文件/快捷方式/卸载项；Registry 保存实际 `InstallLocation` | 可以保留官方生命周期，但需验证自定义路径后的升级、覆盖安装与卸载全链路 |

上游 #945 报告 **vpk / NuGet 1.2.0** 的 PerUser MSI passive/quiet 模式默认落在 `C:\{packId}`；#970 是随后修复，不能假定已回补本仓库的固定版本。#985 的 portable/MSI launcher 命名修复也晚于 1.2.0，与本项目 packTitle / mainExe 不同有关。#997 对 MSI 产品注册在 Velopack 更新后的协调提出问题；这是未解决的上游风险信号，不是本机实测结论。MSI 的文件组件/repair 与 Velopack 文件替换形成两套所有权，不能未经验证切换。

## 轻量 Wizard 包装原生 Setup

当前链路为 **Final Check 安装向导 → 未修改的 Velopack Setup → 原有 Velopack layout / updater**。原生程序继续负责安装、更新和卸载。

向导和发布验收的职责分工如下。

1. 构建核对原生版本，向导校验包装层版本、内嵌 Setup 与其尾部完整包的 SHA-256。`--verify-only` 仅输出元数据，不运行检测、释放或安装。verifier 核对 metrics、feed、nuspec 和 Portable。当前包未签名，checksum 不能代替来源认证。
2. 向导只读查询 HKCU 两个视图的 InstallLocation，校验已有卸载命令、`current/sq.version`、`Update.exe`，对照本地同版本 nupkg 检查 current 内文件名。注册冲突、无法归属的文件或重解析点均阻断。快捷方式目标另在独立环境验收。
3. 首装显示推荐完整目录、文本编辑和“浏览”；已有实例显示实际目录并固定为原地维护，不允许用户通过新目录创建第二实例。再次检查安装目录与 bootstrap 指向的 DataRoot/已保留旧数据位置不重叠。
4. 验证绝对路径、固定磁盘、当前用户写入/重命名权限、剩余空间、空目录或已确认本应用实例；拒绝其他非空目录、盘根、危险路径、链接/重解析点和网络目录。即使 manifest 是本应用，也须检查安装根目录是否混入业务/未知用户文件，出现异常先停止维护，不让官方覆盖流程删除这些文件。不得让原生 Setup 的覆盖流程处理未知用户目录。
5. 确认后取得 `Local\FinalCheck.Installer.Mutex`，按盘合计临时释放、安装、数据空间和余量。写入探测针对现有目录或最近现有父目录，做 flush、回读与重命名，再检查目录。通过禁用 Shell 的 `ProcessStartInfo` 传入 `--installto "<规范化路径>" --silent`，路径拒绝引号并去掉尾部分隔符。临时文件独占创建、回读校验，启动期间只共享读，finally 清理。
6. 核对退出状态、安装路径、清单版本与通道、主程序、更新器和卸载注册。已有 bootstrap 或旧库只保留，路径变更交给「设置 → 存储」。全新数据在安装核验成功后持有 `bootstrap.lock`，先发布 PascalCase 的 `.finalcheck-root.json`，再发布 camelCase 的 `bootstrap.json`。同目录临时文件逐一 flush、无覆盖重命名并回读。两个文件并非共同事务，中断后若身份或历史不明确则阻断并保留现场。完成页由用户选择是否启动。

更新仍使用 `.nupkg` / `releases.<channel>.json` 和实际 locator 的根目录，不能把首次安装 Wizard 当作每次更新引擎。固定 PackageId、mainExe、hooks 和 channel 契约保持不变。可写的 per-user 路径是首选；受保护 Program Files / per-machine 提权不是本方案首阶段支持范围。若安装根目录后来失去写权限，应诊断并验证官方提权/恢复行为，绝不能回退到 C 盘重装。

包装层依赖 Windows 自带的 .NET Framework 4.8 WinForms，不引入浏览器、第三方 NuGet、第二套 .NET 10 Runtime 或外部资源编译器。启动时按系统 DPI 布局，跨显示器缩放效果仍需人工核验。

Velopack 自管 `packages`、Update.exe、manifest 是安装/更新载荷，不是合同数据或应用 Backup，不能搬入 DataRoot 或删掉来降低体积。上游 locator 还可能使用 `%LocalAppData%\velopack` 日志、不可写根目录时的 updater cache fallback；其位置与行为需要单独审计，不能宣称“全部运行文件已可移动”。业务 SQLite/缓存/日志绝不能以此为借口存入安装目录。

## 本地验证与发布门禁

2026-12-30 本地 Test `0.1.0-dev.999.1` 的 Setup 为 62,597,632 字节，原生载荷 62,381,962 字节，增加 215,670 字节。版本字段精确匹配，内嵌载荷篡改副本自检失败，详见 [Stage B task](../tasks/installer-and-storage-settings-v0.md)。以下矩阵仍需现场验收。

在隔离 Windows VM / 测试用户执行，不拿正常用户数据或真实合同试装；保留现有原生包装作为回归基线。记录精确源 SHA、工具版本、路径、安装范围、hash、exit code、日志及每个检查的真实结果。

| 检查组 | 必须覆盖 |
|---|---|
| UI / 路径 | 默认目录可见、Browse 可用、取消无安装；D/E 盘、空格、中文路径、拒绝未知非空/只读/网络/链接/低空间目录 |
| 单实例 / 覆盖 | 旧默认安装被识别；新自定义安装被识别；同版本维护/新版 Setup 沿用实际路径；选择另一目录被阻止；并发两个 Setup 不产生双实例 |
| 连续更新 | 同一自定义目录中版本 A→B→C 至少两次官方 UpdateManager 更新；退出/重启、channel 转换及失败重试；C 盘没有新应用副本；原目录版本与快捷方式持续正确 |
| 注册 / 卸载 | HKCU InstallLocation / UninstallString 指向实际根目录；Apps & Features、Desktop/StartMenu 快捷方式正确；更新后的普通卸载完整，DataRoot/bootstrap 不变 |
| 数据安全 | 默认/自定义 DataRoot 的 SQLite logical digest、Snapshot/Comparison/restore 历史、Working Copy、原始 DOCX 与 bootstrap 在安装/更新/卸载中不被破坏；hooks 不访问数据库 |
| Packaging | 包 ID/channel/feed/nupkg 不变；公开 Setup 名称与 assets 清单正确；外层及内层版本/hash/签名可验证；无重复载荷/额外 Runtime；既有 CI 与三类包统一机制 |

正式交付仍须完成上述门禁、CI 和 Windows Test Build。原生中间 Setup 不作为普通用户可绕过向导的替代入口；公开 Setup 保持既有友好命名，内部载荷另外校验，updater feed 不改。Portable 不属于安装器，保留原 layout；不提供第二个注册安装实例，也不作为数据隔离承诺。

本地 Test 打包与离屏检查仅用于开发回归，尚未验收 CI、正式签名和三类包的实际安装生命周期。

## 官方依据（访问日期 2026-09-12）

- [Velopack installer 文档](https://docs.velopack.io/packaging/installer)：one-click 与 MSI / install location 能力。
- [1.2.0 MSI template](https://github.com/velopack/velopack/blob/1.2.0/src/vpk/Velopack.Packaging.Windows/Msi/Templates/MsiTemplate.hbs)、[InstallScopeDlg](https://github.com/velopack/velopack/blob/1.2.0/src/vpk/Velopack.Packaging.Windows/Msi/Templates/InstallScopeDlg.wxs)：目录属性及页面导航。
- [1.2.0 install.rs](https://github.com/velopack/velopack/blob/1.2.0/src/bins/src/commands/install.rs)、[Windows locator](https://github.com/velopack/velopack/blob/1.2.0/src/lib-csharp/Locators/WindowsVelopackLocator.cs)、[Registry](https://github.com/velopack/velopack/blob/1.2.0/src/bins/src/windows/registry.rs)：实际根目录和官方生命周期。
- [MSI custom directory #916](https://github.com/velopack/velopack/pull/916)、[MSI passive/quiet #945](https://github.com/velopack/velopack/issues/945)、[launcher #985](https://github.com/velopack/velopack/pull/985)、[MSI registration #997](https://github.com/velopack/velopack/issues/997)：已纳入后续验证的限制/风险。

相关决策见 [ADR-0006](ADR-0006-install-location-and-data-root.md)，数据路径契约见 [storage-and-paths.md](storage-and-paths.md)。
