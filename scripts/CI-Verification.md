# 本地 CI 验证记录

记录日期：2026-12-08。时间统一使用 UTC+08:00。

本页保存已完成运行的结果与验证边界，供后续提交和排查时追溯。日常命令、模式选择和环境要求见[根 README](../README.md#提交前-ci-预检)，后端单独复现见[隔离测试说明](Test-Backend.README.md)。原始 summary 和测试报告属于临时产物，不提交到源码仓库；以下摘录保留其关键字段。

## 2026-12-08：full、scale 与浏览器回归收尾

### 已完成的运行

通过记录来自本机 Windows 的统一入口 `Invoke-CI.ps1`。原会话使用事先生成的计划执行 `-PlanPath <本轮计划路径> -RunTimeoutMinutes 240`；`full` 和 `scale` 分别运行。

| 模式 | summary 落盘时间 | 入口内部计时 | outcome | planComplete | sourceValidated |
|---|---|---:|---|---|---|
| `full` | 2026-12-08 10:02:25 | 869.726 秒 | `Passed` | `true` | `true` |
| `scale` | 2026-12-08 10:07:47 | 238.880 秒 | `Passed` | `true` | `true` |

耗时取自 summary 的 `seconds`，不包含外层启动器的全部耗时，也不作为以后运行的固定基线。

| 已执行模块 | 结果 | 模块计时 | 验证范围 |
|---|---|---:|---|
| `contracts` | `Passed` | 32.773 秒 | CI 计划、过期计划、契约影响与测试分组回归；同一生成器检查 App/Web 两份契约 |
| `api` | `Passed` | 477.452 秒 | 后端 Release 构建与分析器、隔离 PostgreSQL 非规模测试、`ToolTests` |
| `app` | `Passed` | 91.220 秒 | App 类型、行为、国际化检查及生产构建 |
| `web` | `Passed` | 122.374 秒 | Web 类型、行为检查及生产构建 |
| `e2e` | `Passed` | 129.065 秒 | Playwright Chromium 安装及 App H5 移动端、桌面端浏览器回归 |
| `scale` | `Passed` | 237.833 秒 | 后端 Release 构建及隔离 PostgreSQL `Category=Scale` 测试 |

前五项属于 `full`，最后一项属于独立的 `scale`。`full` 不包含规模用例；不能仅凭 `full` 成功推断 `scale` 成功。summary 记录到模块级，本页不据此推算测试数量。

### 原始证据与源码指纹

原始摘要位于本机系统临时目录的 `shinemusic-ci/82DCDF19AC4DE0C1/`：

- `full`：`summary-f030ae6f54374238b6f0a39886efd79b.json`。
- `scale`：`summary-2e322ac6a83b48bbb5151e47992a2a4f.json`。

两份摘要均记录以下相同的源码标识：

```text
head   = ef02f274ed01c7e8411a1e2e8ad15552db6b6475
digest = 7C293A03219BB240B100C55699859E3B7E2F681D868B3667D25ADC4BB9338F98
```

`head` 是当时检出的提交，不能单独代表已验证内容：当时工作区仍有未提交的业务改动。`digest` 还覆盖已跟踪差异和未忽略的未跟踪文件，与 `Invoke-CI.ps1` 的 `Get-CISourceStamp` 规则一致。

收尾时已重新计算工作区指纹，并与两份成功记录匹配。跨运行时复算曾出现不一致；使用与原逻辑一致的字符串排序后，HEAD 和 digest 均匹配。因此，上个会话单独出现的 `SnapshotFiles=1`、`SourceDrift=1` 计数不作为源码漂移结论。原会话 scratch 已不可用，复核依据是仍保存的 summary 及重新计算的指纹。

### 资源清理与工作区检查

收尾时已执行并确认：

- `git diff --check` 退出码为 0，没有空白错误；Git 的 LF/CRLF 提示不属于检查失败。
- `shinemusic-test-*` 测试容器无残留，CI 与测试进程无残留。
- `ShineMusicApi/obj/ci` 隔离编译产物已手动清理，既有业务修改保留。

`obj/ci` 是 CI 使用的可复用编译缓存，正常运行不保证自动删除；上述删除是本次收尾动作。清理后下一次运行需要重新生成编译产物。

### 本次文档补记与验证边界

2026-12-08 补记本页，并同步根 README、后端测试说明和本机 `docs/CI与GitHub提交流程.md`。文档更新按当前工作流、维护脚本和保存的 summary 核对，不为文档修改重复运行整套 `full`、`scale`。

上述指纹匹配发生在本次文档补记之前。修改根 README、脚本说明或新增本页也会改变源码指纹；再次执行保存的计划前应重新生成计划。历史通过记录不能描述为文档更新后又完成了一轮 CI。

本记录覆盖当时的本地自动化检查。GitHub Ubuntu 对应提交的运行结果未核验；真实平台账号、上传播放链路和 Android/iOS 真机能力不属于本轮自动化验收。未执行提交或推送。
