# Contributing to Lu-memo

感谢你关注并参与 **Lu-memo** 的长期建设！为了保持项目的极致轻量、高可靠与本地优先特质，贡献代码或文档时请遵循以下约定。

## 1. 核心工程准则

1. **性能与轻量优先**：避免引入重型运行时、后台常驻推理服务或与便笺无关的复杂依赖；涉及窗口渲染、文件监听、图片加载的改动需附带启动耗时与内存对比数据。
2. **Markdown 唯一事实源**：禁止引入脱离 Markdown 文件的专有业务数据库；任何元数据扩展都应兼容既有 Front Matter 规范并保留未知字段。
3. **数据安全优先**：写入路径必须遵循同目录临时文件 + 原子替换；遇到并发修改或解析异常时，优先保护用户数据不丢失，禁止静默覆盖。
4. **隐私与边界**：默认零联网、零遥测；严禁将个人工作区、真实客户信息、私钥凭据或私有文档提交到仓库中。

## 2. 分支与提交规范

推荐使用 [Conventional Commits](https://www.conventionalcommits.org/) 风格：

- `feat:` 新增功能（如 `feat(dock): add edge auto-hide toggle`）
- `fix:` 缺陷修复（如 `fix(sync): prevent duplicate watcher reload on self-save`）
- `perf:` 启动/内存/渲染性能优化
- `docs:` 文档与规范更新
- `test:` 单元测试、并发/异常恢复测试与基准脚本
- `chore:` 构建配置、CI 或依赖维护

## 3. 提交前自检

- 确认未包含任何个人工作区文件、私有 PRD、本地配置或敏感信息。
- 如修改数据格式或协作协议，请同步更新 `docs/DATA_FORMAT.md` 与 `examples/sample-workspace/`。
- 如修改性能敏感路径，请记录测试环境（Windows 版本、运行时版本、测试规模与前后数据）。
