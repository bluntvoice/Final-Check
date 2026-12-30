# Phase 3A · Stage D1 修改成果导出

2026-12-30 在 `feat/phase1-c2-and-ci` 的隔离工作树完成本地实现与自动验证，基线为 `c407630`。按本轮授权留给统筹方复核、提交及同步。范围见 [PRD 第 47–50 章](../PRD/PRD-v0.1.0.md#47-导出) 和 [工作台导出说明](../architecture/comparison-ui.md#stage-d1-修改成果导出)。

- 工作台支持全部修改项与当前筛选结果、展开查看和复制本地说明、保存 XLSX / TXT / Markdown。保持冻结记录与人工状态只读，沿用当前主题与最小窗口。
- 共享格式恢复的链接检查。保护合同、模板、内部存储和配置路径。同名须选择覆盖、自动重命名或取消。覆盖前复核目标哈希，同目录临时文件校验后发布。
- 沿用 Open XML SDK 3.5.1，未新增包或更改数据库架构、版本和 CI。未进入全局搜索、备份或发布阶段。

## 本地验证

- `dotnet build FinalCheck.sln --configuration Release --no-restore` 通过，0 警告、0 错误。
- `dotnet test FinalCheck.sln --configuration Release --no-build` 通过 403 项，失败 0，跳过 0。Core 5、Comparison 52、Documents 59、App 117、Data 170。
- D1 新增 12 项。Documents 5 项检查 OpenXmlValidator 零错误、明细和摘要回读、公式前缀隔离、长文本续行及两种说明。Data 3 项检查三种文件落盘、UTF-8、受保护路径、目录联接、冲突选择、目标并发变更与临时文件清理。App 4 项检查筛选与归并成员、格式投影、剪贴板反馈、840×520 Headless 操作和视图色值。
- Windows 真实文件夹选择器、系统剪贴板、Excel 客户端打开及高 DPI 目视验收尚未执行。未打包或安装。
