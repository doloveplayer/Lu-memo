# Lu-memo 本地 JSON CLI (`lumemo-cli`) 使用手册

`lumemo-cli.exe` 是面向脚本与授权本地 AI Agent 的轻量命令行工具，直接复用 `LuMemo.Core`（零 UI 依赖），与桌面端 `LuMemo.exe` 同目录部署，共享同一套无损 YAML Front Matter、原子写入与冲突阻塞协议。所有命令默认输出结构化 UTF-8 JSON（不转义中文）。

---

## 工作区定位优先级

1. `--workspace <dir>` / `-w <dir>` 显式指定
2. 环境变量 `LUMEMO_WORKSPACE`
3. 与 `lumemo-cli.exe` 同目录的 `WorkNotes/`（便携模式）
4. 桌面端首次向导或设置中记住的工作区路径（`%LocalAppData%\LuMemo\bootstrap.json`）
5. 默认 `%USERPROFILE%\Documents\LuMemo`

可选通用参数：
- `--source <tag>`：写入 Front Matter 的 `source` 字段（默认 `cli`，本地 Agent 建议传如 `--source agent:reviewer`）
- `--compact`：单行紧凑 JSON 输出

---

## 常用命令示例

```powershell
# 查看所有项目分组与草稿区的物理目录路径（便于 Agent 发现目录隔离结构）
.\lumemo-cli.exe projects --workspace .\WorkNotes

# 列出当前所有活跃便笺（支持 --project / --drafts / --status / --overdue / --archived）
.\lumemo-cli.exe list --workspace .\WorkNotes
.\lumemo-cli.exe list --status waiting_review --overdue

# 跨分组/草稿区移动便笺（同步物理迁移至 notes/<分组名>/ 或 notes/草稿/）
.\lumemo-cli.exe move api-refactor --project research
.\lumemo-cli.exe move api-refactor --draft

# 实时检索（支持 --filter actionable|waiting|review|drafts）
.\lumemo-cli.exe search "兼容性" --filter review

# 查看单篇结构化详情（支持完整 ID 或唯一前缀）
.\lumemo-cli.exe show api-refactor

# 新建自由草稿或项目断点便笺
.\lumemo-cli.exe create --title "接口压测记录" --project engineering --status in_progress --next "复核吞吐日志" --source agent:bench

# 无损追加文本行或待办事项（不破坏原有待办顺序与未知 YAML 字段）
.\lumemo-cli.exe append api-refactor --todo "补充回归用例" --text "首轮测试已通过"

# 更新状态与断点（桌面端 1 秒内刷新并亮未读蓝点；切为 waiting_review 时可选触发轻通知）
.\lumemo-cli.exe status api-refactor waiting_review --next "请人工复核差异报告" --source agent:executor

# 设置 / 清除便笺提醒（支持 15m / 1h / 24h 或 ISO 8601 时间）
.\lumemo-cli.exe remind api-refactor --at 1h --note "确认编译与测试结果"
.\lumemo-cli.exe remind api-refactor --at "2026-12-30T09:30:00+08:00" --repeat weekdays --note "晨会同步进度"
.\lumemo-cli.exe remind api-refactor --clear

# 归档与恢复
.\lumemo-cli.exe archive api-refactor
.\lumemo-cli.exe unarchive api-refactor

# 保存、查看与回滚断点快照（回滚前自动将当前版本备份至 recovery/）
.\lumemo-cli.exe snapshot api-refactor --label "before-merge"
.\lumemo-cli.exe snapshots api-refactor
.\lumemo-cli.exe restore-snapshot api-refactor 20261229-195000
```

## 退出码约定

- `0`：执行成功（JSON 中 `"ok": true`）
- `1`：参数错误、目标不存在或读写失败（`"ok": false`）
- `2`：检测到外部并发冲突已阻塞写入（`"ok": false`）
