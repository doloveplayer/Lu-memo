# Lu-memo 性能与可靠性实测报告 (Benchmarks)

本报告记录在真实 Windows 11 x64 主机上从 **Phase 1 原型（v0.1）** → **Phase 2 MVP（v0.2）** → **Phase 3 性能收敛与规模验收（v0.3，对应 Issues `#1`–`#5`）** 的实测数据与可靠性验证结果。

---

## 1. 测试环境与条件

| 项目 | 参数 |
|---|---|
| 操作系统 | Microsoft Windows 11 Pro (`10.0.26300`, x64) |
| 处理器 | Intel(R) Core(TM) i7-14700K (28 logical cores) |
| 运行时 / SDK | .NET 10.0.405 (`Microsoft.WindowsDesktop.App 10.0.16`) |
| 测试构建 | `dotnet publish -c Release -r win-x64 --no-self-contained -p:PublishReadyToRun=true`（桌面端 `LuMemo.exe` + CLI `lumemo-cli.exe`） |
| 测试数据集 | 6 张便笺基线 / **100 张便笺 + 1000 条待办 + 50 过期回收文件** / **20 张 `1280×720` PNG 截图便笺** |
| 测量脚本 | [`scripts/benchmark-phase3.ps1`](../scripts/benchmark-phase3.ps1)（兼容 [`benchmark-phase1.ps1`](../scripts/benchmark-phase1.ps1) / [`benchmark-phase2.ps1`](../scripts/benchmark-phase2.ps1)） |

---

## 2. Phase 1 → Phase 2 → Phase 3 实测基准对照

| 指标 | 优化前（WinForms+D3D9） | Phase 1 (v0.1) | Phase 2 (v0.2) | **Phase 3 (v0.3)** | 工程目标 | 结果 |
|---|---|---|---|---|---|---|
| 6 便笺冷启动中位数（5 次） | ~1073 ms | 737 ms | 756 ms | **836 ms**（792–919 ms） | ≤ 1500 ms | ✅ 通过 |
| 6 便笺收纳态工作集（私用内存） | 128.52 MB (70.0 MB) | 90.23 MB (44.9 MB) | 91.77 MB (45.5 MB) | **92.12 MB**（私用 **45.91 MB**） | ≤ 100 MB | ✅ 通过 |
| **100 便笺 / 1000 待办冷启动中位数** | — | — | — | **843 ms**（786–947 ms） | ≤ 1500 ms | ✅ 通过 |
| **100 便笺 / 1000 待办收纳态工作集** | — | — | — | **93.39 MB**（私用 **47.19 MB**） | ≤ 100 MB | ✅ 通过 |
| **过期回收站延迟清理验证** | — | — | 同步阻塞启动 | **后台空闲异步移除 50/50 过期文件** | 不占冷启动路径 | ✅ 通过 |
| **20 张 1280×720 截图展开态内存** | — | — | 145.84 MB (私用 86.7 MB) | **128.64 MB**（私用 **71.80 MB**） | 按需解码、平滑可控 | ✅ 大幅降低 |
| **20 张截图关闭 → 收纳态进程内回落** | — | — | 未回落 | **121.17 MB**（私用 **60.99 MB**，回落 **10.81 MB**） | 无隐性位图泄漏 | ✅ 通过 |
| **20 张截图图片区折叠态内存** | — | — | 147.84 MB (私用 92.3 MB) | **108.64 MB**（私用 **52.77 MB**，省 **19.03 MB**） | 折叠态零解码 | ✅ 通过 |
| **CLI 检索延迟（100 便笺 / 1000 待办）** | — | — | — | **200 ms**（含冷进程启动 + JSON 输出） | 极速响应 | ✅ 通过 |
| 子进程数 / 后台空闲 CPU | 0 / 0.108% | 0 / 0.000% | 0 / 0.000% | **0 / 0.000%** | 单进程 / ≤ 0.5% | ✅ 通过 |

> **关键性能收口（对应 Issues `#1`–`#5`）：**
> - **#1 图库异步与按需释放**：采用单图增量增删改、`FileStream` 零中间数组后台解码、将缩略图解码宽度收口至 `520px` 并在构造阶段提前识别折叠态，20 截图展开态私用内存从 `96.3 MB` 降至 `71.8 MB`，折叠态私用内存降至 `52.77 MB`（零解码）；
> - **#2 标注增量图层与 LOH 回收**：增量挂接矢量/马赛克切片避免历史马赛克重算，关闭大图后在后台线程执行防抖 Gen 2 + `WaitForPendingFinalizers` + LOH 压缩，及时释放原生 WIC 位图句柄；
> - **#3 虚拟化与冗余分配清理**：`OverviewWindow` 改为 `VirtualizingStackPanel` + 隐藏态懒刷新 + 按需右键菜单；`StickyNoteWindow` 去重瀑布流重排并防抖布局持久化；截屏/贴图冻结静态画刷并复用单 `RectangleGeometry` 选区 Clip；
> - **#4 I/O 异步化与差异虚拟化**：截图与置顶贴图 PNG 编码原子落盘下沉 `Task.Run` 顺序队列；`ConflictDiffWindow` 改为虚拟化双 `ListBox` + 后台 Diff 计算；
> - **#5 启动延迟清理与全量规模基准**：`PruneExpiredRecoveryFiles()` 移出启动关键路径，100 便笺 + 1000 待办下冷启动仅 `843 ms`、收纳态工作集仅 `93.39 MB`。

---

## 3. 自动化单元测试与协作压力验证（17 / 17 通过）

运行 `dotnet test src/LuMemo.sln -c Release`：

1. `FrontMatterCodec_PreservesUnknownFieldsAndComments` — 未知 YAML 字段、注释、嵌套块与正文格式 100% 保真；
2. `TodoMarkdownHelper_TogglesInPlaceWithoutReordering` — 原位勾选待办自动附带完成日期 `(YYYY-MM-DD)` 且不打乱行顺序；
3. `WorkspaceStore_MergesNonOverlappingExternalFrontMatterAndLocalBody` — 外部 Agent 仅改状态、用户仅改正文时自动无冲突合并；
4. `WorkspaceStore_FreezesAutoSaveOnTrueBodyCollisionAndBacksUpOnResolve` — 同段碰撞时立即暂停自动保存（不覆盖磁盘），用户确认保留本地后自动将外部版本备份至 `recovery/`；
5. `WorkspaceStore_ScaleTest_100Notes1000TodosSearchAndOrphanCleanup` — 100 张便笺、1000 条待办加载检索与孤儿图片移入 `recovery/` 全部通过；
6. `StructuredBodyCodec_RoundTripsRichTextTodosTableAndCleanImageGallery` — 富文本、圆形待办、GFM 表格与底部纯净图库无损双向转换；
7. `CustomStatus_PreservesWireKeyAndResolvesCustomColorPalette` — 自定义状态名与色值无损持久化及配色派生；
8. `StructuredBodyCodec_NormalizesGappedFigureNumbersOnParse` — 删除中间截图后自动顺延重编 `图1 / 图2`；
9. `ReminderScheduler_HandlesRecurrenceWeekdaysSnoozeAndSingleWakeCatchUp` — 单次/每日/工作日（自动跳过周六周日）/每周重复、推迟 15 分/1 小时/24 小时、休眠唤醒仅补发一次与 `remind_repeat` / `remind_note` 无损读写；
10. `WorkspaceStore_ArchiveUnarchiveRecoveryRestoreAndRetentionPruning` — 归档与恢复、删除入 `recovery/` 与恢复、超过保留天数的过期回收文件自动清理；
11. `WorkspaceStore_ExportSingleNotePackageIncludesOnlyReferencedAssets` — 单篇便携 `.zip` 仅打包目标 Markdown 及实际引用图片，排除无关资产；
12. `WorkspaceStore_SimulatedCrashTempFileAndRapidSavesPreserveData` — 模拟崩溃残余 `.tmp` 文件过滤与 25 次连续原子落盘零丢失验证；
13. `MosaicPixelator_AveragesPixelsInsideRegionAndPreservesExterior` — BGRA32 真像素块马赛克算法正确均化目标区域像素且外部零污染；
14. `StructuredBodyCodec_RoundTripsTrailingProseAfterTodosAndTable` — 待办与表格下方续写尾段正文无损读写及尾段图片引用自动顺延重编；
15. `WorkspaceStore_SnapshotsCreateCapAndSafeRestoreBackupCurrent` — 断点快照创建、单篇滚动上限裁剪与回滚前自动备份当前版本；
16. `CliRunner_EndToEndJsonWorkflowCoversAllCommands` — `lumemo-cli` 全量 12 个 JSON 子命令端到端读写、提醒、快照与归档闭环；
17. `CollaborationStress_AlternatingDesktopAndCliEditsPreserveUnknownYamlAndBlockCollisions` — 10 轮桌面端与 CLI 高频交替协作无冲突合并、未知 YAML 字段全程保真与同段冲突阻塞覆盖验证。

## 工作区初始化、图片复制与项目图案回归（#14–#16）

本地环境为 Windows 10.0.26300 x64、.NET Desktop Runtime 10.0.16、SDK 10.0.405。使用普通 Release 构建，基线为 `4e3c0dd`。两个版本各使用一份基线示例工作区（3 篇便笺、3 个项目），以 `--benchmark-startup` 交替启动，每版预热一次，再取 7 次中位数。此项测量打开便笺后的启动开销，不包含截图复制过程。

| 指标 | 基线 | 本地修改后 |
| --- | ---: | ---: |
| 启动耗时 | 918 ms | 922 ms |
| 工作集 | 111.07 MB | 111.22 MB |
| 私用内存 | 54.20 MB | 54.21 MB |

另在隔离的 Windows 剪贴板中验证，图库复制的位图和 PNG 均保留 960 × 540 原始尺寸。置顶贴图可复制未保存的文字标注，复制后源文件可独占读写、删除。

## 截图选区拖拽（#17）

在上述环境中，保持进程级 `RenderMode.SoftwareOnly`，比较 #14–#16 本地体验版和 #17 修改版。隔离测试用固定种子生成一张 5120 × 1440 的 BGR32 位图，替代真实桌面。预热一次后，每种动作各回放 50 帧，每帧注入 16 个位置，然后处理待绘制坐标、执行布局并用 `RenderTargetBitmap` 重绘整个画面。下表为每帧耗时中位数。该测试用于比较强制全幅重绘的成本，无法代表实际显示帧率或输入到显示的延迟。

| 操作 | 修改前 | 修改后 | 选区更新次数（前 → 后） |
| --- | ---: | ---: | ---: |
| 框选 | 161.5 ms | 40.5 ms | 800 → 50 |
| 移动 | 163.2 ms | 35.9 ms | 800 → 50 |
| 缩放 | 173.4 ms | 31.3 ms | 800 → 50 |

压暗底图按每像素 4 字节占用临时内存，5120 × 1440 约 28.1 MiB。该测试中已提供截图时，预热后窗口构造耗时从 4 ms 增至 51 ms。另在隔离桌面上通过原生 BitBlt 连续打开和关闭 4 次 2560 × 2520 截图层，后三次打开时私用内存为 232.4、231.1、234.1 MiB，关闭约 1 秒后分别为 181.6、184.8、187.8 MiB。

单独在 WPF 窗口内连续注入 1,000 个位置，下一次 `CompositionTarget.Rendering` 只应用最后一个。已验证松手定稿、取消后无残留回调、8 个手柄、模拟 125% 和 150% 缩放下的裁剪尺寸、四种标注、撤销和三次连拍 PNG 原始像素。实际高回报率鼠标与异构 DPI 多屏的显示效果仍需实机体验。
