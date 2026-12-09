using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using NiceIO;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace UnityZed.Tests
{
    public class ZedProcessTests
    {
        private const int TestTimeoutMs = 5000;
        private static string Project => ZedProcess.QuoteArgument(new NPath(Application.dataPath).Parent.ToString());

        [Test]
        public void PendingTargetCanBeReplacedByTheActiveTarget()
        {
            var commands = new List<string>();
            var duplicates = new List<bool>();
            using (var started = new ManualResetEventSlim())
            using (var resume = new ManualResetEventSlim())
            {
                var process = new ZedProcess(null, (arguments, operation) =>
                {
                    commands.Add(arguments);
                    if (commands.Count != 1)
                        return true;
                    started.Set();
                    return resume.Wait(TestTimeoutMs);
                });
                var behavior = ZedOpenBehavior.ExistingWindow;
                var worker = process.EnqueueOpenRequest("A", behavior, duplicates.Add);
                try
                {
                    Assert.IsTrue(started.Wait(TestTimeoutMs));
                    process.EnqueueOpenRequest("A", behavior, duplicates.Add);
                    process.EnqueueOpenRequest("B", behavior, duplicates.Add);
                    process.EnqueueOpenRequest("B", behavior, duplicates.Add);
                    process.EnqueueOpenRequest("A", behavior, duplicates.Add);
                }
                finally
                {
                    resume.Set();
                    Assert.IsTrue(worker.Wait(TestTimeoutMs));
                }
            }
            var project = "--existing " + Project;
            CollectionAssert.AreEqual(new[] { project, project, "--existing \"A\"" }, commands);
            CollectionAssert.AreEqual(new[] { false, true, false, true, false }, duplicates);
        }

        [TestCase("project open request", 3)]
        [TestCase("file open request", 4)]
        public void FailedRequestCanBeRetriedImmediately(string failingOperation, int expectedCommands)
        {
            var commands = 0;
            var failed = false;
            var process = new ZedProcess(null, (arguments, operation) =>
            {
                commands++;
                if (failed || operation != failingOperation)
                    return true;
                failed = true;
                return false;
            });
            var duplicates = new List<bool>();
            for (var i = 0; i < 3; i++)
                Assert.IsTrue(process.EnqueueOpenRequest("A", ZedOpenBehavior.ExistingWindow, duplicates.Add).Wait(TestTimeoutMs));
            Assert.AreEqual(expectedCommands, commands);
            CollectionAssert.AreEqual(new[] { false, false, true }, duplicates);
        }

        [Test]
        public void ProjectFlagsFollowTheSelectedBehaviorForEachRequest()
        {
            var commands = new List<string>();
            var process = new ZedProcess(null, (arguments, operation) =>
            {
                if (operation == "project open request")
                    commands.Add(arguments);
                return true;
            });
            var follow = ZedOpenBehavior.FollowZedSettings;
            var newWindow = ZedOpenBehavior.AlwaysNewWindow;
            var behaviors = new[] { follow, follow, newWindow, newWindow, ZedOpenBehavior.ExistingWindow, newWindow, follow };
            for (var i = 0; i < behaviors.Length; i++)
            {
                // Use the same target across policy changes to exercise cooldown deduplication.
                var target = i == 0 || i == 2 ? "A" : "B";
                Assert.IsTrue(process.EnqueueOpenRequest(target, behaviors[i]).Wait(TestTimeoutMs));
            }
            var existing = "--existing " + Project;
            var create = "--new " + Project;
            CollectionAssert.AreEqual(new[] { Project, existing, create, create, existing, create, Project }, commands);
        }

        [Test]
        public void WaitingForARunningProcessTimesOut()
        {
            LogAssert.Expect(LogType.Warning, "[ZedProcess] Zed CLI timeout test timed out after 10 ms.");
            var wait = Task.Run(() => ZedProcess.WaitForExit(Process.GetCurrentProcess(), "timeout test", 10));
            Assert.IsTrue(wait.Wait(TestTimeoutMs));
            Assert.IsFalse(wait.Result);
        }

        [TestCase("two words", "\"two words\"")]
        [TestCase("a\"b", "\"a\\\"b\"")]
        [TestCase("a\\\"b", "\"a\\\\\\\"b\"")]
        [TestCase("path with space\\", "\"path with space\\\\\"")]
        public void QuotesEachCliArgument(string value, string expected)
        {
            Assert.AreEqual(expected, ZedProcess.QuoteArgument(value));
        }

        [TestCase(RuntimePlatform.WindowsEditor, 4, 2, "file(4,2)")]
        [TestCase(RuntimePlatform.WindowsEditor, 4, -1, "file(4)")]
        [TestCase(RuntimePlatform.OSXEditor, 4, 2, "file:4:2")]
        [TestCase(RuntimePlatform.LinuxEditor, 4, 0, "file:4")]
        [TestCase(RuntimePlatform.WindowsEditor, 0, 2, "file")]
        [TestCase(RuntimePlatform.LinuxEditor, -1, 2, "file")]
        public void FormatsFilePositionForTheEditorPlatform(RuntimePlatform platform, int line, int column, string expected)
        {
            Assert.AreEqual(expected, ZedProcess.BuildFileTargetArgument("file", line, column, platform));
        }
    }
}
