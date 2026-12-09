using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NiceIO;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityZed.Tests
{
    public class ZedDiscoveryTests
    {
        private NPath root;

        [SetUp]
        public void SetUp()
        {
            root = new NPath(Path.GetTempPath()).Combine(Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root.ToString());
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(root.ToString(), true);
        }

        private NPath CreateFile(string relativePath, string contents = "")
        {
            var path = root.Combine(relativePath);
            Directory.CreateDirectory(path.Parent.ToString());
            File.WriteAllText(path.ToString(), contents);
            return path;
        }

        [Test]
        public void WindowsGuiRequiresNativeCliInItsOwnInstallation()
        {
            var gui = CreateFile("Zed Preview/Zed.exe");
            Assert.IsNull(ZedDiscovery.ResolveCliPath(gui.ToString(), RuntimePlatform.WindowsEditor));
            LogAssert.Expect(LogType.Warning, new Regex("Missing Zed CLI at .*Zed Preview/bin/zed.exe"));
            Assert.IsFalse(ZedDiscovery.TryGetInstallationForPath(gui.ToString(), RuntimePlatform.WindowsEditor, out _));
            var script = CreateFile("Zed Preview/bin/zed");
            Assert.IsNull(ZedDiscovery.ResolveCliPath(gui.ToString(), RuntimePlatform.WindowsEditor));
            Assert.IsNull(ZedDiscovery.ResolveCliPath(script.ToString(), RuntimePlatform.WindowsEditor));
            var cli = CreateFile("Zed Preview/bin/zed.exe");
            Assert.AreEqual(cli, ZedDiscovery.ResolveCliPath(gui.ToString(), RuntimePlatform.WindowsEditor));
            Assert.IsTrue(ZedDiscovery.TryGetInstallationForPath(gui.ToString(), RuntimePlatform.WindowsEditor, out var installation));
            Assert.AreEqual("Zed Preview", installation.Name);
        }

        [Test, UnityPlatform(RuntimePlatform.WindowsEditor)]
        public void DiscoversWindowsChannelsInStableFirstOrder()
        {
            var channels = new[] { "Zed", "Zed Preview", "Zed Nightly" };
            foreach (var channel in channels)
            {
                CreateFile(channel + "/Zed.exe");
                CreateFile(channel + "/bin/zed.exe");
            }

            var previous = Environment.GetEnvironmentVariable("ProgramFiles");
            try
            {
                Environment.SetEnvironmentVariable("ProgramFiles", root.ToString());
                var installations = new ZedDiscovery().GetInstallations()
                    .Where(installation => installation.Path.StartsWith(root + "/", StringComparison.Ordinal));
                CollectionAssert.AreEqual(channels, installations.Select(installation => installation.Name));
            }
            finally
            {
                Environment.SetEnvironmentVariable("ProgramFiles", previous);
            }
        }

        [TestCase("Zed/bin/zed.exe")]
        [TestCase("Microsoft/WinGet/Links/zed.exe")]
        [TestCase("scoop/shims/zed.exe")]
        public void KeepsExplicitWindowsCli(string path)
        {
            var selected = CreateFile(path);
            CreateFile(selected.Parent.RelativeTo(root).Combine("bin/zed.exe").ToString());
            Assert.AreEqual(selected, ZedDiscovery.ResolveCliPath(selected.ToString(), RuntimePlatform.WindowsEditor));
        }

        [TestCase("Zed.app")]
        [TestCase("Zed Preview.app")]
        [TestCase("Zed Nightly.app")]
        [TestCase("Zed Dev.app")]
        public void MacBundleAndGuiRequireTheirOwnCli(string name)
        {
            var gui = CreateFile(name + "/Contents/MacOS/zed");
            var app = root.Combine(name);
            Assert.IsNull(ZedDiscovery.ResolveCliPath(app.ToString(), RuntimePlatform.OSXEditor));
            Assert.IsNull(ZedDiscovery.ResolveCliPath(gui.ToString(), RuntimePlatform.OSXEditor));
            var cli = CreateFile(name + "/Contents/MacOS/cli");
            foreach (var path in new[] { app, gui, cli })
            {
                Assert.AreEqual(cli, ZedDiscovery.ResolveCliPath(path.ToString(), RuntimePlatform.OSXEditor));
                Assert.IsTrue(ZedDiscovery.TryGetInstallationForPath(path.ToString(), RuntimePlatform.OSXEditor, out var installation));
                Assert.AreEqual(path.ToString(), installation.Path);
            }
        }

        [TestCase("zed")]
        [TestCase("zeditor")]
        [TestCase("zed-editor")]
        [TestCase("dev.zed.Zed")]
        [TestCase("dev.zed.ZedPreview")]
        public void KeepsExplicitLinuxCli(string name)
        {
            CreateFile("usr/bin/zed");
            var selected = CreateFile("usr/bin/" + name);
            Assert.AreEqual(selected, ZedDiscovery.ResolveCliPath(selected.ToString(), RuntimePlatform.LinuxEditor));
            Assert.IsTrue(ZedDiscovery.TryGetInstallationForPath(selected.ToString(), RuntimePlatform.LinuxEditor, out var installation));
            Assert.AreEqual(selected.ToString(), installation.Path);
        }

        [Test]
        public void LinuxTarballGuiRequiresSiblingCli()
        {
            var gui = CreateFile("zed.app/libexec/zed-editor");
            Assert.IsNull(ZedDiscovery.ResolveCliPath(gui.ToString(), RuntimePlatform.LinuxEditor));
            var cli = CreateFile("zed.app/bin/zed");
            Assert.AreEqual(cli, ZedDiscovery.ResolveCliPath(gui.ToString(), RuntimePlatform.LinuxEditor));
        }

        [TestCase("unrelated/zed.bat", RuntimePlatform.WindowsEditor)]
        [TestCase("Other.app/Contents/MacOS/cli", RuntimePlatform.OSXEditor)]
        [TestCase("Other.app/Contents/MacOS/zed", RuntimePlatform.OSXEditor)]
        [TestCase("Zed.app/contents-copy/MacOS/cli", RuntimePlatform.OSXEditor)]
        [TestCase("bin/zed.txt", RuntimePlatform.LinuxEditor)]
        [TestCase("flatpak/app/dev.zed.Zed/current/active/files/bin/zed", RuntimePlatform.LinuxEditor)]
        public void RejectsInvalidSelection(string path, RuntimePlatform platform)
        {
            Assert.IsFalse(ZedDiscovery.TryGetInstallationForPath(CreateFile(path).ToString(), platform, out _));
        }

        [Test]
        public void MalformedOptionalPlistKeepsTheInstallation()
        {
            var cli = CreateFile("Zed Preview.app/Contents/MacOS/cli");
            var plist = CreateFile("Zed Preview.app/Contents/Info.plist", "<!DOCTYPE plist SYSTEM 'file:///absent.dtd'><plist><dict>" +
                "<key>CFBundleShortVersionString</key><string>1.2.3</string></dict></plist>");
            Assert.IsTrue(ZedDiscovery.TryGetVersionFromPlist(cli, out var version));
            Assert.AreEqual("1.2.3", version);
            File.WriteAllText(plist.ToString(), "<plist>");
            Assert.IsFalse(ZedDiscovery.TryGetVersionFromPlist(cli, out version));
            Assert.IsNull(version);
            Assert.IsTrue(ZedDiscovery.TryGetInstallationForPath(cli.ToString(), RuntimePlatform.OSXEditor, out var installation));
            Assert.AreEqual("Zed Preview", installation.Name);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("  ")]
        public void EmptySelectionFailsBeforeProjectOpen(string path)
        {
            var editor = new ZedExternalCodeEditor();
            editor.Initialize(path);
            LogAssert.Expect(LogType.Error, new Regex("Zed is not initialized"));
            Assert.IsFalse(editor.OpenProject());
            LogAssert.Expect(LogType.Error, new Regex("Cannot find the Zed CLI"));
            Assert.IsFalse(new ZedProcess(path).OpenProject());
        }

        [Test]
        public void GuiOnlyInstallFailsBeforeQueuingOpen()
        {
            var path = Application.platform == RuntimePlatform.WindowsEditor ? "Zed/Zed.exe" :
                Application.platform == RuntimePlatform.OSXEditor ? "Zed.app/Contents/MacOS/zed" : "libexec/zed-editor";
            var process = new ZedProcess(CreateFile(path).ToString());
            LogAssert.Expect(LogType.Error, new Regex("Cannot find the Zed CLI"));
            Assert.IsFalse(process.OpenProject());
        }
    }
}
