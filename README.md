# Lu-memo

**本地优先、极致轻量、面向人机协作的 Windows 桌面工作便笺。**

*Local-first, ultra-lightweight Windows desktop sticky notes designed for fast context resumption and human–AI agent collaboration.*

> **项目当前状态：** `v0.1 — Specification & Repository Bootstrap`  
> 当前仓库已完成开源结构、Markdown 数据与协作规范及架构设计基线，下一步进入 Phase 1 原型验证与性能基准测试。

---

## 为什么做 Lu-memo？

当多个任务并行推进，且工作频繁因编译/实验等待、额度暂停、人工审核或外部反馈而中断时，重新找回「刚才做到哪、下一步干什么、在等谁」往往比干活本身更耗精力。

Lu-memo **不是**重型项目管理系统，也不是庞大知识库，它只专注做好一件事：**用极低的系统开销，在十几秒内保存并恢复工作断点。**

## 核心特性与设计原则

- **极致轻量与快速响应**  
  默认纯本地运行、无后台 AI 模型常驻、无账号与遥测、无强制云端依赖；面向 Windows 10/11 x64 原生架构，追求秒开级启动与极低常驻内存占用。
- **屏幕边缘收纳 + 独立悬浮便笺 + 轻量总览**  
  默认贴边隐藏不占屏幕，支持快捷唤出、置顶/取消置顶、自由拖拽缩放、悬停不抢焦点、系统托盘常驻及多显示器高 DPI 适配。
- **Markdown 为唯一事实源（Single Source of Truth）**  
  所有便笺以标准 UTF-8 Markdown + YAML Front Matter 存储在用户自定义目录中，不绑定专有数据库，卸载程序不丢失任何笔记；支持 `Ctrl+V` 粘贴截图并以标准相对路径保存，任何 Markdown 编辑器均可直接打开。
- **人机双向协作与冲突保护**  
  人类在桌面端随手记录，获得本地目录授权的外部编辑器或 AI Agent 可直接读写同一份标准化文件；内置防抖原子写回、保留未知字段、局部合并与冲突副本保护，不静默覆盖用户内容。
- **清晰克制的界面**  
  聚焦「状态、最近进度、下一步、阻塞/等待原因、待办勾选、截图与链接」，支持深/浅色模式与原生中文输入法。

## 规划技术路线

为了满足**极致启动速度、低常驻内存（多窗口单进程）、原生中文 IME 与不抢焦点边缘交互**的核心指标，Lu-memo 拟采用 **Windows 原生 C# / WPF (.NET)** 作为桌面端与共享核心库（`LuMemo.Core` + `LuMemo.App` + 后续 `LuMemo.Cli`）的主要技术路线，并将在 Phase 1 原型阶段进行实测验证与公开基准汇报。

详见 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)。

## 仓库结构

```text
Lu-memo/
├── README.md                  # 项目概览与定位
├── LICENSE                    # MIT 开源协议
├── CONTRIBUTING.md            # 贡献与协作规范
├── docs/
│   ├── ARCHITECTURE.md        # 系统架构、模块划分与技术选型决策 (ADR)
│   ├── DATA_FORMAT.md         # Markdown + YAML Front Matter 数据与 Agent 协作规范
│   └── ROADMAP.md             # 分阶段开发路线图与非目标边界
├── examples/
│   └── sample-workspace/      # 标准脱敏工作区与示例便笺
└── .github/
    └── ISSUE_TEMPLATE/        # Issue 模板
```

## 文档索引

- [数据与 Agent 协作规范 (DATA_FORMAT.md)](docs/DATA_FORMAT.md) — 目录结构、Front Matter 字段、状态枚举、原子写入与冲突保护协议
- [架构设计与技术选型 (ARCHITECTURE.md)](docs/ARCHITECTURE.md) — 性能预算、原生架构方案与模块规划
- [开发路线图 (ROADMAP.md)](docs/ROADMAP.md) — 从原生原型到 MVP 与本地 CLI 的演进计划
- [示例工作区 (examples/sample-workspace/)](examples/sample-workspace/) — 可直接参考的目录布局与 Markdown 便笺样本

## 贡献与协议

欢迎提交 Issue 讨论需求边界、交互细节与工程实现建议，参与前请阅读 [CONTRIBUTING.md](CONTRIBUTING.md)。

本项目基于 [MIT License](LICENSE) 开源。
