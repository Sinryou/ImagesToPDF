using System.Runtime.InteropServices;

namespace ImgsToPDF.Shared {
    /// <summary>
    /// Core/GUI 共用的 Win32 P/Invoke 集中管理类（本仓库仅面向 Windows，不做其它平台兼容）。
    ///
    /// 这里只放"托管代码无法等价实现"的系统调用；各自程序集专属的调用
    /// （GUI 的光标/内存查询等）留在各自程序的 NativeMethods 中，避免无谓扩散。
    /// </summary>
    internal static class NativeMethods {
        /// <summary>
        /// 与 Windows 资源管理器一致的自然排序比较（"2" 排在 "10" 前面）。
        /// 统一限定从 System32 加载，防止当前目录下的同名 DLL 被优先加载（DLL 预加载劫持防护）。
        /// </summary>
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int StrCmpLogicalW(string psz1, string psz2);
    }
}
