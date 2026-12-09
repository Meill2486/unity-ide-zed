using System;
using System.Text.RegularExpressions;
using Unity.CodeEditor;
using UnityEditor;

namespace UnityZed
{
    /// <summary>让 Zed 的 Roslyn 项目配置与 Unity 实际编译环境保持一致。</summary>
    internal sealed class ZedProjectFilePostprocessor : AssetPostprocessor
    {
        private static readonly Regex sLatest = new Regex(@"(<LangVersion>\s*)latest(\s*</LangVersion>)", RegexOptions.IgnoreCase);

        public static string OnGeneratedCSProject(string path, string content)
        {
            // 回调是全局的，用户切换到其他 IDE 后不能继续改写其项目文件。
            if (string.IsNullOrEmpty(content) || !(CodeEditor.CurrentEditor is ZedExternalCodeEditor))
                return content;

            // VSTU 在当前编辑器不是 Visual Studio 时会写入 latest，导致 Roslyn 推荐 Unity 不支持的新语法。
            content = sLatest.Replace(content, match =>
                match.Groups[1].Value + GetLanguageVersion() + match.Groups[2].Value);

            return content;
        }

        private static string GetLanguageVersion()
        {
#if UNITY_2021_2_OR_NEWER
            return "9.0";
#elif UNITY_2020_2_OR_NEWER
            return "8.0";
#else
            return "7.3";
#endif
        }

    }
}