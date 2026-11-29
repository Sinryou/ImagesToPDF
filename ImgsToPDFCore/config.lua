local common = require("Modules.Common")
local pathUtil = require("Modules.PathUtil")
-- 如需启用 Lua 侧自然排序示例，可取消下方注释：
-- local naturalSort = require("Modules.NaturalSort")
local naturalSort = nil

local iPageSize = CS.iTextSharp.text.PageSize
local iRectangle = CS.iTextSharp.text.Rectangle
local commonUtils = CS.ImgsToPDF.Core.CommonUtils
local PDFWrapper = CS.ImgsToPDF.Core.PDFWrapper
local csPath = CS.System.IO.Path
local csDirectory = CS.System.IO.Directory
local csSearchOption = CS.System.IO.SearchOption

-- add your local funcs below
-- 建议在这个部分添加你自己要用到的函数

-- 合并pdf
local function mergePdfs(path)
    path = pathUtil.normalizeDirPath(path or "")

    if not csDirectory.Exists(path) then return end

    local pdf2MergeList = {}
    local subDirs = csDirectory.GetDirectories(path, "*", csSearchOption.AllDirectories)
    for i = 0, subDirs.Length - 1 do
        local p = subDirs[i]
        local dirName = csPath.GetFileName(p)
        table.insert(pdf2MergeList, csPath.Combine(p, dirName .. ".pdf"))
    end

    local rootDirName = pathUtil.getDirBaseName(path)
    table.insert(pdf2MergeList, csPath.Combine(path, rootDirName .. ".pdf"))
    -- PDFWrapper.PdfMerge(pdf2MergeList, path.."/"..rootDirName .."_Merged.pdf")
    -- PDFWrapper.PdfMergeWithHierarchicalOutlines(pdf2MergeList, path.."/"..rootDirName .."_Merged.pdf")
    PDFWrapper.PdfMergeWithDeepOutlines(pdf2MergeList, csPath.Combine(path, rootDirName .. "_Merged.pdf"), path)
end

-------------------------------------------------------------------
----***************************************************************
----Config for how to generate your images to pdf file
----图片转PDF的配置
----***************************************************************
-------------------------------------------------------------------

local Config = {}

-- the path to save your output pdf file
-- 输出PDF档的保存路径
-- @type string
local pdfFileName
local outputDir
function Config.PathToSave()
    if not outputDir or not pdfFileName or pdfFileName == "" then return nil end
    return csPath.Combine(outputDir, pdfFileName .. ".pdf")
end

-- page size of the output pdf file
-- 输出PDF档的页大小
-- @type iTextSharp.text.Rectangle
-- e.g. Config.PageSizeToSave = iPageSize.A4 (为nil即不改变尺寸, 支持尺寸A0~A10, B0~B10等)
-- 或 Config.PageSizeToSave = iRectangle(0, 0, width, height)
Config.PageSizeToSave = nil

-- 开启 --fast 时的 JPEG 压缩质量（1~100，默认 75；数值越小体积越小，数值越大画质越好）
-- @type int
Config.FastQuality = 75

-- PDF 内部 Flate 无损压缩级别（有效值 1~9）。Flate 是无损压缩，级别只影响压缩速度与产物体积，
-- 解压后的像素始终完全一致，不影响画面本身。
-- 该项只对 WebP 原始 RGB 快路径生效。数字越大压缩级别越高、速度越慢。
-- @type int
Config.FlateLevel = 3

-- func that you can order your input files
-- 自定义文件路径比较器（默认 nil，由 Core 回落至内置自然排序，Windows 下为 StrCmpLogicalW）。
-- 如需在 Lua 中覆盖排序规则，可取消下方注释或替换为自定义比较函数（返回负整数/0/正整数）：
-- @param filePath1, filePath2: string; Full file path of the files to compare.
-- @return: int; If negative, file in filePath1 will be added to your pdf first.
Config.FilePathComparer = nil
-- function Config:FilePathComparer(filePath1, filePath2)
--     return naturalSort.compareFiles(filePath1, filePath2)
-- end

-- 自定义目录路径比较器（默认 nil，由 Core 回落至内置自然排序，Windows 下为 StrCmpLogicalW；
-- 与 FilePathComparer 相互独立，可只覆写其中之一）。
Config.DirectoryPathComparer = nil
-- function Config:DirectoryPathComparer(dirPath1, dirPath2)
--     return naturalSort.compareDirectories(dirPath1, dirPath2)
-- end

-- 递归收集子文件夹
local function collectSubfolders(rootPath, out)
    if not rootPath or not csDirectory.Exists(rootPath) then return end
    local ok, dirsCs = pcall(csDirectory.GetDirectories, rootPath)
    if not ok or not dirsCs then return end
    local subDirs = {}
    for i = 0, dirsCs.Length - 1 do
        table.insert(subDirs, dirsCs[i])
    end
    for i = 1, #subDirs do
        table.insert(out, subDirs[i])
        collectSubfolders(subDirs[i], out)
    end
end

local tempExtraPath
-- this func will be processed before pdf generation start
-- 定义开始前要进行的动作
function Config:PreProcess(...)
    local path, layout, fastFlag, merge = ...
    -- 若用户启用了 Modules.NaturalSort，每次任务开始前清空排序缓存，避免跨任务残留
    if naturalSort then
        naturalSort.clearCache()
    end
    local compressSuffix = { ".zip", ".rar", ".7z" }
    if path and csDirectory.Exists(path) then -- 如果是文件夹
        path = pathUtil.normalizeDirPath(path)
        pdfFileName = pathUtil.getDirBaseName(path)
        outputDir = path
        if merge then
            -- 合并分支也要把"预期输出路径"填好：Program 用它校验本次是否真的产出了 PDF，
            -- 命名与 mergePdfs 写出的文件保持一致
            pdfFileName = pdfFileName .. "_Merged"
            return mergePdfs(path)
        end
        PDFWrapper.ImagesToPDF(path, layout, fastFlag)
        return
    elseif commonUtils.IsManifestFile(path) then
        local manifestData = commonUtils.ParseManifest(path)
        if not manifestData or not manifestData.ImagePaths or manifestData.ImagePaths.Length == 0 then
            if not commonUtils.FailureReported then
                commonUtils.ReportFailure("No valid files found in the manifest file: " .. tostring(path))
            end
            return
        end
        outputDir = manifestData.OutputDir
        pdfFileName = manifestData.PdfFileName
        -- 检查清单首项是否为 PDF 文件；若是则执行多个 PDF 合并逻辑（调用最基础的普通合并 PdfMerge）
        local firstFile = manifestData.ImagePaths[0] or manifestData.ImagePaths[1]
        local ext = firstFile and csPath.GetExtension(firstFile)
        local isPdf = ext and ext:lower() == ".pdf"

        if isPdf then
            local outputPath = Config.PathToSave()
            PDFWrapper.PdfMerge(manifestData.ImagePaths, outputPath)
            return
        end
        local pages = PDFWrapper.ImagesToPDFFromImageFiles(manifestData.ImagePaths, layout, fastFlag)
        if pages == 0 and not commonUtils.FailureReported then
            commonUtils.ReportFailure("Failed to write images to PDF: " .. tostring(path))
        end
        return
    elseif not common.hasVal(compressSuffix, (csPath.GetExtension(path) or ""):lower()) then
        -- 不以压缩格式结尾 不做动作；必须上报，否则上层会把"什么都没生成"当成生成成功
        commonUtils.ReportFailure("Not a folder or a supported archive; no PDF was generated: " .. tostring(path))
        return
    end

    local baseName = csPath.GetFileNameWithoutExtension(path)
    pdfFileName = (baseName and baseName ~= "") and baseName or "Output"
    local dir = csPath.GetDirectoryName(path)
    outputDir = (dir and dir ~= "") and dir or "."
    tempExtraPath = csPath.Combine(outputDir, pdfFileName .. os.date("%Y%m%d%H%M%S"))

    -- 只有确实是加密包才去问密码。否则把解压失败的真实原因（条目非法、磁盘错误等）
    -- 直接上报，免得像以前那样一律提示"密码为空或错误"，用户输多少次密码都没用。
    -- IsArchiveEncrypted 同样可能抛异常（例如压缩包被截断），这里一并兜住，
    -- 抛异常时按"判断不出来"处理，直接上报失败而不是让错误逃逸成 LuaException。
    local encryptedOk, encrypted = pcall(commonUtils.IsArchiveEncrypted, path)
    if not encryptedOk then
        commonUtils.ReportFailure("Failed to extract the archive; no PDF was generated: " .. tostring(path))
        return
    end
    if not encrypted then
        -- pcall 的返回值是 (ok, ...)。必须同时检查 ok：C# 抛出的异常会被 XLua 转成
        -- 一个"字符串"错误对象返回，而字符串在 Lua 里为真——只看第二个返回值会把
        -- "解压抛异常"误判成"解压成功"，然后继续在空目录上跑，最后报成"压缩包里没有图片"，
        -- 真正的原因（磁盘错误、父进程退出等）反而被埋掉，解压目录也不会被清理。
        local ok, result = pcall(commonUtils.Decompress, path, tempExtraPath)
        if not ok or not result then
            commonUtils.ReportFailure("Failed to extract the archive: " .. tostring(result))
            return
        end
    else
        local password = commonUtils.PromptPassword(path)
        if common.isEmpty(password) then
            commonUtils.ReportFailure(
                "Extraction cancelled or no password provided; no PDF was generated: " .. tostring(path))
            return
        end
        -- 带密码解压这一路同样可能抛异常，不能让它逃逸
        local pwdOk, pwdResult = false, false
        if not common.isEmpty(password) then
            pwdOk, pwdResult = pcall(commonUtils.Decompress, path, tempExtraPath, password)
        end
        if not pwdOk or not pwdResult then
            -- 密码为空、密码错误或解压抛异常：必须上报，否则上层会把"什么都没生成"当成生成成功
            commonUtils.ReportFailure(
                "Failed to extract the archive (empty or wrong password); no PDF was generated: " .. tostring(path))
            return
        end
    end

    -- 把解压出来的整棵目录树都交给 Core。
    -- 旧实现只看根目录：根目录有图片就只转根目录，否则只转"第一个子目录"，
    -- 其余目录里的图片会被静默丢掉，却依然上报"生成成功"。
    local folders = { tempExtraPath }
    collectSubfolders(tempExtraPath, folders)

    local pages = PDFWrapper.ImagesToPDFFromFolders(folders, layout, fastFlag)
    if pages == 0 and not commonUtils.FailureReported then
        -- 整包里一张图片都没有：必须上报，否则上层会把"什么都没生成"当成生成成功。
        -- 若已经上报过失败（例如输出文件写不进去），就不再补一条会误导人的"没有图片"。
        commonUtils.ReportFailure("No image found in the archive; no PDF was generated: " .. tostring(path))
    end
end

-- this func will be processed after your pdf generated
-- 定义结束后要进行的动作
function Config:PostProcess()
    if tempExtraPath and csDirectory.Exists(tempExtraPath) then
        pcall(csDirectory.Delete, tempExtraPath, true)
    end
end

return Config
