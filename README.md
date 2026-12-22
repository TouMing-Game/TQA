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
- 工具列表可按 TDebug、TControl 和关键词筛选，也可复制调用示例。
- 执行 TControl 写入时，保持 TControl 窗口打开，在 TQA 开启「允许控制」，并通过 `tcontrol_session` 取得租约。实际输入和回放需要播放模式。
