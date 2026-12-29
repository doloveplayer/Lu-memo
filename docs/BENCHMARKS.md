# Lu-memo 性能与可靠性实测报告 (Benchmarks)

本报告记录在真实 Windows 11 x64 主机上对 **Phase 1 原生原型（v0.1）** 与 **Phase 2 首版 MVP（v0.2）** 执行的实测数据、架构瘦身对照与可靠性验证结果。

---

## 1. 测试环境与条件

| 项目 | 参数 |
|---|---|
| 操作系统 | Microsoft Windows 11 Pro (`10.0.26300`, x64) |
| 处理器 | Intel(R) Core(TM) i7-14700K (28 logical cores) |
| 运行时 / SDK | .NET 10.0.405 (`Microsoft.WindowsDesktop.App 10.0.16`) |
| 测试构建 | `dotnet publish -c Release -r win-x64 --no-self-contained -p:PublishReadyToRun=true` |
| 测试数据集 | 6 张活跃便笺（常规基线） / 20 张 `1280×720` PNG 截图便笺（图库压测） |
| 测量脚本 | [`scripts/benchmark-phase1.ps1`](../scripts/benchmark-phase1.ps1) / [`scripts/benchmark-phase2.ps1`](../scripts/benchmark-phase2.ps1) |

---

## 2. Phase 1 → Phase 2 实测基准对照

首轮原型曾短暂引入 `UseWindowsForms=true` 与 WPF `DropShadowEffect`，剖析进程模块后发现该组合会额外拉起 WinForms/GDI+ 与 Direct3D9 着色器编译管道。通过替换为**纯 Win32 P/Invoke + 2D 矢量软件渲染 + 分层边框阴影 + ReadyToRun**，并在 Phase 2 完整合入零轮询提醒调度器、深浅动态主题、设置中心、工作区管理、并排冲突差异对比与全量会话布局恢复后，实测数据如下：

| 指标 | 优化前（WinForms + D3D9） | Phase 1 (v0.1) | **Phase 2 MVP (v0.2)** | 工程目标 | 结果 |
|---|---|---|---|---|---|
| 冷启动中位数（5 次，进程创建至首帧就绪） | ~1073 ms | 737 ms | **756 ms**（741–886 ms） | ≤ 1500 ms（力争 < 800 ms） | ✅ 通过 |
| 常驻总工作集内存（6 便笺收纳态，含子进程） | 128.52 MB | 90.23 MB | **91.77 MB**（91.62→91.77 MB） | ≤ 100 MB（上限 ≤ 150 MB） | ✅ 通过 |
| 常驻私用内存（Private Memory，收纳态） | 70.00 MB | 44.93 MB | **45.45 MB** | 越低越好 | ✅ 通过 |
| 子进程数 | 0 | 0 | **0**（纯单进程） | 单进程优先 | ✅ 通过 |
| 后台空闲 CPU（30 秒采样均值） | 0.108% | 0.000% (15s) | **0.000%** (30s) | ≤ 0.5% | ✅ 通过 |
| 20 张 `1280×720` 截图展开态工作集（私用内存） | — | — | **145.84 MB**（私用 **86.70 MB**） | 按需解码、平滑可控 | ✅ 通过 |
| 绿色便携包体积（`LuMemo-portable-win-x64.zip`） | — | ~527 KB（未压缩） | **530.5 KB**（含 README/LICENSE） | 绿色便携 | ✅ 通过 |

> **说明：** Phase 2 冷启动 5 次采样分别为 `886 ms / 756 ms / 747 ms / 741 ms / 761 ms`，中位数 `756 ms`。提醒引擎采用单次精确等待定时（`ComputeNextWaitInterval`）+ 休眠唤醒事件订阅，无任何高频后台轮询，30 秒收纳态 CPU 占比保持 `0.000%`。

---

## 3. 自动化单元测试与可靠性验证（14 / 14 通过）

运行 `dotnet test src/LuMemo.sln -c Release`：

1. `FrontMatterCodec_PreservesUnknownFieldsAndComments` — 未知 YAML 字段、注释、嵌套块与正文格式 100% 保真；
2. `TodoMarkdownHelper_TogglesInPlaceWithoutReordering` — 原位勾选待办自动附带完成日期 `(YYYY-MM-DD)` 且不打乱行顺序；
3. `WorkspaceStore_MergesNonOverlappingExternalFrontMatterAndLocalBody` — 外部 Agent 仅改状态、用户仅改正文时自动无冲突合并；
4. `WorkspaceStore_FreezesAutoSaveOnTrueBodyCollisionAndBacksUpOnResolve` — 同段碰撞时立即暂停自动保存（不覆盖磁盘），用户确认保留本地后自动将外部版本备份至 `recovery/`；
5. `WorkspaceStore_ScaleTest_100Notes1000TodosSearchAndOrphanCleanup` — 100 张便笺、1000 条待办加载检索与孤儿图片移入 `recovery/` 全部通过；
6. `StructuredBodyCodec_RoundTripsRichTextTodosTableAndCleanImageGallery` — 富文本、圆形待办、GFM 表格与底部纯净图库无损双向转换；
7. `CustomStatus_PreservesWireKeyAndResolvesCustomColorPalette` — 自定义状态名与色值无损持久化及配色派生；
8. `StructuredBodyCodec_NormalizesGappedFigureNumbersOnParse` — 删除中间截图后自动顺延重编 `图1 / 图2`；
9. `ReminderScheduler_HandlesRecurrenceWeekdaysSnoozeAndSingleWakeCatchUp` — 单次/每日/工作日（自动跳过周六周日）/每周重复、推迟 15 分/1 小时/明天、休眠唤醒仅补发一次与 `remind_repeat` 无损读写；
10. `WorkspaceStore_ArchiveUnarchiveRecoveryRestoreAndRetentionPruning` — 归档与恢复、删除入 `recovery/` 与恢复、超过保留天数的过期回收文件自动清理；
11. `WorkspaceStore_ExportSingleNotePackageIncludesOnlyReferencedAssets` — 单篇便携 `.zip` 仅打包目标 Markdown 及实际引用图片，排除无关资产；
12. `WorkspaceStore_SimulatedCrashTempFileAndRapidSavesPreserveData` — 模拟崩溃残余 `.tmp` 文件过滤与 25 次连续原子落盘零丢失验证；
13. `MosaicPixelator_AveragesPixelsInsideRegionAndPreservesExterior` — BGRA32 真像素块马赛克算法正确均化目标区域像素且外部零污染；
14. `StructuredBodyCodec_RoundTripsTrailingProseAfterTodosAndTable` — 待办与表格下方续写尾段正文无损读写及尾段图片引用自动顺延重编。

---

## 4. 后续演进项

- **Phase 3（P1）**：本地 JSON CLI（`lumemo`）与一键「断点快照」回溯；
- **可选补齐**：首次启动工作区选择向导（当前按需求暂缓，默认便携同目录 `WorkNotes` 或 `--workspace` 指定）。
