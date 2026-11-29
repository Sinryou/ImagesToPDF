local NaturalSort = {}

-- 排序辅助缓存：排序过程中同一个路径会被比较 O(log n) 次，
-- 缓存分段、去扩展名及数字串解析结果，避免重复计算。
local leafNameCache = {}     -- 末端文件名 -> 去扩展名后的名称
local pathSegmentsCache = {} -- 路径 -> 按分隔符切分的段数组
local versionCache = {}      -- 名称段 -> 去前导零的数字串数组（false 表示没有数字）

--- 清空排序缓存（每次任务开始前调用，避免跨任务残留）
function NaturalSort.clearCache()
    leafNameCache = {}
    pathSegmentsCache = {}
    versionCache = {}
end

--- 纯 Lua 去除单个文件名段的扩展名（与 Path.GetFileNameWithoutExtension 语义一致）
local function stripExtension(fileName)
    if not fileName or fileName == "" then
        return ""
    end
    local cached <const> = leafNameCache[fileName]
    if cached ~= nil then
        return cached
    end
    local stem <const> = fileName:match("^(.*)%.")
    local result <const> = stem or fileName
    leafNameCache[fileName] = result
    return result
end

--- 将名称段中所有连续 ASCII 数字段提取为去前导零的数字字符串数组；没有数字时返回 false。
-- 保留原始十进制字符串，支持任意长度整数的精确比较（消除 double 精度截断）：
--   "v1.10.1"              -> {"1", "10", "1"}
--   "20230424201927123456" -> {"20230424201927123456"}
--   "000"                  -> {""}
local function getVersionArray(name)
    local cached <const> = versionCache[name]
    if cached ~= nil then
        return cached
    end
    local version = {}
    for part in name:gmatch("[0-9]+") do
        local stripped <const> = part:gsub("^0+", "")
        table.insert(version, stripped)
    end
    if #version == 0 then
        version = false
    end
    versionCache[name] = version
    return version
end

--- 精确比较两个已去前导零的非负十进制数字串（"" 表示 0）
local function compareBigUint(s1, s2)
    if s1 == s2 then return 0 end
    local l1 <const>, l2 <const> = #s1, #s2
    if l1 ~= l2 then
        return l1 < l2 and -1 or 1
    end
    return s1 < s2 and -1 or 1
end

--- 将路径按目录分隔符拆分为段数组并缓存
local function getPathSegments(path)
    local cached <const> = pathSegmentsCache[path]
    if cached ~= nil then
        return cached
    end
    local segs <const> = {}
    if path and path ~= "" then
        for seg in path:gmatch("[^/\\]+") do
            table.insert(segs, seg)
        end
    end
    pathSegmentsCache[path] = segs
    return segs
end

-- 路径大小写敏感性跟随宿主系统：Windows 忽略大小写（"D:\A" 与 "d:\a" 是同一目录，
-- 仅大小写不同应返回 0 以继续深入比较子段）；POSIX 区分大小写，必须在当段即决出先后，
-- 否则 "A/sub" 与 "a/sub" 会被混排并破坏多级书签合并的前序分组。
local isCaseSensitiveFS <const> = package.config:sub(1, 1) ~= "\\"

--- 按自然序比较单个名称段（无数字段最前，数字段精确数值比较，其余忽略大小写比较；
-- 仅在大小写不敏感的 Windows 上对大小写差异返回 0 以便延续至子路径，
-- POSIX 上按精确字节序当场决出次序，保证大小写不同的同名目录绝不混排）
local function compareNaturalName(name1, name2)
    if name1 == name2 then return 0 end
    local v1 <const> = getVersionArray(name1)
    local v2 <const> = getVersionArray(name2)

    if not v1 and v2 then
        return -1
    elseif v1 and not v2 then
        return 1
    elseif v1 and v2 then
        local maxLen <const> = math.max(#v1, #v2)
        for i = 1, maxLen do
            local cmp <const> = compareBigUint(v1[i] or "", v2[i] or "")
            if cmp ~= 0 then return cmp end
        end
    end

    local l1 <const>, l2 <const> = name1:lower(), name2:lower()
    if l1 ~= l2 then
        return l1 < l2 and -1 or 1
    end
    return isCaseSensitiveFS and (name1 < name2 and -1 or 1) or 0
end

--- 逐级自然排序路径；仅在比较文件时剥离末尾文件名的扩展名，保留全部父目录名中的点号。
local function comparePathSegments(path1, path2, stripLeafExtension)
    if path1 == path2 then return 0 end
    local segs1 <const> = getPathSegments(path1)
    local segs2 <const> = getPathSegments(path2)
    local len1 <const>, len2 <const> = #segs1, #segs2
    local minLen <const> = math.min(len1, len2)

    for i = 1, minLen do
        local s1 <const> = (stripLeafExtension and i == len1) and stripExtension(segs1[i]) or segs1[i]
        local s2 <const> = (stripLeafExtension and i == len2) and stripExtension(segs2[i]) or segs2[i]
        local cmp <const> = compareNaturalName(s1, s2)
        if cmp ~= 0 then return cmp end
    end

    if len1 ~= len2 then
        return len1 < len2 and -1 or 1
    end
    return path1 < path2 and -1 or 1
end

--- 比较两个文件路径（末端文件名剥离扩展名，保留父目录完整名称）
function NaturalSort.compareFiles(filePath1, filePath2)
    return comparePathSegments(filePath1, filePath2, true)
end

--- 比较两个目录路径（不剥离末尾段的点号扩展名，避免 Vol.1 / Vol.10 被截断）
function NaturalSort.compareDirectories(dirPath1, dirPath2)
    return comparePathSegments(dirPath1, dirPath2, false)
end

return NaturalSort
