using Unity.CodeEditor;
using System.Collections.Generic;
using System;
using System.Xml.XPath;
using System.Text;
using System.IO;
using NiceIO;
using UnityEngine;

namespace UnityZed
{
    /// <summary>
    /// Zed 编辑器安装位置探测器。
    /// 负责在 Windows、macOS、Linux 各平台上扫描 Zed 可执行文件的常见安装路径，
    /// 并将发现结果提供给 Unity 的 CodeEditor 系统注册和选择。
    /// </summary>
    public class ZedDiscovery
    {
        /// <summary>
        /// 扫描所有已知平台上 Zed 的常见安装位置，返回可用安装列表。
        /// 扫描时会利用 HashSet 自动去重，避免同一个路径被重复添加。
        /// 如果能获取到版本号，会在显示名称中附带版本信息（如 "Zed [v1.2.3]"）。
        /// </summary>
        public CodeEditor.Installation[] GetInstallations()
        {
            var results = new List<CodeEditor.Installation>();
            var installedPaths = new HashSet<string>(GetPathComparer());

            // 候选路径列表，每个元素包含：
            //   - path: 安装路径的推测位置
            //   - tryGetVersion: 获取版本号的函数（为 null 则使用默认的失败函数）
            var candidates = new (NPath path, TryGetVersion tryGetVersion)[] {
                // [Windows] 常见安装位置：官方安装器、WinGet 链接、Program Files、Scoop
                (GetKnownFolderPath(Environment.SpecialFolder.LocalApplicationData)?.Combine("Programs/Zed/Zed.exe"), null),
                (GetKnownFolderPath(Environment.SpecialFolder.LocalApplicationData)?.Combine("Microsoft/WinGet/Links/zed.exe"), null),
                (GetEnvironmentPath("ProgramFiles")?.Combine("Zed/Zed.exe"), null),
                (GetEnvironmentPath("ProgramFiles(x86)")?.Combine("Zed/Zed.exe"), null),
                (NPath.HomeDirectory.Combine("scoop/shims/zed.exe"), null),

                // [MacOS] 通过 Info.plist 解析版本号
                ("/Applications/Zed.app/Contents/MacOS/cli", TryGetVersionFromPlist),
                (NPath.HomeDirectory.Combine("Applications/Zed.app/Contents/MacOS/cli"), TryGetVersionFromPlist),
                ("/usr/local/bin/zed", null),

                // [Linux] Flatpak 安装方式
                ("/var/lib/flatpak/app/dev.zed.Zed/current/active/files/bin/zed", null),

                // [Linux] 系统软件源安装方式
                ("/usr/bin/zed", null),
                ("/usr/bin/zeditor", null),

                // [Linux] NixOS 系统级安装
                ("/run/current-system/sw/bin/zed", null),
                ("/run/current-system/sw/bin/zeditor", null),
                // [Linux] NixOS 用户级 profile 安装
                (GetPerUserProfilePath("bin/zed"), null),
                (GetPerUserProfilePath("bin/zeditor"), null),

                // [Linux] Nix profile 用户级安装
                (NPath.HomeDirectory.Combine(".nix-profile/bin/zed"), null),
                (NPath.HomeDirectory.Combine(".nix-profile/bin/zeditor"), null),

                // [Linux] 官网手动安装（~/.local/bin 目录）
                (NPath.HomeDirectory.Combine(".local/bin/zed"), null),
            };

            foreach (var candidate in candidates)
            {
                var candidatePath = candidate.path;
                if (candidatePath == null)
                    continue;

                // 如果没有指定版本获取函数，则使用默认的失败函数
                var candidateTryGetVersion = candidate.tryGetVersion ?? TryGetVersionFallback;

                if (candidatePath.FileExists())
                {
                    var resolvedPath = candidatePath.MakeAbsolute().ToString();
                    // 路径去重，避免同一个安装被多次加入列表
                    if (installedPaths.Contains(resolvedPath))
                        continue;

                    var name = new StringBuilder("Zed");

                    if (candidateTryGetVersion(candidatePath, out var version))
                        name.Append($" [{version}]");

                    results.Add(new CodeEditor.Installation
                    {
                        Name = name.ToString(),
                        Path = resolvedPath,
                    });
                    installedPaths.Add(resolvedPath);
                }
            }

            return results.ToArray();
        }

        /// <summary>
        /// 根据 Unity 选择的 Zed GUI 路径推导真正的 CLI 路径。
        /// Windows 官方安装通常同时包含：
        ///   - Zed.exe：图形界面入口
        ///   - bin/Zed.exe：命令行入口，负责解析参数并转发给已有实例
        /// 只在用户所选安装附近查找配套 CLI，避免机器同时安装 Stable、Preview 或多个包管理器版本时，
        /// 静默连接到另一套 Zed 实例。找不到配套 CLI 时回退到用户明确选择的可执行文件。
        /// </summary>
        internal static NPath ResolveCliPath(NPath execPath)
        {
            if (execPath == null)
                return execPath;

            var candidates = new List<NPath>();

            try
            {
                var selectedPath = execPath.MakeAbsolute();
                var installRoot = selectedPath.Parent;

                // 用户从 Unity 列表中选择的路径可能本身就是 CLI（WinGet/Scoop shim、macOS cli、Linux zed）。
                candidates.Add(selectedPath);

                // Windows 官方安装：<install>/Zed.exe 与 <install>/bin/Zed.exe。
                candidates.Add(installRoot.Combine("bin/Zed.exe"));
                candidates.Add(installRoot.Combine("bin/zed.exe"));
                candidates.Add(installRoot.Combine("bin/zed"));

                // 用户也可能直接选择 <install>/bin/Zed.exe，此时补充检查上一级安装目录结构。
                if (string.Equals(installRoot.FileName, "bin", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add(installRoot.Parent.Combine("bin/Zed.exe"));
                    candidates.Add(installRoot.Parent.Combine("bin/zed.exe"));
                    candidates.Add(installRoot.Parent.Combine("bin/zed"));
                }
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[ZedDiscovery] Failed to derive CLI path from '{execPath}'. Exception: {exception.Message}");
                return execPath;
            }

            // GUI 路径旁的配套 CLI 应优先于 GUI 本身；本身就是 CLI 的路径则直接保留。
            for (var index = 1; index < candidates.Count; index++)
            {
                var candidate = candidates[index];
                if (candidate != null && candidate.FileExists())
                    return candidate.MakeAbsolute();
            }

            var selectedCandidate = candidates[0];
            if (selectedCandidate.FileExists())
                return selectedCandidate;

            Debug.LogWarning($"[ZedDiscovery] The selected Zed executable does not exist: '{execPath}'.");
            return execPath;
        }

        /// <summary>
        /// 根据给定的编辑器路径查找或创建对应的安装信息。
        /// 自动发现列表未覆盖该路径时，也允许用户选择合法的 Zed 可执行文件。
        /// </summary>
        /// <param name="editorPath">用户选择的编辑器路径</param>
        /// <param name="installation">匹配到的安装信息（找到时）</param>
        /// <returns>是否找到匹配的安装</returns>
        public bool TryGetInstallationForPath(string editorPath, out CodeEditor.Installation installation)
        {
            var normalizedEditorPath = NormalizePath(editorPath);

            foreach (var installed in GetInstallations())
            {
                if (GetPathComparer().Equals(NormalizePath(installed.Path), normalizedEditorPath))
                {
                    installation = installed;
                    return true;
                }
            }

            // 允许用户在 External Tools 中选择不在预设列表里的合法 Zed 安装。
            if (IsZedExecutable(editorPath))
            {
                installation = new CodeEditor.Installation
                {
                    Name = "Zed",
                    Path = normalizedEditorPath,
                };
                return true;
            }

            installation = default;
            return false;
        }

        private static bool IsZedExecutable(string path)
        {
            if (string.IsNullOrEmpty(path) || File.Exists(path) == false)
                return false;

            var fileName = Path.GetFileNameWithoutExtension(path);
            if (string.Equals(fileName, "zed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, "zeditor", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.Equals(fileName, "cli", StringComparison.OrdinalIgnoreCase)
                && path.IndexOf("Zed.app", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        //
        // 以下为获取 Zed 版本号的各种策略函数
        //
        private delegate bool TryGetVersion(NPath path, out string version);

        /// <summary>
        /// 不同平台路径大小写规则不同，这里统一抽成比较器，避免 Windows 下路径同值但比较失败。
        /// </summary>
        private static StringComparer GetPathComparer()
            => Application.platform == RuntimePlatform.WindowsEditor
                ? StringComparer.OrdinalIgnoreCase  // Windows 文件系统不区分大小写
                : StringComparer.Ordinal;            // macOS/Linux 文件系统区分大小写

        /// <summary>
        /// 把路径统一为绝对路径字符串，尽量消除斜杠和大小写差异。
        /// 统一路径格式后可以更可靠地进行路径去重和比较。
        /// </summary>
        private static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            try
            {
                return new NPath(path).MakeAbsolute().ToString();
            }
            catch
            {
                // 路径格式异常时原样返回，避免整个流程因此崩溃
                return path;
            }
        }

        /// <summary>
        /// 获取系统特殊文件夹（如 LocalApplicationData）的 NPath 表示。
        /// </summary>
        private static NPath GetKnownFolderPath(Environment.SpecialFolder folder)
        {
            var path = Environment.GetFolderPath(folder);
            return string.IsNullOrEmpty(path) ? null : new NPath(path);
        }

        /// <summary>
        /// 获取环境变量对应的路径（如 ProgramFiles、ProgramFiles(x86)）。
        /// </summary>
        private static NPath GetEnvironmentPath(string variableName)
        {
            var path = Environment.GetEnvironmentVariable(variableName);
            return string.IsNullOrEmpty(path) ? null : new NPath(path);
        }

        /// <summary>
        /// 获取 Linux `/etc/profiles/per-user/<user>/...` 形式的用户级 profile 路径。
        /// </summary>
        private static NPath GetPerUserProfilePath(string relativePath)
        {
            var userName = Environment.UserName;
            return string.IsNullOrEmpty(userName)
                ? null
                : new NPath($"/etc/profiles/per-user/{userName}").Combine(relativePath);
        }

        /// <summary>
        /// 默认的版本获取函数——始终返回失败。
        /// 当某个候选路径没有提供专门的版本获取函数时，使用此函数作为兜底。
        /// </summary>
        private static bool TryGetVersionFallback(NPath path, out string version)
        {
            version = null;
            return false;
        }

        /// <summary>
        /// 从 macOS 的 Info.plist 文件中解析 Zed 的版本号。
        /// 通过 XPath 查询 CFBundleShortVersionString 字段的值来实现。
        /// </summary>
        /// <param name="path">Zed.app 内的 cli 工具路径</param>
        /// <param name="version">解析出的版本号字符串</param>
        /// <returns>是否成功解析到版本号</returns>
        private static bool TryGetVersionFromPlist(NPath path, out string version)
        {
            version = null;

            // Info.plist 位于 Zed.app/Contents/Info.plist
            var plistPath = path.Combine("../../").Combine("Info.plist");
            if (plistPath.FileExists() == false)
                return false;

            // 使用 XPath 定位 CFBundleShortVersionString 后面的字符串值
            var xPath = new XPathDocument(plistPath.ToString());
            var xNavigator = xPath.CreateNavigator().SelectSingleNode("/plist/dict/key[text()='CFBundleShortVersionString']/following-sibling::string[1]/text()");
            if (xNavigator == null)
                return false;

            version = xNavigator.Value;
            return true;
        }
    }
}
