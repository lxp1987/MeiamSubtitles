#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MeiamSub.Shared
{
    /// <summary>
    /// 从视频文件名中提取的结构化特征
    /// </summary>
    public sealed class ParsedMediaInfo
    {
        public string RawFileName { get; set; } = string.Empty;
        public string CleanedTitle { get; set; } = string.Empty;
        public string Studio { get; set; } = string.Empty;
        public string StudioSpaced { get; set; } = string.Empty;
        /// <summary>标准化两位年份日期，例如 23.05.12</summary>
        public string ReleaseDateShort { get; set; } = string.Empty;
        /// <summary>标准化四位年份日期，例如 2023.05.12</summary>
        public string ReleaseDateFull { get; set; } = string.Empty;
        /// <summary>紧凑日期，例如 230512</summary>
        public string ReleaseDateCompact { get; set; } = string.Empty;
        /// <summary>演员名与场景标题核心词</summary>
        public List<string> CoreTokens { get; set; } = new List<string>();
        /// <summary>是否判定为欧美 Scene/P2P 风格命名</summary>
        public bool IsWesternPattern { get; set; }
    }

    /// <summary>
    /// 单次多级查询任务定义
    /// </summary>
    public sealed class ThunderQuerySpec
    {
        public string Keyword { get; set; } = string.Empty;
        public int Tier { get; set; }
        public bool IncludeCid { get; set; }
    }

    /// <summary>
    /// 与具体插件 DTO 解耦的迅雷字幕候选适配器
    /// </summary>
    public sealed class ThunderCandidateView<T>
    {
        public T RawItem { get; }
        public string Cid { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Ext { get; set; } = string.Empty;
        public long DurationMs { get; set; }
        public string LanguagesText { get; set; } = string.Empty;
        public double NativeScore { get; set; }
        public int MatchedTier { get; set; }

        public ThunderCandidateView(T rawItem)
        {
            RawItem = rawItem;
        }
    }

    /// <summary>
    /// 经过时长与特征重排后的结果
    /// </summary>
    public sealed class RankedSubtitleResult<T>
    {
        public T RawItem { get; }
        public double FinalScore { get; set; }
        public bool IsCidMatch { get; set; }
        public bool IsHighConfidence { get; set; }
        public double? DurationDiffSeconds { get; set; }
        public string SummaryNote { get; set; } = string.Empty;

        public RankedSubtitleResult(T rawItem)
        {
            RawItem = rawItem;
        }
    }

    public static class WesternSubtitleMatcher
    {
        // 方括号/圆括号内的站点广告或发布标签，例如 [site.com]、(1080p)、【中字】
        private static readonly Regex BracketNoiseRegex = new Regex(
            @"[\[\(【][^\]\)】]{1,40}[\]\)】]",
            RegexOptions.Compiled);

        // 日系番号或常规剧集季集标识（命中则不按欧美 Scene 规则强拆）
        private static readonly Regex NonWesternPatternRegex = new Regex(
            @"(?:\bS\d{1,2}E\d{1,3}\b|^[A-Za-z]{2,6}-\d{2,5}\b|[\u4e00-\u9fff]{3,})",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // 欧美发布日期：支持 23.05.12 / 23-05-12 / 2023.05.12 / 2023-05-12
        private static readonly Regex ReleaseDateRegex = new Regex(
            @"(?<![0-9])(?<year>(?:19|20)?\d{2})[.\-_](?<month>0[1-9]|1[0-2])[.\-_](?<day>0[1-9]|[12]\d|3[01])(?![0-9])",
            RegexOptions.Compiled);

        // 紧贴结尾的 Scene 压制组后缀，例如 -KTR / -WRB / -GUSH / -PR0NSTAR
        private static readonly Regex ReleaseGroupSuffixRegex = new Regex(
            @"-(?:[A-Za-z0-9]{2,14})$",
            RegexOptions.Compiled);

        // 画质、编码、容器、VR 及常见成人发布干扰词
        private static readonly Regex TechnicalNoiseRegex = new Regex(
            @"(?<![A-Za-z0-9])(?:xxx|2160p|1080p|720p|540p|480p|360p|4k|8k|uhd|fhd|hd|sd|mp4|mkv|avi|wmv|mov|flv|webm|" +
            @"x264|x265|h264|h265|hevc|avc|vp9|av1|aac|ac3|dts|webrip|web-dl|webdl|web|dvdrip|bdrip|bluray|remux|hdrip|" +
            @"60fps|30fps|uncensored|subbed|vr|180x180|3dh|sbs|lr|tb|oculus|gearvr|full|complete|splits?|scenes?|rq|ktr|wrb|gush|nby|vsex)(?![A-Za-z0-9])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // 中文水印干扰词
        private static readonly Regex CjkNoiseRegex = new Regex(
            @"(?:中文字幕|中英双字|中英字幕|双语字幕|中字|无码|有码|高清|未删减|流出|破解)",
            RegexOptions.Compiled);

        // 驼峰拆分（如 BlackedRaw -> Blacked Raw，NaughtyAmerica -> Naughty America）
        private static readonly Regex CamelCaseSplitRegex = new Regex(
            @"(?<=[a-z])(?=[A-Z])",
            RegexOptions.Compiled);

        private static readonly HashSet<string> StopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the", "and", "for", "with", "from", "into", "that", "this", "your", "her", "his",
            "she", "him", "you", "are", "was", "not", "but", "all", "new", "hot", "big", "part", "vol"
        };

        /// <summary>
        /// 1. 清洗文件名并提取欧美 Scene 特征（厂牌、发布日期、演员/标题词）
        /// </summary>
        public static ParsedMediaInfo ParseFilename(string fileNameOrPath)
        {
            var rawName = Path.GetFileName(fileNameOrPath ?? string.Empty);
            var stem = Path.GetFileNameWithoutExtension(rawName);
            var info = new ParsedMediaInfo { RawFileName = rawName };

            if (string.IsNullOrWhiteSpace(stem))
            {
                return info;
            }

            // 先剥离方括号广告与尾部压制组
            var working = BracketNoiseRegex.Replace(stem, " ");
            working = CjkNoiseRegex.Replace(working, " ");
            working = ReleaseGroupSuffixRegex.Replace(working, string.Empty);

            // 检测是否明显属于日系番号、美剧季集或纯中文片名
            var isNonWestern = NonWesternPatternRegex.IsMatch(working);

            // 提取日期特征
            var dateMatch = ReleaseDateRegex.Match(working);
            string beforeDate = string.Empty;
            string afterDate = working;

            if (dateMatch.Success)
            {
                var y = dateMatch.Groups["year"].Value;
                var m = dateMatch.Groups["month"].Value;
                var d = dateMatch.Groups["day"].Value;

                var shortYear = y.Length == 4 ? y.Substring(2, 2) : y;
                var fullYear = y.Length == 2 ? (int.Parse(y, CultureInfo.InvariantCulture) >= 70 ? "19" + y : "20" + y) : y;

                info.ReleaseDateShort = $"{shortYear}.{m}.{d}";
                info.ReleaseDateFull = $"{fullYear}.{m}.{d}";
                info.ReleaseDateCompact = $"{shortYear}{m}{d}";

                beforeDate = working.Substring(0, dateMatch.Index).Trim(' ', '.', '_', '-');
                afterDate = working.Substring(dateMatch.Index + dateMatch.Length).Trim(' ', '.', '_', '-');
            }

            // 识别厂牌：日期前段几乎都是厂牌名（如 Blacked / BrazzersExxtra / NaughtyAmerica）
            if (!isNonWestern && !string.IsNullOrWhiteSpace(beforeDate))
            {
                var cleanedStudio = NormalizeSeparators(TechnicalNoiseRegex.Replace(beforeDate, " "));
                if (!string.IsNullOrWhiteSpace(cleanedStudio) && cleanedStudio.Length <= 40)
                {
                    info.Studio = cleanedStudio;
                    info.StudioSpaced = CamelCaseSplitRegex.Replace(cleanedStudio, " ");
                }
            }

            // 清洗剩余文本，提取核心词（演员名 + 标题词）
            var bodyWithoutNoise = TechnicalNoiseRegex.Replace(dateMatch.Success ? afterDate : working, " ");
            var normalizedBody = NormalizeSeparators(bodyWithoutNoise);
            var tokens = TokenizeMeaningfulWords(normalizedBody);

            // 若无日期但属于纯英文多词结构（如 "Vixen Mia Malkova The Invitation"），将首词作为候选厂牌
            if (!isNonWestern && string.IsNullOrEmpty(info.Studio) && tokens.Count >= 3)
            {
                var hasAsciiWords = tokens.All(t => t.All(ch => ch < 128));
                if (hasAsciiWords)
                {
                    info.Studio = tokens[0];
                    info.StudioSpaced = CamelCaseSplitRegex.Replace(tokens[0], " ");
                    info.CoreTokens = tokens.Skip(1).ToList();
                }
                else
                {
                    info.CoreTokens = tokens;
                }
            }
            else
            {
                info.CoreTokens = tokens;
            }

            // 汇总清洗后的完整标题
            var titleParts = new List<string>();
            if (!string.IsNullOrEmpty(info.Studio)) titleParts.Add(info.Studio);
            if (!string.IsNullOrEmpty(info.ReleaseDateShort)) titleParts.Add(info.ReleaseDateShort);
            if (info.CoreTokens.Count > 0) titleParts.Add(string.Join(" ", info.CoreTokens));

            info.CleanedTitle = string.Join(" ", titleParts).Trim();
            if (string.IsNullOrEmpty(info.CleanedTitle))
            {
                info.CleanedTitle = NormalizeSeparators(TechnicalNoiseRegex.Replace(working, " "));
            }

            // 判定是否启用欧美多级匹配策略
            info.IsWesternPattern = !isNonWestern &&
                (!string.IsNullOrEmpty(info.ReleaseDateShort) ||
                 Regex.IsMatch(stem, @"\bxxx\b", RegexOptions.IgnoreCase) ||
                 (!string.IsNullOrEmpty(info.Studio) && info.CoreTokens.Count >= 2));

            return info;
        }

        /// <summary>
        /// 2. 生成由精准到宽泛的多级查询词（最多 4 级，自动去重）
        /// </summary>
        public static List<ThunderQuerySpec> BuildMultiLevelQueries(ParsedMediaInfo info, int maxQueries = 4)
        {
            var queries = new List<ThunderQuerySpec>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAdd(string keyword, int tier, bool includeCid = false)
            {
                var k = Regex.Replace(keyword ?? string.Empty, @"\s+", " ").Trim();
                if (k.Length < 3 || !seen.Add(k))
                {
                    return;
                }
                queries.Add(new ThunderQuerySpec
                {
                    Keyword = k,
                    Tier = tier,
                    IncludeCid = includeCid
                });
            }

            if (info.IsWesternPattern)
            {
                var hasStudio = !string.IsNullOrEmpty(info.Studio);
                var hasDate = !string.IsNullOrEmpty(info.ReleaseDateShort);

                // Tier 1（最精准）：厂牌.YY.MM.DD（Scene 原版命名命中率最高）+ CID
                if (hasStudio && hasDate)
                {
                    var compactStudio = info.Studio.Replace(" ", ".");
                    TryAdd($"{compactStudio}.{info.ReleaseDateShort}", tier: 1, includeCid: true);
                }

                // Tier 2：厂牌 + 日期 + 前两个核心词（通常是主演员名），兼顾带空格收录的条目
                if (hasStudio && hasDate && info.CoreTokens.Count >= 1)
                {
                    var actorHint = string.Join(" ", info.CoreTokens.Take(2));
                    TryAdd($"{info.Studio} {info.ReleaseDateShort} {actorHint}", tier: 2, includeCid: queries.Count == 0);
                }

                // Tier 3：厂牌 + 演员名（无日期，应对字幕上传者删掉日期或用四位年份的情况）
                if (hasStudio && info.CoreTokens.Count >= 1)
                {
                    var actorHint = string.Join(" ", info.CoreTokens.Take(3));
                    TryAdd($"{info.Studio} {actorHint}", tier: 3, includeCid: queries.Count == 0);

                    // 如果厂牌是驼峰连写（如 BlackedRaw），额外尝试空格形式（Blacked Raw）
                    if (!string.Equals(info.Studio, info.StudioSpaced, StringComparison.OrdinalIgnoreCase))
                    {
                        TryAdd(hasDate
                            ? $"{info.StudioSpaced} {info.ReleaseDateShort}"
                            : $"{info.StudioSpaced} {actorHint}", tier: 3);
                    }
                }

                // Tier 4：清洗后的完整标题兜底
                if (!string.IsNullOrEmpty(info.CleanedTitle))
                {
                    TryAdd(info.CleanedTitle, tier: 4, includeCid: queries.Count == 0);
                }
            }
            else
            {
                // 非欧美片（普通电影/美剧/日系番号）：保持原有高精度逻辑
                if (!string.IsNullOrEmpty(info.RawFileName))
                {
                    TryAdd(info.RawFileName, tier: 1, includeCid: true);
                }
                if (!string.IsNullOrEmpty(info.CleanedTitle))
                {
                    TryAdd(info.CleanedTitle, tier: 2, includeCid: false);
                }
            }

            return queries.Take(maxQueries).ToList();
        }

        /// <summary>
        /// 3. 执行多级查询并合并去重（支持高置信度早停，减少无效网络请求）
        /// </summary>
        public static async Task<List<RankedSubtitleResult<T>>> SearchAndRankAsync<T>(
            ParsedMediaInfo parsedInfo,
            string? localVideoCid,
            long? videoRuntimeTicks,
            bool isAutomatedSearch,
            Func<ThunderQuerySpec, CancellationToken, Task<IReadOnlyList<ThunderCandidateView<T>>>> queryExecutor,
            CancellationToken cancellationToken)
        {
            var queries = BuildMultiLevelQueries(parsedInfo);
            var mergedByUrl = new Dictionary<string, ThunderCandidateView<T>>(StringComparer.OrdinalIgnoreCase);
            long? videoDurationMs = (videoRuntimeTicks.HasValue && videoRuntimeTicks.Value > 0)
                ? videoRuntimeTicks.Value / TimeSpan.TicksPerMillisecond
                : (long?)null;

            // 先执行前 2 级（并发），若已命中高置信度结果则直接早停，不再发后续请求
            var firstWave = queries.Take(2).ToList();
            var secondWave = queries.Skip(2).ToList();

            await ExecuteWaveAsync(firstWave, mergedByUrl, queryExecutor, cancellationToken).ConfigureAwait(false);

            var currentRanked = RankCandidates(
                mergedByUrl.Values, parsedInfo, localVideoCid, videoDurationMs, isAutomatedSearch);

            var hasStrongHit = currentRanked.Any(r => r.IsCidMatch || r.IsHighConfidence);
            if (!hasStrongHit && secondWave.Count > 0)
            {
                await ExecuteWaveAsync(secondWave, mergedByUrl, queryExecutor, cancellationToken).ConfigureAwait(false);
                currentRanked = RankCandidates(
                    mergedByUrl.Values, parsedInfo, localVideoCid, videoDurationMs, isAutomatedSearch);
            }

            return currentRanked;
        }

        private static async Task ExecuteWaveAsync<T>(
            IReadOnlyList<ThunderQuerySpec> wave,
            Dictionary<string, ThunderCandidateView<T>> mergedByUrl,
            Func<ThunderQuerySpec, CancellationToken, Task<IReadOnlyList<ThunderCandidateView<T>>>> queryExecutor,
            CancellationToken cancellationToken)
        {
            if (wave.Count == 0) return;

            var tasks = wave.Select(async spec =>
            {
                try
                {
                    var items = await queryExecutor(spec, cancellationToken).ConfigureAwait(false);
                    return (Spec: spec, Items: items);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // 单级查询网络抖动不影响其余级别结果
                    return (Spec: spec, Items: (IReadOnlyList<ThunderCandidateView<T>>)Array.Empty<ThunderCandidateView<T>>());
                }
            }).ToArray();

            var waveResults = await Task.WhenAll(tasks).ConfigureAwait(false);
            foreach (var (spec, items) in waveResults)
            {
                foreach (var item in items)
                {
                    if (string.IsNullOrWhiteSpace(item.Url)) continue;
                    item.MatchedTier = spec.Tier;
                    if (!mergedByUrl.TryGetValue(item.Url, out var existing) || item.MatchedTier < existing.MatchedTier)
                    {
                        mergedByUrl[item.Url] = item;
                    }
                }
            }
        }

        /// <summary>
        /// 4. 综合加权评分与重排：CID 精确哈希 + 视频时长比对 + 厂牌/日期/演员命中率
        /// </summary>
        public static List<RankedSubtitleResult<T>> RankCandidates<T>(
            IEnumerable<ThunderCandidateView<T>> candidates,
            ParsedMediaInfo parsedInfo,
            string? localVideoCid,
            long? videoDurationMs,
            bool isAutomatedSearch)
        {
            var ranked = new List<RankedSubtitleResult<T>>();

            foreach (var item in candidates)
            {
                double score = 0;
                var reasons = new List<string>();
                var subNameRaw = item.Name ?? string.Empty;
                var subNameNormalized = NormalizeForCompare(subNameRaw);

                // (1) CID 哈希精确命中
                var isCidMatch = !string.IsNullOrEmpty(localVideoCid) &&
                                 !string.IsNullOrEmpty(item.Cid) &&
                                 string.Equals(localVideoCid, item.Cid, StringComparison.OrdinalIgnoreCase);
                if (isCidMatch)
                {
                    score += 100;
                    reasons.Add("CID精确匹配");
                }

                // (2) 视频时长比对加权（解决同厂牌/同演员串字幕的核心维度）
                double? durationDiffSec = null;
                bool durationHardConflict = false;
                if (videoDurationMs.HasValue && videoDurationMs.Value > 0 && item.DurationMs > 0)
                {
                    var signedDiffSec = (item.DurationMs - videoDurationMs.Value) / 1000.0;
                    var absDiffSec = Math.Abs(signedDiffSec);
                    durationDiffSec = absDiffSec;

                    var ratio = (double)item.DurationMs / videoDurationMs.Value;

                    if (absDiffSec <= 5)
                    {
                        score += 45;
                        reasons.Add($"时长极准({signedDiffSec:+0;-0;0}s)");
                    }
                    else if (absDiffSec <= 15)
                    {
                        score += 35;
                        reasons.Add($"时长吻合({signedDiffSec:+0;-0;0}s)");
                    }
                    else if (absDiffSec <= 35)
                    {
                        score += 18;
                        reasons.Add($"时长接近({signedDiffSec:+0;-0;0}s)");
                    }
                    else if (absDiffSec <= 75)
                    {
                        score += 4;
                        reasons.Add($"时长偏差({signedDiffSec:+0;-0;0}s)");
                    }
                    else if (signedDiffSec > 75)
                    {
                        // 字幕时长明显大于视频本身，极大概率不是同一版本或不同影片
                        score -= signedDiffSec > 180 ? 60 : 35;
                        durationHardConflict = signedDiffSec > 180;
                        reasons.Add($"字幕超长(+{signedDiffSec:0}s)");
                    }
                    else
                    {
                        // 字幕时长短于视频：若不足 25% 通常是 2~5 分钟预览片段；若在 70%~95% 可能是末尾无对白导致
                        if (ratio < 0.25)
                        {
                            score -= 55;
                            durationHardConflict = true;
                            reasons.Add($"疑似片段({signedDiffSec:0}s)");
                        }
                        else if (ratio < 0.70)
                        {
                            score -= 30;
                            reasons.Add($"时长偏短({signedDiffSec:0}s)");
                        }
                        else
                        {
                            score -= 8;
                            reasons.Add($"末尾略短({signedDiffSec:0}s)");
                        }
                    }
                }

                // (3) 厂牌匹配加权
                bool studioMatched = false;
                if (!string.IsNullOrEmpty(parsedInfo.Studio))
                {
                    var studioCompact = NormalizeForCompare(parsedInfo.Studio);
                    var studioSpaced = NormalizeForCompare(parsedInfo.StudioSpaced);
                    studioMatched =
                        (!string.IsNullOrEmpty(studioCompact) && subNameNormalized.Contains(studioCompact, StringComparison.Ordinal)) ||
                        (!string.IsNullOrEmpty(studioSpaced) && subNameNormalized.Contains(studioSpaced, StringComparison.Ordinal));

                    if (studioMatched)
                    {
                        score += 20;
                        reasons.Add("厂牌命中");
                    }
                    else if (parsedInfo.IsWesternPattern)
                    {
                        score -= 15;
                    }
                }

                // (4) 发布日期核对（命中重奖，日期冲突重罚）
                bool dateMatched = false;
                bool dateConflicted = false;
                if (!string.IsNullOrEmpty(parsedInfo.ReleaseDateShort))
                {
                    var subDateMatch = ReleaseDateRegex.Match(subNameRaw);
                    if (subNameRaw.IndexOf(parsedInfo.ReleaseDateShort, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        subNameRaw.IndexOf(parsedInfo.ReleaseDateFull, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        subNameNormalized.Contains(parsedInfo.ReleaseDateCompact, StringComparison.Ordinal))
                    {
                        dateMatched = true;
                        score += 35;
                        reasons.Add("日期命中");
                    }
                    else if (subDateMatch.Success)
                    {
                        // 字幕名中明确包含另一个不同日期 -> 极大概率是同厂牌的其他作品
                        var sy = subDateMatch.Groups["year"].Value;
                        var sm = subDateMatch.Groups["month"].Value;
                        var sd = subDateMatch.Groups["day"].Value;
                        var subShortDate = $"{(sy.Length == 4 ? sy.Substring(2, 2) : sy)}.{sm}.{sd}";
                        if (!string.Equals(subShortDate, parsedInfo.ReleaseDateShort, StringComparison.Ordinal))
                        {
                            dateConflicted = true;
                            score -= 45;
                            reasons.Add($"日期冲突({subShortDate})");
                        }
                    }
                }

                // (5) 演员与标题核心词重合度（最高 +30 分）
                if (parsedInfo.CoreTokens.Count > 0)
                {
                    int hitCount = 0;
                    foreach (var token in parsedInfo.CoreTokens)
                    {
                        if (subNameNormalized.Contains(token.ToLowerInvariant(), StringComparison.Ordinal))
                        {
                            hitCount++;
                        }
                    }

                    if (hitCount > 0)
                    {
                        double hitRatio = (double)hitCount / parsedInfo.CoreTokens.Count;
                        double tokenScore = Math.Min(30.0, hitRatio * 24.0 + Math.Min(hitCount, 3) * 2.0);
                        score += tokenScore;
                        reasons.Add($"词命中{hitCount}/{parsedInfo.CoreTokens.Count}");
                    }
                }

                // (6) 语言、格式与迅雷原生评分微调
                if (IsChineseHint(item.LanguagesText) || IsChineseHint(subNameRaw))
                {
                    score += 10;
                }

                var extLower = (item.Ext ?? string.Empty).TrimStart('.').ToLowerInvariant();
                if (extLower == "ass" || extLower == "srt")
                {
                    score += 2;
                }

                if (item.NativeScore > 0)
                {
                    score += Math.Min(5.0, item.NativeScore * 0.5);
                }

                // 查询层级轻微倾斜（Tier 1 优先）
                if (item.MatchedTier == 1) score += 3;

                // 自动下载模式：过滤掉明显错配项（日期冲突、严重时长冲突或过低分）
                if (isAutomatedSearch && !isCidMatch)
                {
                    if (dateConflicted || durationHardConflict || score < 30)
                    {
                        continue;
                    }
                }

                var isHighConfidence = isCidMatch ||
                    (!dateConflicted && !durationHardConflict &&
                     ((dateMatched && studioMatched && (!durationDiffSec.HasValue || durationDiffSec.Value <= 35)) ||
                      (score >= 78 && durationDiffSec.HasValue && durationDiffSec.Value <= 15)));

                ranked.Add(new RankedSubtitleResult<T>(item.RawItem)
                {
                    FinalScore = Math.Round(score, 1),
                    IsCidMatch = isCidMatch,
                    IsHighConfidence = isHighConfidence,
                    DurationDiffSeconds = durationDiffSec,
                    SummaryNote = $"[匹配分:{score:0} | {(reasons.Count > 0 ? string.Join(", ", reasons) : "模糊匹配")}]"
                });
            }

            return ranked
                .OrderByDescending(r => r.IsCidMatch)
                .ThenByDescending(r => r.IsHighConfidence)
                .ThenByDescending(r => r.FinalScore)
                .ThenBy(r => r.DurationDiffSeconds ?? double.MaxValue)
                .ToList();
        }

        private static string NormalizeSeparators(string input)
        {
            var replaced = Regex.Replace(input, @"[._\-+/\\]+", " ");
            return Regex.Replace(replaced, @"\s+", " ").Trim();
        }

        private static string NormalizeForCompare(string input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;
            var chars = input.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
            return new string(chars);
        }

        private static List<string> TokenizeMeaningfulWords(string normalizedText)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(normalizedText)) return result;

            foreach (var part in normalizedText.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var token = part.Trim('\'', '"', ',', ';', ':', '!', '?');
                if (token.Length < 2) continue;
                if (StopWords.Contains(token)) continue;
                if (Regex.IsMatch(token, @"^\d{1,4}$")) continue; // 忽略孤立短数字（如年份/分辨率残留）
                result.Add(token);
            }

            return result;
        }

        private static bool IsChineseHint(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            return text.IndexOf("简", StringComparison.Ordinal) >= 0 ||
                   text.IndexOf("繁", StringComparison.Ordinal) >= 0 ||
                   text.IndexOf("中", StringComparison.Ordinal) >= 0 ||
                   text.IndexOf("双语", StringComparison.Ordinal) >= 0 ||
                   text.IndexOf("chs", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf("cht", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf("chi", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf("zho", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
