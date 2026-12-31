# Lu-memo

**本地优先、极致轻量、面向人机协作的 Windows 桌面工作便笺。**

*Local-first, ultra-lightweight Windows desktop sticky notes designed for fast context resumption and human–AI agent collaboration.*

> **最新版本 [`v0.3.2`](https://github.com/doloveplayer/Lu-memo/releases/tag/v0.3.2) · 截图拖拽优化、图库复制原图、项目图案**
>
> Windows 原生 C# / WPF (.NET 10) 桌面端（`LuMemo.exe`）与本地 JSON CLI（`lumemo-cli.exe`）。[查看性能测试与回归记录](docs/BENCHMARKS.md)。

---

## 下载与快速上手（Windows 10/11 x64）

前往 **[GitHub Releases 最新版本页](https://github.com/doloveplayer/Lu-memo/releases/latest)** 直接下载绿色压缩包，解压后双击 `LuMemo.exe` 即可使用（无需安装器）：

| 发布包 | 适用人群 | 说明 |
| :--- | :--- | :--- |
| **`LuMemo-win-x64-standalone.zip`**（推荐） | **所有 Windows 10/11 x64 用户** | 免环境单文件独立版（约 95 MB），内置运行时，开箱即用 |
| **`LuMemo-win-x64-lite.zip`** | 已安装 .NET 10 Desktop Runtime 的机器 | 极简轻量单文件版（约 0.7 MB），功能完全一致 |
| **`SHA256SUMS.txt`** | 完整性校验 | 官方构建产出的 SHA-256 校验值 |

> **使用提示：**
> 1. 首次启动会弹出图形化工作区向导，可自由选择「本机指定目录」或「绿色便携模式（`.\WorkNotes\`）」，后续随时可在「设置」中切换。
> 2. 独立开源版本暂未购买商业代码签名证书，首次运行若遇 Windows SmartScreen 提示，可先核对 `SHA256SUMS.txt` 后点击「更多信息 → 仍要运行」，或按下方步骤自行从源码编译。

---

## v0.3.2 更新

- **截图选区更跟手**。按 `Ctrl + Alt + A` 框选、移动或缩放时，每帧只处理最新鼠标位置，松手时按最终位置裁剪。
- **图库一键复制原图**。悬停图片点击复制按钮，或右键选择「复制图片」。在置顶贴图上按 `Ctrl + C` 还能复制尚未保存的标注。
- **项目图案和 Emoji**。打开「工作区管理 → 项目管理」，为项目选择内置图案或输入一个 Emoji。收纳条、便笺与总览会同步显示，未设置图案的项目显示对齐的两字简称。
- **空工作区保持空白**。首次启动时取消创建欢迎便笺，或之后删除欢迎便笺，重启都不会自动补建。

## 为什么做 Lu-memo？

当多个任务并行推进，且工作频繁因编译/实验等待、额度暂停、人工审核或外部反馈而中断时，重新找回「刚才做到哪、下一步干什么、在等谁」往往比干活本身更耗精力。

Lu-memo **不是**重型项目管理系统，也不是庞大知识库，它只专注做好一件事：**用极低的系统开销，在十几秒内保存并恢复工作断点。**

## 核心特性与设计原则

- **极致轻量与单文件绿色便携**  
  面向 Windows 10/11 x64 原生架构，提供**单文件绿色便携版**（解压后仅 `LuMemo.exe` + `lumemo-cli.exe` + `README.md` + `LICENSE`）；内置**首次启动图形化工作区向导**、**单实例防双开自动唤起**与自定义多分辨率应用图标；无后台 AI 常驻、无账号、无遥测、无强制云端依赖。
- **Cupertino Glass · iOS 灵感风双主题 UI**  
  纯原生 WPF 三层资源字典（浅色 / 深色 / 跟随系统无闪烁实时换肤）与线性矢量图标，严守 `RenderMode.SoftwareOnly` 零 GPU Shader 性能红线；配套 Spotlight 风格总览（支持 `↑`/`↓`/`Enter` 键盘直达与分段筛选）、iOS 风格开关与双主题动态状态色板。
- **草稿区 + 项目区目录级隔离**  
  默认仅启用草稿区（`notes/草稿/`），按需增删改项目分组自动同步物理目录与同级 `./assets/` 截图并采用可读中文文件名；切换归属、重命名或删除分组时自动同步迁移文件、联动已打开图库与屏幕置顶贴图，零断链、零丢失。
- **可自由拖动的边缘收纳 + 「抽屉 + 图钉」悬浮窗与灵动岛状态胶囊**  
  收纳条支持展开态与贴边细条态（具备多显示器锚点锁定与统一右键菜单），可选 300ms 悬停不抢焦点；未钉住便笺切换自动收起，点击图钉可多张并列常驻桌面，折叠后收缩为 `34px` 随状态颜色动态染色的圆润胶囊（单击展开、拖动移动）。
- **零 Markdown 负担的极简编辑 + 内置连续截图与二次标注**  
  提供类似 Apple Notes 的**纯文本富文本编辑**（字号、颜色、加粗、斜体、删除线）、**圆形矢量待办列表**（原位划掉留日期、可一键折叠、支持在待办下方续写正文）与**可自由增删行列的极简表格**；内置原生轻量框选、**标注工具条（矩形框、实心箭头、真像素块马赛克、中文文字、撤销与复制）**及**极速连拍模式**（堆放至底部异步 Masonry 瀑布流图库，拖入正文生成轻量 `图N` 胶囊，支持单击内联放大、双击调系统查看器、独立置顶屏幕并二次标注保存）。底层仍自动落盘为标准 Markdown + GFM 表格。
- **便笺级零打扰提醒与工作区管理**  
  支持单次 / 每日 / 每个工作日 / 每周提醒，零轮询事件驱动调度 + 休眠唤醒单次补发，到期弹出不抢焦点的右下角交互通知；内置图形化项目管理、归档库、30 天回收站、孤儿图安全清理、整工作区与单篇便携 `.zip` 导出及全量会话布局恢复。
- **Markdown 唯一事实源、本地 JSON CLI & 断点快照回溯**  
  UTF-8 Markdown + YAML Front Matter 存储，无损保留未知字段；内置 **`lumemo-cli.exe`** 命令行工具（全命令输出可读 UTF-8 JSON，供脚本与授权本地 AI Agent 读写分组/状态/待办/提醒/归档/快照）；外部更新 ~1 秒刷新并亮未读蓝点，并发冲突时暂停自动保存（阻塞覆盖），提供**虚拟化并排差异对比窗**与**一键断点快照历史回溯**，未选/回滚前版本均自动备份至 `recovery/`。

## 技术路线

为了满足**极致启动速度、低常驻内存（多窗口单进程）、原生中文 IME 与不抢焦点边缘交互**的核心指标，Lu-memo 采用 **Windows 原生 C# / WPF (.NET 10)** 构建桌面端与共享核心库（`LuMemo.Core` + `LuMemo.App` + `LuMemo.Cli`），详见 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)。

## 从源码构建与运行（Windows 10/11 x64）

需要安装 [.NET 10 SDK](https://dotnet.microsoft.com/)（无需 Visual Studio 或 C++ Build Tools）：

```powershell
# 1. 运行全量 32 项单元测试（含工作区初始化、项目图案、截图暗幕、冲突阻塞、CLI 与快照）
dotnet test src/LuMemo.sln -c Release

# 2. 一键构建单文件绿色便携版（Standalone 免环境独立版 / Lite 轻量版）
.\scripts\build-release.ps1 -Mode All

# 3. 双击或命令行启动桌面应用（首次启动自动弹出图形化工作区选择向导）
.\publish\LuMemo-win-x64-standalone\LuMemo.exe
.\publish\LuMemo-win-x64-standalone\lumemo-cli.exe projects

# 4. 运行本机大规模与内存回落基准脚本（6 便笺 / 100 便笺 / 20 截图回落 / CLI 检索）
.\scripts\benchmark-phase3.ps1 -ExePath .\publish\LuMemo-win-x64-standalone\LuMemo.exe -CliPath .\publish\LuMemo-win-x64-standalone\lumemo-cli.exe
```

默认全局快捷键（均可在「设置」界面图形化自定义并实时检测本地/系统冲突）：
- `Ctrl + Alt + Space`：显示 / 隐藏屏幕边缘收纳条
- `Ctrl + Alt + N`：新建快速自由草稿
- `Ctrl + Alt + O`：打开 Spotlight 风格多项目与草稿总览（即打即搜）
- `Ctrl + Alt + A`：启动内置连续截图与标注（拖选自动存入图片栏，`Esc` 结束）

## 仓库结构

```text
Lu-memo/
├── README.md                  # 项目概览、下载入口、快速构建与快捷键
├── LICENSE                    # MIT 开源协议
├── CONTRIBUTING.md            # 贡献与协作规范
├── src/
│   ├── LuMemo.sln             # .NET 10 解决方案
│   ├── LuMemo.Core/           # 零 UI 依赖核心引擎（保真 Front Matter、分组隔离、原子写入、提醒、快照、马赛克）
│   ├── LuMemo.App/            # Windows 原生 WPF 桌面端（Cupertino Glass 双主题、边缘停靠、截屏标注、贴图二次编辑）
│   ├── LuMemo.Cli/            # 本地 JSON CLI（lumemo-cli.exe，面向脚本与授权本地 Agent）
│   └── LuMemo.Tests/          # xUnit 单元测试与并发/规模/CLI 压测（32 项）
├── scripts/
│   ├── build-release.ps1      # 单文件 Standalone / Lite 便携包一键构建脚本
│   ├── benchmark-phase1.ps1   # Phase 1 基础基准脚本
│   ├── benchmark-phase2.ps1   # Phase 2 基准脚本
│   └── benchmark-phase3.ps1   # Phase 3 100 便笺规模与 20 截图内存回落基准脚本
├── docs/
│   ├── ARCHITECTURE.md        # 系统架构、模块划分与技术选型决策 (ADR)
│   ├── BENCHMARKS.md          # 真实主机实测基准与可靠性报告
│   ├── CLI.md                 # lumemo-cli 本地 JSON CLI 使用手册
│   ├── DATA_FORMAT.md         # Markdown + YAML Front Matter 数据与 Agent 协作规范
│   └── ROADMAP.md             # 分阶段开发路线图与非目标边界
├── examples/
│   └── sample-workspace/      # 标准脱敏工作区与示例便笺
└── .github/
    ├── ISSUE_TEMPLATE/        # Issue 模板
    ├── dependabot.yml         # NuGet 与 GitHub Actions 自动依赖更新配置
    └── workflows/             # CI 测试构建、CodeQL 安全扫描与自动发版工作流
```

## 文档索引

- [性能与可靠性实测报告 (BENCHMARKS.md)](docs/BENCHMARKS.md) — 冷启动 / 常驻内存 / 空闲 CPU / 20 图回落与单元测试验证报告
- [本地 JSON CLI 手册 (CLI.md)](docs/CLI.md) — `lumemo-cli.exe` 全部子命令与 Agent 协作约定
- [数据与 Agent 协作规范 (DATA_FORMAT.md)](docs/DATA_FORMAT.md) — 目录隔离结构、Front Matter 字段、状态枚举、原子写入与冲突阻塞协议
- [架构设计与技术选型 (ARCHITECTURE.md)](docs/ARCHITECTURE.md) — 性能预算、原生架构方案与模块规划
- [开发路线图 (ROADMAP.md)](docs/ROADMAP.md) — 从原生原型到 MVP、截图增强与本地 CLI 的演进计划
- [示例工作区 (examples/sample-workspace/)](examples/sample-workspace/) — 可直接参考的目录布局与 Markdown 便笺样本

## 贡献与协议

欢迎提交 Issue 讨论需求边界、交互细节与工程实现建议，参与前请阅读 [CONTRIBUTING.md](CONTRIBUTING.md)。

本项目基于 [MIT License](LICENSE) 开源。
