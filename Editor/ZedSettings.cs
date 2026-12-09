using UnityEngine;
using NiceIO;
using UnityZed.SimpleJSON;
using System;
using System.Collections.Generic;

namespace UnityZed
{
    /// <summary>
    /// Zed 本地配置文件管理器。
    /// 负责维护 Unity 项目根目录下的 .zed/settings.json 文件。
    /// 主要作用是确保 Zed 不会索引 Unity 项目中大量的构建产物和二进制资源文件
    /// （如 Library、Temp、.meta、.dll、图片、模型等），从而提升 Zed 的搜索速度和性能。
    /// </summary>
    public class ZedSettings
    {
        /// <summary>
        /// Unity 编辑器启动或脚本重编译后，自动确保项目内存在可用的 Zed 配置文件。
        /// 使用 InitializeOnLoadMethod 特性，在进入 Editor 时自动执行一次 Sync。
        /// </summary>
        [UnityEditor.InitializeOnLoadMethod]
        public static void AutoSyncOnLoad()
        {
            var settings = new ZedSettings();
            settings.Sync();
        }

        /// <summary>Zed 配置文件路径：<项目根目录>/.zed/settings.json</summary>
        private readonly NPath m_SettingsPath;

        public ZedSettings()
        {
            m_SettingsPath = new NPath(Application.dataPath).Parent.Combine(".zed/settings.json");
        }

        /// <summary>
        /// 同步 Zed 配置文件。
        /// 如果文件不存在则创建默认配置；如果文件损坏则重新创建；
        /// 无论哪种情况，都会确保 file_scan_exclusions 中包含 Unity 项目所需的排除项。
        /// 用户自定义的其他配置项会被保留（因为这里是补齐而非覆盖）。
        /// </summary>
        public void Sync()
        {
            JSONNode root;
            string originalText = null;

            if (m_SettingsPath.FileExists() == false)
            {
                root = CreateDefaultSettings();
            }
            else
            {
                try
                {
                    originalText = m_SettingsPath.ReadAllText();

                    // SimpleJSON 在解析空文件或纯空白文本时，不会抛异常，
                    // 而是会返回一个值为 string.Empty 的 JSONString 节点。
                    // 这会让后续逻辑误以为配置有效，并最终把 settings.json 写成 ""。
                    // 因此这里必须先把空文本显式视为无效配置。
                    if (string.IsNullOrWhiteSpace(originalText))
                    {
                        throw new InvalidOperationException("Zed settings file is empty.");
                    }

                    root = JSON.Parse(originalText);

                    // settings.json 的根节点必须是 JSON 对象。
                    // 像 ""、123、[] 这类虽然是合法 JSON，但都不是我们期望的配置结构，
                    // 必须按损坏配置处理并重建。
                    if (root == null || root.IsObject == false)
                    {
                        throw new InvalidOperationException("Parsed JSON is null.");
                    }
                }
                catch (Exception exception)
                {
                    Debug.LogWarning($"[ZedSettings] Zed settings file is invalid and will be recreated. Exception: {exception.Message}");
                    root = CreateDefaultSettings();
                }
            }

            // 这里不是简单覆盖用户配置，而是把 Unity 项目常见的大文件和生成物排除项补齐进去。
            // 这样既能保留用户自定义配置，也能避免 Zed 把 Library、Temp、资源文件等都扫进去。
            EnsureFileScanExclusions(root);

            var updatedText = root.ToString(2);
            if (string.Equals(originalText, updatedText, StringComparison.Ordinal))
                return;

            // 仅在内容变化时写回，避免无意义的文件系统事件触发 Zed 重新扫描。
            m_SettingsPath.Parent.CreateDirectory();
            m_SettingsPath.WriteAllText(updatedText);
        }

        /// <summary>
        /// 根据默认模板创建一个最小可用配置。
        /// 初始配置只有一个空的 file_scan_exclusions 数组。
        /// </summary>
        private static JSONNode CreateDefaultSettings()
            => JSON.Parse(kDefaultSettings);

        /// <summary>
        /// 确保 settings.json 中存在并补齐 file_scan_exclusions 字段。
        /// 该方法会：
        /// 1. 如果字段不存在，创建一个新的 JSON 数组
        /// 2. 清理由旧版插件添加、但会影响 Roslyn 项目热重载的排除项
        /// 3. 收集已有排除项（去重）
        /// 4. 将必要的排除项合并进去（不会重复添加）
        /// 这样既可以保留用户的个性化排除配置，也能保证 Unity 项目的必须排除项不缺漏。
        /// </summary>
        private static void EnsureFileScanExclusions(JSONNode root)
        {
            var array = root["file_scan_exclusions"]?.AsArray;
            if (array == null)
            {
                array = new JSONArray();
                root["file_scan_exclusions"] = array;
            }

            // 旧版插件会排除项目文件，导致 Zed 可能无法把 Unity 重新生成项目后的文件变化通知给 Roslyn。
            // 倒序删除可避免数组索引在移除元素后发生偏移。
            for (var index = array.Count - 1; index >= 0; index--)
            {
                var value = array[index].Value;
                if (sObsoleteProjectFileExclusions.Contains(value))
                    array.Remove(index);
            }

            // 收集已有的排除项，避免重复添加
            // 这里必须使用区分大小写的去重方式。
            // 原因：Zed 的 glob/路径匹配并不能假定一定是大小写不敏感，
            // 所以像 "*.fbx" 和 "*.FBX"、"library/" 和 "Library/" 在配置语义上不是同一条。
            // 如果用 OrdinalIgnoreCase，会把这些本来需要并存的规则吞掉，导致部分文件未被排除。
            var existing = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in array.Children)
            {
                var value = item.Value;
                if (string.IsNullOrWhiteSpace(value) == false)
                    existing.Add(value);
            }

            // 补齐必要但缺失的排除项
            foreach (var exclusion in kRequiredExclusions)
            {
                if (existing.Add(exclusion))
                    array.Add(exclusion);
            }
        }

        private static readonly HashSet<string> sObsoleteProjectFileExclusions = new HashSet<string>(StringComparer.Ordinal)
        {
            "*.csproj",
            "**/*.csproj",
            "*.sln",
            "**/*.sln",
            "*.slnx",
            "**/*.slnx",
        };

        /// <summary>默认配置文件内容模板</summary>
        private const string kDefaultSettings = @"{
  ""file_scan_exclusions"": []
}";

        /// <summary>
        /// Unity 项目必需的文件扫描排除列表。
        /// Unity 项目里这些文件和目录通常不需要让 Zed 建索引，否则会拖慢搜索、占用更多资源。
        /// 包括：
        ///   - 特定隐藏目录（.git/、.vs/、.vscode/，注意没有排除 .zed/）
        ///   - 临时文件（*~）
        ///   - Unity 元数据和资源文件（.meta、.asset、.prefab、.unity 等）
        ///   - 二进制/图片/音频资产
        ///   - 3D 模型文件
        ///   - 构建输出目录（build/、library/、temp/、obj/ 等）
        ///   - 日志文件
        /// </summary>
        private static readonly string[] kRequiredExclusions =
        {
            ".git/",
            ".vs/",
            ".vscode/",
            "**/*~",
            "**/*.meta",
            "**/*.booproj",
            "**/*.pibd",
            "**/*.suo",
            "**/*.user",
            "**/*.userprefs",
            "**/*.unityproj",
            "**/*.dll",
            "**/*.exe",
            "**/*.pdf",
            "**/*.mid",
            "**/*.midi",
            "**/*.wav",
            "**/*.gif",
            "**/*.ico",
            "**/*.jpg",
            "**/*.jpeg",
            "**/*.png",
            "**/*.psd",
            "**/*.tga",
            "**/*.tif",
            "**/*.tiff",
            "**/*.3ds",
            "**/*.3DS",
            "**/*.fbx",
            "**/*.FBX",
            "**/*.lxo",
            "**/*.LXO",
            "**/*.ma",
            "**/*.MA",
            "**/*.obj",
            "**/*.OBJ",
            "**/*.asset",
            "**/*.cubemap",
            "**/*.flare",
            "**/*.mat",
            "**/*.prefab",
            "**/*.unity",
            "build/",
            "Build/",
            "library/",
            "Library/",
            "obj/",
            "Obj/",
            "ProjectSettings/",
            "UserSettings/",
            "temp/",
            "Temp/",
            "logs",
            "Logs"
        };
    }
}
