<div align="center">
  <img src="docs/icon.png" width="120" alt="MCLauncher Reborn">
  <h1>MCLauncher Reborn</h1>
  <p>Minecraft Java 版第三方启动器 · Windows · .NET 10 + WPF</p>

  <p>
    <a href="https://github.com/MelodyOX-Team/MCLauncher-Reborn/releases/latest"><img src="https://img.shields.io/github/v/release/MelodyOX-Team/MCLauncher-Reborn?style=flat-square&label=%E7%89%88%E6%9C%AC&color=orange" alt="版本"></a>
    <img src="https://img.shields.io/badge/%E5%B9%B3%E5%8F%B0-Windows%2010%2F11-0078D4?style=flat-square" alt="平台">
    <img src="https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square" alt=".NET">
    <a href="https://github.com/MelodyOX-Team/MCLauncher-Reborn/releases"><img src="https://img.shields.io/github/downloads/MelodyOX-Team/MCLauncher-Reborn/total?style=flat-square&label=%E4%B8%8B%E8%BD%BD&color=brightgreen" alt="下载量"></a>
  </p>
</div>

最初那个「忘却的旋律 Minecraft 启动器」（5.31）是易语言写的。这个项目把它整个重写成了 C#，界面还是老样子：无边框窗口、整窗背景图、贴角的窗口按钮、左下角署名。

> 当前版本 6.0.0.3，还在收尾。没有安装包也没有代码签名，只发单文件 exe，更新由启动器自己下载、替换、重启。

## 现在能干什么

- 装原版和 Forge / NeoForge / Fabric / Quilt。装完就是一个自洽实例，不会在 versions 里留一个原版基底目录
- 装整合包：本地文件、下载链接、CurseForge / Modrinth 在线浏览都行；认得 MCBBS、MultiMC、Modrinth、CurseForge 这几种结构
- 实例隔离、补全缺失文件、改内存和 Java、设窗口大小、快速游玩
- 管理模组、资源包、光影、世界、原理图、服务器；文件直接拖进窗口也能装
- 离线 / 微软 / 外置登录，外置登录走 authlib-injector
- 好友直连、樱花穿透、陶瓦联机
- 启动器自己检查更新、下载、替换、重启
- 游戏崩了会去读 crash-report，给个大概原因

其他的界面上都能看到，就不一条条列了。

## 跑起来

运行需要 Windows 10 1809+ 或 Windows 11，x64 / arm64 都行。发的是自包含单文件，不用另装 .NET。

构建需要 .NET 10 SDK：

```powershell
git clone https://github.com/MelodyOX-Team/MCLauncher-Reborn.git
cd MCLauncher-Reborn
dotnet build MCLauncher-reborn.slnx
dotnet run --project src/MCLauncher.App
```

发布单文件：

```powershell
dotnet publish src\MCLauncher.App\MCLauncher.App.csproj -c Release -p:PublishProfile=FolderProfile
```

输出在 `artifacts/publish/win-x64/MCLauncher-Reborn.exe`。

测试：

```powershell
dotnet test tests/MCLauncher.Core.Tests --filter "Category!=Live"
dotnet test tests/MCLauncher.Core.Tests --filter "Category=Live"
```

后者要真联网，会慢一些。

## 第一次用

1. 启动后跟着初始化向导走一遍，加账号、确认 Java 和内存。
2. 去「实例列表」装游戏，要加载器就一起勾上。
3. 回首页点启动。

游戏目录默认在启动器旁边的 `.minecraft`，设置里可以追加别的目录。

## 微软登录

用的是 OAuth 2.0 设备码流程，仓库里不带客户端 ID。要登录正版得自己注册一个 Azure 应用：

- 账户类型要包含个人 Microsoft 账户
- 「允许公共客户端流」打开
- 把客户端 ID 填进 `src/MCLauncher.Core/Secrets/LocalSecrets.cs`，或者设环境变量 `MCLR_MS_CLIENT_ID`

登录时启动器会申请一个短码并自动复制，然后打开微软的验证页。别往地址后面拼 `?otc=`，微软会把这种走法当成第一方应用，第三方应用过不去，只能手动粘贴短码。

另外一个绕不开的限制：Mojang 对新的 Java 版服务 API 应用实行白名单，没通过审核时调用 `login_with_xbox` 会直接 403。申请入口是 <https://aka.ms/mce-reviewappid>，表单里的应用名别带 Mojang、Minecraft、Microsoft 这类词。审核没过之前，离线账号和外置登录都能正常用。

## 配置和凭据

整个启动器是绿色版，东西都在自己的目录里：

- `mclcfg/settings.json`：设置、账号、实例覆盖项
- `mclcfg/logs/launcher-<日期>.log`：运行日志
- `.minecraft`：默认游戏目录
- `src/MCLauncher.Core/Secrets/LocalSecrets.cs`：本机凭据，已经在 .gitignore 里

凭据读取顺序是 settings.json → 环境变量 → LocalSecrets。环境变量名是 `MCLR_MS_CLIENT_ID` 和 `MCLR_CURSEFORGE_API_KEY`。同目录有个 `LocalSecrets.example.cs` 可以照着填。

## 实现上的一些坑

- 下载源按文件类型分别映射官方和 BMCLAPI，失败自动换源；断点续传只认 206，服务端返回 200 就丢弃重下
- Forge / NeoForge 没有去跑 installer 的 `--installClient`，而是自己解析 install_profile、自己跑 processors
- 合并 inheritsFrom 时，libraries 是子在前父在后，arguments 反过来；继承成环会直接报错
- 1.7 及更早的资源索引是 virtual / map_to_resources，得真的把目录展开，不然贴图全丢
- 离线 UUID 是 `MD5("OfflinePlayer:" + name)`，版本位和变体位要按协议改，不然皮肤和统计会出问题

## 已知问题

- 只支持 Windows
- 没有安装包，也没签名
- 个别网络下部分镜像不通，会自动回退官方源
- 单文件 exe 大概 65 MB，第一次启动要解压运行时，会比后面几次慢

## 免责声明

非官方项目，和 Mojang Studios、Microsoft 没有隶属、授权或认可关系。仓库不包含游戏本体、资源文件或任何 Mojang 资产；启动器只从官方或第三方公开镜像获取文件，版权归各自权利人所有。请先通过官方渠道购买正版并遵守最终用户许可协议，第三方镜像的内容和可用性由提供方负责。

因为使用本启动器造成的账号、数据或游戏问题，只能自己承担。

## 致谢

- Terracotta（陶瓦联机）：运行时只下载调用官方二进制，不内置也不重打包
- SakuraFrp：调用官方 frpc 客户端
- authlib-injector：外置登录的注入组件
- Modrinth、CurseForge：资源检索和下载用的公开 API
