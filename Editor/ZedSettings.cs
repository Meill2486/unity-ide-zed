using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NiceIO;
using UnityEngine;
using UnityZed.SimpleJSON;

namespace UnityZed
{
    public class ZedSettings
    {
        [UnityEditor.InitializeOnLoadMethod]
        public static void AutoSyncOnLoad()
        {
            if (!(Unity.CodeEditor.CodeEditor.CurrentEditor is ZedExternalCodeEditor))
                return;
            new ZedSettings().Sync();
        }

        private const string kExclusions = "file_scan_exclusions";
        private static readonly Encoding sUtf8 = new UTF8Encoding(false, true);
        private readonly NPath m_SettingsPath;

        public ZedSettings() : this(new NPath(Application.dataPath).Parent.Combine(".zed/settings.json"))
        {
        }

        internal ZedSettings(NPath settingsPath)
        {
            m_SettingsPath = settingsPath;
        }

        public void Sync()
        {
            string path = m_SettingsPath.ToString();
            try
            {
                bool exists = File.Exists(path);
                // Decode bytes directly so an existing UTF-8 BOM survives the insertion.
                string text = exists ? sUtf8.GetString(File.ReadAllBytes(path)) : "{\n}\n";
                var root = JSON.Parse(text);
                if (!root.IsObject)
                    throw new FormatException("Expected a settings object.");

                bool createArray = !root.HasKey(kExclusions);
                var target = createArray ? root : root[kExclusions];
                if (!createArray && !target.IsArray)
                    throw new FormatException("Expected an array for file_scan_exclusions.");

                var existing = new HashSet<string>(StringComparer.Ordinal);
                if (!createArray)
                    foreach (var item in target.Children)
                        if (item.IsString)
                            existing.Add(item.Value);

                var missing = new List<string>();
                if (createArray)
                    missing.Add("\"...\"");
                foreach (string pattern in kRequiredExclusions)
                    if (!existing.Contains(pattern))
                        missing.Add(new JSONString(pattern).ToString());
                if (missing.Count == 0)
                    return;

                string updated = InsertExclusions(text, target, createArray, missing);
                m_SettingsPath.Parent.CreateDirectory();
                // Stage in the same directory so failed writes leave the original intact.
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temp, updated, sUtf8);
                    if (exists)
                    {
                        if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
                            throw new UnauthorizedAccessException("The settings file is read-only.");
                        File.Replace(temp, path, null);
                    }
                    else
                        File.Move(temp, path);
                }
                finally
                {
                    File.Delete(temp);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                e is FormatException || e is DecoderFallbackException || e is System.Security.SecurityException)
            {
                Debug.LogWarning($"[ZedSettings] Could not sync {path}: {e.Message}");
            }
        }

        private static string InsertExclusions(string text, JSONNode target, bool createArray, List<string> missing)
        {
            int insert = target.ClosingOffset;
            while (insert > 0 && (text[insert - 1] == ' ' || text[insert - 1] == '\t'))
                --insert;
            bool ownLine = insert > 0 && (text[insert - 1] == '\n' || text[insert - 1] == '\r');
            string newline = "";
            string indent = "";
            if (ownLine)
            {
                newline = text[insert - 1] == '\r' ? "\r" : "\n";
                if (insert >= 2 && text[insert - 2] == '\r' && newline == "\n")
                    newline = "\r\n";
                indent = text.Substring(insert, target.ClosingOffset - insert) + "  ";
            }

            string separator = ownLine ? newline + indent : " ";
            string values = string.Join("," + separator + (ownLine && createArray ? "  " : ""), missing);
            if (createArray)
            {
                if (ownLine)
                    values = separator + "  " + values + separator;
                values = "\"" + kExclusions + "\": [" + values + "]";
            }
            if (target.Count > 0 && target.SeparatorOffset < 0)
                values += ",";
            if (!ownLine && target.Count > 0)
                indent = " ";

            text = text.Insert(insert, indent + values + newline);
            return target.SeparatorOffset >= 0 ? text.Insert(target.SeparatorOffset, ",") : text;
        }

        private static readonly string[] kRequiredExclusions =
        {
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
            "library/",
            "Library/",
            "obj/",
            "Obj/",
            "UserSettings/",
            "temp/",
            "Temp/",
            "logs/",
            "Logs/"
        };
    }
}
