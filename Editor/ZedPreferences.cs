using UnityEngine;
using UnityEditor;
using Microsoft.Unity.VisualStudio.Editor;

namespace UnityZed
{
    /// <summary>Zed CLI 打开 Unity 工程时采用的窗口策略。</summary>
    public enum ZedOpenBehavior
    {
        ExistingWindow = 0,
        FollowZedSettings = 1,
        AlwaysNewWindow = 2,
    }

    /// <summary>
    /// Zed 编辑器的偏好设置界面类。
    /// 在 Unity 的 External Tools（Preferences > External Tools）设置面板中渲染
    /// Zed 相关信息，以及 .csproj 生成范围控制。
    /// </summary>
    public class ZedPreferences
    {
        private const string OpenBehaviorPreferenceKey = "UnityZed.OpenBehavior";

        /// <summary>Visual Studio 风格的项目生成器，用于控制 .csproj 的生成选项</summary>
        private readonly IGenerator m_Generator;

        /// <summary>
        /// 当前窗口策略。使用 EditorPrefs 可在 Unity 2019 及更高版本中持久保存，
        /// 且不会向 Unity 工程写入仅属于本机编辑器的偏好。
        /// </summary>
        public static ZedOpenBehavior OpenBehavior
        {
            get
            {
                var value = EditorPrefs.GetInt(OpenBehaviorPreferenceKey, (int)ZedOpenBehavior.FollowZedSettings);
                return System.Enum.IsDefined(typeof(ZedOpenBehavior), value)
                    ? (ZedOpenBehavior)value
                    : ZedOpenBehavior.FollowZedSettings;
            }
            private set => EditorPrefs.SetInt(OpenBehaviorPreferenceKey, (int)value);
        }

        public ZedPreferences(IGenerator generator)
        {
            m_Generator = generator;
        }

        /// <summary>
        /// 绘制偏好设置界面。
        /// 包括当前 Zed 包的版本信息，以及选择为哪些类型的包生成 .csproj 文件的选项。
        /// 如果项目生成器不可用，则仅显示版本信息。
        /// </summary>
        public void OnGUI()
        {
            // 右上角显示 Zed 包版本信息
            GUILayout.BeginHorizontal();
            GUILayout.FlexibleSpace();

            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(GetType().Assembly);

            var style = new GUIStyle
            {
                richText = true,
                margin = new RectOffset(0, 4, 0, 0)
            };

            var packageLabel = package == null
                ? "Zed Editor enabled"
                : $"{package.displayName} v{package.version} enabled";

            GUILayout.Label($"<size=10><color=grey>{packageLabel}</color></size>", style);
            GUILayout.EndHorizontal();

            EditorGUILayout.Space();
            DrawOpenBehaviorSetting();
            EditorGUILayout.Space();

            if (m_Generator == null)
            {
                EditorGUILayout.HelpBox("No compatible Visual Studio project generator was found. Automatic solution and project file generation is disabled.", MessageType.Warning);
                return;
            }

            // 为各类包生成 .csproj 的开关选项
            EditorGUILayout.LabelField("Generate .csproj files for:");
            EditorGUI.indentLevel++;
            SettingsButton(ProjectGenerationFlag.Embedded, "Embedded packages", "", m_Generator);
            SettingsButton(ProjectGenerationFlag.Local, "Local packages", "", m_Generator);
            SettingsButton(ProjectGenerationFlag.Registry, "Registry packages", "", m_Generator);
            SettingsButton(ProjectGenerationFlag.Git, "Git packages", "", m_Generator);
            SettingsButton(ProjectGenerationFlag.BuiltIn, "Built-in packages", "", m_Generator);
            SettingsButton(ProjectGenerationFlag.LocalTarBall, "Local tarball", "", m_Generator);
            SettingsButton(ProjectGenerationFlag.Unknown, "Packages from unknown sources", "", m_Generator);
            if (m_Generator.GetType().Name != "SdkStyleProjectGeneration")
                SettingsButton(ProjectGenerationFlag.PlayerAssemblies, "Player projects", "For each player project generate an additional csproj with the name 'project-player.csproj'", m_Generator);
            RegenerateProjectFiles(m_Generator);
            EditorGUI.indentLevel--;
        }

        /// <summary>
        /// 绘制 Zed 窗口策略。默认遵循 Zed CLI 设置；打开脚本时由进程管理器分两阶段激活工程和文件。
        /// </summary>
        private static void DrawOpenBehaviorSetting()
        {
            EditorGUILayout.LabelField("Zed window behavior:");
            EditorGUI.indentLevel++;

            var labels = new[]
            {
                new GUIContent("Reuse existing Zed window", "Ask Zed to reuse an existing window when opening the project."),
                new GUIContent("Follow Zed CLI setting", "Use cli_default_open_behavior for the first project open, then reuse the project window."),
                new GUIContent("Always open a new window", "Open the project in a new Zed window for each request."),
            };

            var selectedIndex = (int)OpenBehavior;
            var newSelectedIndex = EditorGUILayout.Popup(new GUIContent("Open projects in"), selectedIndex, labels);
            if (newSelectedIndex != selectedIndex)
                OpenBehavior = (ZedOpenBehavior)newSelectedIndex;

            if (OpenBehavior == ZedOpenBehavior.AlwaysNewWindow)
            {
                EditorGUILayout.HelpBox(
                    "This mode creates a new Zed window for every open request, including file navigation from the Unity Console.",
                    MessageType.Warning);
            }

            EditorGUI.indentLevel--;
        }

        /// <summary>
        /// 绘制 "重新生成项目文件" 按钮，点击后强制执行一次完整的 .csproj 和 solution 同步。
        /// </summary>
        private static void RegenerateProjectFiles(IGenerator generator)
        {
            var rect = EditorGUI.IndentedRect(EditorGUILayout.GetControlRect());
            rect.width = 252;
            if (GUI.Button(rect, "Regenerate project files"))
                generator.Sync();
        }

        /// <summary>
        /// 绘制一个切换开关，用于控制是否为指定类型的包生成 .csproj 文件。
        /// </summary>
        /// <param name="preference">项目生成标志，表示包的类型</param>
        /// <param name="guiMessage">界面上显示的文本</param>
        /// <param name="toolTip">鼠标悬停时的提示文本</param>
        /// <param name="generator">项目生成器实例</param>
        private static void SettingsButton(ProjectGenerationFlag preference, string guiMessage, string toolTip, IGenerator generator)
        {
            var prevValue = generator.AssemblyNameProvider.ProjectGenerationFlag.HasFlag(preference);

            var newValue = EditorGUILayout.Toggle(new GUIContent(guiMessage, toolTip), prevValue);
            if (newValue != prevValue)
                generator.AssemblyNameProvider.ToggleProjectGeneration(preference);
        }
    }
}
