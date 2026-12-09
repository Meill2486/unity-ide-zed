# Zed for Unity

[English](README.md) | 简体中文

将 [Zed](https://zed.dev) 注册为 Unity 外部脚本编辑器，支持从 Project 窗口打开脚本、从 Console 跳转到指定行列，以及同步 C# 工程文件。

## 环境与安装

- Unity Editor 2019.4+，支持 Windows、macOS 和 Linux。
- Zed 0.232.2+。这是首个支持 `--existing`（`-e`）的正式版本，打开脚本时需要此参数。
- Visual Studio Editor 包（`com.unity.ide.visualstudio`）2.0.20+，由 UPM 作为依赖安装。

在 Package Manager 中选择 **Add package from git URL**，输入 `https://github.com/Meill2486/unity-ide-zed.git`。如需固定到 0.2.0 版本，请使用 `https://github.com/Meill2486/unity-ide-zed.git#v0.2.0`。也可以将整个包（含仓库中的 `.meta` 文件）复制到项目的 `Packages/com.meill2486.ide.zed/`。

## 选择 Zed

打开 **Preferences > External Tools**，在 **External Script Editor** 中选择对应的 Zed 安装。自动发现范围如下。

| 平台 | 自动查找的位置 |
| --- | --- |
| Windows | 在 `%LOCALAPPDATA%/Programs`、`%ProgramFiles%` 和 `%ProgramFiles(x86)%` 下查找 `Zed`、`Zed Preview`、`Zed Nightly` 的 `Zed.exe`，使用同一安装的 `bin/zed.exe`。也识别 WinGet 的 `%LOCALAPPDATA%/Microsoft/WinGet/Links/zed.exe` 和 Scoop 的 `~/scoop/shims/zed.exe`。 |
| macOS | 在 `/Applications`、`~/Applications` 下查找上述三个渠道的 `.app` 包，使用包内的 `Contents/MacOS/cli`。也查找 `/usr/local/bin/zed` 和 `~/.local/bin/zed`。 |
| Linux | 在 `/usr/bin`、`/usr/local/bin`、`~/.local/bin` 及 Nix 的 `/run/current-system/sw/bin`、`/etc/profiles/per-user/<用户名>/bin`、`~/.nix-profile/bin` 中查找 `zed`、`zeditor`、`zed-editor`。也查找系统和用户 Flatpak 宿主导出目录中的 `dev.zed.Zed`、`dev.zed.ZedPreview`。 |

自定义安装可在同一面板手动选择对应的 CLI。macOS 也可选择 Zed 的 `.app` 包。

## 打开项目和脚本

打开项目时，插件将项目根目录传给 Zed。打开脚本时，先按窗口策略打开项目，待 CLI 成功返回后，再用 `--existing` 打开目标文件并传递 Unity 提供的行列。分两次调用可避免旧版 Zed 将脚本和项目建立为并列工作树。连续跳转时，请求串行执行，只保留最新的待处理目标。`Packages/...` 路径会解析为包文件的实际位置；如果另一个 Zed 窗口已包含该文件，跳转可能落在那个窗口。

在 **Preferences > External Tools** 中可选择工程窗口策略：

- **Follow Zed CLI setting**（默认）：首次打开项目或切回此策略时遵循 Zed 的 `cli_default_open_behavior`，后续复用窗口。
- **Reuse existing Zed window**：使用 `--existing` 打开项目。
- **Always open a new window**：使用 `--new` 打开项目，连续从 Console 跳转也可能创建多个窗口。

## 工程文件与索引

插件复用 Visual Studio Editor 的生成器来同步 `.csproj` 和解决方案，具体格式（`.sln` 或 `.slnx`）取决于生成器版本。在 **Preferences > External Tools** 中可选择生成工程的包类型或手动重新生成。使用 `SdkStyleProjectGeneration` 时会隐藏 **Player projects**，因为该生成器忽略 `PlayerAssemblies`。缺少兼容生成器时，面板显示警告提示框（HelpBox），工程文件自动同步停用，仍可打开脚本。

仅当当前外部编辑器为 Zed 时，插件才将生成的 `.csproj` 中的 `<LangVersion>latest</LangVersion>` 改为与 Unity 版本对应的 7.3、8.0 或 9.0，保留其他语言版本设置。

选择 Zed 后，插件会在 Unity 启动、脚本重载或完整同步时检查项目的 `.zed/settings.json`。文件或 `file_scan_exclusions` 字段缺失时，创建数组并加入 `"..."` 以继承 Zed 默认或上级配置的排除项。已有数组只补缺少的规则，保留注释和用户条目。插件排除 `Library/`、`Temp/`、`*.meta` 等缓存或资源，不添加针对 `ProjectSettings/`、`build/` 或 `Build/` 的目录排除规则。

## 验证

1. 在 **Preferences > External Tools** 选中 Zed，双击 Project 窗口中的 C# 脚本，确认 Zed 打开对应工程和文件。
2. 双击 Console 中带文件位置的日志，确认定位到对应脚本和行。
3. 要运行包内测试，请在项目的 `Packages/manifest.json` 顶层启用 `"testables": ["com.meill2486.ide.zed"]`（已有列表时追加包名），然后在 **Window > General > Test Runner > EditMode** 中运行 `Tests/Editor` 下的测试。

## 开源协议

本项目采用 [MIT 协议](LICENSE)。第三方组件的版权与许可声明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
