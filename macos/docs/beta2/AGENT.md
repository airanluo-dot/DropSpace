# 在 Mac 上连接 DropSpace 和本地 Agent

适用于 macOS 0.1.0 Beta 2。打开 DropSpace，完成首次使用的隐私选择，并让应用保持运行。每个绑定各自授权访问工作区，建议为不同 Agent 分别创建绑定，方便随时撤销。

## 使用设置页配对

1. 在 **设置 → Agent 连接** 输入便于识别的名称，点 **创建配对密钥**。
2. 点 **复制 Skill 安装提示词**。把整段提示词交给可信的本地 Agent。它包含配对密钥、随应用安装的说明文件路径、原生助手路径、绑定 ID 和端点文件路径。密钥只能使用一次，有效期为 30 分钟。复制时使用本机剪贴板，并标明内容为临时及隐藏。不要把提示词发到公开对话、工单或日志。
3. Agent 按提示词通过标准输入将密钥交给助手。配对成功后，授权保存在这台 Mac 的钥匙串里。设置页中的该条记录显示 **已配对 · 已授权访问**。
4. 对支持 MCP 的客户端，在该绑定旁点 **复制 MCP 配置**，把 `mcpServers.dropspace` 添加到客户端的本地服务器配置，保留原有服务器。客户端只接受独立的命令和参数时，分别使用 `command` 和 `args`。更改应用的安装位置后请重新复制配置。

配置不含密钥。能以相同 macOS 用户身份运行助手并使用已配对参数的程序可能使用该授权，请将配置留在可信的本地客户端。MCP 和命令行共用授权。使用 MCP 时先请求 `tools/list` 读取正在运行的应用实际提供的命令，再通过 `tools/call` 传递相应参数。

## 从终端核对

以 macOS 自带的 zsh 为例。把 `client`、`binding` 和 `endpoint` 替换为设置页给出的实际值。开发预览与正式安装可能使用不同的端点文件。

```zsh
client="/Applications/DropSpace.app/Contents/Helpers/DropSpaceAgentClient"
binding="替换为绑定 UUID"
endpoint="$HOME/Library/Application Support/DropSpace/macOS/Agent/endpoint.json"
ds_args=(--binding-id "$binding" --endpoint-file "$endpoint")

"$client" --version
"$client" --help
"$client" status "${ds_args[@]}"
"$client" catalog "${ds_args[@]}"
```

如果没有让 Agent 自行配对，可先在本地运行以下命令。出现提示时只粘贴密钥，不含引号。终端会隐藏输入，密钥不会写入命令参数或命令历史。完成后再次运行上面的 `status`，确认结果中的 `status` 为 `authorized`。

```zsh
read -rs 'pairing_key?一次性配对密钥 '
printf '\n'
printf '{"pairingKey":"%s"}\n' "$pairing_key" | "$client" pair "${ds_args[@]}"
unset pairing_key
```

可以先读取应用状态，然后打开最近文件页。切换到最近文件页会清空旧的搜索与筛选条件，不会启用任何监听目录。最后一行生成与设置页相同的 MCP 配置。

```zsh
printf '%s\n' '{"command":"app.state","arguments":{}}' | "$client" execute "${ds_args[@]}"
printf '%s\n' '{"command":"windows.navigate","arguments":{"section":"Recent"}}' | "$client" execute "${ds_args[@]}"
"$client" mcp-config "${ds_args[@]}"
```

`execute` 每次通过标准输入接收一个 UTF-8 JSON 对象，输入结束后返回结果。导航页名称区分大小写，支持 `Space`、`Clipboard`、`Pinned`、`Recent`、`Music` 和 `Settings`。偏好设置先用 `settings.get` 查询，再以 `settings.patch` 提交必需的字段。可见系统横幅、屏幕取样和辅助功能等权限只能在本机决定。录屏及共享屏幕时仍应留意屏幕上的可见内容。

## 确认与撤销

- 收到 `requested` 或 `pending_confirmation` 时，请在 DropSpace 查看执行进度或确认对话框。网络中断或超时后先查状态，避免重复提交。
- 若提示 `not_paired`，请核对当前 macOS 用户、绑定 ID 和端点文件。若应用未运行，请先打开 DropSpace。已过期、已撤销或无法再次使用的密钥需要重新创建。
- 在 **设置 → Agent 连接** 找到对应记录，点 **撤销访问**。新请求将被拒绝，仍在进行的接口请求会被取消。已经发生的修改和应用接手的后台任务会保留。最后从客户端配置中移除该服务器。
