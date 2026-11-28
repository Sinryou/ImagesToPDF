using ImgsToPDF.Localization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ImgsToPDF {
    /// <summary>
    /// 单个 Core 子进程问题中经过规范化折行后的单行日志条目。
    /// 同一进程输出的重复同类错误行会在采集中折叠为一条记录并累加 <see cref="Count"/>。
    /// </summary>
    internal sealed class IssueLineEntry(string normalizedPattern, string sampleText, int count) {

        /// <summary>去除路径等实例差异后的错误模式，用于跨目录归类分组。</summary>
        public string NormalizedPattern { get; } = normalizedPattern;

        /// <summary>首次出现该模式时的原始日志文本（已去掉冗余前缀并限长），用于单条展示。</summary>
        public string SampleText { get; } = sampleText;

        /// <summary>该模式在当前问题（或分组）中累计出现的次数。</summary>
        public int Count { get; } = count;
    }

    /// <summary>
    /// 单次子进程（或批处理前置检查）产出的结构化失败/警告记录。
    /// </summary>
    internal sealed class ProcessIssue {
        public const int MaxDistinctLinesPerIssue = 12;
        private const int MaxRawLineScanLength = 4096;
        private const int MaxStoredLineLength = 400;

        private ProcessIssue(
            string targetPath,
            int exitCode,
            bool isFailure,
            IReadOnlyList<IssueLineEntry> lines,
            int omittedLinePatterns,
            int totalLineCount,
            string groupingKey) {
            TargetPath = targetPath;
            ExitCode = exitCode;
            IsFailure = isFailure;
            Lines = lines;
            OmittedLinePatterns = omittedLinePatterns;
            TotalLineCount = totalLineCount;
            GroupingKey = groupingKey;
        }

        public string TargetPath { get; }

        public int ExitCode { get; }

        public bool IsFailure { get; }

        public IReadOnlyList<IssueLineEntry> Lines { get; }

        /// <summary>单个进程内超出保留上限的其余不同错误模式数。</summary>
        public int OmittedLinePatterns { get; }

        /// <summary>该次 stderr 原始非空总行数。</summary>
        public int TotalLineCount { get; }

        /// <summary>用于跨目录聚合同类问题的规范化签名。</summary>
        public string GroupingKey { get; }

        /// <summary>
        /// 从单次进程执行结果流式解析并折叠重复行，构造结构化问题记录。
        /// 对超长 stderr 只按行扫描并按模式去重，避免在内存中保留或拼接巨型文本。
        /// </summary>
        public static ProcessIssue FromProcessOutput(string targetPath, string? stderr, int exitCode, bool isFailure) {
            string safeTarget = targetPath ?? string.Empty;
            var distinctOrder = new List<string>();
            var patternCounts = new Dictionary<string, (string Sample, int Count)>(StringComparer.Ordinal);
            int totalLines = 0;
            int omittedPatterns = 0;
            string? trailingPattern = null;
            string? trailingSample = null;

            if (!string.IsNullOrWhiteSpace(stderr)) {
                using var reader = new StringReader(stderr);
                string? rawLine;
                while ((rawLine = reader.ReadLine()) != null) {
                    // 先在不截断路径的前提下清理空白和前缀并做路径规范化，
                    // 避免超长路径在闭合引号之前被截断而破坏对后半句异常原因的识别。
                    string cleaned = BatchIssueFormatter.CleanRawLine(rawLine, MaxRawLineScanLength);
                    if (cleaned.Length == 0) {
                        continue;
                    }

                    totalLines++;
                    string normalized = BatchIssueFormatter.NormalizeLine(cleaned, safeTarget, MaxStoredLineLength);
                    string storedSample = BatchIssueFormatter.TruncateText(cleaned, MaxStoredLineLength);

                    if (patternCounts.TryGetValue(normalized, out var existing)) {
                        patternCounts[normalized] = (existing.Sample, existing.Count + 1);
                        continue;
                    }

                    if (distinctOrder.Count < MaxDistinctLinesPerIssue) {
                        distinctOrder.Add(normalized);
                        patternCounts[normalized] = (storedSample, 1);
                    }
                    else {
                        omittedPatterns++;
                        trailingPattern = normalized;
                        trailingSample = storedSample;
                    }
                }
            }

            // 失败但没有任何可解析 stderr 时补齐退出码说明；
            // 若保留行数已满且后续出现末尾行（常见于：前置图片警告较多、真正的致命失败在末尾），
            // 保留最后一条模式覆盖末位，避免根因被前置警告挤出视野。
            if (distinctOrder.Count == 0 && isFailure) {
                string fallback = BatchIssueFormatter.TruncateText(
                    string.Format(Strings.NoErrorOutput, exitCode),
                    MaxStoredLineLength);
                distinctOrder.Add(fallback);
                patternCounts[fallback] = (fallback, 1);
                totalLines = 1;
            }
            else if (isFailure && omittedPatterns > 0 && trailingPattern != null && trailingSample != null) {
                string lastKey = distinctOrder[distinctOrder.Count - 1];
                patternCounts.Remove(lastKey);
                distinctOrder[distinctOrder.Count - 1] = trailingPattern;
                patternCounts[trailingPattern] = (trailingSample, 1);
            }

            var lines = new List<IssueLineEntry>(distinctOrder.Count);
            var keyBuilder = new StringBuilder();
            keyBuilder.Append(isFailure ? $"F:{exitCode}|" : "W:0|");

            for (int i = 0; i < distinctOrder.Count; i++) {
                string pattern = distinctOrder[i];
                var (sample, count) = patternCounts[pattern];
                lines.Add(new IssueLineEntry(pattern, sample, count));
                if (i > 0) {
                    keyBuilder.Append('\n');
                }
                keyBuilder.Append(pattern);
            }

            if (omittedPatterns > 0) {
                keyBuilder.Append("\n...");
            }

            return new ProcessIssue(
                safeTarget,
                exitCode,
                isFailure,
                lines,
                omittedPatterns,
                totalLines,
                keyBuilder.ToString());
        }
    }

    /// <summary>
    /// 按同质原因归类聚合后的问题组，对应弹窗中的一个展示条目。
    /// </summary>
    internal sealed class IssueGroup(
        string groupingKey,
        bool isFailure,
        IReadOnlyList<IssueLineEntry> representativeLines,
        int omittedPatternCount,
        IReadOnlyList<string> targetPaths,
        int itemCount,
        int totalOccurrences) {
        public string GroupingKey { get; } = groupingKey;

        public bool IsFailure { get; } = isFailure;

        public IReadOnlyList<IssueLineEntry> RepresentativeLines { get; } = representativeLines;

        public int OmittedPatternCount { get; } = omittedPatternCount;

        public IReadOnlyList<string> TargetPaths { get; } = targetPaths;

        public int ItemCount { get; } = itemCount;

        public int TotalOccurrences { get; } = totalOccurrences;
    }

    /// <summary>
    /// 将批处理产生的问题列表进行“归类去重 + 摘要截断”，生成适合 MessageBox 展示的有界文本。
    /// </summary>
    internal static class BatchIssueFormatter {
        public const int MaxTotalMessageChars = 1800;
        public const int MaxGroupsPerSection = 6;
        public const int MaxDisplayLinesPerGroup = 4;
        public const int MaxPatternDisplayChars = 240;
        public const int MaxTargetsPerGroup = 3;
        public const int MaxTargetPathCharsSingle = 140;
        public const int MaxTargetPathCharsMulti = 75;

        private const string CoreLogPrefix = "[ImgsToPDFCore]";

        // 匹配单引号、双引号及中文弯引号中包裹的 Windows 盘符路径或 UNC 路径（含可选 file:/// URI 前缀）
        private static readonly Regex QuotedWindowsPathRegex = new(
            @"'(?:file:///)?(?:[A-Za-z]:[\\/]|\\\\)[^']*'|""(?:file:///)?(?:[A-Za-z]:[\\/]|\\\\)[^""]*""|“(?:file:///)?(?:[A-Za-z]:[\\/]|\\\\)[^”]*”",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // 匹配未加引号、但以扩展名结尾后接纯文本描述的路径（如 iTextSharp 的 "file:///E:/.../bad.jpg is not a recognized imageformat."）
        private static readonly Regex UnquotedFileWithTrailingProseRegex = new(
            @"(?<![A-Za-z0-9_])(?:file:///)?(?:[A-Za-z]:[\\/]|\\\\)[^\r\n'""“”:]*\.[A-Za-z0-9]{1,8}(?=\s[^\\/]*$)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // 匹配未加引号的 Windows 盘符路径或 UNC 路径（遇到引号、换行或冒号即止，避免吞掉异常类型后的冒号说明）
        private static readonly Regex UnquotedWindowsPathRegex = new(
            @"(?<![A-Za-z0-9_])(?:file:///)?(?:[A-Za-z]:[\\/]|\\\\)[^\r\n'""“”:]+",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex WhitespaceRegex = new(
            @"\s+",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>
        /// 清理原始 stderr 单行：去首尾空白、折叠制表符/多余空白并剥离冗余的 [ImgsToPDFCore] 前缀。
        /// </summary>
        public static string CleanRawLine(string rawLine, int maxLength = MaxPatternDisplayChars) {
            if (string.IsNullOrWhiteSpace(rawLine)) {
                return string.Empty;
            }

            string text = WhitespaceRegex.Replace(rawLine.Trim(), " ");
            if (text.StartsWith(CoreLogPrefix, StringComparison.Ordinal)) {
                text = text.Substring(CoreLogPrefix.Length).TrimStart();
            }

            return TruncateText(text, maxLength);
        }

        /// <summary>
        /// 将单行错误/警告文本中的具体文件或目录路径替换为统一占位符，便于对跨目录同类问题归类去重。
        /// 诸如 'config.lua' 等无盘符的纯文件名不会被误替换，保留其诊断语义。
        /// </summary>
        public static string NormalizeLine(string cleanedLine, string? targetPath = null, int maxLength = MaxPatternDisplayChars) {
            if (string.IsNullOrEmpty(cleanedLine)) {
                return string.Empty;
            }

            string normalized = QuotedWindowsPathRegex.Replace(cleanedLine, m => {
                char openQuote = m.Value[0];
                char closeQuote = m.Value[m.Value.Length - 1];
                return $"{openQuote}<path>{closeQuote}";
            });

            normalized = UnquotedFileWithTrailingProseRegex.Replace(normalized, "<path>");
            normalized = UnquotedWindowsPathRegex.Replace(normalized, "<path>");

            // 兼容相对目标路径（主要覆盖单元测试或手工传参场景）
            if (!string.IsNullOrWhiteSpace(targetPath) && !Path.IsPathRooted(targetPath) && targetPath!.Length >= 2) {
                normalized = ReplaceRelativeTargetPath(normalized, targetPath);
            }

            return TruncateText(normalized, maxLength);
        }

        private static string ReplaceRelativeTargetPath(string text, string relativeTarget) {
            string escaped = Regex.Escape(relativeTarget)
                .Replace(@"\\", @"[\\/]")
                .Replace(@"/", @"[\\/]");

            // 仅在引号或分隔边界内替换相对路径及可能的子路径，防止误伤普通英文单词
            var quotedPattern = new Regex(
                $@"(['""“]){escaped}(?:[\\/][^'""”\r\n]*)?(['""”])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            string result = quotedPattern.Replace(text, "$1<path>$2");

            var trailingPattern = new Regex(
                $@"(?<=:\s){escaped}(?:[\\/][^\r\n'""“”:]+)?$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return trailingPattern.Replace(result, "<path>");
        }

        /// <summary>
        /// 将过长的路径做中间省略（保留盘符/根部与末尾最有区分度的文件夹或文件名）。
        /// </summary>
        public static string CompactPath(string path, int maxLength) {
            if (string.IsNullOrEmpty(path) || maxLength <= 0 || path.Length <= maxLength) {
                return path ?? string.Empty;
            }
            if (maxLength <= 8) {
                return path.Substring(0, maxLength);
            }

            const string ellipsis = "...";
            int available = maxLength - ellipsis.Length;
            int prefixLen = Math.Min(24, available / 3);
            int slashNearPrefix = path.LastIndexOfAny(['\\', '/'], Math.Min(prefixLen + 4, path.Length - 1));
            if (slashNearPrefix >= 3 && slashNearPrefix <= available / 2) {
                prefixLen = slashNearPrefix + 1;
            }

            int suffixLen = available - prefixLen;
            if (suffixLen <= 0) {
                return path.Substring(0, available) + ellipsis;
            }

            return path.Substring(0, prefixLen) + ellipsis + path.Substring(path.Length - suffixLen);
        }

        public static string TruncateText(string text, int maxLength) {
            if (string.IsNullOrEmpty(text) || maxLength <= 0 || text.Length <= maxLength) {
                return text ?? string.Empty;
            }
            if (maxLength <= 3) {
                return text.Substring(0, maxLength);
            }
            return text.Substring(0, maxLength - 3) + "...";
        }

        /// <summary>
        /// 按规范化错误签名对问题归类聚合，并按受影响条目数降序、首目标自然序排序。
        /// </summary>
        public static List<IssueGroup> GroupIssues(IReadOnlyList<ProcessIssue> issues) {
            if (issues == null || issues.Count == 0) {
                return [];
            }

            var buckets = new Dictionary<string, List<ProcessIssue>>(StringComparer.Ordinal);
            foreach (var issue in issues) {
                if (!buckets.TryGetValue(issue.GroupingKey, out var list)) {
                    list = [];
                    buckets[issue.GroupingKey] = list;
                }
                list.Add(issue);
            }

            var groups = new List<IssueGroup>(buckets.Count);
            foreach (var bucket in buckets.Values) {
                groups.Add(MergeBucket(bucket));
            }

            groups.Sort((a, b) => {
                int byItems = b.ItemCount.CompareTo(a.ItemCount);
                if (byItems != 0) return byItems;

                int byOccurrences = b.TotalOccurrences.CompareTo(a.TotalOccurrences);
                if (byOccurrences != 0) return byOccurrences;

                string pathA = a.TargetPaths.Count > 0 ? a.TargetPaths[0] : string.Empty;
                string pathB = b.TargetPaths.Count > 0 ? b.TargetPaths[0] : string.Empty;
                return FolderScanner.NaturalPathComparer.Instance.Compare(pathA, pathB);
            });

            return groups;
        }

        private static IssueGroup MergeBucket(List<ProcessIssue> bucket) {
            var first = bucket[0];
            var lineOrder = new List<string>();
            var lineSamples = new Dictionary<string, string>(StringComparer.Ordinal);
            var lineCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var uniqueTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var orderedTargets = new List<string>();

            int maxOmittedPatterns = 0;
            int totalOccurrences = 0;

            foreach (var issue in bucket) {
                totalOccurrences += issue.TotalLineCount;
                if (issue.OmittedLinePatterns > maxOmittedPatterns) {
                    maxOmittedPatterns = issue.OmittedLinePatterns;
                }

                if (!string.IsNullOrEmpty(issue.TargetPath) && uniqueTargets.Add(issue.TargetPath)) {
                    orderedTargets.Add(issue.TargetPath);
                }

                foreach (var line in issue.Lines) {
                    if (lineCounts.TryGetValue(line.NormalizedPattern, out int count)) {
                        lineCounts[line.NormalizedPattern] = count + line.Count;
                    }
                    else {
                        lineOrder.Add(line.NormalizedPattern);
                        lineSamples[line.NormalizedPattern] = line.SampleText;
                        lineCounts[line.NormalizedPattern] = line.Count;
                    }
                }
            }

            orderedTargets.Sort(FolderScanner.NaturalPathComparer.Instance);

            var mergedLines = new List<IssueLineEntry>(lineOrder.Count);
            foreach (var pattern in lineOrder) {
                mergedLines.Add(new IssueLineEntry(pattern, lineSamples[pattern], lineCounts[pattern]));
            }

            return new IssueGroup(
                first.GroupingKey,
                first.IsFailure,
                mergedLines,
                maxOmittedPatterns,
                orderedTargets,
                bucket.Count,
                totalOccurrences);
        }

        /// <summary>
        /// 统一格式化失败与警告列表为严格有界的弹窗正文。
        /// 同时存在失败与警告时会在同一弹窗中分节展示（不会像原先那样静默丢弃警告）。
        /// </summary>
        public static string FormatReport(IReadOnlyList<ProcessIssue> failures, IReadOnlyList<ProcessIssue> warnings) {
            var failureList = failures ?? [];
            var warningList = warnings ?? [];
            if (failureList.Count == 0 && warningList.Count == 0) {
                return string.Empty;
            }

            var failureGroups = GroupIssues(failureList);
            var warningGroups = GroupIssues(warningList);

            var sb = new StringBuilder();
            bool hasBoth = failureGroups.Count > 0 && warningGroups.Count > 0;

            if (failureGroups.Count > 0) {
                string warningFallbackFooter = hasBoth
                    ? Environment.NewLine + Environment.NewLine +
                      string.Format(Strings.BatchWarningsSummaryFooter, warningList.Count, warningGroups.Count)
                    : string.Empty;

                // 既有失败又有警告时，优先保证错误区充分展开，仅按单行警告底注扣减预算；
                // 若错误写完后剩余空间 >= 220 则继续展开警告详情，否则直接落入警告底注分支。
                int failureBudget = hasBoth
                    ? MaxTotalMessageChars - warningFallbackFooter.Length
                    : MaxTotalMessageChars;

                bool showHeader = hasBoth || failureList.Count > 1;
                string? header = showHeader
                    ? string.Format(Strings.BatchErrorsHeader, failureList.Count, failureGroups.Count)
                    : null;

                AppendSection(sb, header, failureGroups, failureBudget);
            }

            if (warningGroups.Count > 0) {
                if (sb.Length > 0) {
                    sb.Append(Environment.NewLine).Append(Environment.NewLine);
                }

                int remainingBudget = MaxTotalMessageChars - sb.Length;
                string fallbackFooter = string.Format(Strings.BatchWarningsSummaryFooter, warningList.Count, warningGroups.Count);

                if (hasBoth && remainingBudget < 220) {
                    if (remainingBudget >= fallbackFooter.Length) {
                        sb.Append(fallbackFooter);
                    }
                    else {
                        int maxPrefix = Math.Max(0, MaxTotalMessageChars - fallbackFooter.Length - Environment.NewLine.Length * 2);
                        string prefix = TruncateText(sb.ToString().TrimEnd(), maxPrefix);
                        return prefix.Length > 0
                            ? prefix + Environment.NewLine + Environment.NewLine + fallbackFooter
                            : TruncateText(fallbackFooter, MaxTotalMessageChars);
                    }
                }
                else {
                    bool showHeader = hasBoth || warningList.Count > 1;
                    string? header = showHeader
                        ? string.Format(Strings.BatchWarningsHeader, warningList.Count, warningGroups.Count)
                        : null;

                    AppendSection(sb, header, warningGroups, remainingBudget);
                }
            }

            return TruncateText(sb.ToString(), MaxTotalMessageChars);
        }

        private static void AppendSection(StringBuilder sb, string? header, List<IssueGroup> groups, int sectionBudget) {
            int startLength = sb.Length;
            int maxEnd = startLength + Math.Max(120, sectionBudget);

            if (!string.IsNullOrEmpty(header)) {
                sb.Append(header).Append(Environment.NewLine);
            }

            // 先估算尾部省略提示可能占用的空间，确保加上 footer 后也不会超出 sectionBudget
            string maxPossibleFooter = Environment.NewLine + Environment.NewLine +
                string.Format(Strings.BatchOmittedGroupsFooter, groups.Count, groups.Sum(g => g.ItemCount));
            int footerReserve = groups.Count > 1 ? Math.Max(64, maxPossibleFooter.Length) : 0;
            int displayed = 0;

            for (int i = 0; i < groups.Count; i++) {
                if (displayed >= MaxGroupsPerSection) {
                    break;
                }

                string block = FormatGroupBlock(i + 1, groups[i]);
                bool hasMoreAfter = i < groups.Count - 1;
                int reserve = hasMoreAfter ? footerReserve : 0;

                if (displayed == 0) {
                    if (sb.Length + block.Length + reserve > maxEnd) {
                        int allow = Math.Max(60, maxEnd - sb.Length - reserve);
                        sb.Append(TruncateText(block, allow));
                        displayed = 1;
                        break;
                    }
                    sb.Append(block);
                    displayed = 1;
                    continue;
                }

                string separator = Environment.NewLine + Environment.NewLine;
                if (sb.Length + separator.Length + block.Length + reserve > maxEnd) {
                    break;
                }

                sb.Append(separator).Append(block);
                displayed++;
            }

            if (displayed < groups.Count) {
                int omittedGroups = groups.Count - displayed;
                int omittedItems = 0;
                for (int i = displayed; i < groups.Count; i++) {
                    omittedItems += groups[i].ItemCount;
                }
                string footer = string.Format(Strings.BatchOmittedGroupsFooter, omittedGroups, omittedItems);
                sb.Append(Environment.NewLine).Append(Environment.NewLine).Append(footer);
            }
        }

        private static string FormatGroupBlock(int index, IssueGroup group) {
            var sb = new StringBuilder();
            bool preferConcreteLine = group.ItemCount == 1;

            // 构建第一行头："[1] (30 项) <首行原因>" 或 "[1] <首行原因>"
            sb.Append('[').Append(index).Append("] ");
            if (group.ItemCount > 1) {
                sb.Append(string.Format(Strings.BatchGroupItemCount, group.ItemCount)).Append(' ');
            }

            var linesToShow = SelectDisplayLines(group, out int omittedLines);
            if (linesToShow.Count > 0) {
                sb.Append(FormatEntryLine(linesToShow[0], preferConcreteLine, group.ItemCount));
                for (int i = 1; i < linesToShow.Count; i++) {
                    if (omittedLines > 0 && group.IsFailure && i == linesToShow.Count - 1) {
                        sb.Append(Environment.NewLine).Append("    ")
                            .Append(string.Format(Strings.BatchOmittedLinesSuffix, omittedLines));
                    }
                    sb.Append(Environment.NewLine).Append("    ")
                        .Append(FormatEntryLine(linesToShow[i], preferConcreteLine, group.ItemCount));
                }

                if (omittedLines > 0 && !group.IsFailure) {
                    sb.Append(Environment.NewLine).Append("    ")
                        .Append(string.Format(Strings.BatchOmittedLinesSuffix, omittedLines));
                }
                else if (omittedLines > 0 && group.IsFailure && linesToShow.Count == 1) {
                    sb.Append(Environment.NewLine).Append("    ")
                        .Append(string.Format(Strings.BatchOmittedLinesSuffix, omittedLines));
                }
            }

            if (group.TargetPaths.Count == 1) {
                string target = CompactPath(group.TargetPaths[0], MaxTargetPathCharsSingle);
                sb.Append(Environment.NewLine).Append("    ")
                    .Append(string.Format(Strings.BatchTargetLine, target));
            }
            else if (group.TargetPaths.Count > 1) {
                int sampleCount = Math.Min(MaxTargetsPerGroup, group.TargetPaths.Count);
                var samples = new string[sampleCount];
                for (int i = 0; i < sampleCount; i++) {
                    samples[i] = CompactPath(group.TargetPaths[i], MaxTargetPathCharsMulti);
                }

                string joined = string.Join("; ", samples);
                if (group.TargetPaths.Count > sampleCount) {
                    int remaining = group.TargetPaths.Count - sampleCount;
                    joined += string.Format(Strings.BatchMoreTargetsSuffix, remaining, group.TargetPaths.Count);
                }

                sb.Append(Environment.NewLine).Append("    ")
                    .Append(string.Format(Strings.BatchTargetsLine, joined));
            }

            return sb.ToString();
        }

        private static List<IssueLineEntry> SelectDisplayLines(IssueGroup group, out int omittedCount) {
            var all = group.RepresentativeLines;
            if (all.Count <= MaxDisplayLinesPerGroup) {
                omittedCount = group.OmittedPatternCount;
                return [.. all];
            }

            omittedCount = (all.Count - MaxDisplayLinesPerGroup) + group.OmittedPatternCount;
            var selected = new List<IssueLineEntry>(MaxDisplayLinesPerGroup);

            if (group.IsFailure && MaxDisplayLinesPerGroup >= 2) {
                // 失败组保留前面若干行 + 最后一行，保证末尾致命原因始终可见
                int headCount = MaxDisplayLinesPerGroup - 1;
                for (int i = 0; i < headCount; i++) {
                    selected.Add(all[i]);
                }
                selected.Add(all[all.Count - 1]);
            }
            else {
                for (int i = 0; i < MaxDisplayLinesPerGroup; i++) {
                    selected.Add(all[i]);
                }
            }

            return selected;
        }

        private static string FormatEntryLine(IssueLineEntry entry, bool preferConcreteWhenSingleOccurrence, int groupItemCount) {
            string body = (preferConcreteWhenSingleOccurrence && entry.Count == 1)
                ? entry.SampleText
                : entry.NormalizedPattern;

            body = TruncateText(body, MaxPatternDisplayChars);
            if (entry.Count > groupItemCount) {
                body = $"{body} {string.Format(Strings.BatchRepeatedCount, entry.Count)}";
            }
            return body;
        }
    }
}
