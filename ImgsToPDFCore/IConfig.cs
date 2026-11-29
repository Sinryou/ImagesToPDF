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
        /// iTextSharp.text.Rectangle 为引用类型(class),标注为 Rectangle? 仅附加编译期可空注解,
        /// 运行时属性类型仍为 Rectangle(并非 Nullable&lt;T&gt;),XLua 仍按 nil/对象映射且调用方须显式判空。
        /// </summary>
        iTextSharp.text.Rectangle? PageSizeToSave { get; set; }
        /// <summary>可选的文件路径比较器；为 nil 或未定义时由 Core 回落到自然排序。</summary>
        int FilePathComparer(string a, string b);
        /// <summary>可选的目录路径比较器；为 nil 或未定义时由 Core 回落到自然排序。</summary>
        int DirectoryPathComparer(string a, string b);
        void PreProcess(string directoryPath, Layout layout, bool fastFlag, bool merge);
        void PostProcess();
        int FastQuality { get; set; }
        int FlateLevel { get; set; }
    }
}
