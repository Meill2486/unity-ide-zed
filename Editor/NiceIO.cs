// The MIT License(MIT)
// =====================
//
// Copyright © `2015-2017` `Lucas Meijer`
//
// Permission is hereby granted, free of charge, to any person
// obtaining a copy of this software and associated documentation
// files (the “Software”), to deal in the Software without
// restriction, including without limitation the rights to use,
// copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following
// conditions:
//
// The above copyright notice and this permission notice shall be
// included in all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED “AS IS”, WITHOUT WARRANTY OF ANY KIND,
// EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES
// OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
// NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT
// HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY,
// WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR
// OTHER DEALINGS IN THE SOFTWARE.
/// <summary>
/// NiceIO 的 C# 移植版路径操作库。
/// 提供跨平台（Windows/macOS/Linux）的路径处理工具 NPath，
/// 比 System.IO.Path 更易用、更安全。
/// 主要特性：
///   - 链式调用（Combine、Parent、Files 等方法返回 NPath）
///   - 统一的路径格式（内部统一使用正斜杠 /）
///   - 跨平台文件系统抽象（WindowsFileSystem、PosixFileSystem）
///   - 支持长路径（Windows MAX_PATH 限制处理）
///   - 符号链接检测与创建
/// 本文件源自 https://github.com/lucasmeijer/NiceIO
/// </summary>
using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Serialization;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;

// 将 System.IO.File 和 System.IO.Directory 通过别名屏蔽，
// 强制用户通过 NPath 的 FileSystem 抽象层来访问文件系统。
// 这样可以确保所有文件操作都经过跨平台兼容处理（如长路径、符号链接等）。
using File = NiceIO.Do_Not_Use_File_Directly_Use_FileSystem_Active_Instead;
using Directory = NiceIO.Do_Not_Use_Directory_Directly_Use_FileSystem_Active_Instead;

namespace NiceIO
{
    /// <summary>
    /// 跨平台文件系统路径操作类。
    /// 路径可以是绝对路径或相对路径，指向文件或目录，目标实体可以不存在于文件系统中。
    /// 所有路径内部统一使用正斜杠（/）存储，对外可转换为不同系统的分隔符风格。
    /// </summary>
    /// <remarks>
    /// NiceIO 常被各种项目随意引入，导致 NPath 不经意间暴露在公共 API 中。
    /// 如果两个项目同时这样做，会造成非常烦人的不兼容问题。
    /// 因此默认设为 internal，仅在显式定义 NICEIO_PUBLIC 时才公开。
    /// </remarks>
    [DebuggerDisplay("{" + nameof(_path) + "}")]
    [DataContract]
#if NICEIO_PUBLIC
    public class NPath
#else
    internal class NPath
#endif
        : IComparable, IEquatable<NPath>
    {
        // 文件系统大小写敏感性：Linux 一般情况下区分大小写，macOS 和 Windows 不区分。

        // 警告：不要在静态初始化器中使用 FileSystem.Active 来检查 /proc。
        // 因为此时 k_IsWindows 尚未保证被设置，可能导致 Windows 系统错误地
        // 激活了 PosixFileSystem 文件系统后端，引发难以追踪的问题。
        static readonly bool k_IsCaseSensitiveFileSystem = !CalculateIsWindows() && System.IO.Directory.Exists("/proc");

        /// <summary>当前是否为 Windows 系统</summary>
        static readonly bool k_IsWindows = CalculateIsWindows();

        /// <summary>
        /// 检测当前操作系统是否为 Windows。
        /// </summary>
        private static bool CalculateIsWindows() => Environment.OSVersion.Platform == PlatformID.Win32Windows || Environment.OSVersion.Platform == PlatformID.Win32NT;

        /// <summary>
        /// 检测当前是否为 Windows 10 或更高版本。
        /// </summary>
        /// <remarks>
        /// 使用 Environment.OSVersion 检测不够可靠，因为它只有在进程被正确清单标记为
        /// Windows 10 兼容时才会返回 10.0+ 的版本号。
        /// 更可靠的方式是通过 kernel32.dll 的文件版本信息来判断。
        /// </remarks>
        private static bool CalculateIsWindows10()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                return false;

            var kernel32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "kernel32.dll");
            var versionInfo = FileVersionInfo.GetVersionInfo(kernel32);

            return versionInfo.ProductMajorPart >= 10;
        }

        /// <summary>根据平台大小写敏感性，选择合适的字符串比较方式</summary>
        static readonly StringComparison PathStringComparison =
            k_IsCaseSensitiveFileSystem ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        [DataMember]
        private readonly string _path;

        /// <summary>表示空路径的静态实例</summary>
        static NPath Empty => new NPath("");

        #region 构造方法

        /// <summary>
        /// 根据给定的路径字符串创建一个 NPath。
        /// 构造时自动对路径进行格式化处理（统一分隔符、合并相对路径等）。
        /// </summary>
        /// <param name="path">路径字符串</param>
        public NPath(string path)
        {
            if (path == null)
                throw new ArgumentNullException();
            _path = MakeCompletelyWellFormatted(path);
        }

        // 私有构造方法：跳过格式化校验，直接使用已确认格式正确的路径。
        // 只能通过 guaranteed_well_formed=true 调用，避免创建格式不正确的 NPath。
        private NPath(string path, bool guaranteed_well_formed)
        {
            if (!guaranteed_well_formed)
                throw new ArgumentException("For not well formed paths, use the public NPath constructor");

            _path = path;
        }

        /// <summary>判断路径是否为 UNC 网络路径（以 \\ 开头）</summary>
        static bool IsUNCPath(string path)
        {
            return path.Length > 2 && path[0] == '\\' && path[1] == '\\';
        }

        /// <summary>将路径中的反斜杠统一转换为正斜杠（UNC 路径例外）</summary>
        static string ConvertToForwardSlashPath(string path)
        {
            if (IsUNCPath(path)) // UNC 路径保留前导双反斜杠，仅转换后续部分
                return @"\\" + path.Substring(2).Replace(@"\", @"/");
            return path.Replace(@"\", @"/");
        }

        /// <summary>
        /// 将原始路径字符串转换为完全规范化格式。
        /// 处理步骤：统一正斜杠、合并双斜杠、处理单点（.）和双点（..），
        /// 并处理 Windows 驱动器号等特殊情况。
        /// </summary>
        /// <param name="path">原始路径</param>
        /// <param name="doubleDotsAreCollapsed">是否已处理过双点（避免重复处理）</param>
        /// <returns>规范化后的路径字符串</returns>
        static string MakeCompletelyWellFormatted(string path, bool doubleDotsAreCollapsed = false)
        {
            if (path == ".")
                return ".";
            if (path.Length == 0)
                return ".";

            var numberOfForwardSlashes = 0;
            var hasNonDotsOrSeparators = false;
            var startsWithDot = false;
            char previousChar = '\0';
            for (int i = 0; i != path.Length; i++)
            {
                var c = path[i];
                var nextChar = path.Length > (i + 1) ? path[i + 1] : '\0';
                var isDot = c == '.';
                if (isDot && i == 0)
                    startsWithDot = true;
                var isSlash = IsSlash(c);
                hasNonDotsOrSeparators |= !isDot && !isSlash;

                // MakeCompletelyWellFormatted + CollapseDoubleDots is fairly expensive, so only do it when needed:
                // If we have a "..", that is not just a bunch of "../.." in front of the path and nowhere else
                // (these have nothing to collapse on anyway)
                if (!doubleDotsAreCollapsed && (hasNonDotsOrSeparators || !startsWithDot) && isDot &&
                    previousChar == '.')
                    return MakeCompletelyWellFormatted(CollapseDoubleDots(path), true);

                if (isDot && (IsSlash(previousChar) || previousChar == '\0') && (IsSlash(nextChar) || nextChar == '\0'))
                    return MakeCompletelyWellFormatted(CollapseSingleDots(path));

                if (c == '\\' && (!IsUNCPath(path) || i >= 2))
                    return MakeCompletelyWellFormatted(ConvertToForwardSlashPath(path));

                if (c == '/' && previousChar == '/')
                    return MakeCompletelyWellFormatted(CollapseDoubleSlashes(path));

                if (c == '/')
                    numberOfForwardSlashes++;

                previousChar = c;
            }

            var lastChar = path[path.Length - 1];
            var secondToLastChar = path.Length >= 2 ? path[path.Length - 2] : '\0';

            // Remove trailing (non-root significant slash)
            if (lastChar == '/')
            {
                // this is a root path
                if (secondToLastChar == '\0' || secondToLastChar == ':')
                    return path;

                if (numberOfForwardSlashes == 1 && IsUNCPath(path))
                    return path;

                return path.Substring(0, path.Length - 1);
            }

            if (numberOfForwardSlashes == 0 && IsUNCPath(path))
                return path + "/";

            return path;
        }

        static string CollapseSingleDots(string path)
        {
            var result = ConvertToForwardSlashPath(path).Replace("/./", "/");
            if (result.StartsWith("./", StringComparison.Ordinal))
                result = result.Substring(2);
            if (result.EndsWith("/.", StringComparison.Ordinal))
                result = result.Substring(0, result.Length - 2);
            return result;
        }

        static string CollapseDoubleSlashes(string path)
        {
            return ConvertToForwardSlashPath(path).Replace("//", "/");
        }

        static string CollapseDoubleDots(string path)
        {
            path = ConvertToForwardSlashPath(path);
            var isRegularRoot = path[0] == '/';
            var isRootWithDriveLetter = (path[1] == ':' && path[2] == '/');
            var isUNCRoot = IsUNCPath(path);
            bool isRoot = isRegularRoot || isRootWithDriveLetter || isUNCRoot;

            var startIndex = 0;
            if (isRoot) startIndex = 1;
            if (isRootWithDriveLetter) startIndex = 3;
            if (isUNCRoot) startIndex = path.IndexOf('/') + 1;

            var stack = new Stack<string>();
            int segmentStart = startIndex;
            for (int i = startIndex; i != path.Length; i++)
            {
                if (path[i] == '/' || i == path.Length - 1)
                {
                    int extra = (i == path.Length - 1) ? 1 : 0;
                    var substring = path.Substring(segmentStart, i - segmentStart + extra);
                    if (substring == "..")
                    {
                        if (stack.Count == 0)
                        {
                            if (isRoot)
                                throw new ArgumentException(
                                    $"Cannot parse path because it's ..'ing beyond the root: {path}");
                            stack.Push(substring);
                        }
                        else
                        {
                            if (stack.Peek() == "..")
                                stack.Push(substring);
                            else
                                stack.Pop();
                        }
                    }
                    else
                        stack.Push(substring);

                    segmentStart = i + 1;
                }
            }

            return path.Substring(0, startIndex) + string.Join("/", stack.Reverse().ToArray());
        }

        /// <summary>
        /// .NET 4.5 以下版本没有 MethodImplOptions.AggressiveInlining 枚举值，
        /// 这里手动定义常量以保证兼容性。
        /// </summary>
        const int MethodImplOptions_AggressiveInlining = 256;

        [MethodImpl(MethodImplOptions_AggressiveInlining)]
        private static bool IsSlash(char c) => c == '/' || c == '\\';

        /// <summary>
        /// 将路径片段追加到当前路径末尾，生成新路径。
        /// </summary>
        /// <param name="append">要追加的路径片段（文件名或相对路径）</param>
        /// <returns>拼接后的新 NPath</returns>
        public NPath Combine(string append)
        {
            if (IsSlash(append[0]))
                throw new ArgumentException($"You cannot .Combine a non-relative path: {append}");
            return new NPath(_path + "/" + append);
        }

        /// <summary>
        /// 将两个路径片段依次追加到当前路径末尾。
        /// </summary>
        /// <param name="append1">第一个路径片段</param>
        /// <param name="append2">第二个路径片段</param>
        /// <returns>拼接后的新 NPath</returns>
        public NPath Combine(string append1, string append2)
        {
            return new NPath(_path + "/" + append1 + "/" + append2);
        }

        /// <summary>
        /// 将另一个 NPath 路径片段追加到当前路径末尾。
        /// </summary>
        /// <param name="append">要追加的路径片段</param>
        /// <returns>拼接后的新 NPath</returns>
        public NPath Combine(NPath append)
        {
            if (append == null)
                throw new ArgumentNullException(nameof(append));

            var firstChar = append._path[0];
            if (IsSlash(firstChar))
                throw new ArgumentException($"You cannot .Combine a non-relative path: {append._path}");

            // 如果待追加路径以 '.' 开头（上溯目录如 ".."），或当前路径较短，
            // 需要走完整格式化构造函数（处理 .. 合并）；否则走快速路径。
            if (firstChar == '.' || _path[0] == '.' || _path.Length == 1)
                return new NPath(_path + "/" + append._path);
            return new NPath(_path + "/" + append, true);
        }

        /// <summary>
        /// 将多个 NPath 路径片段依次追加到当前路径末尾。
        /// </summary>
        /// <param name="append">要追加的路径片段数组，按顺序依次拼接</param>
        /// <returns>拼接后的新 NPath</returns>
        public NPath Combine(params NPath[] append)
        {
            var sb = new StringBuilder(ToString());
            foreach (var a in append)
            {
                if (!a.IsRelative)
                    throw new ArgumentException($"You cannot .Combine a non-relative path: {a}");

                sb.Append("/");
                sb.Append(a);
            }

            return new NPath(sb.ToString());
        }

        /// <summary>
        /// 获取当前路径的父目录。
        /// 例如："/a/b/c" 的父目录为 "/a/b"。
        /// </summary>
        /// <exception cref="ArgumentException">如果当前路径已经是根目录，则抛出异常</exception>
        public NPath Parent
        {
            get
            {
                if (IsRoot)
                    throw new ArgumentException($"Parent invoked on {this}");

                for (int i = _path.Length - 1; i >= 0; i--)
                {
                    if (i == 0)
                        return _path[0] == '/' ? new NPath("/") : new NPath("");
                    if (_path[i] != '/') continue;
                    var isRooted = _path[i - 1] == ':' || _path[0] == '/';

                    var length = isRooted ? (i + 1) : i;

                    var substring = _path.Substring(0, length);

                    return new NPath(substring);
                }

                return Empty;
            }
        }

        /// <summary>
        /// 计算当前路径相对于另一个基路径的相对路径。
        /// 如果当前路径或基路径是相对路径，会自动先转成绝对路径再计算。
        /// </summary>
        /// <param name="path">基路径</param>
        /// <returns>从基路径到当前路径的相对路径</returns>
        public NPath RelativeTo(NPath path)
        {
            if (IsRelative || path.IsRelative)
                return MakeAbsolute().RelativeTo(path.MakeAbsolute());

            var thisString = _path;
            var pathString = path._path;

            if (thisString == pathString)
                return ".";

            if (!HasSameDriveLetter(path) || !HasSameUNCServerName(path))
                return this;

            if (path.IsRoot)
                return new NPath(thisString.Substring(pathString.Length));

            if (thisString.StartsWith(pathString, PathStringComparison))
            {
                if (thisString.Length >= pathString.Length && (IsSlash(thisString[pathString.Length])))
                    return new NPath(thisString.Substring(Math.Min(pathString.Length + 1, thisString.Length)));
            }

            var sb = new StringBuilder();
            foreach (var parent in path.RecursiveParents.ToArray())
            {
                sb.Append("../");
                if (IsChildOf(parent))
                {
                    sb.Append(thisString.Substring(parent.ToString().Length));
                    return new NPath(sb.ToString());
                }
            }

            throw new ArgumentException();
        }

        /// <summary>
        /// 更改路径的文件扩展名，返回新路径。
        /// 如果传入空字符串，则去除扩展名（包括点号）。
        /// 扩展名前的点号可选（传入 "txt" 和 ".txt" 效果相同）。
        /// </summary>
        /// <param name="extension">新的扩展名（点号可选，传空字符串则去除扩展名）</param>
        /// <returns>更改扩展名后的新路径</returns>
        public NPath ChangeExtension(string extension)
        {
            ThrowIfRoot();

            var s = ToString();
            int lastDot = -1;
            for (int i = s.Length - 1; i >= 0; i--)
            {
                if (s[i] == '.')
                {
                    lastDot = i;
                    break;
                }

                if (s[i] == '/')
                    break;
            }

            var newExtension = extension.Length == 0 ? extension : WithDot(extension);
            if (lastDot == -1)
                return s + newExtension;
            return s.Substring(0, lastDot) + newExtension;
        }

        #endregion construction

        #region inspection

        /// <summary>
        /// 判断当前路径是否为相对路径。
        /// 绝对路径以 /、驱动器号（如 C:/）或 UNC 前缀（\\）开头。
        /// </summary>
        public bool IsRelative
        {
            get
            {
                if (_path[0] == '/')
                    return false;

                if (_path.Length >= 3 && _path[1] == ':' && _path[2] == '/')
                    return false;

                if (_path[0] == '\\')
                    return false;

                return true;
            }
        }

        /// <summary>
        /// 获取路径末尾的文件名或目录名（包含扩展名）。
        /// 例如："/a/b/c.txt" 返回 "c.txt"。
        /// </summary>
        public string FileName
        {
            get
            {
                ThrowIfRoot();

                if (_path.Length == 0)
                    return string.Empty;

                if (_path == ".")
                    return string.Empty;

                // 从末尾向前查找最后一个 '/'，其后即为文件名
                for (int i = _path.Length - 1; i >= 0; i--)
                {
                    if (_path[i] == '/')
                    {
                        return i == _path.Length - 1 ? string.Empty : _path.Substring(i + 1);
                    }
                }

                return _path;
            }
        }

        /// <summary>
        /// 获取路径末尾的文件名（不包含扩展名）。
        /// 例如："/a/b/c.txt" 返回 "c"。
        /// </summary>
        public string FileNameWithoutExtension => Path.GetFileNameWithoutExtension(FileName);

        /// <summary>
        /// 判断当前路径是否包含或位于指定名称的目录下。
        /// 例如："/a/b/c/d.txt" 有目录 "b" 返回 true。
        /// </summary>
        /// <param name="dir">要查找的目录名（不能包含路径分隔符）</param>
        public bool HasDirectory(string dir)
        {
            if (dir.Contains("/") || dir.Contains("\\"))
                throw new ArgumentException($"Directory cannot contain slash {dir}");
            if (dir == ".")
                throw new ArgumentException("Single dot is not an allowed argument");

            if (_path.StartsWith(dir + "/", PathStringComparison))
                return true;
            if (_path.EndsWith("/" + dir, PathStringComparison))
                return true;
            return _path.Contains("/" + dir + "/");
        }

        /// <summary>
        /// 获取路径的深度（以路径分隔符数量计算）。
        /// 例如："/a/b/c" 深度为 2（根目录不算）。
        /// </summary>
        public int Depth
        {
            get
            {
                if (IsRoot)
                    return 0;
                if (IsCurrentDir)
                    return 0;

                var depth = IsRelative ? 1 : 0;
                for (var i = 0; i != _path.Length; i++)
                {
                    if (_path[i] == '/')
                        depth++;
                }

                return depth;
            }
        }

        /// <summary>
        /// 判断当前路径是否仅为当前目录符号 "."。
        /// </summary>
        public bool IsCurrentDir => ToString() == ".";

        /// <summary>
        /// 判断路径是否存在（文件或目录均可）。
        /// </summary>
        /// <param name="append">可选的追加路径片段，追加后再判断</param>
        public bool Exists(NPath append = null)
        {
            return FileExists(append) || DirectoryExists(append);
        }

        /// <summary>
        /// 判断路径是否存在且为目录。
        /// </summary>
        /// <param name="append">可选的追加路径片段</param>
        public bool DirectoryExists(NPath append = null) => FileSystem.Active.Directory_Exists(append != null ? Combine(append) : this);

        /// <summary>
        /// 判断路径是否存在且为文件。
        /// </summary>
        /// <param name="append">可选的追加路径片段</param>
        public bool FileExists(NPath append = null) => FileSystem.Active.File_Exists(append != null ? Combine(append) : this);

        /// <summary>
        /// 获取文件扩展名（不包含点号）。
        /// 例如："file.txt" 返回 "txt"。
        /// 如果没有扩展名则返回空字符串。
        /// </summary>
        public string Extension
        {
            get
            {
                if (IsRoot)
                    throw new ArgumentException("A root directory does not have an extension");

                for (int i = _path.Length - 1; i >= 0; i--)
                {
                    var c = _path[i];
                    if (c == '.' || c == '/')
                        return _path.Substring(i + 1);
                }

                return string.Empty;
            }
        }

        /// <summary>
        /// UNC server name of the path, if present. Null if not present.
        /// </summary>
        public string UNCServerName
        {
            get
            {
                if (!IsUNC)
                    return null;
                var indexOfFirstSlash = _path.IndexOf('/');
                if (indexOfFirstSlash < 0)
                    indexOfFirstSlash = _path.Length;
                return _path.Substring(2, indexOfFirstSlash - 2);
            }
        }

        bool HasSameUNCServerName(NPath other) => UNCServerName == other.UNCServerName;

        /// <summary>
        /// The Windows drive letter of the path, if present. Null if not present.
        /// </summary>
        public string DriveLetter => _path.Length >= 2 && _path[1] == ':' ? _path[0].ToString() : null;

        bool HasSameDriveLetter(NPath other) => DriveLetter == other.DriveLetter;

        /// <summary>
        /// 返回带引号的路径字符串，可用于命令行参数传递。
        /// </summary>
        /// <param name="slashMode">路径分隔符风格（默认正斜杠）</param>
        public string InQuotes(SlashMode slashMode = SlashMode.Forward)
        {
            return "\"" + ToString(slashMode) + "\"";
        }

        /// <summary>
        /// 将路径转换为字符串（使用正斜杠）。
        /// </summary>
        public override string ToString()
        {
            return _path;
        }

        /// <summary>
        /// 将路径转换为字符串，使用指定的路径分隔符风格。
        /// </summary>
        /// <param name="slashMode">路径分隔符风格</param>
        public string ToString(SlashMode slashMode)
        {
            if (slashMode == SlashMode.Forward || (slashMode == SlashMode.Native && !k_IsWindows))
                return _path;

            return _path.Replace("/", "\\");
        }

        /// <summary>
        /// 判断两个路径对象是否表示同一路径。
        /// 比较时遵循平台的大小写规则（Windows 不区分大小写，macOS/Linux 区分）。
        /// </summary>
        public override bool Equals(object obj)
        {
            return Equals(obj as NPath);
        }

        /// <summary>
        /// Checks if this NPath is equal to another NPath.
        /// </summary>
        /// <param name="p">The path to compare to.</param>
        /// <returns>True if this NPath represents the same path as the other NPath; false otherwise.</returns>
        /// <remarks>Note that the comparison requires that the paths are the same, not just that the targets are the same; "foo/bar" and "foo/baz/../bar" refer to the same target but will not be treated as equal by this comparison. However, this comparison will ignore case differences when the current operating system does not use case-sensitive filesystems.</remarks>
        public bool Equals(NPath p)
        {
            return p != null && string.Equals(p._path, _path, PathStringComparison);
        }

        /// <summary>
        /// Compare two NPaths for equality.
        /// </summary>
        /// <param name="a">The first NPath to compare.</param>
        /// <param name="b">The second NPath to compare.</param>
        /// <returns>True if the NPaths are both equal (or both null), false otherwise. See <see cref="Equals(NPath)">Equals.</see></returns>
        public static bool operator ==(NPath a, NPath b)
        {
            // If both are null, or both are same instance, return true.
            if (ReferenceEquals(a, b))
                return true;

            // If one is null, but not both, return false.
            if ((object)a == null || (object)b == null)
                return false;

            // Return true if the fields match:
            return a.Equals(b);
        }

        /// <summary>
        /// Get an appropriate hash value for this NPath.
        /// </summary>
        /// <returns>A hash value for this NPath.</returns>
        public override int GetHashCode()
        {
            if (k_IsCaseSensitiveFileSystem)
                return _path.GetHashCode();

            uint hash = 27644437;
            for (int i = 0, len = _path.Length; i < len; ++i)
            {
                uint c = _path[i];
                if (c > 0x80) c = 0x80; // All non-ASCII chars may (potentially) compare Equal.
                c |= 0x20; // ASCII case folding.
                hash ^= (hash << 5) ^ c;
            }

            return unchecked((int)hash);
        }

        /// <summary>
        /// Compare this NPath to another NPath, returning a value that can be used to sort the two objects in a stable order.
        /// </summary>
        /// <param name="obj">The object to compare to. Note that this object must be castable to NPath.</param>
        /// <returns>A value that indicates the relative order of the two objects. The return value has these meanings:
        /// <list type="table">
        /// <listheader><term>Value</term><description>Meaning</description></listheader>
        /// <item><term>Less than zero</term><description>This instance precedes <c>obj</c> in the sort order.</description></item>
        /// <item><term>Zero</term><description>This instance occurs in the same position as <c>obj</c> in the sort order.</description></item>
        /// <item><term>Greater than zero</term><description>This instance follows <c>obj</c> in the sort order.</description></item>
        /// </list>
        /// </returns>

        public int CompareTo(object obj)
        {
            if (obj == null)
                return -1;

            return string.Compare(_path, ((NPath)obj)._path, PathStringComparison);
        }

        /// <summary>
        /// Compare two NPaths for inequality.
        /// </summary>
        /// <param name="a">The first NPath to compare.</param>
        /// <param name="b">The second NPath to compare.</param>
        /// <returns>True if the NPaths are not equal, false otherwise.</returns>
        public static bool operator !=(NPath a, NPath b)
        {
            return !(a == b);
        }

        /// <summary>
        /// Tests whether this NPath has the provided extension.
        /// </summary>
        /// <param name="extension">The extension to test for.</param>
        /// <returns>True if this NPath has has the provided extension. False otherwise.</returns>
        /// <remarks>The extension "*" is special, and will return true for all paths if specified.</remarks>
        public bool HasExtension(string extension)
        {
            if (extension == "*")
                return true;

            if (IsRoot)
                return false;

            if (extension.Length > _path.Length)
                return false;

            int extensionOffset = _path.Length - extension.Length;
            if (extension.Length == 0 || extension[0] != '.')
            {
                // Supplied extension doesn't have a dot, so we must check
                // that there is a dot or a slash before the extension in our path
                if (extensionOffset < 1)
                    return false;

                char extensionSeparator = _path[extensionOffset - 1];
                if (extensionSeparator != '.' && extensionSeparator != '/')
                    return false;
            }

            return string.Compare(extension, 0, _path, extensionOffset, extension.Length, StringComparison.OrdinalIgnoreCase) == 0;
        }

        /// <summary>
        /// Tests whether this NPath has one of the provided extensions, or if no extensions are provided, whether it has any extension at all.
        /// </summary>
        /// <param name="extensions">The possible extensions to test for.</param>
        /// <returns>True if this NPath has one of the provided extensions; or, if no extensions are provided, true if this NPath has an extension. False otherwise.</returns>
        /// <remarks>The extension "*" is special, and will return true for all paths if specified.</remarks>
        public bool HasExtension(params string[] extensions)
        {
            if (extensions.Length == 0)
                return FileName.Contains(".");

            foreach (var e in extensions)
            {
                if (HasExtension(e))
                    return true;
            }

            return false;
        }

        private static string WithDot(string extension)
        {
            return extension.StartsWith(".", StringComparison.Ordinal) ? extension : "." + extension;
        }

        /// <summary>
        /// 判断当前路径是否为根目录（如 /、C:/、\\server\share）。
        /// </summary>
        public bool IsRoot
        {
            get
            {
                if (_path == "/")
                    return true;

                if (_path.Length == 3 && _path[1] == ':' && _path[2] == '/')
                    return true;

                if (IsUNC && _path.Length == _path.IndexOf('/') + 1)
                    return true;

                return false;
            }
        }

        /// <summary>
        /// 判断当前路径是否为 UNC 网络路径（以 \\ 开头）。
        /// </summary>
        public bool IsUNC => IsUNCPath(_path);

        #endregion inspection

        #region 目录文件枚举

        /// <summary>
        /// 查找当前路径下匹配指定筛选条件的所有文件。
        /// </summary>
        /// <param name="filter">文件通配符过滤条件（如 "*.cs"）</param>
        /// <param name="recurse">是否递归搜索子目录</param>
        public NPath[] Files(string filter, bool recurse = false) => FileSystem.Active.Directory_GetFiles(_path, filter, recurse ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly);

        /// <summary>
        /// 查找当前路径下的所有文件。
        /// </summary>
        /// <param name="recurse">是否递归搜索子目录</param>
        public NPath[] Files(bool recurse = false) => Files("*", recurse);

        /// <summary>
        /// 查找当前路径下具有指定扩展名集合的所有文件。
        /// </summary>
        /// <param name="extensions">要查找的扩展名数组</param>
        /// <param name="recurse">是否递归搜索子目录</param>
        public NPath[] Files(string[] extensions, bool recurse = false)
        {
            if (!DirectoryExists() || extensions.Length == 0)
                return new NPath[] { };

            return FileSystem.Active.Directory_GetFiles(this, "*", recurse ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly).Where(p => extensions.Contains(p.Extension)).ToArray();
        }

        /// <summary>
        /// 查找当前路径下匹配筛选条件的所有文件和目录。
        /// </summary>
        /// <param name="filter">通配符过滤条件</param>
        /// <param name="recurse">是否递归搜索子目录</param>
        public NPath[] Contents(string filter, bool recurse = false)
        {
            return Files(filter, recurse).Concat(Directories(filter, recurse)).ToArray();
        }

        /// <summary>
        /// 查找当前路径下的所有文件和目录。
        /// </summary>
        /// <param name="recurse">是否递归搜索子目录</param>
        public NPath[] Contents(bool recurse = false)
        {
            return Contents("*", recurse);
        }

        /// <summary>
        /// 查找当前路径下匹配筛选条件的所有子目录。
        /// </summary>
        /// <param name="filter">目录通配符过滤条件</param>
        /// <param name="recurse">是否递归搜索子目录</param>
        public NPath[] Directories(string filter, bool recurse = false)
        {
            return FileSystem.Active.Directory_GetDirectories(this, filter, recurse ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly);
        }

        /// <summary>
        /// 查找当前路径下的所有子目录。
        /// </summary>
        /// <param name="recurse">是否递归搜索子目录</param>
        public NPath[] Directories(bool recurse = false)
        {
            return Directories("*", recurse);
        }

        #endregion

        #region 文件系统写入操作

        /// <summary>
        /// 在当前路径创建空文件（如已存在则覆盖）。
        /// </summary>
        /// <returns>返回当前 NPath，支持链式调用</returns>
        public NPath CreateFile()
        {
            ThrowIfRoot();
            EnsureParentDirectoryExists();
            FileSystem.Active.File_WriteAllBytes(this, new byte[0]);
            return this;
        }

        /// <summary>
        /// Append the given path fragment to this path, and create an empty file there.
        /// </summary>
        /// <param name="file">The path fragment to append.</param>
        /// <returns>The path to the created file, for chaining further operations.</returns>
        /// <remarks>If a file already exists at that path, it will be overwritten.</remarks>
        public NPath CreateFile(NPath file)
        {
            if (!file.IsRelative)
                throw new ArgumentException(
                    "You cannot call CreateFile() on an existing path with a non relative argument");
            return Combine(file).CreateFile();
        }

        /// <summary>
        /// Create this path as a directory if it does not already exist.
        /// </summary>
        /// <returns>This NPath, for chaining further operations.</returns>
        /// <remark>This is identical to <see cref="EnsureDirectoryExists(NPath)"/>, except that EnsureDirectoryExists triggers "Stat" callbacks and this doesn't.</remark>
        public NPath CreateDirectory()
        {
            if (IsRoot)
                throw new NotSupportedException(
                    "CreateDirectory is not supported on a root level directory because it would be dangerous:" +
                    ToString());

            FileSystem.Active.Directory_CreateDirectory(this);
            return this;
        }

        /// <summary>
        /// Append the given path fragment to this path, and create it as a directory if it does not already exist.
        /// </summary>
        /// <param name="directory">The path fragment to append.</param>
        /// <returns>The path to the created directory, for chaining further operations.</returns>
        public NPath CreateDirectory(NPath directory)
        {
            if (!directory.IsRelative)
                throw new ArgumentException("Cannot call CreateDirectory with an absolute argument");

            return Combine(directory).CreateDirectory();
        }

        /// <summary>
        /// Create this path as a symbolic link to another file or directory.
        /// </summary>
        /// <param name="targetPath">The path that this path should be a symbolic link to. Can be relative or absolute.</param>
        /// <param name="targetIsFile">Specifies whether this link is to a file or to a directory (required on Windows). Defaults to file.</param>
        /// <returns>The path to the created symbolic link, for chaining further operations.</returns>
        public NPath CreateSymbolicLink(NPath targetPath, bool targetIsFile = true)
        {
            ThrowIfRoot();

            if (Exists())
                throw new InvalidOperationException(
                    "Cannot create symbolic link at {this} because it already exists as a file or directory.");

            FileSystem.Active.CreateSymbolicLink(this, targetPath, targetIsFile);
            return this;
        }

        /// <summary>
        /// Checks whether the entity referred to by this path is a symbolic link.
        /// </summary>
        public bool IsSymbolicLink
        {
            get
            {
                return FileSystem.Active.IsSymbolicLink(this);
            }
        }

        /// <summary>
        /// Copy this NPath to the given destination.
        /// </summary>
        /// <param name="dest">The path to copy to.</param>
        /// <returns>The path to the copied result, for chaining further operations.</returns>
        public NPath Copy(NPath dest)
        {
            return Copy(dest, p => true);
        }

        /// <summary>
        /// Copy this NPath to the given destination, applying a filter function to decide which files are copied.
        /// </summary>
        /// <param name="dest">The path to copy to.</param>
        /// <param name="fileFilter">The filter function. Each candidate file is passed to this function; if the function returns true, the file will be copied, otherwise it will not.</param>
        /// <returns></returns>
        public NPath Copy(NPath dest, Func<NPath, bool> fileFilter)
        {
            if (dest.DirectoryExists())
                return CopyWithDeterminedDestination(dest.Combine(FileName), fileFilter);

            return CopyWithDeterminedDestination(dest, fileFilter);
        }

        /// <summary>
        /// Create a new NPath by converting this path into an absolute representation.
        /// </summary>
        /// <param name="base">Optional base to use as a root for relative paths.</param>
        /// <returns></returns>
        public NPath MakeAbsolute(NPath @base = null)
        {
            if (!IsRelative)
                return this;

            return (@base ?? CurrentDirectory).Combine(this);
        }

        NPath CopyWithDeterminedDestination(NPath destination, Func<NPath, bool> fileFilter)
        {
            destination = destination.MakeAbsolute();

            if (FileExists())
            {
                if (!fileFilter(destination))
                    return null;

                destination.EnsureParentDirectoryExists();

                FileSystem.Active.File_Copy(this, destination, true);
                return destination;
            }

            if (DirectoryExists())
            {
                destination.EnsureDirectoryExists();
                foreach (var thing in Contents())
                    thing.CopyWithDeterminedDestination(destination.Combine(thing.RelativeTo(this)),
                        fileFilter);
                return destination;
            }

            throw new ArgumentException("Copy() called on path that doesnt exist: " + ToString());
        }

        /// <summary>
        /// Deletes the file or directory referred to by the NPath.
        /// </summary>
        /// <param name="deleteMode">The deletion mode to use, see <see cref="DeleteMode">DeleteMode.</see> Defaults to DeleteMode.Normal.</param>
        /// <exception cref="System.InvalidOperationException">The path does not exist. See also <see cref="DeleteIfExists">DeleteIfExists</see>.</exception>
        public void Delete(DeleteMode deleteMode = DeleteMode.Normal)
        {
            if (IsRoot)
                throw new NotSupportedException(
                    "Delete is not supported on a root level directory because it would be dangerous:" + ToString());

            try
            {
                if (FileExists())
                    FileSystem.Active.File_Delete(this);
                else if (DirectoryExists())
                    FileSystem.Active.Directory_Delete(this, true);
                else
                    throw new InvalidOperationException("Trying to delete a path that does not exist: " + ToString());
            }
            catch (IOException)
            {
                if (deleteMode == DeleteMode.Normal)
                    throw;
            }
            catch (UnauthorizedAccessException)
            {
                if (deleteMode == DeleteMode.Normal)
                    throw;
            }
        }

        /// <summary>
        /// Deletes the file or directory referred to by the NPath, if it exists.
        /// </summary>
        /// <param name="deleteMode">The deletion mode to use, see <see cref="DeleteMode">DeleteMode.</see> Defaults to DeleteMode.Normal.</param>
        /// <returns>This NPath, for chaining further operations.</returns>
        public NPath DeleteIfExists(DeleteMode deleteMode = DeleteMode.Normal)
        {
            if (FileExists() || DirectoryExists())
                Delete(deleteMode);

            return this;
        }

        /// <summary>
        /// Deletes all files and directories inside the directory referred to by this NPath.
        /// </summary>
        /// <returns>This NPath, for chaining further operations.</returns>
        /// <exception cref="System.InvalidOperationException">This NPath refers to a file, rather than a directory.</exception>
        public NPath DeleteContents()
        {
            if (IsRoot)
                throw new NotSupportedException(
                    "DeleteContents is not supported on a root level directory because it would be dangerous:" +
                    ToString());

            if (FileExists())
                throw new InvalidOperationException("It is not valid to perform this operation on a file");

            if (DirectoryExists())
            {
                try
                {
                    Files().Delete();
                    Directories().Delete();
                }
                catch (IOException)
                {
                    if (Files(true).Any())
                        throw;
                }

                return this;
            }

            return EnsureDirectoryExists();
        }

        /// <summary>
        /// Create a temporary directory in the system temporary location and return the NPath of it.
        /// </summary>
        /// <param name="prefix">A prefix to use for the name of the temporary directory.</param>
        /// <returns>A new NPath which targets the newly created temporary directory.</returns>
        public static NPath CreateTempDirectory(string prefix = "")
        {
            var sb = new StringBuilder();

            sb.Append(Path.GetTempPath());
            sb.Append("/");
            if (!string.IsNullOrEmpty(prefix))
            {
                sb.Append(prefix);
                sb.Append("_");
            }
            sb.Append(Path.GetRandomFileName());

            var path = new NPath(sb.ToString());
            return path.CreateDirectory();
        }

        /// <summary>
        /// Move the file or directory targetted by this NPath to a new location.
        /// </summary>
        /// <param name="dest">The destination for the move.</param>
        /// <returns>An NPath representing the newly moved file or directory.</returns>
        public NPath Move(NPath dest)
        {
            if (IsRoot)
                throw new NotSupportedException(
                    "Move is not supported on a root level directory because it would be dangerous:" + ToString());

            if (dest.DirectoryExists())
                return Move(dest.Combine(FileName));

            if (FileExists())
            {
                dest.EnsureParentDirectoryExists();
                FileSystem.Active.File_Move(this, dest);
                return dest;
            }

            if (DirectoryExists())
            {
                FileSystem.Active.Directory_Move(this, dest);
                return dest;
            }

            throw new ArgumentException("Move() called on a path that doesn't exist: " + ToString());
        }

        #endregion

        #region special paths

        /// <summary>
        /// The current directory in use by the process.
        /// </summary>
        /// <remarks>Note that every read from this property will result in an operating system query, unless <see cref="WithFrozenCurrentDirectory">WithFrozenCurrentDirectory</see> is used.</remarks>
        public static NPath CurrentDirectory => FileSystem.Active.Directory_GetCurrentDirectory();

        class SetCurrentDirectoryOnDispose : IDisposable
        {
            public NPath Directory { get; }

            public SetCurrentDirectoryOnDispose(NPath directory)
            {
                Directory = directory;
            }

            public void Dispose()
            {
                SetCurrentDirectory(Directory);
            }
        }

        /// <summary>
        /// Temporarily change the current directory for the process.
        /// </summary>
        /// <param name="directory">The new directory to set as the current directory.</param>
        /// <returns>A token representing the change in current directory. When this is disposed, the current directory will be returned to its previous value. The usual usage pattern is to capture the token with a <c>using</c> statement, such that it is automatically disposed of when the <c>using</c> block exits.</returns>
        public static IDisposable SetCurrentDirectory(NPath directory)
        {
            var result = new SetCurrentDirectoryOnDispose(CurrentDirectory);
            FileSystem.Active.Directory_SetCurrentDirectory(directory);
            return result;
        }

        /// <summary>
        /// The current user's home directory.
        /// </summary>
        public static NPath HomeDirectory
        {
            get
            {
                if (Path.DirectorySeparatorChar == '\\')
                    return new NPath(Environment.GetEnvironmentVariable("USERPROFILE"));
                return new NPath(Environment.GetEnvironmentVariable("HOME"));
            }
        }

        /// <summary>
        /// The system temporary directory.
        /// </summary>
        public static NPath SystemTemp => new NPath(Path.GetTempPath());

        #endregion

        private void ThrowIfRoot()
        {
            if (IsRoot)
                throw new ArgumentException(
                    "You are attempting an operation that is not valid on a root level directory");
        }

        /// <summary>
        /// Append an optional path fragment to this NPath, then create it as a directory if it does not already exist.
        /// </summary>
        /// <param name="append">The path fragment to append.</param>
        /// <returns>The path to the directory that is now guaranteed to exist.</returns>
        /// <remark>This is identical to <see cref="CreateDirectory()"/>, except that this triggers "Stat" callbacks and CreateDirectory doesn't.</remark>
        public NPath EnsureDirectoryExists(NPath append = null)
        {
            var combined = append != null ? Combine(append) : this;
            if (combined.DirectoryExists())
                return combined;
            combined.EnsureParentDirectoryExists();
            combined.CreateDirectory();
            return combined;
        }

        /// <summary>
        /// Create the parent directory of this NPath if it does not already exist.
        /// </summary>
        /// <returns>This NPath, for chaining further operations.</returns>
        public NPath EnsureParentDirectoryExists()
        {
            Parent.EnsureDirectoryExists();
            return this;
        }

        /// <summary>
        /// Throw an exception if this path does not exist as a file.
        /// </summary>
        /// <returns>This path, in order to chain further operations.</returns>
        /// <exception cref="System.IO.FileNotFoundException">The path does not exist, or is not a file.</exception>
        public NPath FileMustExist()
        {
            if (!FileExists())
                throw new FileNotFoundException("File was expected to exist : " + ToString());

            return this;
        }

        /// <summary>
        /// Throw an exception if this directory does not exist.
        /// </summary>
        /// <returns>This path, in order to chain further operations.</returns>
        /// <exception cref="System.IO.FileNotFoundException">The path does not exist, or is not a directory.</exception>
        public NPath DirectoryMustExist()
        {
            if (!DirectoryExists())
                throw new DirectoryNotFoundException("Expected directory to exist : " + ToString());

            return this;
        }

        /// <summary>
        /// Check if this path is a child of the given path hierarchy root (i.e. is a file or directory that is inside the given hierachy root directory or one of its descendent directories).
        /// </summary>
        /// <param name="potentialBasePath">The path hierarchy root to check.</param>
        /// <returns>True if this path is a child of the given root path, false otherwise.</returns>
        public bool IsChildOf(NPath potentialBasePath)
        {
            if (IsRelative != potentialBasePath.IsRelative)
                return MakeAbsolute().IsChildOf(potentialBasePath.MakeAbsolute());

            if (!IsRelative && !HasSameDriveLetter(potentialBasePath) || !HasSameUNCServerName(potentialBasePath))
                return false;

            if (potentialBasePath.IsRoot)
                return true;

            if (IsRelative && potentialBasePath._path == ".")
                return !_path.StartsWith("..", StringComparison.Ordinal);

            var potentialBaseString = potentialBasePath._path;
            var potentialBaseStringLength = potentialBaseString.Length;

            return _path.Length > potentialBaseStringLength + 1 &&
                _path.StartsWith(potentialBaseString, PathStringComparison) &&
                _path[potentialBaseStringLength] == '/';
        }

        /// <summary>
        /// Check if this path is a child of the given path hierarchy root (i.e. is a file or directory that is inside the given hierachy root directory or one of its descendent directories), or is equal to it.
        /// </summary>
        /// <param name="potentialBasePath">The path hierarchy root to check.</param>
        /// <returns>True if this path is equal to or is a child of the given root path, false otherwise.</returns>
        public bool IsSameAsOrChildOf(NPath potentialBasePath)
        {
            return MakeAbsolute() == potentialBasePath.MakeAbsolute() || IsChildOf(potentialBasePath);
        }

        /// <summary>
        /// Return each parent directory of this path, starting with the immediate parent, then that directory's parent, and so on, until the root of the path is reached.
        /// </summary>
        public IEnumerable<NPath> RecursiveParents
        {
            get
            {
                var candidate = this;
                while (true)
                {
                    if (candidate.IsRoot || candidate._path == ".")
                        yield break;

                    candidate = candidate.Parent;
                    yield return candidate;
                }
            }
        }

        /// <summary>
        /// Search all parent directories of this path for one that contains a file or directory with the given name.
        /// </summary>
        /// <param name="needle">The name of the file or directory to search for.</param>
        /// <returns>The path to the parent directory that contains the file or directory, or null if none of the parents contained a file or directory with the requested name.</returns>
        public NPath ParentContaining(NPath needle)
        {
            return RecursiveParents.FirstOrDefault(p => p.Exists(needle));
        }

        /// <summary>
        /// Open this path as a text file, write the given string to it, then close the file.
        /// </summary>
        /// <param name="contents">The string to write to the text file.</param>
        /// <returns>The path to this file, for use in chaining further operations.</returns>
        public NPath WriteAllText(string contents)
        {
            EnsureParentDirectoryExists();
            FileSystem.Active.File_WriteAllText(this, contents);
            return this;
        }

        /// <summary>
        /// Open this file as a text file, and replace the contents with the provided string, if they do not already match. Then close the file.
        /// </summary>
        /// <param name="contents">The string to replace the file's contents with.</param>
        /// <returns>The path to this file, for use in chaining further operations.</returns>
        /// <remarks>Note that if the contents of the file already match the provided string, the file is not modified - this includes not modifying the file's "last written" timestamp.</remarks>
        public NPath ReplaceAllText(string contents)
        {
            if (FileExists() && ReadAllText() == contents)
                return this;
            WriteAllText(contents);
            return this;
        }

        /// <summary>
        /// Open this path as a file, write the given bytes to it, then close the file.
        /// </summary>
        /// <param name="bytes">The bytes to write to the file.</param>
        /// <returns>The path to this file, for use in chaining further operations.</returns>
        public NPath WriteAllBytes(byte[] bytes)
        {
            EnsureParentDirectoryExists();
            FileSystem.Active.File_WriteAllBytes(this, bytes);
            return this;
        }

        /// <summary>
        /// Opens a text file, reads all the text in the file into a single string, then closes the file.
        /// </summary>
        /// <returns>The contents of the text file, as a single string.</returns>
        public string ReadAllText() => FileSystem.Active.File_ReadAllText(this);

        /// <summary>
        /// Opens a file, reads all the bytes in the file, then closes the file.
        /// </summary>
        /// <returns>The contents of the file, as a bytes array.</returns>
        public byte[] ReadAllBytes() => FileSystem.Active.File_ReadAllBytes(this);

        /// <summary>
        /// Opens a text file, writes all entries of a string array as separate lines into the file, then closes the file.
        /// </summary>
        /// <param name="contents">The entries to write into the file as separate lines.</param>
        /// <returns>The path to this file.</returns>
        public NPath WriteAllLines(string[] contents)
        {
            EnsureParentDirectoryExists();
            FileSystem.Active.File_WriteAllLines(this, contents);
            return this;
        }

        /// <summary>
        /// Opens a text file, reads all lines of the file into a string array, and then closes the file.
        /// </summary>
        /// <returns>A string array containing all lines of the file.</returns>
        public string[] ReadAllLines() => FileSystem.Active.File_ReadAllLines(this);

        /// <summary>
        /// Copy all files in this NPath to the given destination directory.
        /// </summary>
        /// <param name="destination">The directory to copy the files to.</param>
        /// <param name="recurse">If true, files inside subdirectories of this NPath will also be copied. If false, only immediate child files of this NPath will be copied.</param>
        /// <param name="fileFilter">An optional predicate function that can be used to filter files. It is passed each source file path in turn, and if it returns true, the file is copied; otherwise, the file is not copied.</param>
        /// <returns>The paths to all the newly copied files.</returns>
        /// <remarks>Note that the directory structure of the files relative to this NPath will be preserved within the target directory.</remarks>
        public IEnumerable<NPath> CopyFiles(NPath destination, bool recurse, Func<NPath, bool> fileFilter = null)
        {
            destination.EnsureDirectoryExists();
            return Files(recurse).Where(fileFilter ?? AlwaysTrue)
                .Select(file => file.Copy(destination.Combine(file.RelativeTo(this)))).ToArray();
        }

        /// <summary>
        /// Move all files in this NPath to the given destination directory.
        /// </summary>
        /// <param name="destination">The directory to move the files to.</param>
        /// <param name="recurse">If true, files inside subdirectories of this NPath will also be moved. If false, only immediate child files of this NPath will be moved.</param>
        /// <param name="fileFilter">An optional predicate function that can be used to filter files. It is passed each source file path in turn, and if it returns true, the file is moved; otherwise, the file is not moved.</param>
        /// <returns>The paths to all the newly moved files.</returns>
        /// <remarks>Note that the directory structure of the files relative to this NPath will be preserved within the target directory.</remarks>
        public IEnumerable<NPath> MoveFiles(NPath destination, bool recurse, Func<NPath, bool> fileFilter = null)
        {
            if (IsRoot)
                throw new NotSupportedException(
                    "MoveFiles is not supported on this directory because it would be dangerous:" + ToString());

            destination.EnsureDirectoryExists();
            return Files(recurse).Where(fileFilter ?? AlwaysTrue)
                .Select(file => file.Move(destination.Combine(file.RelativeTo(this)))).ToArray();
        }

        static bool AlwaysTrue(NPath p)
        {
            return true;
        }

        /// <summary>
        /// Implicitly construct a new NPath from a string.
        /// </summary>
        /// <param name="input">The string to construct the new NPath from.</param>
        public static implicit operator NPath(string input)
        {
            return input != null ? new NPath(input) : null;
        }

        /// <summary>
        /// Set the last time the file was written to, in UTC.
        /// </summary>
        /// <returns>The last time the file was written to, in UTC.</returns>
        /// <remarks>This is set automatically by the OS when the file is modified, but it can sometimes be useful
        /// to explicitly update the timestamp without modifying the file contents.</remarks>
        public NPath SetLastWriteTimeUtc(DateTime lastWriteTimeUtc)
        {
            FileSystem.Active.File_SetLastWriteTimeUtc(this, lastWriteTimeUtc);
            return this;
        }

        /// <summary>
        /// Get the last time the file was written to, in UTC.
        /// </summary>
        /// <returns>The last time the file was written to, in UTC.</returns>
        public DateTime GetLastWriteTimeUtc()
        {
            return FileSystem.Active.File_GetLastWriteTimeUtc(this);
        }

        /// <summary>
        /// Get the file length in bytes.
        /// </summary>
        /// <returns>The file length in bytes.</returns>
        public long GetFileSize()
        {
            return FileSystem.Active.File_GetSize(this);
        }

        /// <summary>
        /// The filesystem attributes of the given file, assuming it exists. Note that when you set this property, the
        /// OS may still modify the the actual attributes of the file beyond what you requested, so setting and then
        /// getting the property is not guaranteed to roundtrip the value. Note also that some attributes (e.g.
        /// FileAttributes.Hidden) are not supported on every OS, and may throw exceptions or simply be ignored.
        /// </summary>
        public FileAttributes Attributes
        {
            get { return FileSystem.Active.File_GetAttributes(this); }
            set
            {
                FileSystem.Active.File_SetAttributes(this, value);
            }
        }

        /// <summary>
        /// Until .Dispose is invoked on the returnvalue, makes all NPath's on this thread use the provided filesystem implementation for all filesystem access.
        /// </summary>
        /// <param name="fileSystem"></param>
        /// <returns>An object you can invoke .Dispose() on, which will make all NPath filesystem operations stop using the provided filesystem</returns>
        public static IDisposable WithFileSystem(FileSystem fileSystem) => new WithFileSystemHelper(fileSystem);


        /// <summary>
        /// Lets the currently active filesystem resolve the path.
        /// </summary>
        /// <returns></returns>
        public NPath ResolveWithFileSystem() => FileSystem.Active.Resolve(this);

        /// <summary>
        /// Shorthand for .ResolveWithFileSystem.InQuotes()
        /// </summary>
        /// <param name="slashMode"></param>
        /// <returns></returns>
        public string InQuotesResolved(SlashMode slashMode = SlashMode.Forward) => ResolveWithFileSystem().InQuotes(slashMode);

        /// <summary>
        /// 可插拔的文件系统抽象基类。
        /// 允许为 NPath 操作插入不同的底层文件系统行为实现。
        /// NPath 的所有文件系统操作最终都委托给当前活动的 FileSystem 实例。
        /// 默认根据操作系统自动选择 WindowsFileSystem 或 PosixFileSystem。
        /// </summary>
        public abstract class FileSystem : IDisposable
        {
            /// <summary>当前线程活动的文件系统实例（线程静态，支持多线程并发）</summary>
            [ThreadStatic] internal static FileSystem _active;

            /// <summary>
            /// 获取当前活动的文件系统实例。
            /// 如果尚未设置，则根据当前操作系统自动创建对应的实现。
            /// </summary>
            public static FileSystem Active => _active = _active ?? MakeFileSystemForCurrentMachine();

            /// <summary>根据操作系统创建对应的文件系统实现</summary>
            private static FileSystem MakeFileSystemForCurrentMachine()
            {
                if (CalculateIsWindows())
                    return new WindowsFileSystem();
                else
                    return new PosixFileSystem();
            }

            /// <inheritdoc />
            public virtual void Dispose()
            {
            }

#pragma warning disable 1591
            // 以下所有抽象方法在具体子类中实现，提供跨平台的文件系统操作：
            public abstract NPath[] Directory_GetFiles(NPath path, string filter, SearchOption searchOptions);
            public abstract bool Directory_Exists(NPath path);
            public abstract bool File_Exists(NPath path);
            public abstract void File_WriteAllBytes(NPath path, byte[] bytes);
            public abstract void File_Copy(NPath path, NPath destinationPath, bool overWrite);
            public abstract void File_Delete(NPath path);
            public abstract void File_Move(NPath path, NPath destinationPath);
            public abstract void File_WriteAllText(NPath path, string contents);
            public abstract string File_ReadAllText(NPath path);
            public abstract void File_WriteAllLines(NPath path, string[] contents);
            public abstract byte[] File_ReadAllBytes(NPath path);
            public abstract string[] File_ReadAllLines(NPath path);
            public abstract void File_SetLastWriteTimeUtc(NPath path, DateTime lastWriteTimeUtc);
            public abstract DateTime File_GetLastWriteTimeUtc(NPath path);
            public abstract long File_GetSize(NPath path);
            public abstract void File_SetAttributes(NPath path, FileAttributes value);
            public abstract FileAttributes File_GetAttributes(NPath path);
            public abstract void Directory_CreateDirectory(NPath path);
            public abstract void Directory_Delete(NPath path, bool b);
            public abstract void Directory_Move(NPath path, NPath destPath);
            public abstract NPath Directory_GetCurrentDirectory();
            public abstract void Directory_SetCurrentDirectory(NPath directoryPath);
            public abstract NPath[] Directory_GetDirectories(NPath path, string filter, SearchOption searchOptions);

            /// <summary>
            /// 如果文件系统需要做任何重定向或其他魔法操作，
            /// Resolve() 应返回可用于访问操作系统底层文件系统的路径。
            /// </summary>
            /// <param name="path">需要解析的路径</param>
            /// <returns>可在操作系统实际文件系统上使用的解析后路径</returns>
            public abstract NPath Resolve(NPath path);

            /// <summary>判断路径是否为符号链接</summary>
            public abstract bool IsSymbolicLink(NPath path);

            /// <summary>创建符号链接</summary>
            public abstract void CreateSymbolicLink(NPath fromPath, NPath targetPath, bool targetIsFile);
        }
#pragma warning restore 1591

        /// <summary>
        /// 基于标准 System.IO 的文件系统实现。
        /// 作为 Windows 和 Posix 实现的基类，所有方法直接委托给 System.IO。
        /// 路径在传递前通过 ToString(SlashMode.Native) 转为系统原生格式。
        /// </summary>
        abstract class SystemIOFileSystem : FileSystem
        {
            public override NPath[] Directory_GetFiles(NPath path, string filter, SearchOption searchOptions) => System.IO.Directory.GetFiles(path.ToString(SlashMode.Native), filter, searchOptions).ToNPaths().ToArray();
            public override bool Directory_Exists(NPath path) => System.IO.Directory.Exists(path.ToString(SlashMode.Native));
            public override bool File_Exists(NPath path) => System.IO.File.Exists(path.ToString(SlashMode.Native));
            public override void File_WriteAllBytes(NPath path, byte[] bytes) => System.IO.File.WriteAllBytes(path.ToString(SlashMode.Native), bytes);
            public override void File_Copy(NPath path, NPath destinationPath, bool overWrite) => System.IO.File.Copy(path.ToString(SlashMode.Native), destinationPath.ToString(SlashMode.Native), overWrite);
            public override void File_Delete(NPath path) => System.IO.File.Delete(path.ToString(SlashMode.Native));
            public override void File_Move(NPath path, NPath destinationPath) => System.IO.File.Move(path.ToString(SlashMode.Native), destinationPath.ToString(SlashMode.Native));
            public override void File_WriteAllText(NPath path, string contents) => System.IO.File.WriteAllText(path.ToString(SlashMode.Native), contents);
            public override string File_ReadAllText(NPath path) => System.IO.File.ReadAllText(path.ToString(SlashMode.Native));
            public override void File_WriteAllLines(NPath path, string[] contents) => System.IO.File.WriteAllLines(path.ToString(SlashMode.Native), contents);
            public override string[] File_ReadAllLines(NPath path) => System.IO.File.ReadAllLines(path.ToString(SlashMode.Native));
            public override byte[] File_ReadAllBytes(NPath path) => System.IO.File.ReadAllBytes(path.ToString(SlashMode.Native));
            public override void File_SetLastWriteTimeUtc(NPath path, DateTime lastWriteTimeUtc) => System.IO.File.SetLastWriteTimeUtc(path.ToString(SlashMode.Native), lastWriteTimeUtc);
            public override DateTime File_GetLastWriteTimeUtc(NPath path) => System.IO.File.GetLastWriteTimeUtc(path.ToString(SlashMode.Native));
            public override void File_SetAttributes(NPath path, FileAttributes value) => System.IO.File.SetAttributes(path.ToString(SlashMode.Native), value);
            public override FileAttributes File_GetAttributes(NPath path) => System.IO.File.GetAttributes(path.ToString(SlashMode.Native));
            public override long File_GetSize(NPath path) => new FileInfo(path.ToString(SlashMode.Native)).Length;
            public override void Directory_CreateDirectory(NPath path) => System.IO.Directory.CreateDirectory(path.ToString(SlashMode.Native));
            public override void Directory_Delete(NPath path, bool b) => System.IO.Directory.Delete(path.ToString(SlashMode.Native), b);
            public override void Directory_Move(NPath path, NPath destPath) => System.IO.Directory.Move(path.ToString(SlashMode.Native), destPath.ToString(SlashMode.Native));
            public override NPath Directory_GetCurrentDirectory() => System.IO.Directory.GetCurrentDirectory();
            public override void Directory_SetCurrentDirectory(NPath path) => System.IO.Directory.SetCurrentDirectory(path.ToString(SlashMode.Native));
            public override NPath[] Directory_GetDirectories(NPath path, string filter, SearchOption searchOptions) => System.IO.Directory.GetDirectories(path.ToString(SlashMode.Native), filter, searchOptions).ToNPaths().ToArray();
            public override NPath Resolve(NPath path) => path;
        }

        /// <summary>
        /// Windows 专用文件系统实现。
        /// 处理 Windows 特有的文件系统行为：
        ///   - 长路径（超过 MAX_PATH=260 字符）的支持
        ///   - 使用 Win32 API 绕开 System.IO 的路径长度限制
        ///   - 处理 Windows 的符号链接
        /// </summary>
        class WindowsFileSystem : SystemIOFileSystem
        {
            public override long File_GetSize(NPath path)
            {
                // 短路径直接使用基类方法（性能更好）
                if (path._path.Length < Win32Native.MAX_PATH_LEN)
                    return base.File_GetSize(path);

                // 长路径需要 Win32 API 才能正确获取文件大小
                var longPath = MakeLongPath(path).TrimEnd('\\');
                Win32Native.FIND_DATA findData;
                IntPtr findHandle = Win32Native.FindFirstFile(longPath, out findData);
                if (findHandle == new IntPtr(-1))
                    throw new FileNotFoundException($"The path {path} does not exist.", path.ToString());
                Win32Native.FindClose(findHandle);

                var fileSizeLow = (long)findData.nFileSizeLow;
                long fileSize;
                if (fileSizeLow < 0 && (long)findData.nFileSizeHigh > 0)
                    fileSize = fileSizeLow + 0x100000000 + findData.nFileSizeHigh * 0x100000000;
                else
                {
                    if ((long)findData.nFileSizeHigh > 0)
                        fileSize = fileSizeLow + findData.nFileSizeHigh * 0x100000000;
                    else if (fileSizeLow < 0)
                        fileSize = fileSizeLow + 0x100000000;
                    else
                        fileSize = fileSizeLow;
                }

                return fileSize;
            }

            public override bool File_Exists(NPath path)
            {
                // Windows .NET implementation of File.Exists() does not handle paths longer than MAX_PATH correctly
                if (path._path.Length < Win32Native.MAX_PATH_LEN)
                    return base.File_Exists(path);

                // If the path is long, fall back to querying with P/Invoke directly
                var longPath = MakeLongPath(path).TrimEnd('\\');
                var attributes = Win32Native.GetFileAttributes(longPath);
                return attributes != Win32Native.INVALID_FILE_ATTRIBUTES && ((attributes & (uint)Win32Native.FileAttributes.Directory) == 0);
            }

            public override void File_Delete(NPath path)
            {
                if (!IsSymbolicLink(path) && path._path.Length < Win32Native.MAX_PATH_LEN)
                {
                    base.File_Delete(path);
                    return;
                }

                InternalFileDelete(path);
            }

            private void InternalFileDelete(NPath path)
            {
                // Cleaning up symlinks requires slightly special handling on Windows
                // Windows .NET implementation of File.Delete() does not handle paths longer than MAX_PATH correctly
                var longPath = MakeLongPath(path).TrimEnd('\\');
                if (!Win32Native.DeleteFile(longPath))
                {
                    // try MoveFile
                    if (!Win32Native.MoveFileEx(longPath, null, Win32Native.MoveFileExFlags.DelayUntilReboot))
                        throw new IOException($"Cannot delete file {path}.", new Win32Exception(Marshal.GetLastWin32Error()));
                }
            }

            public override void File_Copy(NPath path, NPath destinationPath, bool overWrite)
            {
                if (path._path.Length < Win32Native.MAX_PATH_LEN && destinationPath._path.Length < Win32Native.MAX_PATH_LEN)
                {
                    base.File_Copy(path, destinationPath, overWrite);
                    return;
                }

                var longPath = MakeLongPath(path).TrimEnd('\\');
                var longDestPath = MakeLongPath(destinationPath).TrimEnd('\\');
                if (!Win32Native.CopyFile(longPath, longDestPath, !overWrite))
                    throw new IOException($"Cannot copy file {path} to {destinationPath}.", new Win32Exception(Marshal.GetLastWin32Error()));
            }

            public override void File_Move(NPath path, NPath destinationPath)
            {
                if (path._path.Length < Win32Native.MAX_PATH_LEN && destinationPath._path.Length < Win32Native.MAX_PATH_LEN)
                {
                    base.File_Move(path, destinationPath);
                    return;
                }

                var longPath = MakeLongPath(path).TrimEnd('\\');
                var longDestPath = MakeLongPath(destinationPath).TrimEnd('\\');
                if (!Win32Native.MoveFile(longPath, longDestPath))
                {
                    var lastWin32Error = Marshal.GetLastWin32Error();
                    // try copy/delete
                    if (!Win32Native.CopyFile(longPath, longDestPath, true))
                        throw new IOException($"Cannot move file {path} to {destinationPath}.", new Win32Exception(lastWin32Error));

                    if (!Win32Native.DeleteFile(longPath))
                        throw new IOException($"Cannot move file {path} to {destinationPath}.", new Win32Exception(lastWin32Error));
                }
            }

            public override bool Directory_Exists(NPath path)
            {
                // Windows .NET implementation of File.Exists() does not handle paths longer than MAX_PATH correctly
                if (path._path.Length < Win32Native.MAX_PATH_LEN)
                    return base.Directory_Exists(path);

                // If the path is long, fall back to querying with P/Invoke directly
                var longPath = MakeLongPath(path).TrimEnd('\\');
                var attributes = Win32Native.GetFileAttributes(longPath);
                return attributes != Win32Native.INVALID_FILE_ATTRIBUTES &&
                    ((attributes & (uint)Win32Native.FileAttributes.Directory) != 0 || (attributes & (uint)Win32Native.FileAttributes.ReparsePoint) != 0);
            }

            public override void Directory_CreateDirectory(NPath path)
            {
                // See https://docs.microsoft.com/en-us/windows/win32/fileio/maximum-file-path-limitation
                // When using an API to create a directory, the specified path cannot be so long that you cannot append an 8.3 file name
                // (that is, the directory name cannot exceed MAX_PATH minus 12)
                if (path._path.Length < Win32Native.MAX_PATH_LEN - 12)
                {
                    base.Directory_CreateDirectory(path);
                    return;
                }

                InternalCreateDirectory(path);
            }

            private void InternalCreateDirectory(NPath directoryPath)
            {
                if (Directory_Exists(directoryPath))
                    return;

                var path = directoryPath.ToString(SlashMode.Native).TrimEnd('\\');
                var pos = path.LastIndexOf(@"\");
                if (pos > 2)
                    InternalCreateDirectory(new NPath(path.Substring(0, pos)));

                var longPath = MakeLongPath(path, Win32Native.MAX_PATH_LEN - 12);
                if (!Win32Native.CreateDirectory(longPath, IntPtr.Zero))
                {
                    var lastError = Marshal.GetLastWin32Error();
                    if (lastError == Win32Native.ERROR_INVALID_NAME && directoryPath.FileName.Length > 255)
                        throw new PathTooLongException($"Directory name {directoryPath.FileName} exceeds limit of 255 characters.");
                    throw new IOException($"Cannot create directory {directoryPath}.", new Win32Exception(lastError));
                }
            }

            public override void Directory_Delete(NPath path, bool recursive)
            {
                if (recursive)
                {
                    var files = Directory_GetFiles(path, "*", SearchOption.TopDirectoryOnly);
                    var dirs = Directory_GetDirectories(path, "*", SearchOption.TopDirectoryOnly);

                    try
                    {
                        foreach (var file in files)
                        {
                            try
                            {
                                // remove read-only attribute or delete will fail
                                var attributes = File_GetAttributes(file);
                                if ((attributes & FileAttributes.ReadOnly) != 0)
                                    File_SetAttributes(file, attributes & ~FileAttributes.ReadOnly);

                                File_Delete(file);
                            }
                            // Another process/thread may have deleted (or be in the process of deleting) the file since the time we listed out the directory, causing any of these exceptions.
                            catch (Exception e) when (e is InvalidOperationException || e is FileNotFoundException || e is UnauthorizedAccessException)
                            {
                                if (file.FileExists())
                                    throw;
                            }
                        }

                        foreach (var dir in dirs)
                            Directory_Delete(dir, true);
                    }
                    catch (IOException e)
                    {
                        throw new IOException($"Cannot delete directory {path}.", e);
                    }
                }

                var longPath = MakeLongPath(path).TrimEnd('\\');
                if (!Win32Native.RemoveDirectory(longPath))
                    throw new IOException($"Cannot delete directory {path}.", new Win32Exception(Marshal.GetLastWin32Error()));
            }

            public override void Directory_Move(NPath path, NPath destinationPath)
            {
                if (path._path.Length < Win32Native.MAX_PATH_LEN && destinationPath._path.Length < Win32Native.MAX_PATH_LEN)
                {
                    base.Directory_Move(path, destinationPath);
                    return;
                }

                var longPath = MakeLongPath(path).TrimEnd('\\');
                var longDestPath = MakeLongPath(destinationPath).TrimEnd('\\');

                if (!Win32Native.MoveFileEx(longPath, longDestPath, Win32Native.MoveFileExFlags.CopyAllowed | Win32Native.MoveFileExFlags.WriteThrough))
                {
                    var lastWin32Error = Marshal.GetLastWin32Error();
                    try
                    {
                        if (!Directory_Exists(destinationPath))
                            Directory_CreateDirectory(destinationPath);

                        var files = Directory_GetFiles(path, "*", SearchOption.AllDirectories);
                        foreach (var file in files)
                        {
                            var dest = destinationPath.Combine(file.RelativeTo(path));
                            dest.Parent.EnsureDirectoryExists();

                            File_Copy(file, dest, false);
                        }

                        Directory_Delete(path, true);
                    }
                    catch (IOException)
                    {
                        throw new IOException($"Cannot move directory {path} to {destinationPath}.", new Win32Exception(lastWin32Error));
                    }
                }
            }

            public override bool IsSymbolicLink(NPath path)
            {
                // Retrieve the reparse tag, using FindFirstFile
                Win32Native.FIND_DATA findData;
                var longPath = MakeLongPath(path).TrimEnd('\\');
                IntPtr findHandle = Win32Native.FindFirstFile(longPath, out findData);
                if (findHandle == new IntPtr(-1))
                    throw new FileNotFoundException($"The path {path} does not exist.", path.ToString());
                Win32Native.FindClose(findHandle);

                // We already tested this above, but retest just in case it changed
                if ((findData.dwFileAttributes & Win32Native.FileAttributes.ReparsePoint) != Win32Native.FileAttributes.ReparsePoint)
                    return false;

                return findData.dwReserved0 == Win32Native.IO_REPARSE_TAG_SYMLINK;
            }

            public override void CreateSymbolicLink(NPath fromPath, NPath targetPath, bool targetIsFile)
            {
                var flags = Win32Native.SymbolicLinkFlags.File;
                if (CalculateIsWindows10())
                    flags |= Win32Native.SymbolicLinkFlags.AllowUnprivilegedCreate;
                if (!targetIsFile)
                    flags |= Win32Native.SymbolicLinkFlags.Directory;

                var path = MakeLongPath(fromPath).TrimEnd('\\');
                var destPath = MakeLongPath(targetPath).TrimEnd('\\');
                if (!Win32Native.CreateSymbolicLink(path, destPath, flags))
                    throw new IOException($"Cannot create symbolic link {path} from {targetPath}.", new Win32Exception(Marshal.GetLastWin32Error()));
            }

            public override FileAttributes File_GetAttributes(NPath path)
            {
                // Windows .NET implementation of File.Exists() does not handle paths longer than MAX_PATH correctly
                if (path._path.Length < Win32Native.MAX_PATH_LEN)
                    return base.File_GetAttributes(path);

                // If the path is long, fall back to querying with P/Invoke directly
                var longPath = MakeLongPath(path).TrimEnd('\\');
                return (FileAttributes)(Win32Native.GetFileAttributes(longPath) & 0x0000FFFF);
            }

            public override void File_SetAttributes(NPath path, FileAttributes value)
            {
                if (path._path.Length < Win32Native.MAX_PATH_LEN)
                {
                    base.File_SetAttributes(path, value);
                    return;
                }

                // If the path is long, fall back to querying with P/Invoke directly
                var longPath = MakeLongPath(path).TrimEnd('\\');
                Win32Native.SetFileAttributes(longPath, (uint)value);
            }

            public override NPath[] Directory_GetFiles(NPath path, string filter, SearchOption searchOptions)
            {
                if (!Directory_Exists(path))
                    throw new DirectoryNotFoundException($"The path {path} does not exist.");

                var results = new List<NPath>();
                Win32Native.FIND_DATA findData;
                var longPath = MakeLongPath(path, Win32Native.MAX_PATH_LEN - filter.Length - 1).TrimEnd('\\') + "\\" + filter;
                IntPtr findHandle = Win32Native.FindFirstFile(longPath, out findData);
                if (findHandle != new IntPtr(-1))
                {
                    try
                    {
                        bool found;
                        do
                        {
                            var currentFileName = findData.cFileName;
                            // if this is a file, find its contents
                            if (((uint)findData.dwFileAttributes & (uint)Win32Native.FileAttributes.Directory) == 0)
                            {
                                results.Add(path.Combine(currentFileName));
                            }

                            // find next
                            found = Win32Native.FindNextFile(findHandle, out findData);
                        }
                        while (found);
                    }
                    finally
                    {
                        // close the find handle
                        Win32Native.FindClose(findHandle);
                    }
                }

                if (searchOptions == SearchOption.AllDirectories)
                {
                    foreach (var dir in Directory_GetDirectories(path, "*", SearchOption.TopDirectoryOnly))
                        results.AddRange(Directory_GetFiles(dir, filter, searchOptions));
                }

                return results.ToArray();
            }

            public override NPath[] Directory_GetDirectories(NPath path, string filter, SearchOption searchOptions)
            {
                var results = new List<NPath>();
                Win32Native.FIND_DATA findData;
                var longPath = MakeLongPath(path, Win32Native.MAX_PATH_LEN - filter.Length - 1).TrimEnd('\\') + "\\" + filter;
                IntPtr findHandle = Win32Native.FindFirstFile(longPath, out findData);
                if (findHandle != new IntPtr(-1))
                {
                    try
                    {
                        bool found;
                        do
                        {
                            var currentFileName = findData.cFileName;
                            // if this is a directory, find its contents
                            if (((uint)findData.dwFileAttributes & (uint)Win32Native.FileAttributes.Directory) != 0)
                            {
                                if (currentFileName != "." && currentFileName != "..")
                                    results.Add(path.Combine(currentFileName));
                            }

                            // find next
                            found = Win32Native.FindNextFile(findHandle, out findData);
                        }
                        while (found);
                    }
                    finally
                    {
                        // close the find handle
                        Win32Native.FindClose(findHandle);
                    }
                }

                if (searchOptions == SearchOption.AllDirectories)
                {
                    foreach (var dir in Directory_GetDirectories(path, "*", SearchOption.TopDirectoryOnly))
                        results.AddRange(Directory_GetDirectories(dir, filter, searchOptions));
                }

                return results.ToArray();
            }

            public override void File_WriteAllText(NPath path, string contents)
            {
                if (path._path.Length < Win32Native.MAX_PATH_LEN)
                {
                    base.File_WriteAllText(path, contents);
                    return;
                }

                var longPath = MakeLongPath(path).TrimEnd('\\');
                using (var handle = CreateFileHandle(path, longPath,
                    Win32Native.CreationDisposition.CreateAlways,
                    Win32Native.FileAccess.GenericWrite,
                    FileShare.Read))
                {
                    using (var fs = new FileStream(handle, FileAccess.Write))
                    {
                        using (var sw = new StreamWriter(fs))
                        {
                            sw.Write(contents, new UTF8Encoding(false, true));
                        }
                    }
                }
            }

            public override void File_WriteAllLines(NPath path, string[] contents)
            {
                File_WriteAllText(path, string.Join(Environment.NewLine, contents));
            }

            public override void File_WriteAllBytes(NPath path, byte[] bytes)
            {
                if (path._path.Length < Win32Native.MAX_PATH_LEN)
                {
                    base.File_WriteAllBytes(path, bytes);
                    return;
                }

                if (!path.Parent.Exists())
                    path.Parent.CreateDirectory();

                var longPath = MakeLongPath(path).TrimEnd('\\');
                using (var handle = CreateFileHandle(path, longPath,
                    Win32Native.CreationDisposition.CreateAlways,
                    Win32Native.FileAccess.GenericWrite,
                    FileShare.Read))
                {
                    using (var fs = new FileStream(handle, FileAccess.Write))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                    }
                }
            }

            public override string File_ReadAllText(NPath path)
            {
                if (path._path.Length < Win32Native.MAX_PATH_LEN)
                    return base.File_ReadAllText(path);

                var longPath = MakeLongPath(path).TrimEnd('\\');
                string contents;
                using (var handle = CreateFileHandle(path, longPath,
                    Win32Native.CreationDisposition.OpenExisting,
                    Win32Native.FileAccess.GenericRead,
                    FileShare.Read))
                {
                    using (var fs = new FileStream(handle, FileAccess.Read))
                    {
                        using (var sr = new StreamReader(fs, new UTF8Encoding(false, true)))
                        {
                            contents = sr.ReadToEnd();
                        }
                    }
                    return contents;
                }
            }

            public override string[] File_ReadAllLines(NPath path)
            {
                if (path._path.Length < Win32Native.MAX_PATH_LEN)
                    return base.File_ReadAllLines(path);

                var lines = new List<string>();
                var longPath = MakeLongPath(path).TrimEnd('\\');
                using (var handle = CreateFileHandle(path, longPath,
                    Win32Native.CreationDisposition.OpenExisting,
                    Win32Native.FileAccess.GenericRead,
                    FileShare.Read))
                {
                    using (var fs = new FileStream(handle, FileAccess.Read))
                    {
                        using (var sr = new StreamReader(fs, new UTF8Encoding(false, true)))
                        {
                            string line;
                            while ((line = sr.ReadLine()) != null)
                                lines.Add(line);
                        }
                    }
                }
                return lines.ToArray();
            }

            public override byte[] File_ReadAllBytes(NPath path)
            {
                if (path._path.Length < Win32Native.MAX_PATH_LEN)
                    return base.File_ReadAllBytes(path);

                byte[] buffer = null;
                var longPath = MakeLongPath(path).TrimEnd('\\');
                using (var handle = CreateFileHandle(path, longPath,
                    Win32Native.CreationDisposition.OpenExisting,
                    Win32Native.FileAccess.GenericRead,
                    FileShare.Read))
                {
                    using (var fs = new FileStream(handle, FileAccess.Read))
                    {
                        buffer = new byte[fs.Length];
                        fs.Read(buffer, 0, buffer.Length);
                    }
                }
                return buffer;
            }

            public override void File_SetLastWriteTimeUtc(NPath path, DateTime lastWriteTimeUtc)
            {
                if (path._path.Length < Win32Native.MAX_PATH_LEN)
                {
                    base.File_SetLastWriteTimeUtc(path, lastWriteTimeUtc);
                    return;
                }

                var longPath = MakeLongPath(path).TrimEnd('\\');
                using (var handle = CreateFileHandle(path, longPath,
                    Win32Native.CreationDisposition.OpenExisting,
                    Win32Native.FileAccess.FileWriteAttributes,
                    FileShare.ReadWrite))
                {
                    var d = lastWriteTimeUtc.ToFileTime();
                    if (!Win32Native.SetLastWriteFileTime(handle.DangerousGetHandle(), IntPtr.Zero, IntPtr.Zero, ref d))
                        throw new IOException($"Cannot set last write time to {path}.", new Win32Exception(Marshal.GetLastWin32Error()));
                }
            }

            public override DateTime File_GetLastWriteTimeUtc(NPath path)
            {
                if (path._path.Length < Win32Native.MAX_PATH_LEN)
                    return base.File_GetLastWriteTimeUtc(path);

                Win32Native.FIND_DATA findData;
                var longPath = MakeLongPath(path).TrimEnd('\\');
                IntPtr findHandle = Win32Native.FindFirstFile(longPath, out findData);
                if (findHandle == new IntPtr(-1))
                    return DateTime.MinValue;

                try
                {
                    if (findHandle.ToInt64() == Win32Native.ERROR_FILE_NOT_FOUND)
                        return DateTime.MinValue;

                    var utcFileTime = ((long)findData.ftLastWriteTime.dwHighDateTime << 32) + findData.ftLastWriteTime.dwLowDateTime;
                    return DateTime.FromFileTimeUtc(utcFileTime);
                }
                finally
                {
                    Win32Native.FindClose(findHandle);
                }
            }

            public override void Directory_SetCurrentDirectory(NPath path)
            {
                if (path._path.Length < Win32Native.MAX_PATH_LEN)
                {
                    base.Directory_SetCurrentDirectory(path);
                    return;
                }


                var shortPath = GetShortName(path);
                if (!Win32Native.SetCurrentDirectory(shortPath))
                    throw new IOException($"Cannot set current directory to {path}.", new Win32Exception(Marshal.GetLastWin32Error()));
            }

            public override NPath Directory_GetCurrentDirectory()
            {
                NPath path = System.IO.Directory.GetCurrentDirectory();
                if (path._path.IndexOf('~') > 0)
                    return GetLongName(path);
                return path;
            }

            private static string GetShortName(NPath path)
            {
                var longPath = MakeLongPath(path).TrimEnd('\\');
                char[] shortPathChars = new char[Win32Native.MAX_PATH_LEN];
                var length = Win32Native.GetShortPathName(longPath, shortPathChars, (uint)shortPathChars.Length);
                if (length <= 0)
                    throw new IOException($"Cannot get short path name for {path}.", new Win32Exception(Marshal.GetLastWin32Error()));

                var shortPath = new string(shortPathChars);
                return shortPath.Substring(0, (int)length);
            }

            private static string GetLongName(NPath path)
            {
                char[] longPathChars = null;
                var length = Win32Native.GetLongPathName(path._path, longPathChars, 0);
                if (length <= 0)
                    throw new IOException($"Cannot get long path name for {path}.", new Win32Exception(Marshal.GetLastWin32Error()));

                longPathChars = new char[length];
                if (Win32Native.GetLongPathName(path._path, longPathChars, length) <= 0)
                    throw new IOException($"Cannot get long path name for {path}.", new Win32Exception(Marshal.GetLastWin32Error()));

                var longPath = new string(longPathChars);
                return longPath.Substring(0, (int)length - 1);
            }

            private static SafeFileHandle CreateFileHandle(
                NPath path,
                string filePath,
                Win32Native.CreationDisposition creationDisposition,
                Win32Native.FileAccess fileAccess,
                FileShare fileShare)
            {
                var fileHandle = Win32Native.CreateFile(filePath, fileAccess, fileShare,
                    IntPtr.Zero,
                    creationDisposition,
                    Win32Native.FileAttributes.Normal,
                    IntPtr.Zero);
                if (fileHandle.IsInvalid)
                {
                    var lastError = Marshal.GetLastWin32Error();
                    if (lastError == Win32Native.ERROR_INVALID_NAME && path.FileName.Length > 255)
                        throw new PathTooLongException($"File name {path.FileName} exceeds limit of 255 characters.");
                    throw new IOException($"Cannot access {filePath}.", new Win32Exception(lastError));
                }

                return fileHandle;
            }

            private static string MakeLongPath(NPath path, int maxLength = Win32Native.MAX_PATH_LEN)
            {
                NPath localPath = path._path;
                if (localPath.IsRelative)
                    localPath = localPath.MakeAbsolute();

                var longPath = localPath.ToString(SlashMode.Native);
                if (string.IsNullOrEmpty(longPath) || longPath.StartsWith(@"\\?\"))
                    return longPath;

                if (longPath.Length >= maxLength)
                    return @"\\?\" + longPath;

                return longPath;
            }

            static class Win32Native
            {
                public const long ERROR_FILE_NOT_FOUND = 2;
                public const int ERROR_INVALID_NAME = 123;
                public const int ERROR_DIR_NOT_EMPTY = 145;

                // See https://docs.microsoft.com/en-us/windows/win32/fileio/naming-a-file#maximum-path-length-limitation
                public const int MAX_PATH_LEN = 260;

                [Flags]
                public enum SymbolicLinkFlags
                {
                    File = 0,
                    Directory = 1,
                    AllowUnprivilegedCreate = 2
                }

                public enum CreationDisposition : uint
                {
                    New = 1,
                    CreateAlways = 2,
                    OpenExisting = 3,
                    OpenAlways = 4,
                    TruncateExisting = 5
                }

                [Flags]
                public enum FileAccess : uint
                {
                    GenericRead = 0x80000000,
                    GenericWrite = 0x40000000,
                    GenericExecute = 0x20000000,
                    GenericAll = 0x10000000,
                    FileReadAttributes = 0x80,
                    FileWriteAttributes = 0x100,
                    FileAppendData = 4
                }

                [Flags]
                public enum FileAttributes : uint
                {
                    Readonly = 0x00000001,
                    Hidden = 0x00000002,
                    System = 0x00000004,
                    Directory = 0x00000010,
                    Archive = 0x00000020,
                    Device = 0x00000040,
                    Normal = 0x00000080,
                    Temporary = 0x00000100,
                    SparseFile = 0x00000200,
                    ReparsePoint = 0x00000400,
                    Compressed = 0x00000800,
                    Offline = 0x00001000,
                    NotContentIndexed = 0x00002000,
                    Encrypted = 0x00004000,
                    Write_Through = 0x80000000,
                    Overlapped = 0x40000000,
                    NoBuffering = 0x20000000,
                    RandomAccess = 0x10000000,
                    SequentialScan = 0x08000000,
                    DeleteOnClose = 0x04000000,
                    BackupSemantics = 0x02000000,
                    PosixSemantics = 0x01000000,
                    OpenReparsePoint = 0x00200000,
                    OpenNoRecall = 0x00100000,
                    FirstPipeInstance = 0x00080000
                }

                [Flags]
                public enum MoveFileExFlags : uint
                {
                    None = 0x0,
                    ReplaceExisting = 0x1,
                    CopyAllowed = 0x2,
                    DelayUntilReboot = 0x4,
                    WriteThrough = 0x8,
                    CreateHardlink = 0x10,
                    FailIfNotTrackable = 0x20
                }

                [DllImport(@"kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
                public static extern bool CreateSymbolicLink(string lpSymlinkFileName, string lpTargetFileName, SymbolicLinkFlags dwFlags);

                [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
                public struct FIND_DATA
                {
                    public FileAttributes dwFileAttributes;
                    public FILETIME ftCreationTime;
                    public FILETIME ftLastAccessTime;
                    public FILETIME ftLastWriteTime;
                    public uint nFileSizeHigh;
                    public uint nFileSizeLow;
                    public uint dwReserved0;
                    public uint dwReserved1;

                    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
                    public string cFileName;

                    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
                    public string cAlternateFileName;
                }

                [DllImport(@"kernel32.dll", CharSet = CharSet.Unicode)]
                public static extern IntPtr FindFirstFile(string fileName, out FIND_DATA findData);

                [DllImport(@"kernel32.dll", CharSet = CharSet.Unicode)]
                [return: MarshalAs(UnmanagedType.Bool)]
                public static extern bool FindNextFile(IntPtr handle, out FIND_DATA findData);

                [DllImport(@"kernel32.dll", CharSet = CharSet.Unicode)]
                public static extern bool FindClose(IntPtr handle);

                public const uint IO_REPARSE_TAG_SYMLINK = 0xA000000C;

                [DllImport(@"kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
                public static extern uint GetFileAttributes(string fileName);

                [DllImport(@"kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
                public static extern void SetFileAttributes(string fileName, uint attributes);

                public const uint INVALID_FILE_ATTRIBUTES = 0xffffffff;

                [DllImport(@"kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
                [return: MarshalAs(UnmanagedType.Bool)]
                public static extern bool DeleteFile(string lpFileName);

                [DllImport(@"kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
                [return: MarshalAs(UnmanagedType.Bool)]
                public static extern bool CopyFile(string sourceFileName, string destFileName, bool failIfExists);

                [DllImport(@"kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
                [return: MarshalAs(UnmanagedType.Bool)]
                public static extern bool MoveFile(string existingFileName, string newFileName);

                [DllImport(@"kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
                [return: MarshalAs(UnmanagedType.Bool)]
                public static extern bool MoveFileEx(string existingFileName, string newFileName, MoveFileExFlags exFlags);

                [DllImport(@"kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
                [return: MarshalAs(UnmanagedType.Bool)]
                public static extern bool CreateDirectory(string lpPathName, IntPtr lpSecurityAttributes);

                [DllImport(@"kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
                [return: MarshalAs(UnmanagedType.Bool)]
                public static extern bool RemoveDirectory(string lpPathName);

                [DllImport(@"kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
                [return: MarshalAs(UnmanagedType.Bool)]
                public static extern bool SetCurrentDirectory(string lpPathName);

                [DllImport(@"kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
                internal static extern uint GetCurrentDirectory(uint nBufferLength, char[] lpBuffer);

                [DllImport(@"kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
                public static extern SafeFileHandle CreateFile(
                    string lpFileName,
                    FileAccess dwDesiredAccess,
                    FileShare dwShareMode,
                    IntPtr lpSecurityAttributes,
                    CreationDisposition dwCreationDisposition,
                    FileAttributes dwFlagsAndAttributes,
                    IntPtr hTemplateFile);

                [DllImport(@"kernel32.dll", EntryPoint = "SetFileTime", SetLastError = true, CharSet = CharSet.Unicode)]
                [return: MarshalAs(UnmanagedType.Bool)]
                public static extern bool SetLastWriteFileTime(
                    IntPtr hFile,
                    IntPtr lpCreationTime,
                    IntPtr lpLastAccessTime,
                    ref long lpLastWriteTime);

                [DllImport(@"kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
                public static extern uint GetShortPathName(
                    string lpszLongPath,
                    char[] lpszShortPath,
                    uint cchBuffer);

                [DllImport(@"kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
                public static extern uint GetLongPathName(
                    string lpszShortPath,
                    char[] lpszLongPath,
                    uint cchBuffer);
            }
        }

        /// <summary>
        /// Linux/macOS（POSIX）文件系统实现。
        /// 使用 lstat/symlink 等 POSIX API 处理符号链接。
        /// 注意：Hidden 属性在 POSIX 系统上不受支持。
        /// </summary>
        class PosixFileSystem : SystemIOFileSystem
        {
            public override bool IsSymbolicLink(NPath path)
            {
                PosixNative.Stat stat;
                if (PosixNative.lstat(path.ToString(SlashMode.Native), out stat) != 0)
                {
                    var errorCode = Marshal.GetLastWin32Error();
                    throw new IOException($"Failed to create stat path {this} (error code {errorCode})", errorCode);
                }

                return PosixNative.S_ISLNK(stat.st_mode);
            }

            public override void CreateSymbolicLink(NPath fromPath, NPath targetPath, bool targetIsFile)
            {
                int retVal = PosixNative.symlink(targetPath.ToString(SlashMode.Native), fromPath.ToString(SlashMode.Native));
                if (retVal != 0)
                {
                    var errorCode = Marshal.GetLastWin32Error();
                    throw new IOException($"Failed to create symlink (error code {errorCode})", errorCode);
                }
            }

            public override void File_SetAttributes(NPath path, FileAttributes value)
            {
                if ((value & FileAttributes.Hidden) != 0)
                    throw new NotSupportedException($"{FileAttributes.Hidden} file attribute is only supported on Windows.");
                base.File_SetAttributes(path, value);
            }

            static class PosixNative
            {
                [DllImport("libc", SetLastError = true)]
                public static extern int symlink([MarshalAs(UnmanagedType.LPStr)] string targetPath,
                    [MarshalAs(UnmanagedType.LPStr)] string linkPath);

                // Notice that this is not a mapping for the normal 'stat' structure, but specifically for MonoPosixHelper's
                // own Mono_Posix_Stat structure (in support/map.h). This means we don't need to worry about e.g. Darwin's
                // 64bit inode stuff.
                [StructLayout(LayoutKind.Sequential)]
                public struct Stat
                {
                    public ulong st_dev; // device
                    public ulong st_ino; // inode
                    public uint st_mode; // protection
                    [NonSerialized]
#pragma warning disable 169
                    private uint _padding_; // padding for structure alignment
#pragma warning restore 169
                    public ulong st_nlink; // number of hard links
                    public uint st_uid; // user ID of owner
                    public uint st_gid; // group ID of owner
                    public ulong st_rdev; // device type (if inode device)
                    public long st_size; // total size, in bytes
                    public long st_blksize; // blocksize for filesystem I/O
                    public long st_blocks; // number of blocks allocated
                    public long st_atime; // time of last access
                    public long st_mtime; // time of last modification
                    public long st_ctime; // time of last status change
                    public long st_atime_nsec; // Timespec.tv_nsec partner to st_atime
                    public long st_mtime_nsec; // Timespec.tv_nsec partner to st_mtime
                    public long st_ctime_nsec; // Timespec.tv_nsec partner to st_ctime
                }

                [DllImport("MonoPosixHelper", SetLastError = true, EntryPoint = "Mono_Posix_Syscall_lstat")]
                public static extern int lstat(string file_name, out Stat buf);

                private const uint Mono_Posix_FilePermissions_S_IFLNK = 0x0000a000;

                public static bool S_ISLNK(uint m)
                {
                    return (m & Mono_Posix_FilePermissions_S_IFLNK) == Mono_Posix_FilePermissions_S_IFLNK;
                }
            }
        }

        /// <summary>
        /// 中继文件系统——将所有调用转发到另一个文件系统实例。
        /// 如果只需要修改少数几个方法的行为，可以从此类派生，
        /// 而不必实现 FileSystem 抽象基类的所有方法。
        /// </summary>
        public abstract class RelayingFileSystem : FileSystem
        {
            /// <summary>
            /// 所有调用将被转发到的基文件系统
            /// </summary>
            protected FileSystem BaseFileSystem { get; }

            /// <summary>
            /// 创建中继文件系统实例。
            /// </summary>
            /// <param name="baseFileSystem">所有调用将被转发到的基文件系统</param>
            protected RelayingFileSystem(NPath.FileSystem baseFileSystem) => BaseFileSystem = baseFileSystem;
            /// <inheritdoc />
            public override NPath[] Directory_GetFiles(NPath path, string filter, SearchOption searchOptions) => BaseFileSystem.Directory_GetFiles(path, filter, searchOptions);
            /// <inheritdoc />
            public override bool Directory_Exists(NPath path) => BaseFileSystem.Directory_Exists(path);
            /// <inheritdoc />
            public override bool File_Exists(NPath path) => BaseFileSystem.File_Exists(path);
            /// <inheritdoc />
            public override void File_WriteAllBytes(NPath path, byte[] bytes) => BaseFileSystem.File_WriteAllBytes(path, bytes);
            /// <inheritdoc />
            public override void File_Copy(NPath path, NPath destinationPath, bool overWrite) => BaseFileSystem.File_Copy(path, destinationPath, overWrite);
            /// <inheritdoc />
            public override void File_Delete(NPath path) => BaseFileSystem.File_Delete(path);
            /// <inheritdoc />
            public override void File_Move(NPath path, NPath destinationPath) => BaseFileSystem.File_Move(path, destinationPath);
            /// <inheritdoc />
            public override void File_WriteAllText(NPath path, string contents) => BaseFileSystem.File_WriteAllText(path, contents);
            /// <inheritdoc />
            public override string File_ReadAllText(NPath path) => BaseFileSystem.File_ReadAllText(path);
            /// <inheritdoc />
            public override void File_WriteAllLines(NPath path, string[] contents) => BaseFileSystem.File_WriteAllLines(path, contents);
            /// <inheritdoc />
            public override string[] File_ReadAllLines(NPath path) => BaseFileSystem.File_ReadAllLines(path);
            /// <inheritdoc />
            public override byte[] File_ReadAllBytes(NPath path) => BaseFileSystem.File_ReadAllBytes(path);
            /// <inheritdoc />
            public override void File_SetLastWriteTimeUtc(NPath path, DateTime lastWriteTimeUtc) => BaseFileSystem.File_SetLastWriteTimeUtc(path, lastWriteTimeUtc);
            /// <inheritdoc />
            public override DateTime File_GetLastWriteTimeUtc(NPath path) => BaseFileSystem.File_GetLastWriteTimeUtc(path);
            /// <inheritdoc />
            public override void File_SetAttributes(NPath path, FileAttributes value) => BaseFileSystem.File_SetAttributes(path, value);
            /// <inheritdoc />
            public override FileAttributes File_GetAttributes(NPath path) => BaseFileSystem.File_GetAttributes(path);
            /// <inheritdoc />
            public override long File_GetSize(NPath path) => BaseFileSystem.File_GetSize(path);
            /// <inheritdoc />
            public override void Directory_CreateDirectory(NPath path) => BaseFileSystem.Directory_CreateDirectory(path);
            /// <inheritdoc />
            public override void Directory_Delete(NPath path, bool b) => BaseFileSystem.Directory_Delete(path, b);
            /// <inheritdoc />
            public override void Directory_Move(NPath path, NPath destPath) => BaseFileSystem.Directory_Move(path, destPath);
            /// <inheritdoc />
            public override NPath Directory_GetCurrentDirectory() => BaseFileSystem.Directory_GetCurrentDirectory();
            /// <inheritdoc />
            public override void Directory_SetCurrentDirectory(NPath directoryPath) => BaseFileSystem.Directory_SetCurrentDirectory(directoryPath);
            /// <inheritdoc />
            public override NPath[] Directory_GetDirectories(NPath path, string filter, SearchOption searchOptions) => BaseFileSystem.Directory_GetDirectories(path, filter, searchOptions);

            /// <inheritdoc />
            public override NPath Resolve(NPath path) => BaseFileSystem.Resolve(path);
            /// <inheritdoc />
            public override bool IsSymbolicLink(NPath path) => BaseFileSystem.IsSymbolicLink(path);
            /// <inheritdoc />
            public override void CreateSymbolicLink(NPath fromPath, NPath targetPath, bool targetIsFile) => BaseFileSystem.CreateSymbolicLink(fromPath, targetPath, targetIsFile);
        }

        /// <summary>
        /// 临时切换文件系统实现的作用域辅助类。
        /// 使用 using 语句包裹，可在作用域结束时自动恢复之前的文件系统。
        /// 例如：using (new NPath.WithFileSystemHelper(new MyCustomFileSystem())) { ... }
        /// </summary>
        class WithFileSystemHelper : IDisposable
        {
            /// <summary>切换前的文件系统，用于恢复</summary>
            private FileSystem _previousFileSystem;
            /// <summary>要切换到的文件系统</summary>
            private FileSystem _newFileSystem;

            public WithFileSystemHelper(FileSystem newFileSystem)
            {
                _previousFileSystem = FileSystem.Active;
                _newFileSystem = newFileSystem;
                FileSystem._active = newFileSystem;
            }

            public void Dispose()
            {
                // 安全校验：如果当前活动文件系统已被其他代码修改，则报错
                if (FileSystem._active != _newFileSystem)
                    throw new InvalidOperationException("While disposing WithFileSystem result, the originally set FileSystem was not the active one.");
                FileSystem._active = _previousFileSystem;
            }
        }

        /// <summary>
        /// （已废弃）临时冻结当前目录的假设值以提升性能。
        /// 此方法已废弃，如需类似功能请实现自定义 NPath.FileSystem 并使用 NPath.WithFileSystem()。
        /// </summary>
        [Obsolete("Obsolete. If you need this behaviour you can implement a custom NPath.FileSystem and install it with NPath.WithFileSystem()", true)]
        public static IDisposable WithFrozenCurrentDirectory(NPath frozenCurrentDirectory) => throw null;
    }

    /// <summary>
    /// 为常见类型提供的 NPath 相关扩展方法。
    /// 包括集合级别的文件复制、移动、删除操作，以及字符串转 NPath 的快捷方式。
    /// </summary>
#if NICEIO_PUBLIC
    public static class Extensions
#else
    internal static class Extensions
#endif
    {
        /// <summary>
        /// 将集合中的所有路径复制到目标目录。
        /// 源路径的目录结构信息会被忽略，仅保留文件名。
        /// 复制结果全部直接放在目标目录下。
        /// </summary>
        /// <param name="self">要复制的 NPath 集合</param>
        /// <param name="dest">目标目录路径</param>
        /// <returns>新复制文件的路径集合</returns>
        public static IEnumerable<NPath> Copy(this IEnumerable<NPath> self, NPath dest)
        {
            if (dest.IsRelative)
                throw new ArgumentException("When copying multiple files, the destination cannot be a relative path");
            dest.EnsureDirectoryExists();
            return self.Select(p => p.Copy(dest.Combine(p.FileName))).ToArray();
        }

        /// <summary>
        /// 将集合中的所有路径移动到目标目录。
        /// 源路径的目录结构信息会被忽略，仅保留文件名。
        /// 移动结果全部直接放在目标目录下。
        /// </summary>
        /// <param name="self">要移动的 NPath 集合</param>
        /// <param name="dest">目标目录路径</param>
        /// <returns>移动后的文件路径集合</returns>
        public static IEnumerable<NPath> Move(this IEnumerable<NPath> self, NPath dest)
        {
            if (dest.IsRelative)
                throw new ArgumentException("When moving multiple files, the destination cannot be a relative path");
            dest.EnsureDirectoryExists();
            return self.Select(p => p.Move(dest.Combine(p.FileName))).ToArray();
        }

        /// <summary>
        /// 删除集合中所有路径对应的文件或目录。
        /// </summary>
        /// <param name="self">要删除的路径集合</param>
        /// <returns>被删除的路径集合（用于链式调用）</returns>
        public static IEnumerable<NPath> Delete(this IEnumerable<NPath> self)
        {
            foreach (var p in self)
                p.Delete();
            return self;
        }

        /// <summary>
        /// 将集合中所有路径转换为带引号的字符串（使用指定的分隔符风格）。
        /// 适用于将路径列表作为命令行参数传递。
        /// </summary>
        public static IEnumerable<string> InQuotes(this IEnumerable<NPath> self,
            SlashMode slashMode = SlashMode.Forward)
        {
            return self.Select(p => p.InQuotes(slashMode));
        }

        /// <summary>
        /// 将字符串快速转换为 NPath。
        /// 用法："C:/MyProject".ToNPath()
        /// </summary>
        public static NPath ToNPath(this string path)
        {
            return new NPath(path);
        }

        /// <summary>
        /// 将字符串集合批量转换为 NPath 集合。
        /// </summary>
        public static IEnumerable<NPath> ToNPaths(this IEnumerable<string> paths)
        {
            return paths.Select(p => new NPath(p));
        }

        /// <summary>
        /// Invokes .ResolveWithFileSystem on all NPaths
        /// </summary>
        /// <param name="paths"></param>
        /// <returns></returns>
        public static NPath[] ResolveWithFileSystem(this IEnumerable<NPath> paths) => paths.Select(p => p.ResolveWithFileSystem()).ToArray();

        /// <summary>
        /// Invokes InQuotesResolved on all NPaths
        /// </summary>
        /// <param name="paths"></param>
        /// <returns></returns>
        public static string[] InQuotesResolved(this IEnumerable<NPath> paths) => paths.Select(p => p.InQuotesResolved()).ToArray();
    }

    /// <summary>
    /// 路径分隔符风格枚举。
    /// 用于控制 NPath 转换为字符串时使用的路径分隔符类型。
    /// </summary>
#if NICEIO_PUBLIC
public enum SlashMode
#else
    internal enum SlashMode
#endif
    {
        /// <summary>
        /// 使用当前平台原生的分隔符风格——Windows 使用反斜杠，macOS/Linux 使用正斜杠。
        /// </summary>
        Native,

        /// <summary>
        /// 使用正斜杠（/）作为路径分隔符。
        /// </summary>
        Forward,

        /// <summary>
        /// 使用反斜杠（\）作为路径分隔符。
        /// </summary>
        Backward
    }

    /// <summary>
    /// 目录删除方式的枚举。
    /// </summary>
#if NICEIO_PUBLIC
public enum DeleteMode
#else
    internal enum DeleteMode
#endif
    {
        /// <summary>
        /// 正常删除：如果删除过程中发生 IOException，则直接抛出异常。
        /// </summary>
        Normal,

        /// <summary>
        /// 软删除：如果删除过程中发生 IOException，则忽略错误。
        /// 删除请求可能由操作系统在稍后完成。
        /// </summary>
        Soft
    }

    internal struct Do_Not_Use_File_Directly_Use_FileSystem_Active_Instead
    {
    }
    internal struct Do_Not_Use_Directory_Directly_Use_FileSystem_Active_Instead
    {
    }
}
