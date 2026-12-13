将本仓克隆到 assembler/backend，打印协议库克隆到 assembler/agent（含 core 子目录）。用 .NET 10 SDK 运行 dotnet restore --locked-mode 和 dotnet publish。不得从仓库加载生产配置。构建与部署必须锁定两个提交。

## 四季讲义的合成回归

用同级目录中的教研工作台证据包。此测试只创建合成讲义、图片占位和模拟回复；不需要原版讲义、数据库或密钥。

```sh
# in assembler
dotnet run --project backend/tests/SeasonalCurriculum -- teaching/curriculum/coordinates-pilot.json
```

获授权的独立试验进程可追加 `--live-synthetic`，用进程的 LearningAi 配置跑真实 MiMo。实测时题库为空，不导入或传输历史题、教材、学生数据，不写生产草稿。试验构造的批准状态不落到正式证据包。不要从 GitHub Actions 载入生产凭据。
