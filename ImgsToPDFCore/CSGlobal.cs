using ImgsToPDF.Shared;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using XLua;

namespace ImgsToPDF.Core {
    /// <summary>
    /// C#内全局使用的变量，同时供Lua调用
    /// </summary>
    internal static class CSGlobal {
        #region readonlys
        [LuaCallCSharp]
        [ReflectionUse]
        public static readonly List<Type> lua_call_cs_list = [
            typeof(iTextSharp.text.PageSize),
            typeof(iTextSharp.text.Rectangle),
            typeof(CommonUtils),
            typeof(PDFWrapper),
            typeof(File),
            typeof(Path),
            typeof(Directory),
            typeof(SearchOption),
        ];
        public static readonly LuaEnv luaEnv = new();
        #endregion
        private static IConfig? _luaConfig;
        private static bool _hasFilePathComparer;
        private static bool _hasDirectoryPathComparer;

        /// <summary>
        /// Lua 配置对象。时序性为 null:仅在 PreProcess 之前的窗口期(含 PreProcess 抛异常时)为 null。
        /// 排版/写出等必然晚于 PreProcess 的路径请使用 <see cref="RequireConfig"/>,使未初始化问题
        /// 以可读错误呈现,而不是散落各处的 NullReferenceException。
        /// </summary>
        public static IConfig? LuaConfig {
            get => _luaConfig;
            set {
                _luaConfig = value;
                RefreshComparers();
            }
        }

        /// <summary>
        /// 探测 config.lua 中是否定义了有效的 FilePathComparer / DirectoryPathComparer 函数。
        /// 仅检查存在性并立即释放 LuaFunction 引用，避免 LuaEnv.Dispose 时残留回调引用；
        /// 每次排序入口调用一次，使 PreProcess 内动态修改比较器也能及时生效且热路径无探查开销。
        /// </summary>
        public static void RefreshComparers() {
            if (_luaConfig == null) {
                _hasFilePathComparer = false;
                _hasDirectoryPathComparer = false;
                return;
            }
            _hasFilePathComparer = HasLuaFunction("config.FilePathComparer");
            _hasDirectoryPathComparer = HasLuaFunction("config.DirectoryPathComparer");
        }

        private static bool HasLuaFunction(string luaPath) {
            try {
                using var fn = luaEnv.Global.GetInPath<LuaFunction?>(luaPath);
                return fn != null;
            }
            catch {
                return false;
            }
        }

        /// <summary>
        /// 取已初始化的 Lua 配置;尚未初始化时抛出可读异常。
        /// 供 PreProcess 之后的固定调用链(PdfComposer/PdfImagePipeline 排版写出路径)使用。
        /// </summary>
        public static IConfig RequireConfig() {
            return _luaConfig ?? throw new InvalidOperationException(
                "Lua config has not been initialized; PreProcess must run before PDF generation.");
        }

        /// <summary>
        /// 解析当前应使用的文件路径比较器：config.lua 中 FilePathComparer 有有效函数时使用 Lua 排序，
        /// 否则回落到共享的段级自然排序（Windows 下为 StrCmpLogicalW）。
        /// </summary>
        public static IComparer<string> GetFilePathComparer() {
            RefreshComparers();
            return _hasFilePathComparer ? StringLenComparer.Instance : NaturalPathComparer.FileInstance;
        }

        /// <summary>
        /// 解析当前应使用的目录路径比较器：config.lua 中 DirectoryPathComparer 有有效函数时使用 Lua 排序，
        /// 否则回落到共享的段级自然排序（Windows 下为 StrCmpLogicalW，不剥离点号扩展名）。
        /// </summary>
        public static IComparer<string> GetDirectoryPathComparer() {
            RefreshComparers();
            return _hasDirectoryPathComparer ? DirectoryPathComparer.Instance : NaturalPathComparer.DirectoryInstance;
        }

        /// <summary>
        /// 比较文件路径：config.lua 中 FilePathComparer 存在时调用 Lua 实现，否则回落到自然排序。
        /// </summary>
        public static int CompareFilePaths(string? x, string? y) {
            if (ReferenceEquals(x, y)) return 0;
            if (x == null) return -1;
            if (y == null) return 1;
            if (_hasFilePathComparer && _luaConfig != null) {
                return _luaConfig.FilePathComparer(x, y);
            }
            return NaturalPathComparer.FileInstance.Compare(x, y);
        }

        /// <summary>
        /// 比较目录路径：config.lua 中 DirectoryPathComparer 存在时调用 Lua 实现，否则回落到自然排序。
        /// </summary>
        public static int CompareDirectoryPaths(string? x, string? y) {
            if (ReferenceEquals(x, y)) return 0;
            if (x == null) return -1;
            if (y == null) return 1;
            if (_hasDirectoryPathComparer && _luaConfig != null) {
                return _luaConfig.DirectoryPathComparer(x, y);
            }
            return NaturalPathComparer.DirectoryInstance.Compare(x, y);
        }

        /// <summary>
        /// 当前是否由 GUI（父进程）拉起。
        /// </summary>
        public static bool IsGuiMode { get; set; }

        /// <summary>
        /// 父进程（GUI）是否已断开标准输入管道（即父进程已关闭或崩溃退出）。
        /// </summary>
        public static volatile bool IsCancelled;

        /// <summary>
        /// 临时文件与解压目录的清理是否已完成。供看门狗判断：
        /// 清理已完成后不要再用 Environment.Exit 强制结束进程，否则会顶掉真实退出码。
        /// </summary>
        public static volatile bool CleanupCompleted;

        /// <summary>
        /// 存储由看门狗读取线程从标准输入分发而来的交互指令行（如 GUI 返回的密码响应）。
        /// </summary>
        private static readonly BlockingCollection<string> _stdinLineQueue = [];

        /// <summary>
        /// 供看门狗或标准输入读取线程投递接收到的行。传入 null 表示 EOF（管道关闭）。
        /// </summary>
        public static void DeliverStdinLine(string? line) {
            if (line == null) {
                _stdinLineQueue.CompleteAdding();
                return;
            }
            if (!_stdinLineQueue.IsAddingCompleted) {
                try {
                    _stdinLineQueue.Add(line);
                }
                catch (InvalidOperationException) {
                    // 队列已关闭
                }
            }
        }

        /// <summary>
        /// 阻塞等待下一行标准输入（带超时与取消感知）。返回 null 表示超时或队列已关闭（EOF）。
        /// </summary>
        public static string? WaitForStdinLine(TimeSpan timeout) {
            try {
                if (_stdinLineQueue.TryTake(out string? line, (int)timeout.TotalMilliseconds)) {
                    return line;
                }
            }
            catch (InvalidOperationException) {
                // 队列已完成添加且已取空
            }
            return null;
        }

        /// <summary>
        /// 若已收到父进程退出信号，抛出取消异常以中断耗时循环并触发 finally 清理临时文件。
        /// </summary>
        public static void ThrowIfCancelled() {
            if (IsCancelled) {
                throw new OperationCanceledException("The parent process has exited.");
            }
        }
    }
}
