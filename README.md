# Zed for Unity

English | [简体中文](README.zh-CN.md)

Register [Zed](https://zed.dev) as Unity's external script editor to open scripts from the Project window, jump to specific lines and columns from the Console, and sync C# project files.

## Requirements and installation

- Unity Editor 2019.4 or later on Windows, macOS, or Linux.
- Zed 0.232.2 or later. This is the first stable release that supports `--existing` (`-e`), which is required to open scripts.
- Visual Studio Editor (`com.unity.ide.visualstudio`) 2.0.20 or later. Unity Package Manager installs it as a dependency.

In Package Manager, select **Add package from git URL** and enter `https://github.com/Meill2486/unity-ide-zed.git`. To pin version 0.2.0, use `https://github.com/Meill2486/unity-ide-zed.git#v0.2.0`. You can also copy the entire package, including its `.meta` files, to `Packages/com.meill2486.ide.zed/` in your Unity project.

## Select Zed

Open **Preferences > External Tools** and choose your Zed installation under **External Script Editor**. The integration discovers Zed installations in the following locations.

| Platform | Locations searched |
| --- | --- |
| Windows | Looks for `Zed.exe` in the `Zed`, `Zed Preview`, and `Zed Nightly` folders under `%LOCALAPPDATA%/Programs`, `%ProgramFiles%`, and `%ProgramFiles(x86)%`, and uses `bin/zed.exe` from the same installation. Also checks the WinGet link at `%LOCALAPPDATA%/Microsoft/WinGet/Links/zed.exe` and the Scoop shim at `~/scoop/shims/zed.exe`. |
| macOS | Looks for the `.app` bundles for the same three channels in `/Applications` and `~/Applications`, and uses each bundle's `Contents/MacOS/cli`. Also checks `/usr/local/bin/zed` and `~/.local/bin/zed`. |
| Linux | Looks for `zed`, `zeditor`, and `zed-editor` in `/usr/bin`, `/usr/local/bin`, `~/.local/bin`, and the Nix paths `/run/current-system/sw/bin`, `/etc/profiles/per-user/<username>/bin`, and `~/.nix-profile/bin`. Also looks for `dev.zed.Zed` and `dev.zed.ZedPreview` in the system and user Flatpak host export directories. |

For a custom installation, browse to the CLI from the same panel. On macOS, you can also select the Zed `.app` bundle.

## Open projects and scripts

When you open a project, the integration passes the project root to Zed. When you open a script, it first opens the project according to the window policy. Once the CLI returns successfully, it opens the target file with `--existing` and passes along any line and column supplied by Unity. Using two calls keeps older Zed versions from opening the script and the project as separate worktrees. For successive jumps, requests run one at a time and only the latest pending target is kept. Paths under `Packages/...` resolve to the actual package file. If another Zed window already contains the file, the jump may go to that window.

Choose the project window policy in **Preferences > External Tools**.

- **Follow Zed CLI setting** (default) follows Zed's `cli_default_open_behavior` the first time you open a project or switch back to this policy. Subsequent opens reuse the window.
- **Reuse existing Zed window** opens the project with `--existing`.
- **Always open a new window** opens the project with `--new`. Successive jumps from the Console can create multiple windows.

## Project files and indexing

The integration uses the Visual Studio Editor generator to sync `.csproj` files and the solution. The generator version determines whether the solution uses `.sln` or `.slnx`. In **Preferences > External Tools**, you can choose which package types to generate project files for or regenerate them manually. The **Player projects** option is hidden when using `SdkStyleProjectGeneration` because that generator ignores `PlayerAssemblies`. If a compatible generator is unavailable, the panel displays a warning and automatic project file sync is disabled. You can still open scripts.

When Zed is the selected external editor, the integration replaces `<LangVersion>latest</LangVersion>` in generated `.csproj` files with 7.3, 8.0, or 9.0 according to the Unity version. Other language version settings are preserved.

With Zed selected, the integration checks the project's `.zed/settings.json` when Unity starts, scripts reload, or a full sync runs. If the file or the `file_scan_exclusions` field is missing, it creates the array with `"..."` to inherit exclusions from Zed defaults or higher-level settings. It adds missing rules to an existing array and preserves comments and user entries. The rules cover paths such as `Library/`, `Temp/`, and `*.meta`. The integration adds no directory exclusions for `ProjectSettings/`, `build/`, or `Build/`.

## Verification

1. Select Zed in **Preferences > External Tools**, then double-click a C# script in the Project window. Confirm that Zed opens the corresponding project and file.
2. Double-click a Console entry with a file location. Confirm that Zed jumps to the corresponding script and line.
3. To run the package tests, add `"testables": ["com.meill2486.ide.zed"]` at the top level of your project's `Packages/manifest.json`, or append the package name to the existing list. Run the tests under `Tests/Editor` from **Window > General > Test Runner > EditMode**.

## License

This project is licensed under the [MIT License](LICENSE). See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for third-party copyright and license notices.
