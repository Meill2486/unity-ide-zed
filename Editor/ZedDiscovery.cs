using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;
using System.Xml.XPath;
using NiceIO;
using Unity.CodeEditor;
using UnityEngine;

namespace UnityZed
{
    public class ZedDiscovery
    {
        private static readonly string[] Channels = { "Zed", "Zed Preview", "Zed Nightly" };

        public CodeEditor.Installation[] GetInstallations()
        {
            var results = new List<CodeEditor.Installation>();
            var platform = Application.platform;
            var paths = new HashSet<string>(platform == RuntimePlatform.WindowsEditor
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            void Add(NPath path)
            {
                if (!paths.Add(path.ToString()))
                    return;
                var cli = ResolveCliPath(path.ToString(), platform);
                if (cli != null)
                    results.Add(CreateInstallation(path, cli, platform));
            }

            switch (platform)
            {
                case RuntimePlatform.WindowsEditor:
                    var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    var roots = new[] {
                        string.IsNullOrEmpty(local) ? null : Path.Combine(local, "Programs"),
                        Environment.GetEnvironmentVariable("ProgramFiles"),
                        Environment.GetEnvironmentVariable("ProgramFiles(x86)")
                    };
                    foreach (var channel in Channels)
                        foreach (var root in roots)
                            if (!string.IsNullOrEmpty(root))
                                Add(new NPath(root).Combine(channel, "Zed.exe"));

                    if (!string.IsNullOrEmpty(local))
                        Add(new NPath(local).Combine("Microsoft/WinGet/Links/zed.exe"));
                    Add(NPath.HomeDirectory.Combine("scoop/shims/zed.exe"));
                    break;

                case RuntimePlatform.OSXEditor:
                    foreach (var channel in Channels)
                    {
                        var cli = channel + ".app/Contents/MacOS/cli";
                        Add(new NPath("/Applications").Combine(cli));
                        Add(NPath.HomeDirectory.Combine("Applications", cli));
                    }
                    Add("/usr/local/bin/zed");
                    Add(NPath.HomeDirectory.Combine(".local/bin/zed"));
                    break;

                case RuntimePlatform.LinuxEditor:
                    var directories = new NPath[] {
                        "/usr/bin", "/usr/local/bin", NPath.HomeDirectory.Combine(".local/bin"),
                        "/run/current-system/sw/bin", $"/etc/profiles/per-user/{Environment.UserName}/bin",
                        NPath.HomeDirectory.Combine(".nix-profile/bin")
                    };
                    foreach (var directory in directories)
                        foreach (var name in new[] { "zed", "zeditor", "zed-editor" })
                            Add(directory.Combine(name));

                    foreach (var id in new[] { "dev.zed.Zed", "dev.zed.ZedPreview" })
                    {
                        Add(new NPath("/var/lib/flatpak/exports/bin").Combine(id));
                        Add(NPath.HomeDirectory.Combine(".local/share/flatpak/exports/bin", id));
                    }
                    break;
            }
            return results.ToArray();
        }

        public bool TryGetInstallationForPath(string editorPath, out CodeEditor.Installation installation)
            => TryGetInstallationForPath(editorPath, Application.platform, out installation);

        internal static bool TryGetInstallationForPath(string path, RuntimePlatform platform, out CodeEditor.Installation installation)
        {
            installation = default;
            var cli = ResolveCliPath(path, platform, reportMissingCli: true);
            if (cli == null)
                return false;

            installation = CreateInstallation(new NPath(path), cli, platform);
            return true;
        }

        private static CodeEditor.Installation CreateInstallation(NPath path, NPath cli, RuntimePlatform platform)
        {
            var name = "Zed";
            if (platform == RuntimePlatform.OSXEditor && cli.FileName == "cli")
            {
                name = cli.Parent.Parent.Parent.FileNameWithoutExtension;
                if (TryGetVersionFromPlist(cli, out var version))
                    name += $" [{version}]";
            }
            else if (platform == RuntimePlatform.WindowsEditor && IsWindowsBin(cli.Parent))
            {
                var folder = Path.GetFileName(Path.GetDirectoryName(cli.Parent.ToString()));
                if (Array.IndexOf(Channels, folder) >= 0)
                    name = folder;
            }
            else if (cli.FileName == "dev.zed.ZedPreview")
                name = "Zed Preview";

            return new CodeEditor.Installation { Name = name, Path = path.MakeAbsolute().ToString() };
        }

        internal static NPath ResolveCliPath(string path, RuntimePlatform platform, bool reportMissingCli = false)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            var bundle = platform == RuntimePlatform.OSXEditor && Directory.Exists(path);
            if (!bundle && !File.Exists(path))
                return null;

            var selected = new NPath(path).MakeAbsolute();
            if (selected.IsRoot)
                return null;

            var file = selected.FileName;
            var parent = selected.Parent;
            NPath cli;
            switch (platform)
            {
                case RuntimePlatform.WindowsEditor:
                    if (!file.Equals("zed.exe", StringComparison.OrdinalIgnoreCase))
                        return null;
                    var directory = parent.ToString();
                    if (IsWindowsBin(parent) ||
                        directory.EndsWith("/WinGet/Links", StringComparison.OrdinalIgnoreCase) ||
                        directory.EndsWith("/scoop/shims", StringComparison.OrdinalIgnoreCase))
                        return selected;
                    cli = parent.Combine("bin/zed.exe");
                    break;

                case RuntimePlatform.OSXEditor:
                    if (bundle && IsZedBundle(file))
                        cli = selected.Combine("Contents/MacOS/cli");
                    else if (!bundle && parent.ToString().EndsWith("/Contents/MacOS", StringComparison.Ordinal))
                    {
                        var app = parent.Parent.Parent;
                        if (app.IsRoot || !IsZedBundle(app.FileName) || (file != "zed" && file != "cli"))
                            return null;
                        cli = parent.Combine("cli");
                    }
                    else
                        return !bundle && file == "zed" ? selected : null;
                    break;

                case RuntimePlatform.LinuxEditor:
                    // Flatpak 的宿主导出启动器会设置捆绑库路径并选中同一部署的 GUI。
                    var selectedPath = selected.ToString();
                    if ((selectedPath.Contains("/app/dev.zed.Zed/") || selectedPath.Contains("/app/dev.zed.ZedPreview/")) &&
                        (selectedPath.EndsWith("/files/bin/zed", StringComparison.Ordinal) ||
                         selectedPath.EndsWith("/files/libexec/zed-editor", StringComparison.Ordinal)))
                        return null;
                    if (file == "zed-editor" && !parent.IsRoot && parent.FileName == "libexec")
                        cli = parent.Parent.Combine("bin/zed");
                    else
                        return file == "zed" || file == "zed-editor" || file == "zeditor" ||
                            file == "dev.zed.Zed" || file == "dev.zed.ZedPreview" ? selected : null;
                    break;

                default:
                    return null;
            }
            if (File.Exists(cli.ToString()))
                return cli;
            if (reportMissingCli)
                Debug.LogWarning($"[ZedDiscovery] Missing Zed CLI at '{cli}' for '{selected}'. Reinstall Zed or select its CLI in Preferences > External Tools.");
            return null;
        }

        private static bool IsWindowsBin(NPath directory)
            => !directory.IsRoot && directory.FileName.Equals("bin", StringComparison.OrdinalIgnoreCase);

        private static bool IsZedBundle(string name)
            => name == "Zed.app" || (name.StartsWith("Zed ", StringComparison.Ordinal) &&
                name.EndsWith(".app", StringComparison.Ordinal));

        internal static bool TryGetVersionFromPlist(NPath cli, out string version)
        {
            version = null;
            try
            {
                var plist = cli.Parent.Parent.Combine("Info.plist");
                // Apple plist 常包含外部 DOCTYPE；读取版本号只需要本地 XML。
                var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
                using (var reader = XmlReader.Create(plist.ToString(), settings))
                {
                    var node = new XPathDocument(reader).CreateNavigator().SelectSingleNode(
                        "/plist/dict/key[text()='CFBundleShortVersionString']/following-sibling::*[1][self::string]/text()");
                    version = node?.Value;
                    return !string.IsNullOrWhiteSpace(version);
                }
            }
            catch (Exception ex) when (ex is XmlException || ex is XPathException || ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
