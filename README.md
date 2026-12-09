# Zed for Unity

这是一个用于将 [Zed](https://zed.dev) 集成为 Unity 外部脚本编辑器的自制包。

## 平台支持

当前包面向以下 Unity Editor 平台：

- Windows
- macOS
- Linux

## Windows 自动发现路径

在 Windows 下，包会尝试从以下常见位置自动发现 Zed：

- `%LOCALAPPDATA%/Programs/Zed/Zed.exe`
- `%LOCALAPPDATA%/Microsoft/WinGet/Links/zed.exe`
- `%ProgramFiles%/Zed/Zed.exe`
- `%ProgramFiles(x86)%/Zed/Zed.exe`
- `%USERPROFILE%/scoop/shims/zed.exe`

如果你的 Zed 安装在其它自定义位置，可以在 Unity 的 `External Tools` 中手动选择可执行文件。

## 当前功能

- 将 Zed 注册为 Unity 可选的外部代码编辑器。
- 自动发现常见安装位置中的 Zed。
- 打开脚本时严格分两阶段调用 Zed CLI：先只打开工程并等待完成，再打开目标脚本，兼容仍存在父子路径 worktree 竞态的 Zed 版本。
- 当 Unity 提供行号和列号时，使用 Zed 支持的位置格式传递并在文件打开后定位。
- 可在 Unity `External Tools` 面板配置窗口策略，默认遵循 Zed CLI 的窗口设置。
- 选择 Zed 时自动创建或补齐项目根目录下的 `.zed/settings.json`。
- 自动补齐适用于 Unity 项目的 `file_scan_exclusions`，避免 `Library`、`Temp`、资源文件等内容被 Zed 大量索引。
- 在可用时复用 `com.unity.ide.visualstudio` 的工程生成能力，以支持 `.sln` / `.slnx` / `.csproj` 同步。
- 自动修正生成项目中的 C# 语言版本，避免 Roslyn 推荐当前 Unity 无法编译的新语法。

## 当前行为说明

### 打开项目或脚本

- 如果只是从 Unity 中打开项目，不指定具体脚本文件，则会把项目根目录传给 Zed。
- 如果是双击脚本或从 Console 跳转，每次事务都会先发送仅包含项目根目录的请求：按当前窗口策略打开 Unity 工程；普通 CLI 完成后，再发送仅包含目标文件和行列的请求。
- 工程根目录和其子文件不会出现在同一个 CLI 请求中，避免旧版 Zed 在首次创建时把文件持久化为与工程并列的独立 worktree。
- 不再通过探测 Zed 进程或固定延迟等待首次启动，两个阶段使用 Zed CLI 自身的退出响应进行排序。
- Console 的重复和连续打开请求会被去重并串行处理，运行期间只保留最新待处理目标，避免多个 CLI 同时创建或匹配工作区。
- `Packages/...` 逻辑路径会通过 Unity Package Manager 解析到真实物理路径。项目外的包文件也分两次打开，以兼容 Zed 0.232.3 之前的版本；若其他 Zed 窗口已包含该文件，Zed 可能在那个窗口打开它。

> 如果旧版本插件已经创建过名称类似 `ProjectName, File.cs` 的污染工作区，需要在 Zed 中关闭这些工作区。它们已被 Zed 写入会话数据库，更新插件不会主动修改 Zed 的用户数据；清理一次后，新请求不会再次创建这种并列文件根。

### 窗口策略

可在 Unity `Edit > Preferences > External Tools` 的 Zed 区域配置：

- `Reuse existing Zed window`：显式使用 Zed 的 `--existing` 行为。
- `Follow Zed CLI setting`：默认选项。首次打开或切回此选项时遵循 Zed 的 `cli_default_open_behavior`，随后用 `--existing` 复用项目窗口。
- `Always open a new window`：每次请求都新建窗口；从 Console 连续跳转时也可能创建多个窗口。

### `.zed/settings.json` 同步

选择 Zed 作为外部脚本编辑器后，包会在 Unity 启动或脚本重新编译时检查项目根目录下的 `.zed/settings.json`：

- 缺少文件或 `file_scan_exclusions` 字段时，插件创建排除数组并加入 `"..."`，继承 Zed 用户或父级配置中的排除项。
- 已有数组只追加缺少的 Unity 排除项，保留注释、格式及用户条目。用户省略 `"..."` 时，继续使用该数组替换继承列表。
- 文件无法读写、JSONC 语法错误、根节点不是对象或排除项不是数组时，插件保留原文件并在 Console 提示原因。

### 工程文件同步

插件会后处理 Unity 生成的 `.csproj`，将错误的 `LangVersion=latest` 修正为当前 Unity 支持的保守版本。该处理不会修改 Unity 自身的编译参数。

如果当前 Unity 环境中能正常取得 Visual Studio 工程生成器：

- 支持同步 `.csproj`
- 根据当前 Unity 和 Visual Studio Editor 包版本同步 `.sln` 或 `.slnx`
- 支持在 Unity 偏好设置中切换部分 Project Generation 选项

如果生成器不可用：

- Zed 仍然可以正常打开项目和脚本
- 但 `.sln` / `.slnx` / `.csproj` 自动同步会被禁用
- Unity 偏好设置中会显示对应提示

## 安装方式

将本包目录复制到 Unity 项目的 `Packages/` 目录，或在 Package Manager 中添加本包实际仓库的 Git URL。

## 手动验证步骤

安装完成后，建议手动验证以下流程：

1. 打开 Unity `Edit > Preferences > External Tools`。
2. 将外部脚本编辑器切换为 `Zed Editor`。
3. 在 Unity Project 窗口中双击一个 C# 脚本。
4. 确认 Zed 能正确打开当前 Unity 项目，并聚焦到对应脚本。
5. 在 Unity Console 中双击一条带有文件定位信息的错误或警告。
6. 确认 Zed 能跳转到对应文件和行号。

## 兼容性

- 进程参数构造不依赖较新 .NET 才提供的 `ProcessStartInfo.ArgumentList`，以兼容 Unity 2019 及更高版本。
- Zed CLI 会优先从 Unity 当前选择的 Zed 安装目录中解析，避免 Stable、Preview 或不同包管理器安装之间串用实例。

## 已知限制

- `.sln` / `.slnx` / `.csproj` 同步依赖 `com.unity.ide.visualstudio`；实际生成的 solution 格式由当前 Unity 和 Visual Studio Editor 包版本决定。
- 当前只有 macOS `.app` 路径实现了版本号读取；Windows 和 Linux 发现到安装时暂不显示版本号。
- 如果 Zed 的安装路径不在预设列表中，可以在 Unity External Tools 中手动选择有效的 `zed`、`zeditor` 或 macOS App CLI。

## 近期已修复的问题

- 修复了打开带空格路径脚本时的命令行引号拼接问题。
- 补上了 Windows 常见安装路径的自动发现逻辑。
- 为工程生成器的反射创建增加了兜底处理，避免 Unity 初始化阶段因为类型变动直接报错。
- 将 `.zed/settings.json` 的逻辑从“仅首次创建”改为“校验后补齐缺少的排除项”。
