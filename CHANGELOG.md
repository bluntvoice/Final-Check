# Changelog

Final Check 使用 SemVer。正式版本条目由经过确认的 Release 工作流加入；Internal Test Build 不写入此文件。

<!-- release-changelog:entries -->

## [Unreleased]

- C2/C3 格式恢复支持勾选确认、写入工作副本、撤销上次恢复、处理外部编辑和导出独立 DOCX。保留原始合同与冻结比对结果。
- 界面采用 Clash Traffic Inspired UI v1.0，统一分组卡片、控件和浅色/深色主题，适配 840×520 最小窗口。
- D1 支持按全部或当前筛选范围导出 Excel 修改清单和本地 TXT / Markdown 报告。
- D2 增加业务数据备份、恢复前检查、冲突提示与非破坏式合并。恢复后刷新项目、模板和存储统计，备份不含原始 DOCX。
- 关于页显示版本、作者、仓库、许可证、依赖和隐私说明。显式检查更新默认仅查 Stable，可选 Prerelease，保留多行说明。安装版提供确认下载、进度、取消、校验与重试，源码和便携版引导手动下载。
- 修复 macOS 夹具对系统临时路径别名的处理、全文联动遗漏 Exact 映射的问题，并为工作台搜索增加 220 ms 防抖。
- 完成 [Three-way Compare 可行性评估](docs/architecture/three-way-compare-spike.md)，正式实现延至 v0.1.x。
