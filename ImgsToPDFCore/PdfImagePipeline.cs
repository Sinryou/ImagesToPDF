using ImgsToPDF.Shared;
using iTextSharp.text;
using System;
using System.Buffers;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using WebPWrapper;

namespace ImgsToPDF.Core {
    /// <summary>
    /// 图像加载、解码、EXIF 校正与 PDF 格式重编码管道。
    /// 负责将磁盘文件安全转换为适合写入 PDF 的 PageImage 对象。
    /// </summary>
    internal static class PdfImagePipeline {
        private static readonly ImageCodecInfo? JpegCodec = ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

        /// <summary>
        /// 待排入 PDF 的一张图片：iTextSharp 图像对象 + 仍需在排版期应用的 EXIF 方向。
        /// 方向留到排版期而不是解码期，是为了让原始字节（尤其是 JPEG）能无损直通 PDF：
        /// 解码期旋转必然要重新编码，会带来画质损失与体积膨胀。
        /// </summary>
        public sealed class PageImage(iTextSharp.text.Image image) {
            /// <summary>iTextSharp 图像对象。构造期强制注入并保持只读,杜绝未初始化或中途替换。</summary>
            public readonly iTextSharp.text.Image Image = image;
            /// <summary>EXIF Orientation，1 表示无需变换（方向已在解码期烘焙进位图时同样为 1）。</summary>
            public ushort Orientation = 1;

            /// <summary>应用 EXIF 方向之后的显示宽度。</summary>
            public float Width => ImageExif.SwapsAxes(Orientation) ? Image.PlainHeight : Image.PlainWidth;

            /// <summary>应用 EXIF 方向之后的显示高度。</summary>
            public float Height => ImageExif.SwapsAxes(Orientation) ? Image.PlainWidth : Image.PlainHeight;
        }

        /// <summary>
        /// 只解析元数据读出 EXIF Orientation（纯文件流/头部扫描，零整图加载，避免 LOH 分配）。
        /// 优先通过纯二进制扫描文件前几 KB，未命中时安全降级回 GDI+。
        /// </summary>
        public static ushort ReadExifOrientation(string imagePath) {
            try {
                ushort? orientation = ImageExif.GetOrientation(imagePath);
                if (orientation.HasValue) {
                    return orientation.Value;
                }
            }
            catch (Exception ex) {
                System.Diagnostics.Debug.WriteLine($"[ImgsToPDFCore] Pure-byte EXIF parse failed: {ex.Message}");
            }

            // 极少数格式若未能被二进制扫描命中，安全降级回 GDI+ 流式加载
            try {
                using var stream = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
                using var image = System.Drawing.Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);
                return ImageExif.ReadOrientation(image);
            }
            catch {
                return 1;
            }
        }

        /// <summary>
        /// 只解析元数据读出 EXIF Orientation（纯二进制流扫描，零 GDI+ 实例分配）。
        /// 优先通过纯二进制扫描 JPEG/WebP/TIFF 结构，未命中时安全降级回 GDI+。
        /// </summary>
        public static ushort ReadExifOrientation(byte[] imageBytes) {
            try {
                ushort? orientation = ImageExif.GetImageOrientation(imageBytes);
                if (orientation.HasValue) {
                    return orientation.Value;
                }
            }
            catch (Exception ex) {
                System.Diagnostics.Debug.WriteLine($"[ImgsToPDFCore] Pure-byte EXIF parse failed: {ex.Message}");
            }

            // 极少数格式若未能被二进制扫描命中，安全降级回 GDI+
            try {
                using var stream = new MemoryStream(imageBytes, writable: false);
                using var image = System.Drawing.Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);
                return ImageExif.ReadOrientation(image);
            }
            catch {
                return 1;
            }
        }

        public static long GetFastJpegQuality() {
            try {
                int q = CSGlobal.LuaConfig != null ? CSGlobal.LuaConfig.FastQuality : 0;
                if (q >= 1 && q <= 100) {
                    return q;
                }
            }
            catch {
                // Lua 配置读取异常时安全降级
            }
            return 75L;
        }

        /// <summary>
        /// 读取 config.lua 的 Flate 压缩级别（有效值 1~9）；未配置或非法时返回 null，
        /// 表示不写 Image.CompressionLevel，保持 iTextSharp 的默认值。
        /// 0 必须视为「未配置」：XLua 的 CSharpCallLua 接口在 Lua 表缺少该字段时
        /// 会返回 default(int) == 0，若把 0 当成 NO_COMPRESSION，旧版自定义 config.lua
        /// 会突然生成接近原始像素大小（数百 MB）的 PDF。
        /// </summary>
        public static int? GetFlateLevel() {
            try {
                int level = CSGlobal.LuaConfig != null ? CSGlobal.LuaConfig.FlateLevel : 0;
                return level is >= 1 and <= 9 ? level : null;
            }
            catch {
                return null;
            }
        }

        /// <summary>
        /// 判断 GDI+ 图像是否携带透明通道（覆盖 ARGB 像素格式及带透明调色板的 GIF/索引 PNG）
        /// </summary>
        private static bool HasAlphaChannel(System.Drawing.Image img) {
            if (System.Drawing.Image.IsAlphaPixelFormat(img.PixelFormat) ||
                (img.Flags & (int)ImageFlags.HasAlpha) != 0) {
                return true;
            }
            if ((img.PixelFormat & PixelFormat.Indexed) != 0) {
                try {
                    var entries = img.Palette.Entries;
                    for (int i = 0; i < entries.Length; i++) {
                        if (entries[i].A < byte.MaxValue) {
                            return true;
                        }
                    }
                }
                catch (Exception ex) {
                    System.Diagnostics.Debug.WriteLine($"[ImgsToPDFCore] Failed to inspect image palette: {ex.Message}");
                }
            }
            return false;
        }

        private static void SaveAsJpeg(System.Drawing.Image img, Stream outMs, EncoderParameters encoderParams) {
            if (JpegCodec != null) {
                img.Save(outMs, JpegCodec, encoderParams);
            }
            else {
                img.Save(outMs, ImageFormat.Jpeg);
            }
        }

        /// <summary>
        /// 将 Image 压缩为指定质量的 JPEG 字节流（支持透明通道白底铺垫，防止透明背景变黑）
        /// </summary>
        public static byte[] CompressToJpeg(System.Drawing.Image img, long quality) {
            using var outMs = new MemoryStream();
            using var encoderParams = new EncoderParameters(1);
            encoderParams.Param[0] = new EncoderParameter(Encoder.Quality, quality);

            // 如果原图带透明通道（含 ARGB 及带透明调色板的 GIF/索引 PNG），绘制到白色背景画布上，避免转 JPEG 后透明区域变黑
            if (HasAlphaChannel(img)) {
                using var canvas = new Bitmap(img.Width, img.Height, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(canvas)) {
                    g.Clear(Color.White);
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(
                        img,
                        new System.Drawing.Rectangle(0, 0, img.Width, img.Height),
                        0,
                        0,
                        img.Width,
                        img.Height,
                        GraphicsUnit.Pixel);
                }
                SaveAsJpeg(canvas, outMs, encoderParams);
            }
            else {
                SaveAsJpeg(img, outMs, encoderParams);
            }

            return outMs.ToArray();
        }

        /// <summary>
        /// 载入一张图片用于排版：WebP 必须经 libwebp 解码，其余格式走原始字节直通/按需压缩。
        /// </summary>
        public static PageImage LoadPageImage(string imagePath, bool fastFlag) {
            if (string.Equals(Path.GetExtension(imagePath), ".webp", StringComparison.OrdinalIgnoreCase)) {
                return LoadWebPPageImage(imagePath, fastFlag);
            }
            return LoadPdfImage(imagePath, fastFlag);
        }

        /// <summary>
        /// WebP 无损快路径：libwebp 直接解码为紧密排列的 RGB / RGBA 像素，经 iTextSharp 的 ImgRaw
        /// 只做一次 Flate 写入 PDF（带透明像素时拆出 8 位 /SMask），不再经过「GDI+ Bitmap → 编码 PNG/BMP → iText 再解析」的往返。
        /// EXIF 方向改为记录到 PageImage.Orientation，由 PdfComposer.GetOrientationMatrix
        /// 在排版期用仿射矩阵应用（与 JPEG 路径一致），省掉一次全图像素旋转。
        /// 仅 --fast（需要 JPEG 重编码）沿用原位图路径。
        /// </summary>
        private static PageImage LoadWebPPageImage(string imagePath, bool fastFlag) {
            byte[] rawWebP = File.ReadAllBytes(imagePath);
            ushort orientation = ImageExif.GetOrientation(rawWebP) ?? (ushort)1;

            using WebP webp = new();
            webp.GetInfo(rawWebP, out int width, out int height, out bool hasAlpha, out _, out _);

            if (fastFlag) {
                using var bitmap = DecodeWebPBitmap(webp, rawWebP, orientation);
                return new PageImage(GetImageInstance(bitmap, fastFlag: true));
            }

            int bpp = hasAlpha ? 4 : 3;
            long needed = (long)width * height * bpp;
            if (width <= 0 || height <= 0 || needed > int.MaxValue) {
                throw new InvalidOperationException($"Invalid WebP dimensions: {width}x{height}");
            }

            int pixelCount = width * height;
            int? flateLevel = GetFlateLevel();
            iTextSharp.text.Image image;

            if (!hasAlpha) {
                byte[] rgb = new byte[pixelCount * 3];
                webp.DecodeInto(rawWebP, rgb, width, height, wantAlpha: false);
                image = iTextSharp.text.Image.GetInstance(width, height, 3, 8, rgb);
            }
            else {
                int rgbaBytes = pixelCount * 4;
                byte[] rgb = new byte[pixelCount * 3];
                byte[] alpha = new byte[pixelCount];
                bool hasActualAlpha = false;
                byte[] rgba = ArrayPool<byte>.Shared.Rent(rgbaBytes);
                try {
                    webp.DecodeInto(rawWebP, rgba, width, height, wantAlpha: true);
                    for (int i = 0, s = 0, d = 0; i < pixelCount; i++, s += 4, d += 3) {
                        rgb[d] = rgba[s];
                        rgb[d + 1] = rgba[s + 1];
                        rgb[d + 2] = rgba[s + 2];
                        byte a = rgba[s + 3];
                        alpha[i] = a;
                        if (a != byte.MaxValue) {
                            hasActualAlpha = true;
                        }
                    }
                }
                finally {
                    ArrayPool<byte>.Shared.Return(rgba);
                }

                image = iTextSharp.text.Image.GetInstance(width, height, 3, 8, rgb);
                if (hasActualAlpha) {
                    var smask = iTextSharp.text.Image.GetInstance(width, height, 1, 8, alpha);
                    smask.MakeMask();
                    if (flateLevel is int maskLevel) {
                        smask.CompressionLevel = maskLevel;
                    }
                    image.ImageMask = smask;
                }
            }

            if (flateLevel is int level) {
                image.CompressionLevel = level;
            }

            return new PageImage(image) {
                Orientation = orientation
            };
        }

        /// <summary>
        /// 把解码得到的位图封装为 iTextSharp 图像实例。
        /// --fast 时统一按 FastQuality 压缩为 JPEG（透明区域铺白底），与其它路径保持一致；
        /// 否则带透明通道的位图编码为 PNG（保留 alpha，iText 会据此生成 /SMask），
        /// 不透明的位图仍按 BMP 写出（体积更小，且不会产生多余的 /SMask）。
        /// </summary>
        public static iTextSharp.text.Image GetImageInstance(Bitmap bitmap, bool fastFlag) {
            if (fastFlag) {
                return iTextSharp.text.Image.GetInstance(CompressToJpeg(bitmap, GetFastJpegQuality()));
            }
            // webp 解码得到的是内存位图（RawFormat 为 MemoryBmp），iText 无法直接识别，需要指定格式。
            // 这里必须区分透明与不透明：BMP 不携带 alpha，透明区域会变成纯黑（libwebp 对全透明像素
            // 输出 RGBA(0,0,0,0)）；改用 PNG 则 iText 会生成 /SMask，透明背景得以保留。
            if (bitmap.RawFormat.Equals(ImageFormat.MemoryBmp)) {
                if (System.Drawing.Image.IsAlphaPixelFormat(bitmap.PixelFormat)) {
                    using var ms = new MemoryStream();
                    bitmap.Save(ms, ImageFormat.Png);
                    return iTextSharp.text.Image.GetInstance(ms.ToArray());
                }
                return iTextSharp.text.Image.GetInstance(bitmap, ImageFormat.Bmp);
            }
            return iTextSharp.text.Image.GetInstance(bitmap, bitmap.RawFormat);
        }

        /// <summary>
        /// 载入非 WebP 图片并封装为页面图像。
        /// --fast：解码后按 FastQuality 重编码为 JPEG（EXIF 方向此时烘焙进像素，透明区域铺白底）；
        /// 未开启：JPEG 原始字节直通 PDF（无解码，逐字节一致），PNG/GIF/BMP/TIFF 则无损重编码为
        /// Deflate；EXIF 方向留到排版期由变换矩阵应用，因此带方向的照片不会再被重新编码。
        /// </summary>
        public static PageImage LoadPdfImage(string imagePath, bool fastFlag) {
            var fileExt = Path.GetExtension(imagePath);
            bool needsExifCheck = ImageContracts.ImageExtensionsEXIFOrientation.Contains(fileExt);

            // --- 开启 fastFlag：常规格式均压缩为指定质量的 JPEG，最大化减小产物体积 ---
            if (fastFlag) {
                long quality = GetFastJpegQuality();

                // 常规格式（JPG, PNG, GIF, BMP, TIFF 等）：流式读入后处理 EXIF 旋转，再压缩为目标质量 JPEG
                // 采用缓冲流逐块读取，避免 File.ReadAllBytes 导致大图进入大对象堆 (LOH)
                using var stream = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
                ushort? binaryOrientation = null;
                if (needsExifCheck) {
                    try {
                        binaryOrientation = ImageExif.GetImageOrientation(stream);
                    }
                    catch (Exception ex) {
                        System.Diagnostics.Debug.WriteLine($"[ImgsToPDFCore] Pure-byte EXIF parse failed: {ex.Message}");
                    }
                    stream.Position = 0;
                }
                using var img = System.Drawing.Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);

                if (needsExifCheck) {
                    ushort orientation = binaryOrientation ?? ImageExif.ReadOrientation(img);
                    RotateFlipType rotateFlip = ImageExif.GetRotateFlipType(orientation);

                    if (rotateFlip != RotateFlipType.RotateNoneFlipNone) {
                        img.RotateFlip(rotateFlip);
                        try {
                            if (Array.IndexOf(img.PropertyIdList, ImageExif.OrientationId) != -1) {
                                img.RemovePropertyItem(ImageExif.OrientationId);
                            }
                        }
                        catch (Exception ex) {
                            System.Diagnostics.Debug.WriteLine($"[ImgsToPDFCore] Failed to remove EXIF orientation property: {ex.Message}");
                        }
                    }
                }

                var jpegBytes = CompressToJpeg(img, quality);
                return new PageImage(iTextSharp.text.Image.GetInstance(jpegBytes));
            }

            // --- 未开启 fastFlag：无损直通方案 ---
            // 只解析头部元数据取方向（不解码像素），旋转交给排版期的变换矩阵；
            // 直接传递路径由 iTextSharp 流式直通嵌入，彻底消除托管内存中的巨幅 byte[] 分配
            ushort exifOrientation = needsExifCheck ? ReadExifOrientation(imagePath) : (ushort)1;

            // JPEG 为字节直通（DCTDecode），源文件与 PDF 内嵌流逐字节一致，真正 0 损耗；
            // PNG/GIF/BMP/TIFF 会被解码后用 Deflate 重新压缩（FlateDecode），同样无损（像素不变），
            // 但不是字节直通，需要一次解码 + 一次重编码，因此只有 JPEG 走的是"极速嵌入"路径。
            return new PageImage(iTextSharp.text.Image.GetInstance(imagePath)) {
                Orientation = exifOrientation
            };
        }

        /// <summary>
        /// 仅供 --fast 与带 alpha 的 WebP 使用：解码为 GDI+ 位图并在解码期烘焙 EXIF 方向。
        /// 原字节由调用方读入并复用，避免同一文件读两遍。
        /// </summary>
        private static Bitmap DecodeWebPBitmap(WebP webp, byte[] rawWebP, ushort orientation) {
            // Decode 仅在字节为空（0 字节文件）时返回 null，正常解码失败会直接抛异常。
            // 此时若把 null 传下去，GetImageInstance 会解引用成毫无线索的 NullReferenceException；
            // 在这里抛出可被 WriteFolderPages 捕获、按图片路径上报的真实原因。
            var bitmapWebp = webp.Decode(rawWebP) ?? throw new InvalidDataException("The file is empty or not a valid WebP image.");
            try {
                RotateFlipType rotateFlip = ImageExif.GetRotateFlipType(orientation);
                if (rotateFlip != RotateFlipType.RotateNoneFlipNone) {
                    bitmapWebp.RotateFlip(rotateFlip);
                }
                return bitmapWebp;
            }
            catch {
                bitmapWebp.Dispose();
                throw;
            }
        }
    }
}
