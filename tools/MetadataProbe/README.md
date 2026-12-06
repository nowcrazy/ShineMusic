# MetadataProbe

核对日期：2026-12-05。这个独立工具链接生产的封面获取、身份文本归一化和曲目身份匹配代码，用于小样本诊断；不启动 API、数据库、RabbitMQ 或业务导入任务。

## 构建与测试

安装 .NET 10 SDK 或支持 `net10.0` 的更新 SDK，从仓库根目录运行：

```powershell
dotnet build tools/MetadataProbe/MetadataProbe.csproj
dotnet test tools/MetadataProbe/MetadataProbe.Tests.csproj
```

测试项目链接正式的 `ArtworkFetcherMatchingTests.cs`，使用受控 HTTP 响应，不向真实 iTunes 发起请求。测试用例数量以当前测试发现结果为准。

## 真实网络诊断

从仓库根目录执行：

```powershell
dotnet run --project tools/MetadataProbe/MetadataProbe.csproj -- .artifacts/diagnostics/metadata-probe
```

工具按内置小样本匿名调用 iTunes，报告写入指定目录的 `metadata-probe.json`，封面可能写入其 `artwork/` 子目录。输出目录由调用者指定；示例目录已被 Git 忽略。需要保留既有证据时使用新目录。

报告中的 `success`、`error` 及返回元数据描述本次请求结果。网络、目录差异、曲目本地化、专辑或时长差异均可能影响结果；不将单次未命中解释为平台永久不可用，也不将小样本成功外推为全曲库正确率。

## 项目目录隔离

两个项目共享源码目录，`Directory.Build.props` 按项目名分别使用 `obj/MetadataProbe/`、`obj/MetadataProbe.Tests/` 及对应的 `bin/` 子目录，避免 NuGet 的 `project.assets.json` 相互覆盖。整个 `obj/`、`bin/` 被排除出默认源码收集，旧生成文件不会混入编译。

若 VS Code 的 C# Doctor 仍保留修复前的还原提示，先确认上面的构建与测试成功，再重新检查；必要时运行 `Developer: Reload Window` 刷新项目状态。

系统运行与配置说明见 [根 README](../../README.md)。
