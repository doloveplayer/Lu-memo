# Lu-memo

**本地优先、极致轻量、面向人机协作的 Windows 桌面工作便笺。**

*Local-first, ultra-lightweight Windows desktop sticky notes designed for fast context resumption and human–AI agent collaboration.*

> **项目当前状态：** `v0.2.5 — Phase 2 + Phase 2.5 Accepted`  
> 已完成 Windows 原生 C# / WPF (.NET 10) **Phase 2 MVP 与 Phase 2.5 内置截图标注 / 贴图二次编辑**并通过真实主机基准实测：**冷启动中位数 `756 ms`**、**6 便笺收纳态工作集 `91.77 MB`（私用 `45.45 MB`，0 子进程）**、**空闲 CPU `0%`**、**14 / 14 单元测试全通**。下一步推进 Phase 3（本地 JSON CLI `lumemo` 与断点快照）。

---

## 为什么做 Lu-memo？

当多个任务并行推进，且工作频繁因编译/实验等待、额度暂停、人工审核或外部反馈而中断时，重新找回「刚才做到哪、下一步干什么、在等谁」往往比干活本身更耗精力。

Lu-memo **不是**重型项目管理系统，也不是庞大知识库，它只专注做好一件事：**用极低的系统开销，在十几秒内保存并恢复工作断点。**

## 核心特性与设计原则

- **极致轻量与绿色便携**  
  面向 Windows 10/11 x64 原生架构，首版主打绿色便携版 `.zip`（解压即用、全相对路径，拷入 U 盘或同步盘无缝迁移）；无后台 AI 常驻、无账号、无遥测、无强制云端依赖。
- **草稿区 + 项目区双轨**  
  随时按快捷键随手记自由草稿（无需强制选项目，默认折叠断点头保持极简手感），需要时一键绑定到任意自定义项目；所有活跃便笺扁平存储在 `notes/` 下，切换归属永不断链。
- **可自由拖动的边缘收纳 + 「抽屉 + 图钉」悬浮窗与状态色折叠胶囊**  
  收纳条默认贴屏幕右侧中段并支持自由拖动至任意边缘，默认点击/快捷键唤出（可选 300ms 悬停不抢焦点）；未钉住便笺切换自动收起，点击 `📌` 可多张并列常驻桌面，折叠后向左上角收缩为随状态颜色自然染色的圆润胶囊（`● 标题 · 状态`，单击展开、拖动移动）。
- **零 Markdown 负担的极简编辑 + 内置连续截图与二次标注**  
  用户无需手写任何 Markdown 语法：提供类似 Apple Notes 的**纯文本富文本编辑**（字号、颜色、加粗、斜体、删除线）、**圆形待办列表**（原位划掉留日期、可一键折叠、支持在待办下方继续书写正文）与**可自由增删行列的极简表格**；内置原生轻量框选、**基础标注工具条（矩形框、实心箭头、真实像素块马赛克、中文文字、撤销与复制）**及**极速连拍模式**（堆放至底部 Masonry 瀑布流图库，按需拖入正文生成极简 `图N` 胶囊，支持单击内联放大、双击调 Windows 默认照片查看器、`📌` 独立置顶屏幕并支持在贴图上二次标注保存）。底层仍自动落盘为标准 Markdown + GFM 表格。
- **便笺级本地提醒、工作区管理与深浅动态主题**  
  支持单次 / 每日 / 每个工作日 / 每周提醒，零轮询事件驱动调度 + 休眠唤醒单次补发，到期弹出不抢焦点的右下角交互通知（一键打开 / 推迟 15 分 / 1 小时 / 明天 / 完成）；内置图形化项目管理、归档库、30 天回收站、孤儿图安全清理、整工作区与单篇便携 `.zip` 导出、全量会话布局重启恢复及系统 / 浅色 / 深色动态切换。
- **Markdown 唯一事实源 & 人机双向协作**  
  UTF-8 Markdown + YAML Front Matter 存储，保留未知字段；外部编辑器或授权本地 Agent 修改后 ~1 秒刷新并亮未读蓝点，并发冲突时弹出冲突条并**暂停自动保存（阻塞覆盖）**，提供**并排可视化差异对比窗**，未选版本自动备份至 `recovery/`。

## 规划技术路线

为了满足**极致启动速度、低常驻内存（单进程多窗口）、原生中文 IME、不抢焦点边缘交互及内置轻量截屏**的核心指标，Lu-memo 采用 **Windows 原生 C# / WPF (.NET LTS)** 架构（`LuMemo.Core` + `LuMemo.App` + 后续 `LuMemo.Cli`），并将在 Phase 1 原型阶段公开实测启动与内存基准数据。

详见 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)。

## 快速构建与运行（Windows 10/11 x64）

需要安装 [.NET 10 SDK](https://dotnet.microsoft.com/)（无需 Visual Studio 或 C++ Build Tools）：

```powershell
# 1. 运行核心单元测试（含未知字段保真、冲突阻塞、100 便笺 / 1000 待办规模测试）
dotnet test src/LuMemo.sln -c Release

# 2. 发布便携版（开启 ReadyToRun）
dotnet publish src/LuMemo.App/LuMemo.App.csproj -c Release -r win-x64 --no-self-contained -p:PublishReadyToRun=true -o publish/portable-win-x64

# 3. 启动桌面应用（可选 --workspace 指定本地便笺目录）
.\publish\portable-win-x64\LuMemo.exe --workspace .\local-workspace

# 4. 运行本机性能基准测量脚本（含冷启动 / 常驻内存 / 空闲 CPU / 20 截图内存）
.\scripts\benchmark-phase2.ps1 -ExePath .\publish\portable-win-x64\LuMemo.exe
```

默认全局快捷键（均可在「设置」界面图形化自定义并实时检测冲突）：
- `Ctrl + Alt + Space`：显示 / 隐藏屏幕边缘收纳条
- `Ctrl + Alt + N`：新建快速自由草稿
- `Ctrl + Alt + O`：打开多项目与草稿总览（即打即搜）
- `Ctrl + Alt + A`：启动内置连续截图（拖选自动存入图片栏，`Esc` 结束）

## 仓库结构

```text
Lu-memo/
├── README.md                  # 项目概览、快速构建与快捷键
├── LICENSE                    # MIT 开源协议
├── CONTRIBUTING.md            # 贡献与协作规范
├── src/
│   ├── LuMemo.sln             # .NET 10 解决方案
│   ├── LuMemo.Core/           # 零 UI 依赖核心引擎（保真 Front Matter、原子写入、冲突阻塞、检索）
│   ├── LuMemo.App/            # Windows 原生 WPF 桌面端（纯 Win32 托盘/边缘停靠/连续截图）
│   └── LuMemo.Tests/          # xUnit 单元测试与并发/规模测试
├── scripts/
│   └── benchmark-phase1.ps1   # 真实主机启动/内存/CPU 基准测试脚本
├── docs/
│   ├── ARCHITECTURE.md        # 系统架构、模块划分与技术选型决策 (ADR)
│   ├── BENCHMARKS.md          # Phase 1 真实主机实测基准报告
│   ├── DATA_FORMAT.md         # Markdown + YAML Front Matter 数据与 Agent 协作规范
│   └── ROADMAP.md             # 分阶段开发路线图与非目标边界
├── examples/
│   └── sample-workspace/      # 标准脱敏工作区（含项目断点与自由草稿示例）
└── .github/
    └── ISSUE_TEMPLATE/        # Issue 模板
```

## 文档索引

- [性能与可靠性实测报告 (BENCHMARKS.md)](docs/BENCHMARKS.md) — Phase 2 冷启动 `756ms` / 内存 `91.8MB` / 空闲 CPU `0%` / 12 项核心单测实测报告
- [数据与 Agent 协作规范 (DATA_FORMAT.md)](docs/DATA_FORMAT.md) — 目录结构、Front Matter 字段、状态枚举、原子写入与冲突阻塞协议
- [架构设计与技术选型 (ARCHITECTURE.md)](docs/ARCHITECTURE.md) — 性能预算、原生架构方案与模块规划
- [开发路线图 (ROADMAP.md)](docs/ROADMAP.md) — 从原生原型到 MVP、截图增强与本地 CLI 的演进计划
- [示例工作区 (examples/sample-workspace/)](examples/sample-workspace/) — 可直接参考的目录布局与 Markdown 便笺样本

## 贡献与协议

欢迎提交 Issue 讨论需求边界、交互细节与工程实现建议，参与前请阅读 [CONTRIBUTING.md](CONTRIBUTING.md)。

本项目基于 [MIT License](LICENSE) 开源。
