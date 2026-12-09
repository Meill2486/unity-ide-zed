using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using NiceIO;
using UnityEditor.PackageManager;
using UnityEngine;

namespace UnityZed
{
    /// <summary>
    /// Zed 进程管理器。
    /// 负责构造命令行参数并启动 Zed 编辑器进程。
    /// 支持打开整个 Unity 项目，也支持定位到指定文件的特定行和列（用于错误跳转等场景）。
    /// </summary>
    public class ZedProcess
    {
        /// <summary>Zed 可执行文件的完整路径</summary>
        private readonly string m_ExecPath;
        /// <summary>Zed CLI 可执行文件的完整路径；Windows 下优先使用它转发热启动请求</summary>
        private readonly NPath m_CliPath;
        /// <summary>当前 Unity 项目的根目录路径</summary>
        private readonly NPath m_ProjectPath;
        private const long DuplicateRequestWindowTicks = TimeSpan.TicksPerMillisecond * 250;

        /// <summary>协调 CLI 请求，确保工程创建、文件打开和树定位补偿不会与另一请求交错。</summary>
        private readonly object m_RequestLock = new object();
        private OpenRequest m_PendingRequest;
        private string m_ActiveRequestKey;
        private string m_LastCompletedRequestKey;
        private long m_LastCompletedRequestTicks;
        private bool m_RequestWorkerRunning;
        private int m_NextRequestVersion;
        private int m_LatestRequestVersion;
        private bool m_ProjectWorkspaceInitialized;


        /// <summary>
        /// 创建 Zed 进程管理器。
        /// </summary>
        /// <param name="execPath">Zed 可执行文件的路径</param>
        public ZedProcess(string execPath)
        {
            m_ExecPath = execPath;
            m_CliPath = ZedDiscovery.ResolveCliPath(execPath, Application.platform);
            // 项目根目录 = Application.dataPath 的父目录（即 Assets 上一层）
            m_ProjectPath = new NPath(Application.dataPath).Parent;
        }

        /// <summary>
        /// 在 Zed 中打开指定文件，并可选择定位到某行某列。
        /// </summary>
        /// <param name="filePath">要打开的文件路径（为空则只打开项目）</param>
        /// <param name="line">要定位的行号（-1 表示不指定）</param>
        /// <param name="column">要定位的列号（-1 表示不指定）</param>
        /// <returns>是否成功启动进程</returns>
        public bool OpenProject(string filePath = "", int line = -1, int column = -1)
        {
            if (m_CliPath == null || !System.IO.File.Exists(m_CliPath.ToString()))
            {
                UnityEngine.Debug.LogError($"[ZedProcess] Cannot find the Zed CLI for '{m_ExecPath}'. Select the CLI from this installation in Preferences > External Tools or reinstall Zed.");
                return false;
            }

            try
            {
                var normalizedFilePath = string.IsNullOrEmpty(filePath)
                    ? null
                    : NormalizeFilePath(filePath);
                var targetArgument = normalizedFilePath == null
                    ? null
                    : BuildFileTargetArgument(normalizedFilePath, line, column);
                var requestKey = BuildRequestKey(normalizedFilePath, line, column);
                var request = new OpenRequest
                {
                    InitialProjectArguments = BuildProjectArguments(false),
                    ExistingProjectArguments = BuildProjectArguments(true),
                    TargetArgument = targetArgument,
                    RequestKey = requestKey,
                };

                EnqueueOpenRequest(request);
                return true;
            }
            catch (Exception exception)
            {
                UnityEngine.Debug.LogError($"[ZedProcess] Failed to prepare Zed open request for '{filePath}'. Exception: {exception}");
                return false;
            }
        }

        private string BuildProjectArguments(bool projectWorkspaceInitialized)
        {
            var arguments = new List<string>();

            if (projectWorkspaceInitialized)
            {
                // 后续每次打开文件前都重新精确匹配并激活 Unity 工程，避免 file-only 请求
                // 因其他活动窗口或会话恢复状态而回退成单文件工作区。
                arguments.Add("--existing");
            }
            else
            {
                var openBehaviorArgument = GetOpenBehaviorArgument(ZedPreferences.OpenBehavior);
                if (!string.IsNullOrEmpty(openBehaviorArgument))
                    arguments.Add(openBehaviorArgument);
            }

            // 兼容尚未包含 Zed 父子路径竞态修复的版本：任何请求都不能同时传工程根和其子文件。
            arguments.Add(m_ProjectPath.ToString());
            return BuildArguments(arguments);
        }

        /// <summary>
        /// Console 可能在很短时间内产生重复或连续请求。这里只并发执行一个完整事务，
        /// 运行期间的新目标采用 latest-wins，避免多个初始 CLI 同时匹配或创建工作区。
        /// </summary>
        private void EnqueueOpenRequest(OpenRequest request)
        {
            lock (m_RequestLock)
            {
                var nowTicks = DateTime.UtcNow.Ticks;
                var recentlyCompleted = request.RequestKey == m_LastCompletedRequestKey
                    && nowTicks - m_LastCompletedRequestTicks <= DuplicateRequestWindowTicks;
                if (request.RequestKey == m_ActiveRequestKey
                    || request.RequestKey == m_PendingRequest?.RequestKey
                    || recentlyCompleted)
                {
                    return;
                }

                request.Version = ++m_NextRequestVersion;
                m_LatestRequestVersion = request.Version;
                m_PendingRequest = request;

                if (m_RequestWorkerRunning)
                    return;

                m_RequestWorkerRunning = true;
                Task.Run(ProcessOpenRequests);
            }
        }

        private void ProcessOpenRequests()
        {
            try
            {
                while (true)
                {
                    OpenRequest request;
                    lock (m_RequestLock)
                    {
                        request = m_PendingRequest;
                        m_PendingRequest = null;
                        if (request == null)
                            return;

                        m_ActiveRequestKey = request.RequestKey;
                    }

                    ProcessOpenRequest(request);

                    lock (m_RequestLock)
                    {
                        m_LastCompletedRequestKey = request.RequestKey;
                        m_LastCompletedRequestTicks = DateTime.UtcNow.Ticks;
                        m_ActiveRequestKey = null;
                    }
                }
            }
            catch (Exception exception)
            {
                UnityEngine.Debug.LogError($"[ZedProcess] Zed request worker failed. Exception: {exception}");
            }
            finally
            {
                lock (m_RequestLock)
                {
                    m_ActiveRequestKey = null;
                    m_RequestWorkerRunning = false;

                    // 异常退出前如果已有新目标入队，重新启动消费者，避免请求永久滞留。
                    if (m_PendingRequest != null)
                    {
                        m_RequestWorkerRunning = true;
                        Task.Run(ProcessOpenRequests);
                    }
                }
            }
        }

        private void ProcessOpenRequest(OpenRequest request)
        {
            bool projectWorkspaceInitialized;
            lock (m_RequestLock)
                projectWorkspaceInitialized = m_ProjectWorkspaceInitialized;

            // 每次事务都先用“仅工程”请求建立定向屏障：第一次遵循用户窗口策略，
            // 后续使用 --existing 重新匹配并激活 Unity 工程。普通 CLI 退出后才允许打开文件。
            var projectArguments = projectWorkspaceInitialized
                ? request.ExistingProjectArguments
                : request.InitialProjectArguments;
            if (!RunZedAndWait(projectArguments, "project open request"))
            {
                lock (m_RequestLock)
                    m_ProjectWorkspaceInitialized = false;
                return;
            }

            lock (m_RequestLock)
            {
                m_ProjectWorkspaceInitialized = true;

                // 新请求已到达时跳过旧目标文件，下一事务会负责最终焦点。
                if (request.Version != m_LatestRequestVersion || m_PendingRequest != null)
                    return;
            }

            if (request.TargetArgument == null)
                return;

            // 工程根绝不与子文件出现在同一次请求中。上一步已激活工程后，文件通过父路径匹配进入该工程；
            // 该请求也会在文件打开后触发活动文件事件，从而完成 Project Panel 定位。
            var fileArguments = BuildArguments(new[] { "--existing", request.TargetArgument });
            if (!RunZedAndWait(fileArguments, "file open request"))
            {
                lock (m_RequestLock)
                    m_ProjectWorkspaceInitialized = false;
            }
        }

        private bool RunZedAndWait(string arguments, string operation)
        {
            if (!StartZed(arguments, out var process))
                return false;

            using (process)
            {
                try
                {
                    process.WaitForExit();
                    if (process.ExitCode == 0)
                        return true;

                    UnityEngine.Debug.LogWarning($"[ZedProcess] Zed CLI {operation} exited with code {process.ExitCode}.");
                    return false;
                }
                catch (Exception exception)
                {
                    UnityEngine.Debug.LogWarning($"[ZedProcess] Failed while waiting for Zed CLI {operation}. Exception: {exception}");
                    return false;
                }
            }
        }

        private static string BuildRequestKey(string normalizedFilePath, int line, int column)
            => $"{normalizedFilePath ?? "<project>"}|{line}|{column}";

        private static string EnsureTrailingDirectorySeparator(string path)
        {
            if (path.EndsWith(System.IO.Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                || path.EndsWith(System.IO.Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal))
            {
                return path;
            }

            return path + System.IO.Path.DirectorySeparatorChar;
        }

        /// <summary>
        /// 将 Unity 面板中的窗口策略转换为 Zed CLI 的公开参数。
        /// “遵循 Zed 设置”不传参数，让 Zed 使用 cli_default_open_behavior。
        /// </summary>
        private static string GetOpenBehaviorArgument(ZedOpenBehavior openBehavior)
        {
            switch (openBehavior)
            {
                case ZedOpenBehavior.FollowZedSettings:
                    return null;
                case ZedOpenBehavior.AlwaysNewWindow:
                    return "--new";
                case ZedOpenBehavior.ExistingWindow:
                default:
                    return "--existing";
            }
        }

        /// <summary>
        /// 将独立参数编码为兼容 Unity 2019 所用旧版 .NET Runtime 的命令行字符串。
        /// 不能依赖较新 Runtime 才提供的 ProcessStartInfo.ArgumentList。
        /// </summary>
        private static string BuildArguments(IEnumerable<string> arguments)
        {
            var encodedArguments = new List<string>();
            foreach (var argument in arguments)
                encodedArguments.Add(QuoteArgument(argument));

            return string.Join(" ", encodedArguments);
        }

        /// <summary>
        /// 构造 Zed 可识别的脚本定位参数。
        /// 格式为：文件路径[(行号[,列号])]
        /// 例如：
        ///   "C:/MyProject/Assets/Scripts/Player.cs"         — 仅打开文件
        ///   "C:/MyProject/Assets/Scripts/Player.cs(42)"     — 定位到第 42 行
        ///   "C:/MyProject/Assets/Scripts/Player.cs(42,10)"  — 定位到第 42 行第 10 列
        /// Unity 有时会传入 Assets/... 这类相对路径，必须先转成项目内绝对路径，
        /// 否则 Zed CLI 会按自身当前工作目录解析，导致只能打开项目但定位不到具体文件。
        /// </summary>
        private string BuildFileTargetArgument(string normalizedFilePath, int line, int column)
        {
            var target = new StringBuilder(normalizedFilePath);

            // Windows 默认使用 MSBuild 风格 path(line,column)，避开盘符和行列号的冒号歧义；
            // 其他平台先保留默认的 path:line:column 风格。
            if (line > 0)
            {
                if (ShouldUseMsBuildPositionFormat())
                {
                    target.Append('(');
                    target.Append(line);

                    if (column > 0)
                    {
                        target.Append(',');
                        target.Append(column);
                    }

                    target.Append(')');
                }
                else
                {
                    target.Append(':');
                    target.Append(line);

                    if (column > 0)
                    {
                        target.Append(':');
                        target.Append(column);
                    }
                }
            }

            return target.ToString();
        }

        /// <summary>
        /// 将 Unity 传入的文件路径标准化为绝对路径。
        /// 控制台双击、Project 窗口打开脚本等入口可能传入相对路径，
        /// 统一补齐项目根目录后，Zed 才能稳定匹配文件和行列号。
        /// </summary>
        private string NormalizeFilePath(string filePath)
        {
            var path = new NPath(filePath);
            var absolutePath = path.IsRelative
                ? m_ProjectPath.Combine(path)
                : path;
            var absolutePathString = System.IO.Path.GetFullPath(absolutePath.ToString());

            if (System.IO.File.Exists(absolutePathString))
                return absolutePathString;

            var packageAssetPath = TryGetPackageAssetPath(absolutePathString);
            if (packageAssetPath == null)
                return absolutePathString;

            var packageInfo = PackageInfo.FindForAssetPath(packageAssetPath);
            if (packageInfo == null || string.IsNullOrEmpty(packageInfo.resolvedPath))
                return absolutePathString;

            var firstSeparator = packageAssetPath.IndexOf('/');
            var secondSeparator = firstSeparator < 0 ? -1 : packageAssetPath.IndexOf('/', firstSeparator + 1);
            if (secondSeparator < 0 || secondSeparator + 1 >= packageAssetPath.Length)
                return System.IO.Path.GetFullPath(packageInfo.resolvedPath);

            var relativePackagePath = packageAssetPath.Substring(secondSeparator + 1)
                .Replace('/', System.IO.Path.DirectorySeparatorChar);
            return System.IO.Path.GetFullPath(System.IO.Path.Combine(packageInfo.resolvedPath, relativePackagePath));
        }

        /// <summary>
        /// 把 Console 传入的 Packages 逻辑路径，或 Unity 展开后但并不存在的绝对 Packages 路径，
        /// 还原为 PackageInfo.FindForAssetPath 可识别的资源路径。
        /// </summary>
        private string TryGetPackageAssetPath(string absolutePath)
        {
            var projectPath = EnsureTrailingDirectorySeparator(System.IO.Path.GetFullPath(m_ProjectPath.ToString()));
            var comparison = Application.platform == RuntimePlatform.WindowsEditor
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!absolutePath.StartsWith(projectPath, comparison))
                return null;

            var projectRelativePath = absolutePath.Substring(projectPath.Length)
                .Replace(System.IO.Path.DirectorySeparatorChar, '/')
                .Replace(System.IO.Path.AltDirectorySeparatorChar, '/');
            return projectRelativePath.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)
                ? projectRelativePath
                : null;
        }

        /// <summary>
        /// 判断当前位置参数是否使用 MSBuild 风格 file(line,column)。
        /// </summary>
        private static bool ShouldUseMsBuildPositionFormat()
            => Application.platform == RuntimePlatform.WindowsEditor;



        /// <summary>
        /// 显式静默启动 Zed CLI 进程。
        /// 不再使用 CodeEditor.OSOpenFile，是因为它更偏向“用系统打开某个文件”，
        /// 对带有 CLI 选项或 path:line:column 的参数在不同 Unity/Zed 版本下行为不稳定。
        /// </summary>
        private bool StartZed(string arguments, out Process process)
        {
            process = null;

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = m_CliPath.ToString(),
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = m_ProjectPath.ToString(),
                };

                // 显式启用 CLI 模式，确保参数按命令行语义处理。
                startInfo.EnvironmentVariables["ZED_FORCE_CLI_MODE"] = "1";

                process = Process.Start(startInfo);
                if (process != null)
                    return true;

                UnityEngine.Debug.LogError($"[ZedProcess] Zed CLI did not return a process. cli='{m_CliPath}', selectedExe='{m_ExecPath}', args='{arguments}'");
                return false;
            }
            catch (Exception exception)
            {
                UnityEngine.Debug.LogError($"[ZedProcess] Failed to start Zed. exe='{m_CliPath}', selectedExe='{m_ExecPath}', args='{arguments}', exception={exception}");
                return false;
            }
        }

        private sealed class OpenRequest
        {
            public string InitialProjectArguments;
            public string ExistingProjectArguments;
            public string TargetArgument;
            public string RequestKey;
            public int Version;
        }

        /// <summary>
        /// 按 Windows CommandLineToArgvW/CRT 兼容规则编码单个参数。
        /// 重点处理引号前及参数末尾的反斜杠，避免带空格或以反斜杠结尾的路径被截断。
        /// Mono 在受支持的编辑器平台上也能正确解析这种双引号形式。
        /// </summary>
        private static string QuoteArgument(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "\"\"";

            var result = new StringBuilder(value.Length + 2);
            result.Append('"');
            var pendingBackslashes = 0;

            foreach (var character in value)
            {
                if (character == '\\')
                {
                    pendingBackslashes++;
                    continue;
                }

                if (character == '"')
                {
                    result.Append('\\', pendingBackslashes * 2 + 1);
                    result.Append('"');
                    pendingBackslashes = 0;
                    continue;
                }

                result.Append('\\', pendingBackslashes);
                pendingBackslashes = 0;
                result.Append(character);
            }

            // 结束引号前的反斜杠必须翻倍，否则最后一个反斜杠会转义结束引号。
            result.Append('\\', pendingBackslashes * 2);
            result.Append('"');
            return result.ToString();
        }
    }
}
