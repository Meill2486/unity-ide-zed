using System;
using System.Linq;
using System.Collections.Generic;
using Unity.CodeEditor;
using UnityEngine;

using UnityEditor;
using Microsoft.Unity.VisualStudio.Editor;

namespace UnityZed
{
    /// <summary>
    /// Zed 外部代码编辑器集成的主入口类。
    /// 实现 IExternalCodeEditor 接口，让 Unity 能够将 Zed 注册为可选的外部代码编辑器。
    /// 负责管理 Zed 的安装发现、项目文件同步（.csproj/.sln/.slnx）、
    /// 文件打开请求以及用户偏好设置界面的渲染。
    /// </summary>
    public partial class ZedExternalCodeEditor : IExternalCodeEditor
    {
        /// <summary>
        /// Unity 启动时自动注册 Zed 为可用的外部代码编辑器。
        /// InitializeOnLoadMethod 确保在 Unity Editor 启动或脚本重编译后执行。
        /// 此方法由 Unity 通过反射调用，IDE 静态分析无法识别，因此用 pragma 抑制警告。
        /// </summary>
        [InitializeOnLoadMethod]
#pragma warning disable IDE0051 // 此方法通过 Unity 反射机制被自动调用
        private static void Initialize()
            => CodeEditor.Register(new ZedExternalCodeEditor());
#pragma warning restore IDE0051

        /// <summary>
        /// 尝试创建 Visual Studio 风格的 .csproj/.sln/.slnx 项目生成器。
        /// 这里依赖 com.unity.ide.visualstudio 的内部实现类型。
        /// Unity 包升级后该类型名可能变化，因此必须做反射兜底，避免初始化阶段直接崩溃。
        /// </summary>
        /// <returns>项目生成器实例；如果找不到兼容的类型则返回 null</returns>
        private static IGenerator CreateSdkStyleGeneration()
        {
            // 从 IGenerator 所在程序集中反射查找可用的项目生成器类型
            var assembly = typeof(IGenerator).Assembly;
            var candidateTypeNames = new[]
            {
                "Microsoft.Unity.VisualStudio.Editor.SdkStyleProjectGeneration",
                "Microsoft.Unity.VisualStudio.Editor.ProjectGeneration",
            };

            foreach (var typeName in candidateTypeNames)
            {
                var type = assembly.GetType(typeName);
                if (type == null || typeof(IGenerator).IsAssignableFrom(type) == false)
                    continue;

                try
                {
                    // SDK-style 生成器在部分 Visual Studio Editor 版本中使用非公开构造函数。
                    return (IGenerator)Activator.CreateInstance(type, true);
                }
                catch (Exception exception)
                {
                    Debug.LogWarning($"[ZedExternalCodeEditor] Failed to create project generator '{typeName}'. Exception: {exception}");
                }
            }

            Debug.LogWarning("[ZedExternalCodeEditor] No compatible Visual Studio project generator was found. Zed project sync will be disabled.");
            return null;
        }

        /// <summary>明确允许交给 Zed 打开的文本/代码类文件扩展名白名单</summary>
        private static readonly HashSet<string> sSupportedTextExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".cs",
            ".csx",
            ".shader",
            ".compute",
            ".cginc",
            ".hlsl",
            ".glslinc",
            ".uxml",
            ".uss",
            ".asmdef",
            ".asmref",
            ".rsp",
            ".json",
            ".xml",
            ".txt",
            ".md",
            ".markdown",
            ".yml",
            ".yaml",
            ".toml",
            ".ini",
            ".cfg",
            ".props",
            ".targets",
            ".editorconfig",
            ".gitignore",
            ".gitattributes",
        };

        /// <summary>Zed 安装位置探测器实例</summary>
        private static readonly ZedDiscovery sDiscovery = new ZedDiscovery();

        /// <summary>Zed 进程管理器（负责启动 Zed 并传入参数）</summary>
        private ZedProcess m_Process;
        /// <summary>用户偏好设置界面管理器</summary>
        private readonly ZedPreferences m_Preferences;
        /// <summary>Zed 配置文件同步管理器（.zed/settings.json）</summary>
        private readonly ZedSettings m_Settings;
        /// <summary>Visual Studio 风格的项目生成器（用于 .csproj 和 solution 同步）</summary>
        private readonly IGenerator m_Generator;

        public ZedExternalCodeEditor()
        {
            // Unity 可能在 Initialize(path) 之前调用同步或偏好设置接口，
            // 因此只有依赖所选安装路径的进程管理器延迟初始化。
            m_Generator = CreateSdkStyleGeneration();
            m_Preferences = new ZedPreferences(m_Generator);
            m_Settings = new ZedSettings();
        }

        /// <summary>
        /// 初始化编辑器集成——当用户在 Unity 外部工具设置中选择 Zed 时调用。
        /// </summary>
        /// <param name="editorInstallationPath">用户选择的 Zed 可执行文件路径</param>
        public void Initialize(string editorInstallationPath)
        {
            m_Process = string.IsNullOrWhiteSpace(editorInstallationPath) ? null : new ZedProcess(editorInstallationPath);
        }

        //
        // 安装发现 —— 提供给 Unity 的 CodeEditor 系统调用的安装信息
        //

        /// <summary>当前系统中发现的 Zed 安装列表</summary>
        public CodeEditor.Installation[] Installations
            => sDiscovery.GetInstallations();

        /// <summary>根据路径查找对应的安装信息</summary>
        public bool TryGetInstallationForPath(string editorPath, out CodeEditor.Installation installation)
            => sDiscovery.TryGetInstallationForPath(editorPath, out installation);

        //
        // 与 Unity 的互操作接口
        //

        /// <summary>
        /// 打开指定文件（可选定位到某行某列）。
        /// 这是 Unity 用户在代码编辑器中双击脚本或从控制台跳转时调用的入口。
        /// 打开前会先确保 .csproj、solution 和 Zed 配置已同步。
        /// </summary>
        public bool OpenProject(string filePath = "", int line = -1, int column = -1)
        {
            if (m_Process == null)
            {
                Debug.LogError("[ZedExternalCodeEditor] Zed is not initialized. Select Zed again in Preferences > External Tools.");
                return false;
            }

            if (!string.IsNullOrEmpty(filePath) && !ShouldOpenInZed(filePath))
                return false;

            // 打开文件前同步项目文件，确保代码补全和符号跳转信息是最新的
            m_Generator?.Sync();

            // 同步 Zed 本地配置（如 file_scan_exclusions）
            m_Settings.Sync();

            return m_Process.OpenProject(filePath, line, column);
        }

        /// <summary>
        /// 完全同步所有项目文件和 Zed 配置。
        /// 由 Unity 在需要刷新代码辅助功能时调用（如添加新脚本后）。
        /// </summary>
        public void SyncAll()
        {
            if (m_Generator == null)
            {
                m_Settings.Sync();
                return;
            }

            m_Generator.Sync();
            m_Settings.Sync();
        }

        /// <summary>
        /// 根据文件的增删改变化决定是否需要增量同步项目文件。
        /// 相比 SyncAll 更高效，只处理有变动的文件。
        /// </summary>
        public void SyncIfNeeded(string[] addedFiles, string[] deletedFiles, string[] movedFiles, string[] movedFromFiles, string[] importedFiles)
        {
            if (m_Generator == null)
                return;

            // 将所有有变动的文件合并后交给生成器处理
            m_Generator.SyncIfNeeded(addedFiles.Union(deletedFiles).Union(movedFiles).Union(movedFromFiles), importedFiles);
        }

        //
        // 偏好设置 GUI —— 在 Unity 外部工具设置面板中渲染
        //

        /// <summary>在 Unity 的 External Tools 设置页面绘制 Zed 相关的配置 UI</summary>
        public void OnGUI()
            => m_Preferences.OnGUI();

        /// <summary>
        /// 判断某个文件是否适合交给 Zed 这类代码编辑器打开。
        /// 这里采用“文本/代码白名单”策略，而不是把所有 Unity 资源都交给 Zed。
        /// 例如 `.unity`、`.prefab`、`.asset` 等虽然本质上可序列化为文本，
        /// 但它们通常更适合在 Unity 自己的 Inspector / Scene / Prefab 工作流中处理。
        /// </summary>
        private bool ShouldOpenInZed(string filePath)
        {
            if (m_Generator != null && m_Generator.IsSupportedFile(filePath))
                return true;

            var extension = System.IO.Path.GetExtension(filePath);
            if (string.IsNullOrEmpty(extension))
                return false;

            return sSupportedTextExtensions.Contains(extension);
        }

    }
}
