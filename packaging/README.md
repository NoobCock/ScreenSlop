# ScreenSlop Win64 发布

## 本地打包

在 Windows x64 上安装 .NET 10 SDK 和 PowerShell 7，在仓库根目录运行

```powershell
./packaging/Build.ps1 -Version 1.2.3
```

省略 `-Version` 时使用 `ScreenSlop.csproj` 中的版本号。首次构建会下载并校验 Inno Setup 7，放入 `.packages`。也可以用 `-Iscc` 指定已有的 Inno Setup 7 编译器。

`publish/dist/1.2.3/` 中有三个文件。

- `ScreenSlop-1.2.3-win64-setup.exe` 供安装或覆盖升级。默认安装到 `%LOCALAPPDATA%\Programs\ScreenSlop`。缺少 .NET 10 桌面运行时 x64 时，会询问是否从微软下载安装。
- `ScreenSlop-1.2.3-win64-portable.zip` 解压到可写目录即可使用。电脑需要已安装 .NET 10 桌面运行时 x64。
- `update.json` 记录版本号、安装包字节数和 SHA-256，必须与同次构建的安装包一起发布。

## GitHub Actions

推送到 `master` 或在 Actions 中手动运行 **Win64** 会生成 `ScreenSlop-win64` 构建产物。推送新的版本标签会额外创建附带这三个文件的 Release 草稿。

```powershell
git tag v1.2.3
git push origin v1.2.3
```

在 GitHub Releases 核对草稿并发布为最新正式版。标签格式为 `v主版本.次版本.修订号`，每次发布递增版本号。手动上传时保留文件名，重新编译或签名后须重新生成对应的清单。

## 更新与配置

程序启动 20 秒后检查一次，之后每 24 小时检查一次。用户可在“常规”关闭自动检查或手动检查。更新源为 [最新正式版的 update.json](https://github.com/NoobCock/ScreenSlop/releases/latest/download/update.json)。

用户确认后，程序按标签下载对应安装包，校验大小、SHA-256 和文件版本，再交给 Inno Setup 原地更新并重启。便携版使用同一个安装包的便携模式，不创建快捷方式或卸载项。

手动安装时，安装程序会自动关闭当前会话中的 ScreenSlop。旧版无法报告截图编辑状态，会被直接结束，升级前请先保存正在编辑的截图。

配置在 `ScreenSlop.exe` 旁边的 `config.json`。首次启动时若本地没有配置，会读取旧版 `%APPDATA%\ScreenSlop\config.json`。移动目录时带上本地配置。卸载时保留配置。
