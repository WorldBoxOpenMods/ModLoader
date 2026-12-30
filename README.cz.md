<h1 align="center">
  <img src="https://raw.githubusercontent.com/WorldBoxOpenMods/ModLoader/master/resources/logo.png" alt="logo" width="200">
  <br/>
  NeoModLoader
</h1>

<p align="center">
  <a href="https://github.com/WorldBoxOpenMods/ModLoader/blob/master/README.cz.md"><img alt="zh" src="https://img.shields.io/badge/切换语言-简体中文-red.svg"></a>
  <a href="https://github.com/WorldBoxOpenMods/ModLoader/blob/master/README.md"><img alt="en" src="https://img.shields.io/badge/Change Language-English-green.svg"></a>
<br/>
    <small><small>图标由微软Image Creator于2023/10/13生成, 如有侵权联系更换</small></small>
</p>

为[Worldbox](http://www.superworldbox.com/)提供继[NCMS](https://denq04.github.io/ncms/)后的新模组加载器, 简称NML.
详细介绍见[Gitbook](https://markamibox.github.io/worldbox-modding-box/#/index)

<h2 align="center"> 预览 </h2>


<h2 align="center">
    安装方法
</h2>

### 一键安装(仅限Windows)

链接: https://pan.baidu.com/s/17YB5QRHPsDdQrbMwh908uA?pwd=e9cn 提取码: e9cn 仅Windows可用

### 手动安装

1. 下载NeoModLoader.dll(和NeoModLoader.pdb)放入GAMEPATH/worldbox_Data/StreamingAssets/mods文件夹
2. 删除NCMS_memload.dll (它们可以同时安装, 但不推荐)
3. 在开启实验模式的情况下启动游戏

推荐在创意工坊订阅该加载器以便自动更新(自动更新只有当该加载器已安装才会生效)

### 内置 MCP 调试服务

MCP 默认关闭。直接给每个 WorldBox 副本传启动参数即可并行调试。两个副本可以共用同一份配置，命令行只影响当前进程。

```sh
./game-a/worldbox --debug=readonly
./game-b/worldbox --debug=full
```

单独传 `--debug` 沿用配置中的权限。`--debug=off` 可为本次启动关闭服务。首次加载 NML 后，游戏存档目录中的 `mods_config/NeoModLoader.MCP.json` 默认为

```json
{
  "enabled": false,
  "port": 0,
  "access": "readonly"
}
```

- `enabled` 为 `true` 时自动启动服务。`port` 为 `0` 时由系统分配空闲端口。可用 `--mcp-port=5050` 为单个实例指定首选端口。首选端口已占用时会自动换用空闲端口。
- `access` 支持下表中的四种权限。省略时兼容旧配置的 `gameWrites` 和 `debugToolboxControl`。

| 权限 | 可用工具 |
| --- | --- |
| `readonly` | 事件、运行统计、对象检查、公开字段读取、追踪读取、`list_mods`、`get_patches`、`read_log_file` 和 `get_game_info` |
| `reload` | 只读工具和 `reload_mod_by_uid`，失败时保留上次成功的方法补丁 |
| `control` | 只读工具和 C# 脚本、字段写入、方法调用、句柄释放、追踪启停 |
| `full` | 以上全部 16 个工具，包括脚本执行和热重载 |

调用 `get_game_info` 时，可用 `{"fields":["fps","screen.width","world.units"]}` 只读取帧率、屏幕宽度和单位数。字段名区分大小写，返回值保留嵌套结构。`world` 或 `screen` 可选取整组。省略 `fields` 返回完整信息，空数组返回 `{}`。

脚本拥有游戏进程的权限，仅对可信客户端启用 `control` 和 `full`。从 `list_mods` 获取已加载模组的对象句柄。

每个进程在存档目录生成独立的 `nml-mcp-<进程号>.json`。用 `gamePath`、`pid` 和 `profile` 识别目标实例，使用同一文件中的实际 `url` 和 `token` 配置 Streamable HTTP 客户端。每次请求携带 `Authorization: Bearer <token>`。服务仅监听本机，每次启动生成新令牌，正常退出时清理本进程的会话文件。

#### 只向 AI 提供模组自己的工具

模组可在代码中单独创建 `CustomOnly` 服务，独立于 `--debug` 和全局配置。

```csharp
var mcp = new MCPService(GetDeclaration(), McpAccess.CustomOnly,
    new[] { typeof(KingdomTools) }, port: 5051);
```

服务只开放所传类型中带有 `[Description]` 的公开静态工具方法，允许读写。模组负责限制操作范围和返回的数据。工具列表为空时，客户端没有可调用的工具。`CustomOnly` 需单独使用。

保存服务实例，在 Unity 主线程每帧调用 `mcp.Update()`，在模组停止时调用 `mcp.Dispose()`。向受信任的客户端提供 `mcp.Url` 和 `mcp.SessionToken`，使用上文的 Bearer 鉴权方式。

<h2 align="center">其他相关</h2>
<h3 align="center">
<a href="https://github.com/WorldBoxOpenMods/ModLoader/issues/new?assignees=&labels=bug&projects=&template=bug-report-zh.yaml&title=%5BBug%5D%3A+">
反馈BUG</a>
</h3>
<h3 align="center">
<a href="https://markamibox.github.io/worldbox-modding-box/#/index">制作模组</a>
</h3>
<h3 align="center">
自行编译NML
</h3>

#### 简单流程

1. clone
2. 用Visual Studio/Rider打开NeoModLoader.csproj, 点击编译

#### 用命令行编译

1. clone
2. 下载[.NET Core SDK](https://dotnet.microsoft.com/download)
3. 到NeoModLoader.csproj所在目录
4. 执行`dotnet build NeoModLoader.csproj`

<h3 align="center">
    贡献代码
</h3>

对于小修补:

1. Fork
2. 修改代码
3. 提交PR
4. 等待审核

新特性, 重构等:

1. 提交issue
2. 讨论通过后再重复上述步骤

<h3 align="center">
    后续开发路线
</h3>

1. 自动布局窗口
2. 多网站的一键模组安装支持
3. 管理原版tab栏中的按钮
4. 支持Assembly-CSharp mod(动态修改游戏源码)
