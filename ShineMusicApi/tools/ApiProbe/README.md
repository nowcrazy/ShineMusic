# ApiProbe

.NET 10 控制台工具，替代 `smoke_real_api.py` 和 `e2e_upload_to_stream.py`，不依赖 Python 或应用项目程序集。

从仓库根目录运行：

```powershell
dotnet run --project ShineMusicApi/tools/ApiProbe -- smoke
dotnet run --project ShineMusicApi/tools/ApiProbe -- smoke --base http://127.0.0.1:5180
dotnet run --project ShineMusicApi/tools/ApiProbe -- upload-to-stream
```

`--base` 优先于环境变量 `SMOKE_BASE`，默认 `http://127.0.0.1:5180`。HTTP 请求禁用系统代理及自动重定向，凭据仅从环境变量 `SMOKE_ADMIN_USERNAME`、`SMOKE_ADMIN_PASSWORD` 读取；报告不打印密码、令牌或响应正文。Ctrl+C 取消当前检查。

## smoke

检查健康、匿名管理接口拒绝、正确/错误密码、管理查询、歌单创建读取清理、上传预检、聚合搜索和公共曲库分页。有凭据时使用唯一命名的测试歌单并在 finally 中删除。无凭据时执行三个匿名检查后退出 2；登录失败退出 1，不继续匿名执行写请求。外部依赖可接受原脚本中的非 5xx 降级状态，但所有 5xx 均失败。

## upload-to-stream

需要正在运行的 API、数据库、消息队列、处理上传的 Worker 和测试音频。通过 `SMOKE_TEST_AUDIO` 指定文件；未设置时向上查找仓库的 `logs/e2e-smoke.flac`。此模式会上传文件并保留本人曲库中的导入结果，建议在测试环境使用独有的测试音频。

旧 Python 脚本将用户上传项送到管理员导入审核/发布接口；当前管理员接口显式排除 `IsUserUpload`，因此该旧流程已无法适用当前业务。C# 工具按当前接口检查：

1. `POST /api/v1/me/uploads` 上传，确认 202、`batchId` 和 `queued.itemId`。
2. `GET /api/v1/me/uploads/{batchId}` 在最多 120 秒内轮询对应 item，要求 `published` 和有效 `trackId`。处理失败、人工确认或超时均失败。
3. `GET /api/v1/me/library` 确认新曲目出现在本人曲库。
4. 以登录身份请求新曲目的音频流，确认成功状态、音频 Content-Type 和非空内容。
5. 发送规范的 `Range: bytes=0-15`，要求 206、正确的 `Content-Range` 和恰好 16 字节。

该模式验证用户上传的私有入库和播放；公共候选审核/发布属于另一条业务流程，不把旧脚本的错误管理端调用移植过来。缺失 `trackId`、JSON 错误页或服务器忽略 Range 都不会算作通过。

退出码：0 = 所有步骤通过；1 = 验证失败、登录失败或缺少测试音频；2 = 缺少凭据或参数错误；130 = 用户取消。缺少凭据时退出 2，即使匿名部分失败，报告仍保留失败步骤。

自动回归测试位于 `../ToolTests`，使用受控 HTTP 响应验证请求、multipart、状态断言、轮询、清理及 Range；不向真实曲库写入：

```powershell
dotnet test ShineMusicApi/tools/ToolTests/ToolTests.csproj
```
