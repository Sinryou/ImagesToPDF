using ImgsToPDF.Shared;
using XLua;

namespace ImgsToPDF.Core {
    /// <summary>
    /// Lua内定义的配置属性及方法
    /// </summary>
    [CSharpCallLua]
    public interface IConfig {
        /// <summary>输出 PDF 路径。Lua 侧合法状态:config.lua 中输出目录/文件名未就绪时返回 nil(C# 收到 null)。</summary>
        string? PathToSave();
        /// <summary>
        /// 页尺寸。Lua 侧允许为 nil(未配置页尺寸,按图像原始尺寸输出)。
        /// 刻意保持 Rectangle 运行时类型而非 Rectangle?:XLua 的 CSharpCallLua 适配器
        /// 对 Nullable&lt;T&gt; 的转换支持不确定,改类型有运行时风险;实际的 null 即 Lua nil,
        /// 调用方(PdfComposer)以 != null 判空。
        /// </summary>
        iTextSharp.text.Rectangle PageSizeToSave { get; set; }
        int FilePathComparer(string a, string b);
        void PreProcess(string directoryPath, Layout layout, bool fastFlag, bool merge);
        void PostProcess();
        int FastQuality { get; set; }
        int FlateLevel { get; set; }
    }
}
