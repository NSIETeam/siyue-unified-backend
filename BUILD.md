将本仓克隆到 assembler/backend，打印协议库克隆到 assembler/agent（含 core 子目录）。用 .NET 10 SDK 运行 dotnet restore --locked-mode 和 dotnet publish。不得从仓库加载生产配置。构建与部署必须锁定两个提交。

## 四季讲义的合成回归

用同级目录中的教研工作台证据包。此测试只创建合成讲义、图片占位和模拟回复；不需要原版讲义、数据库或密钥。

```sh
# in assembler
dotnet run --project backend/tests/SeasonalCurriculum -- teaching/curriculum/coordinates-pilot.json
```

获授权的独立试验进程可追加 `--live-synthetic`，用进程的 LearningAi 配置跑真实 MiMo。实测时题库为空，不导入或传输历史题、教材、学生数据，不写生产草稿。试验构造的批准状态不落到正式证据包。不要从 GitHub Actions 载入生产凭据。

### 旧题本地抽检

`--local-archive` 只用于获授权的试点 8 条草稿，使用本机私有目录，进行摘要校验和候选、混编、拒用、回退逻辑验证。HTTP 响应为进程内模拟，不载入环境凭据，不连接 MiMo，不写回题库：

```sh
dotnet run --project backend/tests/SeasonalCurriculum -- teaching/curriculum/coordinates-pilot.json \
  --local-archive /path/to/private/library /path/to/private/coordinates-tags.draft.json
```

只启用知识点卡、暂不授权旧题云端复用时，配置证据包但不设置 `SeasonalHandouts:CurriculumTags`。绑定卡走完整自编与独立复核；已有未绑定大纲仍用旧流程。

## 地区课位与讲义资料格式回归

`dotnet run --project backend/tests/RegionalShelf` 验证分类别名、保留独立校区和学段、只在来源一致且无歧义时合并文件展示、地区课位拼接、旧课位兼容及大纲保存。测试只用合成数据。

线上发布从已在用的源码基线构建；比较 `Siyue.Server.deps.json`、`Siyue.Server.runtimeconfig.json`，排空队列再同步切换 API 与 Worker。上线后核对两个进程实际映射相同的当前 DLL，不能只看磁盘版本。
