using System;
using System.IO;
using NUnit.Framework;
using Unity.CodeEditor;
using UnityEditor;
using UnityEngine;

namespace UnityZed.Tests
{
    public class ZedProjectFilePostprocessorTests
    {
        [Test]
        public void RewritesOnlyLatestAndOnlyForZed()
        {
            const string content = "<Project><LangVersion>latest</LangVersion><LangVersion>7.0</LangVersion></Project>";
#if UNITY_2021_2_OR_NEWER
            const string expectedVersion = "9.0";
#elif UNITY_2020_2_OR_NEWER
            const string expectedVersion = "8.0";
#else
            const string expectedVersion = "7.3";
#endif
            const string preference = "kScriptsDefaultApp";
            var hadPreference = EditorPrefs.HasKey(preference);
            var previousEditor = CodeEditor.CurrentEditorInstallation;
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "bin"));
            try
            {
                var cli = Path.Combine(directory.FullName, Application.platform == RuntimePlatform.WindowsEditor ? "zed.exe" : "zed");
                File.WriteAllText(cli, "");
                CodeEditor.SetExternalScriptEditor(cli);
                Assert.IsInstanceOf<ZedExternalCodeEditor>(CodeEditor.CurrentEditor);
                Assert.AreEqual(content.Replace("latest", expectedVersion),
                    ZedProjectFilePostprocessor.OnGeneratedCSProject("Test.csproj", content));

                CodeEditor.SetExternalScriptEditor("");
                Assert.IsFalse(CodeEditor.CurrentEditor is ZedExternalCodeEditor);
                Assert.AreEqual(content, ZedProjectFilePostprocessor.OnGeneratedCSProject("Test.csproj", content));
            }
            finally
            {
                CodeEditor.SetExternalScriptEditor(previousEditor);
                if (!hadPreference)
                    EditorPrefs.DeleteKey(preference);
                directory.Parent.Delete(true);
            }
        }
    }
}
