# F6 Launcher

HoYoShade Hub 的非官方 DLSS5 分支，用于管理米哈游/自定义游戏的 ReShade、插件和 OptiScaler。

本产品名称为 **F6 Launcher**，由 thx114 独立维护，与上游官方无隶属关系。
原作者为 **哆啦D夢|DuolaD**。来源说明及第三方许可见 [NOTICE.md](NOTICE.md)、
[LICENSE](LICENSE) 和 [Starward_LICENSE](Starward_LICENSE)。本分支不使用上游官方的私有镜像 API。

## 功能

- 游戏发现与多游戏 `ReShade.ini` 管理。
- 插件安装、卸载、版本切换和按游戏启用/禁用。
- RenoDX DLSS / DLSS5 配置：HookPoint、`DX11Source`、`EnableHooks`、`LoadFromDllMain`。
- DLSS5 / DLSS-NR 运行时检查与组件版本识别。
- OptiScaler 构建下载、选择和启动注入。
- 覆盖包（`filelist.json`）安装，支持 HoYoShade、OptiScaler、插件和运行时 DLL。

## 运行要求

- Windows 10 1809（17763）或更高。
- WebView2 Runtime。
- 使用 DLSS5 / DLSS-NR 时，按插件要求准备游戏目录中的 `nvngx_dlssnr.dll`。

## 下载与更新

当前版本为 **1.5.0**，支持 F6 v5.3 系列覆盖包和按游戏配置的 Mods 扫描。F6 v5.3.1 覆盖包继续使用 `F6/v5.3` 构建槽位，无需为此升级启动器。详见 [1.5.0 更新说明](release-notes/1.5.0.md)和 [F6 v5.3.1 发行记录](https://github.com/thx114/DLSS5-F6-NEXT/releases/tag/v5.3.1)。

从 [Releases](https://github.com/thx114/F6-Launcher/releases) 下载
`F6Launcher_Portable_<版本>_x64.zip`，解压到便携版目录并覆盖旧文件。

GitHub 发行仅提供普通便携 ZIP，解压后运行 **F6Launcher.exe**。包内原样保留 MIT `LICENSE`、`Starward_LICENSE` 和 `NOTICE.md`，不单独上传许可或校验附件。Full 包仅在本地构建与交付，本次不上传 F5 覆盖包。
历史根目录 `HoYoShadeHub.exe` 入口仅为已有安装的更新兼容而保留；实际主程序与进程名为 `F6Launcher.exe`，程序及图标均为 F6 Launcher。
旧启动器发行包已停止推荐，合规更新后不提供回退到这些旧包的入口。

包不包含 `config.ini`，不会覆盖已有配置、游戏列表和用户数据。当前目录结构为：

```text
F6Launcher.exe
version.ini
LICENSE
Starward_LICENSE
NOTICE.md
app-<版本>/
```

## 构建

需要 .NET 10 SDK。指定 SDK 路径后执行：

```powershell
# 普通便携包
./package.ps1 -Version 1.3.9.7 -Architecture x64 -Configuration Release `
  -DotNet C:\Users\<用户>\.dotnet10\dotnet.exe

# 真便携包：缓存、临时文件和数据库备份也放在包内
./package.ps1 -Version 1.3.9.7 -PortableLocal

# 完整包：额外包含 HoYoShade 框架和精简资源
./package-full.ps1 -Version 1.3.9.7 `
  -ShadeSource 'D:\APPS\HoYoShadeHub\HoYoShade'
```

输出：

```text
build/deploy-<版本>/
build/release/F6Launcher_Portable_<版本>_<架构>.zip
```

普通包不携带 HoYoShade 框架；完整包只携带框架和必要资源，插件目录保持为空，由启动器按需安装。

## 覆盖包

在插件页选择“本地安装”，或将 zip 拖入窗口。带顶层 `filelist.json` 的包按清单安装：

```json
{
  "hysxOverlay": 1,
  "name": "示例覆盖包",
  "version": "1.0",
  "targets": [
    { "from": "HoYoShade", "to": "shade" },
    { "from": "OptiScaler", "to": "optiscaler" }
  ]
}
```

支持的目标：`shade`、`optiscaler`、`modules`、`skip`。安装只覆盖包内文件，不删除用户文件、缓存或账本；没有清单的旧包也兼容按目录结构识别。

## 开发说明

- 主程序：`src/HoYoShadeHub/`
- 扩展服务：`src/HoYoShadeHub.Extensions/`
- 测试：`src/HoYoShadeHub.Extensions.Tests/`
- 构建脚本：`compile.ps1`、`package.ps1`、`package-full.ps1`
- 测试命令：

```powershell
& C:\Users\<用户>\.dotnet10\dotnet.exe run `
  --project src/HoYoShadeHub.Extensions.Tests/HoYoShadeHub.Extensions.Tests.csproj `
  -c Release
```

## 许可

本项目沿用 HoYoShade Hub 的 MIT 许可。HoYoShade 框架、ReShade、字体及其他第三方组件遵循各自许可证。
