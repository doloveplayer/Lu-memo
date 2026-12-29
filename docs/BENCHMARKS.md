# Lu-memo 性能与可靠性实测报告 (Benchmarks)

本报告记录在真实 Windows 11 x64 主机上对 **Phase 1 原生原型（v0.1）** 执行的实测数据、优化对照与测试脚本。

---

## 1. 测试环境与条件

| 项目 | 参数 |
|---|---|
| 操作系统 | Microsoft Windows 11 Pro (`10.0.26300`, x64) |
| 处理器 | Intel(R) Core(TM) i7-14700K (28 logical cores) |
| 运行时 / SDK | .NET 10.0.405 (`Microsoft.WindowsDesktop.App 10.0.16`) |
| 测试构建 | `dotnet publish -c Release -r win-x64 --no-self-contained -p:PublishReadyToRun=true` |
| 测试数据集 | 6 张活跃便笺（5 张项目断点便笺 + 1 张自由草稿） |
| 测量脚本 | [`scripts/benchmark-phase1.ps1`](../scripts/benchmark-phase1.ps1) |

---

## 2. Phase 1 实测数据与架构瘦身对照

首轮原型曾短暂引入 `UseWindowsForms=true` 与 WPF `DropShadowEffect`，剖析进程模块后发现该组合会额外拉起 WinForms/GDI+ 以及 GPU Direct3D9 着色器编译管道（如 `igc64.dll`、`igd9dxva64.dll`、`D3DCompiler_47_cor3.dll`）。通过替换为**纯 Win32 P/Invoke 托盘/截屏/多屏 API + 2D 矢量软件渲染 + 分层边框阴影 + ReadyToRun**，实测结果如下：

| 指标 | 优化前（WinForms + D3D9） | 优化后（纯 Win32 + 2D 矢量 + R2R） | 工程目标 | 结果 |
|---|---|---|---|---|
| 冷启动中位数（5 次，进程创建至首帧就绪） | ~1073 ms（壁钟） | **737 ms**（711–838 ms） | ≤ 1500 ms（力争 < 800 ms） | ✅ 通过 |
| 常驻总工作集内存（6 便笺收纳态，含子进程） | 128.52 MB | **90.23 MB** | ≤ 100 MB（上限 ≤ 150 MB） | ✅ 通过 |
| 常驻私用内存（Private Memory，收纳态） | 70.00 MB | **44.93 MB** | 越低越好 | ✅ 通过 |
| 子进程数 | 0 | **0**（纯单进程） | 单进程优先 | ✅ 通过 |
| 后台空闲 CPU（15 秒采样均值） | 0.108% | **0.000%** | ≤ 0.5% | ✅ 通过 |
| 便携构建核心体积（不含 .NET 共享运行时） | — | **~527 KB** | 绿色便携 | ✅ 通过 |

> **说明：** 冷启动 5 次采样（包含创建并渲染边缘收纳条 + 展开首张可编辑便笺）分别为 `838 ms / 737 ms / 721 ms / 711 ms / 743 ms`，中位数 `737 ms`。工作态（同时展开主便笺 + 边缘收纳条）工作集约 `105 MB`，收回收纳态回落至 `90.23 MB`。

---

## 3. 自动化单元测试与规模验证（5 / 5 通过）

运行 `dotnet test src/LuMemo.sln -c Release`：

- `FrontMatterCodec_PreservesUnknownFieldsAndComments` — 未知 YAML 字段、注释、嵌套块与正文格式 100% 保真；
- `TodoMarkdownHelper_TogglesInPlaceWithoutReordering` — 原位勾选待办自动附带完成日期 `(YYYY-MM-DD)` 且不打乱行顺序；
- `WorkspaceStore_MergesNonOverlappingExternalFrontMatterAndLocalBody` — 外部 Agent 仅改状态、用户仅改正文时自动无冲突合并；
- `WorkspaceStore_FreezesAutoSaveOnTrueBodyCollisionAndBacksUpOnResolve` — 同段碰撞时立即暂停自动保存（不覆盖磁盘），用户确认保留本地后自动将外部版本备份至 `recovery/`；
- `WorkspaceStore_ScaleTest_100Notes1000TodosSearchAndOrphanCleanup` — 100 张便笺、1000 条待办加载检索与孤儿图片移入 `recovery/` 全部通过。

---

## 4. 已知限制与 Phase 2 待补齐项

以下能力属于 Phase 2（MVP）与 Phase 2.5（P0.5）范围，当前 Phase 1 原型中尚未实现或仅为基础形态：
- 便笺级定时提醒调度器与休眠唤醒补发逻辑（当前仅解析和展示 `remind_at` 字段及逾期标记）；
- 内置截图的基础标注工具条（矩形框 / 箭头 / 马赛克 / 文字，规划在 P0.5）；
- 首次启动图形化工作区向导、开机自启开关、系统深/浅色自动切换及 5 分钟长时空闲 CPU 回归；
- 并排可视化差异对比窗口（当前冲突条提供「保留我的 / 采用外部 / 查看外部全文」三项）。
