# TQA

Unity 编辑器中的本机 QA 服务。通过 HTTP 和 MCP 查询 TDebug 日志并调用 TControl 的输入和回放工具。

![TQA Unity 编辑器窗口](Documentation~/TQA.png)

## 安装

需要 Unity 6.3 或更高版本，以及已加入 PATH 的 Git。打开 `Window → Package Management → Package Manager`，从 `+` 菜单选择 **Install package from git URL**。 依次添加以下三个地址。先安装 TDebug 和 TControl，再安装 TQA。TControl 的输入配置见 [TControl README](https://github.com/TouMing-Game/TControl)。

```text
https://github.com/TouMing-Game/TDebug.git#v0.2.0
https://github.com/TouMing-Game/TControl.git#v0.1.0
https://github.com/TouMing-Game/TQA.git#v0.1.0
```

如果项目已有同一插件的 Assets 副本，迁移前请先备份，再移除旧副本，避免重复的程序集和资源 GUID。

## 使用

通过 `Window → TQA` 打开窗口，按需启用令牌保护并启动服务。服务启动后默认只读。

- AI 使用说明默认位于 `http://127.0.0.1:17861/`。
- MCP 客户端使用 Streamable HTTP，默认地址为 `http://127.0.0.1:17861/mcp`。
- 工具列表可按 TDebug、TControl、任务工具和关键词筛选，也可复制调用示例。
- 执行 TControl 写入时，保持 TControl 窗口打开，在 TQA 开启「允许控制」，并通过 `tcontrol_session` 取得租约。实际输入和回放需要播放模式。

## 声明式任务

任务模块开发版（本仓库 0.2.0）需要同时使用 TControl 0.2.0 源码。上面的 Git 标签安装命令对应已发布的 0.1.0。

通过「任务」页粘贴 spec JSON 后保存，选取已保存修订即可运行。HTTP 或 MCP 客户端先读 `tqa_task_inspect` 和 `tqa_task_validate`，再调用 `tqa_task_create` 保存，或用一个 `tqa_task_run` 启动。任务自动持有并释放输入租约，关闭任务页后继续执行。使用 `tqa_task_get` 读取输入回执和断言证据，取消时向 `tqa_task_cancel` 传具体 runId。

日志断言覆盖 TDebug 已提交历史。项目可注册 UI 和标量状态检查，按 `inspect` 的 targets 清单选择目标。输入任务需要前台播放和打开的 TControl 工作区。任务鼠标动作与隔离套件仍按后续开发阶段验收。

### 从服务发现任务格式

先读根地址或 `tdebug_get_skill`，核对项目和实例。HTTP 的 `/skills` 和 MCP 的 `tools/list` 都包含任务参数 Schema 和控制回执字段。使用 `tqa_task_inspect` 查询以下内容。

- `section=schema` 返回当前已实现的任务结构，取 `schema` 字段校验单份 spec。
- `section=examples` 返回观察、按键、触摸、布尔、触发和多步示例。仅观察模板无需项目目标，其他模板先读 `note` 并按实际场景调整。
- `section=targets` 和 `section=signals` 分别查询当前目标和已发布信号。
- `section=environment` 返回播放、焦点、权限、日志和工作区状态。纯观察看 `ready` 和 `blockers`，需要输入时看 `inputReady` 和 `inputBlockers`。
- `section=tasks` 和 `section=runs` 查看已保存任务与运行历史。列表从 `items` 读取，继续传 `offset=nextOffset` 直到没有下一页。

`tqa_task_validate` 和 `tqa_task_run` 都只接受一种定义来源，传内联 `spec` 或成对的 `taskId`、`revision`。任务写入使用独立的 `requestId`。输入任务自动管理租约，运行前先释放自己的手动租约。用 `tqa_task_get` 取证，报告状态 `Passed` 才代表测试通过。

### 运行时信号

业务程序集引用 `TQA.Runtime` 后，可在主线程调用 `TQA.Signals.SetBool("Battle.Ready", true)`、`TQA.Signals.SetTrigger("Battle.Started")` 和 `TQA.Signals.ResetTrigger("Battle.Started")`。仅编辑器采集。窗口「信号」页及 `tqa_task_inspect` 的 `section=signals` 可只读查看当前值、变更帧及消费帧。

```json
{
    "before": {
        "all": [
            { "bool": { "name": "Battle.Ready", "equals": true } },
            { "trigger": "Battle.Started" }
        ]
    }
}
```

`before` 支持单条信号以及与 UI、状态混用的单层 `all` 或 `any`。布尔值跨任务保留，未定义不会匹配 false。启动任务会清除旧触发。本轮重复触发合并，在动作放行时消费，`any` 只选第一个成立的分支。退出播放清空全部信号。
