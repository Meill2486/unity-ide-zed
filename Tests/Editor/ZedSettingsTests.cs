using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NiceIO;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityZed.SimpleJSON;

namespace UnityZed.Tests
{
    public class ZedSettingsTests
    {
        private string directory;
        private string path;
        private ZedSettings settings;

        [SetUp]
        public void SetUp()
        {
            directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
            path = Path.Combine(directory, "settings.json");
            settings = new ZedSettings(new NPath(path));
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(directory, true);
        }

        [Test]
        public void ParsesCommentsAndTrailingCommas()
        {
            var root = JSON.Parse("// preamble\r\n{\"a\": /* note */ [\"//literal/*\",],}");
            Assert.AreEqual(1, root.Count);
            Assert.AreEqual(1, root["a"].Count);
            Assert.AreEqual("//literal/*", root["a"][0].Value);
        }

        [Test]
        public void DisablingCommentsRejectsBothStyles()
        {
            bool previous = JSONNode.allowLineComments;
            try
            {
                JSONNode.allowLineComments = false;
                Assert.Throws<FormatException>(() => JSON.Parse("// note\n{}"));
                Assert.Throws<FormatException>(() => JSON.Parse("{/* note */}"));
            }
            finally
            {
                JSONNode.allowLineComments = previous;
            }
        }

        [TestCase("{/* unfinished")]
        [TestCase("{\"a\":1,\"nested\":{")]
        [TestCase("[1,")]
        [TestCase("{\"a\":1]")]
        [TestCase("[1 2]")]
        [TestCase("[1,,]")]
        [TestCase("{\"a\":}")]
        [TestCase("{\"a\":01}")]
        [TestCase("{} {}")]
        public void RejectsMalformedJson(string source)
        {
            Assert.Throws<FormatException>(() => JSON.Parse(source));
        }

        [Test]
        public void CreatesDefaultsInMissingDirectory()
        {
            path = Path.Combine(directory, ".zed", "settings.json");
            new ZedSettings(new NPath(path)).Sync();
            var values = JSON.Parse(File.ReadAllText(path))["file_scan_exclusions"].Children.Select(n => n.Value).ToArray();
            CollectionAssert.IsSubsetOf(new[] { "...", "Library/", "logs/", "Logs/", "**/*.meta" }, values);
            Assert.IsFalse(values.Intersect(new[] { "build/", "Build/", "ProjectSettings/", "logs", "Logs" }).Any());
        }

        [TestCase(true)]
        [TestCase(false)]
        public void InsertsOnlyMissingEntriesAndPreservesSourceBytes(bool existingArray)
        {
            string prefix = "\uFEFF{\r\n  // a large number\r\n  \"n\": 9007199254740993,\r\n" +
                "  \"nested\": {\"file_scan_exclusions\": false},\r\n" +
                (existingArray ? "  \"file_scan_exclu\\u0073ions\": [\"*.csproj\", \"Library/\", /* mine ] } */\r\n"
                               : "  /* mine ] } */\r\n");
            string suffix = existingArray ? "  ],\r\n}\r\n" : "}\r\n";
            var utf8 = new UTF8Encoding(false);
            File.WriteAllBytes(path, utf8.GetBytes(prefix + suffix));
            settings.Sync();
            byte[] bytes = File.ReadAllBytes(path);
            CollectionAssert.AreEqual(utf8.GetBytes(prefix), bytes.Take(utf8.GetByteCount(prefix)));
            CollectionAssert.AreEqual(utf8.GetBytes(suffix), bytes.Skip(bytes.Length - utf8.GetByteCount(suffix)));
            var array = JSON.Parse(utf8.GetString(bytes))["file_scan_exclusions"];
            var values = array.Children.Select(n => n.Value).ToArray();
            Assert.AreEqual(!existingArray, values.Contains("..."));
            Assert.AreEqual(existingArray, values.Contains("*.csproj"));
            Assert.AreEqual(1, values.Count(v => v == "Library/"));
            CollectionAssert.Contains(values, "Temp/");
            Assert.IsTrue(utf8.GetString(bytes).EndsWith(",\r\n" + suffix, StringComparison.Ordinal));

            File.SetLastWriteTimeUtc(path, new DateTime(2001, 1, 1));
            var timestamp = File.GetLastWriteTimeUtc(path);
            settings.Sync();
            Assert.AreEqual(timestamp, File.GetLastWriteTimeUtc(path));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }

        [TestCase("{}", true)]
        [TestCase("{\"a\":42 // keep\n}", true)]
        [TestCase("{\"file_scan_exclusions\":[]}", false)]
        [TestCase("{\"file_scan_exclusions\":[\"foo\" // keep\n]}", false)]
        public void InsertsIntoEmptyContainersAndAfterValuesWithoutTrailingCommas(string source, bool inherit)
        {
            File.WriteAllText(path, source);
            settings.Sync();
            var array = JSON.Parse(File.ReadAllText(path))["file_scan_exclusions"];
            Assert.IsTrue(array.Children.Any(n => n.Value == "Temp/"));
            Assert.AreEqual(inherit, array.Children.Any(n => n.Value == "..."));
            if (source.Contains("// keep"))
                StringAssert.Contains(", // keep\n", File.ReadAllText(path));
        }

        [TestCase("")]
        [TestCase("{\"nested\":{")]
        [TestCase("{/*}")]
        [TestCase("[]")]
        [TestCase("null")]
        [TestCase("{\"file_scan_exclusions\":null}")]
        [TestCase("{\"file_scan_exclusions\":\"override\"}")]
        public void InvalidSettingsStayUntouched(string source)
        {
            File.WriteAllText(path, source);
            byte[] original = File.ReadAllBytes(path);
            ExpectWarning();
            settings.Sync();
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
        }

        [Test]
        public void UnreadableSettingsStayUntouched()
        {
            File.WriteAllText(path, "{}");
            using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                ExpectWarning();
                settings.Sync();
            }
            Assert.AreEqual("{}", File.ReadAllText(path));
        }

        [Test]
        public void UndecodableSettingsStayUntouched()
        {
            byte[] original = { (byte)'{', (byte)'/', (byte)'/', 0xff, 10, (byte)'}' };
            File.WriteAllBytes(path, original);
            ExpectWarning();
            settings.Sync();
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
        }

        [Test]
        public void ReadOnlySettingsStayUntouched()
        {
            File.WriteAllText(path, "{}");
            File.SetAttributes(path, FileAttributes.ReadOnly);
            try
            {
                ExpectWarning();
                settings.Sync();
                Assert.AreEqual("{}", File.ReadAllText(path));
            }
            finally
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }
        }

        private static void ExpectWarning()
        {
            LogAssert.Expect(LogType.Warning, new Regex(@"^\[ZedSettings\] Could not sync "));
        }
    }
}
