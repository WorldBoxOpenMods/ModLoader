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

服务默认关闭。启动 WorldBox 时添加 `--debug` 可仅为本次运行开启。首次加载 NML 后，在游戏存档目录的 `mods_config/NeoModLoader.MCP.json` 中调整以下配置，重启游戏生效。

```json
{
  "enabled": false,
  "port": 5050,
  "gameWrites": false,
  "debugToolboxControl": false
}
```

- `enabled` 设为 `true` 后每次启动都会开启服务。两种启动方式都使用配置中的权限。
- 只读会话提供事件、运行统计、对象检查、公开字段读取、追踪读取、`list_mods` 和 `get_patches`。从 `list_mods` 获取已加载模组的对象句柄。
- `gameWrites` 开启 `reload_mod_by_uid`。重载失败时保留上次成功的方法补丁。
- `debugToolboxControl` 开启 C# 脚本、字段写入、方法调用、句柄释放和追踪启停。脚本拥有游戏进程的权限，可直接更改游戏状态，仅对可信客户端开启。

NML 内置了全部 11 个 DebugToolbox 工具。游戏日志会显示会话文件位置。使用存档目录中 `nml-mcp-<进程号>.json` 的 `url` 和 `token` 配置 Streamable HTTP 客户端，每次请求携带 `Authorization: Bearer <token>`。服务仅监听本机，每次启动生成新令牌。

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