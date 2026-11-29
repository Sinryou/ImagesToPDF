using System;
using System.Collections.Generic;

namespace ImgsToPDF.Shared {
    /// <summary>
    /// 遵循 Windows 资源管理器自然排序规范的路径/字符串比较器
    /// （"img2.jpg" 排在 "img10.jpg" 之前，而不是按字符序把 "10" 排到 "2" 前面）。
    ///
    /// 直接复用系统实现 <see cref="NativeMethods.StrCmpLogicalW"/>（本仓库仅面向 Windows）。
    /// 提供三档实例：
    /// - <see cref="Instance"/>：整串自然比较（适合单层列表或 GUI 展示排序）；
    /// - <see cref="DirectoryInstance"/>：按目录层级逐段自然比较（不剥离点号后缀，适合目录树如 Vol.1 / Vol.10）；
    /// - <see cref="FileInstance"/>：按目录层级逐段自然比较，末端文件先比较主干再比较扩展名。
    /// </summary>
    internal sealed class NaturalPathComparer : IComparer<string> {
        private enum PathCompareMode {
            Raw,
            DirectorySegments,
            FileSegments
        }

        public static readonly NaturalPathComparer Instance = new(PathCompareMode.Raw);
        public static readonly NaturalPathComparer DirectoryInstance = new(PathCompareMode.DirectorySegments);
        public static readonly NaturalPathComparer FileInstance = new(PathCompareMode.FileSegments);

        private static readonly char[] PathSeparators = ['/', '\\'];
        private readonly PathCompareMode _mode;

        private NaturalPathComparer(PathCompareMode mode) {
            _mode = mode;
        }

        public int Compare(string? x, string? y) {
            if (ReferenceEquals(x, y)) return 0;
            if (x == null) return -1;
            if (y == null) return 1;

            return _mode switch {
                PathCompareMode.DirectorySegments => ComparePathSegments(x, y, splitLeafExtension: false),
                PathCompareMode.FileSegments => ComparePathSegments(x, y, splitLeafExtension: true),
                _ => NativeMethods.StrCmpLogicalW(x, y),
            };
        }

        /// <summary>
        /// 逐段比较路径（支持混用 '/' 与 '\'）。
        /// 按层级切分后，目录与兄弟目录不会因符号/数字优先级差异在树序上发生交叉；
        /// 文件模式下将末段拆分为主干与扩展名两项顺序键，保证严格弱序（可传递）。
        /// 全部键相等（StrCmpLogicalW 大小写不敏感所致）时以序数比较给出确定性次序。
        /// </summary>
        private static int ComparePathSegments(string x, string y, bool splitLeafExtension) {
            if (string.Equals(x, y, StringComparison.Ordinal)) {
                return 0;
            }

            string[] segsX = x.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);
            string[] segsY = y.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);

            if (!splitLeafExtension) {
                int minLen = Math.Min(segsX.Length, segsY.Length);
                for (int i = 0; i < minLen; i++) {
                    int cmp = NativeMethods.StrCmpLogicalW(segsX[i], segsY[i]);
                    if (cmp != 0) {
                        return cmp;
                    }
                }
                if (segsX.Length != segsY.Length) {
                    return segsX.Length.CompareTo(segsY.Length);
                }
                return string.CompareOrdinal(x, y);
            }

            // 文件比较模式：将每个路径映射为 [dir_0, ..., dir_{n-2}, stem(, ext)] 序列，保证严格弱序（可传递）
            var keysX = BuildFileComparisonKeys(segsX);
            var keysY = BuildFileComparisonKeys(segsY);
            int minKeys = Math.Min(keysX.Count, keysY.Count);
            for (int i = 0; i < minKeys; i++) {
                int cmp = NativeMethods.StrCmpLogicalW(keysX[i], keysY[i]);
                if (cmp != 0) {
                    return cmp;
                }
            }
            if (keysX.Count != keysY.Count) {
                return keysX.Count.CompareTo(keysY.Count);
            }
            return string.CompareOrdinal(x, y);
        }

        private static List<string> BuildFileComparisonKeys(string[] segments) {
            var keys = new List<string>(segments.Length + 1);
            for (int i = 0; i < segments.Length - 1; i++) {
                keys.Add(segments[i]);
            }

            string leaf = segments[segments.Length - 1];
            int dot = leaf.LastIndexOf('.');
            if (dot >= 0) {
                keys.Add(leaf.Substring(0, dot));
                keys.Add(leaf.Substring(dot));
            }
            else {
                keys.Add(leaf);
            }
            return keys;
        }
    }
}
