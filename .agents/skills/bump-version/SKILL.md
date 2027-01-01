---
name: bump-version
description: 在 SyncClipboard 仓库准备正式版或 Beta 版本变更，更新应用版本号、编写或校对 Changes.md 中英文发布说明、核对贡献者署名。适用于升级产品版本、Beta 转正式版及单独整理本版日志，不用于升级依赖或直接发布。
---

# SyncClipboard 版本变更

按用户指定的范围操作。完整版本变更通常只涉及 `src/Directory.Build.props` 和根目录 `Changes.md`。单独翻译、署名或检查时保留其余内容。遵守仓库的 `AGENTS.md`。准备版本本身不授权提交、推送、合并、打标签或发布。

## 确定版本与范围

- 先查看 `git status -sb`、当前版本和日志首段，保留已有编辑。用户要求从某分支新建本地分支时，核对本地和远端进度，按指定基线操作。未指定新分支名时可用 `codex/release-X.Y.Z[-betaN]`。未要求切换时在当前分支工作。
- 从请求或上下文确认目标版本。仅当目标不明确且需要改版本号时再询问。输入可带 `v`。项目常用 `X.Y.Z` 和 `X.Y.Z-betaN`。其他格式先核对 `src/SyncClipboard.Core/Utilities/Updater/AppVersion.cs` 和发布工作流，尤其注意 CI 通过 `beta` 判断预发布。
- 结合 `git tag --merged HEAD`、`git log --oneline <基线标签>..HEAD` 和实际差异确定范围。正式版和首个 Beta 默认从上一正式版汇总，后续 Beta 从上一同系列 Beta 梳理增量。正式版包括本轮 Beta 中最终保留的功能，去掉已撤销的改动及过期试用说明。用户指定的范围优先。

## 修改版本

- 在 `src/Directory.Build.props` 中将 `VersionPrefix` 设为数字版本，`VersionSuffix` 在正式版留空，Beta 版写 `betaN`，两项均不带 `v` 或连字符。保持 macOS 包的数字版本约定，应用内版本来自 `SyncClipboard.Shared`。
- 检查本次功能涉及的版本提示。区分本次发布版本与历史兼容边界。例如 `ServerDatabaseFile.WriteDowngradeNotice` 标明首次采用新数据库的版本，后续升级应保留这个边界。只在本次引入迁移或明确纠错时同步中英文提示。

## 编写 Changes.md

- 在文件开头插入新版本。目标已在首段时就地编辑，避免重复或覆盖手写内容。保留以前的发布记录。第一行仅写 `v` 加完整版本号，Windows 和 Linux 打包均依赖该行。
- 默认中文在前，单行 `---` 分隔，英文在后。按实际内容使用 `#### 服务端` / `#### Server`、`#### 桌面端` / `#### Desktop` 等小标题，无内容的分组省略。**版本内部不留空行**，英文结束后留一个空行再接旧版本。`build/PreRelease.bat` 只提取首个空行前的内容。
- 从用户视角写变化，合并重复项，省略纯内部重构。优先说明升级影响、备份和回退、默认值变化、兼容性和必要操作。若涉及服务端，区分新装与升级。涉及 Docker 时核实 `.github/workflows/server-release.yml` 的镜像标签和 `latest` 行为。
- 核实关联的 Issue 或 PR。外部贡献按 `(#123 by @login)` 署名，用 GitHub PR 作者账号核对，勿从 Git 显示名猜测或把报告者当成实现者。查不到时保留已知编号并说明未核实的署名。中英文逐项对应，保留平台、版本、编号、署名和必要的技术标识。

## 验证

在仓库根目录执行 `git diff --check` 并检查实际差异。默认双语格式可运行以下只读校验，将参数替换为目标版本。

```sh
python3 .agents/skills/bump-version/scripts/check_release.py vX.Y.Z-betaN
dotnet msbuild src/SyncClipboard.Shared/SyncClipboard.Shared.csproj -nologo -getProperty:Version
```

脚本检查版本和发布段落结构，仍需核对内容是否准确、旧版本是否完整保留。用户只要求局部改动时，报告范围外的不一致即可。若改到产品逻辑或迁移提示，运行对应测试。交付时列出目标版本、分支、变更范围和验证结果。
