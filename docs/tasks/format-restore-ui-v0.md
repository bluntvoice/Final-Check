# Final Check — Format Restore UI v0

> Status: IN PROGRESS
> Stage: C
> Version: v0.1.0 development
> Started: 2026-10-05
> Baseline: `47d47a9`

## 授权与范围

2026-10-15 用户确认精简测试流程：各 Phase 按 [按风险验证标准](../development/README.md#按风险验证标准) 运行相关检查并 commit/push，不逐 Phase 重复整库测试与安装矩阵；C4 仍验证实际交付产物覆盖全部可执行改动、恢复安全及受影响 UI/重启。纯文档追记不要求重打包。本调整不将 C2–C4 或 Stage B 的未完成门禁标为通过。

用户于 2026-10-05 明确选择进入 Stage C，保留 Stage B 安装器待验项。Stage A 人工触控板验收、B2 隔离安装/连续升级/卸载、B3 发布接入仍按各自任务记录，不因进入本阶段标记通过。

以 PRD 第 31–40、47.3–50、63.12、64 章为准。复用现有 Planner、Renderer、WorkingCopy journal 与 Undo 管线，保持原始 DOCX、Comparison 历史及修订/批注；不新增样式库或降低映射阈值，不更换技术栈、数据库 schema 或 packaging workflow，不创建 Tag/Release。

## Phase 与检查点

1. **C1 — 恢复计划与工作台预览：DONE**。从已保存比对解析真实 ContractVersion 身份；核验原文件或当前 Working Copy 后生成计划；工作台显示位置、当前/目标属性、类型、可信度、诊断和全部/类型/单项选择。分析只读，部分解析、外部修改、待恢复 journal 明确阻断。真实引擎/数据库、Headless 与隔离 Debug GUI 验证已通过，形成正常 commit/push 检查点。
2. **C2 — 确认执行与 Working Copy：DONE（本地实现与自动化验证完成，待统筹复核提交）**。明确清单确认、服务端重新核验输入/范围、真实阶段进度/取消、成功标记与即时重新分析；跨进程屏障及离开/关闭保护；保留 Comparison 原始事实。
3. **C3 — Undo / 外部编辑 / DOCX 导出：DONE（本地实现与自动化验证完成，待统筹复核提交）**。最近一次安全撤销、显式保留或重建、独立 DOCX 和同名冲突处理已接入。验证覆盖失败保护和重新创建工作台服务后读取持久状态，实际应用重启留给 C4。
4. **C4 — 交付验收：PENDING**。核对交付实现的 Windows/macOS CI、覆盖全部可执行改动的内部 Test Artifact 与相关 GUI/文件/历史/重启验证，复用适用证据；只追记文档不重打包。样式/表格低可信边界如实记录，安装器门禁仍独立。

每个 Phase 完成实现、相关测试、任务/架构/开发说明更新，正常 commit/push 并核实远端后，才进入下一 Phase。现场证据保存在忽略的 artifacts；不将 Headless/单元测试等同于真实 GUI 或安装器验收。

## C3 本地验证（2026-12-30）

- 分支 `feat/phase1-c2-and-ci`，基线 `0558702`。按本轮要求只在隔离工作树开发，不提交、推送或创建远端检查点。未改版本、Tag、数据库 schema、CI 和打包流程。
- 撤销与外部操作复用版本锁、存储会话和 ADR-0005 管线。确认绑定版本、DataRoot、代次、操作 ID、原件身份和实测 SHA。外部修改后不能直接撤销或导出。保留追加快照与结果，重建须二次确认并校验原始修订版，替换前保留内部备份。操作后刷新计划。
- 独立 DOCX 默认存到当前修订版目录，允许手填完整路径或选择目录。同名可确认覆盖、自动改名或取消。覆盖前复查冲突文件 SHA，拒绝原件、模板和内部路径。仅发布已校验的同目录临时文件，成功显示实际路径。
- Data 新增 7 例。隔离 SQLite 和合成 DOCX 验证格式撤销及哈希、禁用连续撤销、重新创建服务并执行启动核验、过期确认、版本锁、Prepared 阻断、外部两条路径及备份、原件和冻结 Comparison payload 保留。验证导出 SHA、同名三选、目标再次变化、取消、非法路径和真实目录联接。Windows 对独占、只读和可读但禁止替换的目标验证旧字节不变且不遗留临时文件。
- App 新增 4 例。ViewModel 验证操作互斥、确认失效、撤销后刷新、冲突与路径绑定、实际输出路径、异常脱敏和外部变化。Avalonia Headless 在 840×520 检查新增按钮及确认区滚动可达、自动化名称、撤销时离开/关闭保护与取消。
- Windows 上的 PowerShell 7.6.4 进程使用 .NET SDK 10.0.401。首次 App 局部构建被沙箱限制 Avalonia 日志写入，获准重跑并修复路径可空警告。最终 `dotnet build FinalCheck.sln --configuration Release --no-restore` 通过，0 warning / 0 error。`dotnet test FinalCheck.sln --configuration Release --no-build` 通过 388/388（Core 5、Documents 54、Comparison 52、Data 167、App 110），失败 0、跳过 0。`git diff --check` 通过，已有三个 LF 文件保留原换行，Git 提示未来可能自动转换 CRLF。
- 未执行真实 Word/WPS、原生目录选择器、实际应用进程重启、安装包或 macOS CI。服务重建和 Headless 结果不替代 C4 交付验收。

## C2 本地验证（2026-12-30）

- 本轮按用户指定在 `feat/phase1-c2-and-ci`（基线 `f231952`）隔离工作树验证。保留按风险验证规则，提交、推送和远端检查点留给统筹方。未进入 C3/C4。
- 先展示勾选清单，显式确认后按合同版本、来源 SHA、Plan ID、DataRoot 及代次重新核验，复用版本锁和 journal 发布。候选已验证与最终提交分离。取消、异常、待核验均不显示虚假成功。启动核验异常记录版本和原因码，分析时对仍未解决的记录明确阻断。
- App Headless 覆盖 840×520 清单、操作按钮滚动可达、执行期间导航与关闭阻断、取消、恢复前格式和核验提示。Data 使用隔离 SQLite 与生成式 DOCX，验证真实提交与即时重新分析、低可信和过期请求拒绝、未知哈希保留现场、原件 SHA 及 ComparisonRecord/Result payload 不变。
- 同轮修复全文联动遗漏 Exact，保留 High、唯一映射和 0.8 阈值。搜索输入防抖 220 ms，清空和筛选立即刷新。夹具只规范化 macOS 指向 `/private/var` 的 `/var/folders/` 系统前缀，保留逐级验链、目录穿越及防覆盖断言。
- 本机 Windows 账户无创建符号链接特权，改用真实目录联接并单独解除测试联接后验证目标仍在。Unix 测试使用目录及清单符号链接。PowerShell 夹具脚本 Generate / Verify 核对 18 份合成 DOCX 的名称与 SHA-256 一致。
- Windows、PowerShell 7.6.4、.NET SDK 10.0.401。NuGet 经本进程直连官方源还原，缓存位于工作树 `artifacts/nuget/`。解决首次还原 TLS、Avalonia 构建日志写入权限及分析器警告后，`dotnet build FinalCheck.sln --configuration Release` 通过，0 warning / 0 error。
- `dotnet test FinalCheck.sln --configuration Release --no-build` 通过 377/377（Core 5、Documents 54、Comparison 52、Data 160、App 106），0 失败、0 跳过。`git diff --check` 通过。
- 未运行 macOS CI、真实窗口鼠标/触控板、安装包及重启验收。未更改版本、Tag、工作流或数据库 schema。

## C1 历史证据

- 进入阶段前 main / origin/main 对齐，B1 最终实现 HEAD 的 CI/Test Build 与本机安装证据已核对并补齐到 Stage B task。
- C1 Release build：0 warning / 0 error；相关全量测试 356/356 PASS（Core 5、Documents 45、Comparison 52、Data 156、App 98）。初次 Data 新用例的测试 fixture 未接入 managed session、错误假定初始 Snapshot 数量，已改为与生产一致的 coordinator/session 和比较实际初始数量；修正后 Data 全量 156/156。最终布局调整后 App 全量 98/98，包含最小窗口 840×520 下虚拟化列表、当前/目标属性、返回审阅和安全选择。
- 最终整库 Release build 0 warning / 0 error；`test-version.ps1`、`test-release-infrastructure.ps1` 与 `git diff --check` PASS。发布基础设施脚本只在临时本地 fixture 仓库测试 Tag/分支竞争，未为本项目创建 Tag/Release 或改变正式版本。
- Data 集成通过：真实版本关联、忽略规则不裁剪 Plan、基准 DOCX 缺失仍使用历史 Snapshot、分析不写历史/工作目录、同哈希重新关联路径、原文件变化阻断、当前 Working Copy 的新映射、外部修改保留、Pending journal 不自动恢复、无关联旧历史/部分解析/不存在的记录不猜测身份。
- 正式工作台通过新 Core 契约/DI 接入，不增加业务 schema、Avalonia/Windows API 到核心层或新产品依赖。首次分析选择为空；Eligible 项目才能勾选，表格分类包含 Cell，失败重新分析清除旧 Plan/选择；恢复预览不改审阅状态和原 Comparison 事实。
- 实际 Debug 隔离 GUI：生成式 400/508 段 DOCX、368 项 Comparison 变化，分析得到 202 项格式恢复预览。全部/字符类型选择 202，实际取消单项后 201；实际窄窗、属性预览、返回审阅、普通关闭和重开通过。重开重新分析仍为 202，选择回到空；GUI 前、后和重启后的全表逻辑摘要、原 DOCX SHA 相同，integrity_check=ok / foreign_key_check 无错误，工作文件与恢复操作仍为零。没有触碰正常用户的安装或合同数据。
- 初次后台启动捕获为黑图，已显示窗口后重新取证，黑图不计通过；UI Automation 调用参数适配与独立 helper 分析器警告不属于产品结果。实际窄窗回读为物理 1062×651；不将其混同于 Headless 的逻辑 840×520 最小窗口。
- 证据位于 `artifacts/stage-c-20261005/`：TRX、before/after/restart JSON、UI tree、截图与 GUID 隔离路径。只读预览不代表确认执行、Undo/外部编辑选择、DOCX 导出或最终 Test Artifact 已验收；C2–C4 保持待完成。
