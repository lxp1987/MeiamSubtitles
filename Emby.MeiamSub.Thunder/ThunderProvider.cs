using Emby.MeiamSub.Thunder.Model;
using MeiamSubtitles.Shared;
using MediaBrowser.Common;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Base;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Providers;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.System;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Emby.MeiamSub.Thunder
{
    /// <summary>
    /// 迅雷看看字幕提供程序
    /// 支持 CID 哈希、欧美多级清洗查询、本地 NFO 演员提取、日期 ±1 天容错、视频时长加权，以及并发探测真实文件大小与正文语言。
    /// </summary>
    public class ThunderProvider : ISubtitleProvider, IHasOrder
    {
        #region 变量声明
        public const string ASS = "ass";
        public const string SSA = "ssa";
        public const string SRT = "srt";

        private const int MaxProbeConcurrency = 8;
        private const int ProbeTimeoutMs = 6000;
        private const int MaxProbeBytes = 2 * 1024 * 1024;

        protected readonly ILogger _logger;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly IHttpClient _httpClient;
        private readonly IServiceRoot _serviceRoot;

        private Plugin MainPlugin { get; set; }

        public int Order => 100;

        public string Name => "MeiamSub.Thunder";

        public IEnumerable<VideoContentType> SupportedMediaTypes => new[] { VideoContentType.Movie, VideoContentType.Episode };
        #endregion

        #region 构造函数
        public ThunderProvider(ILogManager logManager, IJsonSerializer jsonSerializer, IHttpClient httpClient, IApplicationHost applicationHost)
        {
            _logger = logManager.GetLogger(GetType().Name);
            _jsonSerializer = jsonSerializer;
            _httpClient = httpClient;
            _serviceRoot = new ServiceRoot(applicationHost);
            MainPlugin = _serviceRoot.GetService<IApplicationHost>().Plugins.OfType<Plugin>().FirstOrDefault();

            _logger.Info("{0} Init", new object[1] { Name });
        }
        #endregion

        #region 查询字幕

        public async Task<IEnumerable<RemoteSubtitleInfo>> Search(SubtitleSearchRequest request, CancellationToken cancellationToken)
        {
            if (request == null)
            {
                _logger.Info("{0} Search | Request is null, skip search.", Name);
                return Array.Empty<RemoteSubtitleInfo>();
            }

            _logger.Info("{0} Search | ContentType -> {1} | Language -> {2}", Name, request.ContentType, request.Language);

            var subtitles = await SearchSubtitlesAsync(request, cancellationToken);

            return subtitles;
        }

        private async Task<IEnumerable<RemoteSubtitleInfo>> SearchSubtitlesAsync(SubtitleSearchRequest request, CancellationToken cancellationToken)
        {
            var rawFileName = Path.GetFileName(request.MediaPath ?? string.Empty);
            string movieName;
            if (MainPlugin != null && MainPlugin.Options != null && MainPlugin.Options.EnableUseMetadata)
            {
                if (request.ContentType == VideoContentType.Episode)
                {
                    movieName = $"{request.SeriesName} S{request.ParentIndexNumber}E{request.IndexNumber}";
                }
                else if (request.ContentType == VideoContentType.Movie)
                {
                    movieName = request.Name;
                }
                else
                {
                    movieName = rawFileName;
                }
            }
            else
            {
                movieName = rawFileName;
            }

            if (string.IsNullOrWhiteSpace(movieName))
            {
                movieName = rawFileName;
            }

            try
            {
                var language = NormalizeLanguage(request.Language);

                _logger.Info("{0} Search | Target -> {1} | File -> {2} | Language -> {3}", Name, movieName, rawFileName, language);

                if (language != "chi")
                {
                    _logger.Info("{0} Search | Summary -> Language not supported, skip search.", Name);
                    return Array.Empty<RemoteSubtitleInfo>();
                }

                var cid = string.Empty;
                var stopWatch = Stopwatch.StartNew();
                try
                {
                    cid = await GetCidByFileAsync(request.MediaPath, cancellationToken);
                    _logger.Info("{0} Search | FileHash -> {1} (Took {2}ms)", Name, cid, stopWatch.ElapsedMilliseconds);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    _logger.Warn("{0} Search | File hash unavailable ({1}: {2}), continue with name search.", Name, ex.GetType().Name, ex.Message);
                }
                finally
                {
                    stopWatch.Stop();
                }

                // 1) 解析文件名特征（欧美 Scene 文件名优先，防中文刮削标题覆盖）
                var parsedFromFile = WesternMatcher.ParseFilename(rawFileName);
                var parsedInfo = parsedFromFile.IsWesternPattern
                    ? parsedFromFile
                    : WesternMatcher.ParseFilename(movieName);

                // 2) 若判定为欧美格式，读取同目录 NFO 中的演员列表并自动与文件名词条去重
                if (parsedInfo.IsWesternPattern)
                {
                    var nfoActors = TryReadNfoActors(request.MediaPath);
                    if (nfoActors.Count > 0)
                    {
                        WesternMatcher.AttachNfoActors(parsedInfo, nfoActors);
                    }
                }

                var runtimeTicks = TryGetRuntimeTicks(request);
                var isAutomated = TryGetIsAutomated(request);

                _logger.Info(
                    "{0} Search | Parsed -> Western={1}, Studio={2}, Date={3}, Actors=[{4}], Cleaned={5}, RuntimeSec={6}",
                    Name,
                    parsedInfo.IsWesternPattern,
                    parsedInfo.Studio,
                    parsedInfo.ReleaseDateShort,
                    string.Join(", ", parsedInfo.NfoActors),
                    parsedInfo.CleanedTitle,
                    runtimeTicks.HasValue ? (runtimeTicks.Value / TimeSpan.TicksPerSecond).ToString(CultureInfo.InvariantCulture) : "N/A");

                // 3) 构建两波多级查询（含日期 ±1 天与 NFO 演员兜底）
                var queryPlan = WesternMatcher.BuildQueryPlan(parsedInfo, movieName, !string.IsNullOrEmpty(cid));

                // 4) 并发查询、探测字幕文件大小与真实语言，并综合重排
                var rankedResults = await SearchProbeAndRankAsync(
                    queryPlan,
                    parsedInfo,
                    cid,
                    runtimeTicks,
                    isAutomated,
                    cancellationToken);

                var remoteSubtitles = new List<RemoteSubtitleInfo>();
                foreach (var ranked in rankedResults.Take(20))
                {
                    var item = ranked.Candidate;
                    var format = NormalizeFormat(item.Ext);
                    if (format == null) continue;

                    var badgeParts = new List<string> { $"{ranked.FinalScore:0}分" };
                    string commentExtra;

                    if (ranked.ProbeInfo != null && ranked.ProbeInfo.ProbeSucceeded)
                    {
                        badgeParts.Add(ranked.ProbeInfo.LanguageLabel);
                        badgeParts.Add(ranked.ProbeInfo.SizeDisplay);
                        commentExtra = $"语言:{ranked.ProbeInfo.LanguageLabel} 大小:{ranked.ProbeInfo.SizeDisplay}";
                    }
                    else
                    {
                        var fallbackLang = string.IsNullOrWhiteSpace(item.LangsText) ? "未知" : item.LangsText;
                        badgeParts.Add(fallbackLang);
                        commentExtra = $"语言:{fallbackLang}(未探测)";
                    }

                    if (!string.IsNullOrEmpty(ranked.ShortBadge))
                    {
                        badgeParts.Add(ranked.ShortBadge);
                    }

                    var badgePrefix = $"[{string.Join("|", badgeParts)}]";

                    remoteSubtitles.Add(new RemoteSubtitleInfo()
                    {
                        Id = Base64Encode(_jsonSerializer.SerializeToString(new DownloadSubInfo
                        {
                            Url = item.Url,
                            Format = format,
                            Language = request.Language,
                            IsForced = request.IsForced
                        })),
                        Name = $"{badgePrefix} {item.Name}",
                        Language = request.Language,
                        Author = "Meiam ",
                        ProviderName = $"{Name}",
                        Format = format,
                        Comment = $"Format : {format} | {commentExtra} | {ranked.SummaryNote}",
                        IsHashMatch = ranked.FinalHashMatch,
                    });
                }

                _logger.Info("{0} Search | Summary -> Get  {1}  Subtitles", new object[2] { Name, remoteSubtitles.Count });
                return remoteSubtitles;
            }
            catch (Exception ex)
            {
                _logger.Error("{0} Search | Exception -> [{1}] {2}", Name, ex.GetType().Name, ex.Message);
            }

            _logger.Info("{0} Search | Summary -> Get  0  Subtitles", new object[1] { Name });
            return Array.Empty<RemoteSubtitleInfo>();
        }

        private async Task<List<RankedCandidate>> SearchProbeAndRankAsync(
            QueryPlan queryPlan,
            ParsedMediaInfo parsedInfo,
            string localVideoCid,
            long? videoRuntimeTicks,
            bool isAutomatedSearch,
            CancellationToken cancellationToken)
        {
            var mergedByUrl = new Dictionary<string, ThunderCandidate>(StringComparer.OrdinalIgnoreCase);
            var probeCache = new Dictionary<string, SubtitleProbeInfo>(StringComparer.OrdinalIgnoreCase);
            long? videoDurationMs = (videoRuntimeTicks.HasValue && videoRuntimeTicks.Value > 0)
                ? (long?)(videoRuntimeTicks.Value / TimeSpan.TicksPerMillisecond)
                : null;

            // 第一波：精准日期 + CID + 演员组合
            await ExecuteWaveAsync(queryPlan.FirstWave, localVideoCid, mergedByUrl, cancellationToken);

            var wave1Ranked = WesternMatcher.RankCandidates(
                mergedByUrl.Values, parsedInfo, localVideoCid, videoDurationMs);

            // 若第一波已有高置信度候选，先探测其前 10 条验证是否真的是中文字幕
            var hasVerifiedChineseHit = false;
            if (wave1Ranked.Any(r => r.IsCidMatch || r.IsHighConfidence))
            {
                var wave1Top = wave1Ranked.Take(10).ToList();
                await ProbeCandidatesAsync(wave1Top, probeCache, cancellationToken);
                var wave1Verified = WesternMatcher.ApplyProbeResults(wave1Top, probeCache, parsedInfo.IsWesternPattern, isAutomatedSearch: false);
                hasVerifiedChineseHit = wave1Verified.Any(r =>
                    r.FinalHashMatch && r.ProbeInfo != null && r.ProbeInfo.IsChinese);
            }

            // 第一波未拿到“经正文验证的中文高置信度字幕”时，触发第二波兜底
            if (!hasVerifiedChineseHit && queryPlan.SecondWave.Count > 0)
            {
                await ExecuteWaveAsync(queryPlan.SecondWave, localVideoCid, mergedByUrl, cancellationToken);
            }

            // 全量初排，取前 25 条并发探测真实大小与正文语言（已探测过的直接命中缓存）
            var combinedRanked = WesternMatcher.RankCandidates(
                mergedByUrl.Values, parsedInfo, localVideoCid, videoDurationMs);

            var probeTargets = combinedRanked.Take(25).ToList();
            await ProbeCandidatesAsync(probeTargets, probeCache, cancellationToken);

            return WesternMatcher.ApplyProbeResults(probeTargets, probeCache, parsedInfo.IsWesternPattern, isAutomatedSearch);
        }

        private async Task ExecuteWaveAsync(
            List<ThunderQuerySpec> wave,
            string localVideoCid,
            Dictionary<string, ThunderCandidate> mergedByUrl,
            CancellationToken cancellationToken)
        {
            if (wave.Count == 0) return;

            var tasks = wave.Select(spec => QueryThunderOnceAsync(spec, localVideoCid, cancellationToken)).ToArray();
            var waveResults = await Task.WhenAll(tasks);

            foreach (var waveResult in waveResults)
            {
                if (waveResult == null || waveResult.Items == null) continue;

                foreach (var candidate in waveResult.Items)
                {
                    if (string.IsNullOrWhiteSpace(candidate.Url)) continue;

                    ThunderCandidate existing;
                    if (!mergedByUrl.TryGetValue(candidate.Url, out existing) || candidate.MatchedTier < existing.MatchedTier)
                    {
                        mergedByUrl[candidate.Url] = candidate;
                    }
                }
            }
        }

        private async Task ProbeCandidatesAsync(
            List<RankedCandidate> candidates,
            Dictionary<string, SubtitleProbeInfo> probeCache,
            CancellationToken cancellationToken)
        {
            var pending = candidates
                .Where(c => !string.IsNullOrWhiteSpace(c.Candidate.Url) && !probeCache.ContainsKey(c.Candidate.Url))
                .ToList();

            if (pending.Count == 0) return;

            var sw = Stopwatch.StartNew();
            using (var semaphore = new SemaphoreSlim(MaxProbeConcurrency))
            {
                var tasks = pending.Select(async item =>
                {
                    await semaphore.WaitAsync(cancellationToken);
                    try
                    {
                        var info = await ProbeSingleSubtitleAsync(item.Candidate, cancellationToken);
                        return new KeyValuePair<string, SubtitleProbeInfo>(item.Candidate.Url, info);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }).ToArray();

                var results = await Task.WhenAll(tasks);
                foreach (var kv in results)
                {
                    probeCache[kv.Key] = kv.Value;
                }
            }

            sw.Stop();
            var chiCount = pending.Count(c => probeCache.TryGetValue(c.Candidate.Url, out var p) && p.IsChinese);
            var nonChiCount = pending.Count(c => probeCache.TryGetValue(c.Candidate.Url, out var p) && p.IsConfirmedNonChinese);
            var invalidCount = pending.Count(c => probeCache.TryGetValue(c.Candidate.Url, out var p) && p.IsInvalid);

            _logger.Info(
                "{0} Search | Probed {1} subtitles (Took {2}ms) -> Chinese={3}, NonChinese={4}, Invalid={5}",
                Name, pending.Count, sw.ElapsedMilliseconds, chiCount, nonChiCount, invalidCount);
        }

        private sealed class ProbeReadResult
        {
            public byte[] Data { get; set; }
            public bool Truncated { get; set; }
        }

        private async Task<SubtitleProbeInfo> ProbeSingleSubtitleAsync(
            ThunderCandidate candidate,
            CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                var response = await _httpClient.GetResponse(new HttpRequestOptions
                {
                    Url = candidate.Url,
                    UserAgent = $"{Name}",
                    TimeoutMs = ProbeTimeoutMs,
                    AcceptHeader = "*/*",
                });

                if (response == null || response.StatusCode != HttpStatusCode.OK || response.Content == null)
                {
                    return new SubtitleProbeInfo { ProbeSucceeded = false };
                }

                ProbeReadResult readResult;
                using (var content = response.Content)
                {
                    readResult = await ReadBytesWithLimitAsync(content, MaxProbeBytes, cancellationToken);
                }

                var format = NormalizeFormat(candidate.Ext) ?? SRT;
                var decodedText = DecodeSubtitleTextForProbe(readResult.Data, format, response.ContentType);

                return SubtitleContentAnalyzer.Analyze(readResult.Data.Length, readResult.Truncated, decodedText, format);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warn("{0} Search | Probe failed for {1} -> {2}", Name, candidate.Name, ex.Message);
                return new SubtitleProbeInfo { ProbeSucceeded = false };
            }
        }

        private static async Task<ProbeReadResult> ReadBytesWithLimitAsync(
            Stream source,
            int maxBytes,
            CancellationToken cancellationToken)
        {
            var truncated = false;
            using (var ms = new MemoryStream())
            {
                var buffer = new byte[16384];
                int totalRead = 0;

                while (totalRead < maxBytes)
                {
                    var toRead = Math.Min(buffer.Length, maxBytes - totalRead);
                    var read = await source.ReadAsync(buffer, 0, toRead, cancellationToken);
                    if (read <= 0)
                    {
                        break;
                    }

                    ms.Write(buffer, 0, read);
                    totalRead += read;
                }

                if (totalRead >= maxBytes)
                {
                    var extra = new byte[1];
                    if (await source.ReadAsync(extra, 0, 1, cancellationToken) > 0)
                    {
                        truncated = true;
                    }
                }

                return new ProbeReadResult
                {
                    Data = ms.ToArray(),
                    Truncated = truncated
                };
            }
        }

        private static byte[] SanitizeUtf16LeOddTrailingByte(byte[] data)
        {
            // 兼容迅雷部分 UTF-16LE 字幕末尾多出一个孤立 0x0A 字节导致严格解码抛异常的情况
            if (data != null &&
                data.Length >= 3 &&
                data[0] == 0xFF &&
                data[1] == 0xFE &&
                (data.Length % 2) == 1 &&
                data[data.Length - 1] == 0x0A)
            {
                var trimmed = new byte[data.Length - 1];
                Buffer.BlockCopy(data, 0, trimmed, 0, trimmed.Length);
                return trimmed;
            }
            return data;
        }

        private static string DecodeSubtitleTextForProbe(byte[] rawData, string format, string contentType)
        {
            if (rawData == null || rawData.Length == 0)
            {
                return string.Empty;
            }

            var data = SanitizeUtf16LeOddTrailingByte(rawData);

            // 优先走仓库自带的多编码校验转换（完整覆盖 UTF-8 / UTF-16 / GB18030 / Big5）
            try
            {
                var utf8Bytes = SubtitleContentValidator.ValidateAndConvertToUtf8(data, format, contentType);
                return Encoding.UTF8.GetString(utf8Bytes);
            }
            catch
            {
                // 回退宽松解码用于识别错误页或异常编码字幕
                if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
                {
                    var byteLen = data.Length - 2;
                    if ((byteLen % 2) == 1) byteLen--;
                    return byteLen > 0 ? Encoding.Unicode.GetString(data, 2, byteLen) : string.Empty;
                }

                if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
                {
                    var byteLen = data.Length - 2;
                    if ((byteLen % 2) == 1) byteLen--;
                    return byteLen > 0 ? Encoding.BigEndianUnicode.GetString(data, 2, byteLen) : string.Empty;
                }

                return Encoding.UTF8.GetString(data);
            }
        }

        private async Task<WaveQueryResult> QueryThunderOnceAsync(
            ThunderQuerySpec spec,
            string localVideoCid,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var url = $"https://api-shoulei-ssl.xunlei.com/oracle/subtitle?name={Uri.EscapeDataString(spec.Keyword)}";
            if (spec.IncludeCid && !string.IsNullOrEmpty(localVideoCid))
            {
                url += $"&cid={Uri.EscapeDataString(localVideoCid)}";
            }

            try
            {
                var options = new HttpRequestOptions
                {
                    Url = url,
                    UserAgent = $"{Name}",
                    TimeoutMs = 30000,
                    AcceptHeader = "*/*",
                };

                var response = await _httpClient.GetResponse(options);
                _logger.Info("{0} Search | Tier {1} ({2}{3}) -> {4}",
                    Name, spec.Tier, spec.Keyword, spec.IncludeCid ? "+CID" : string.Empty, response != null ? response.StatusCode.ToString() : "Null");

                if (response == null || response.StatusCode != HttpStatusCode.OK || response.Content == null)
                {
                    return new WaveQueryResult(spec, Array.Empty<ThunderCandidate>());
                }

                ThunderSearchResponse subtitleResponse;
                using (var content = response.Content)
                {
                    subtitleResponse = _jsonSerializer.DeserializeFromStream<ThunderSearchResponse>(content);
                }

                if (subtitleResponse == null || subtitleResponse.Code != 0 || subtitleResponse.Data == null)
                {
                    return new WaveQueryResult(spec, Array.Empty<ThunderCandidate>());
                }

                var items = new List<ThunderCandidate>();
                foreach (var raw in subtitleResponse.Data)
                {
                    if (raw == null || string.IsNullOrWhiteSpace(raw.Name) || string.IsNullOrWhiteSpace(raw.Url))
                    {
                        continue;
                    }

                    if (NormalizeFormat(raw.Ext) == null)
                    {
                        continue;
                    }

                    var langsText = !string.IsNullOrWhiteSpace(raw.Langs)
                        ? raw.Langs
                        : (raw.Languages != null
                            ? string.Join("/", raw.Languages.Where(l => !string.IsNullOrWhiteSpace(l)))
                            : string.Empty);

                    items.Add(new ThunderCandidate
                    {
                        Cid = raw.Cid ?? string.Empty,
                        Url = raw.Url.Trim(),
                        Name = raw.Name.Trim(),
                        Ext = raw.Ext ?? string.Empty,
                        DurationMs = raw.Duration > 0 ? (long)Math.Round(raw.Duration) : 0,
                        LangsText = langsText,
                        NativeScore = raw.Score,
                        MatchedTier = spec.Tier
                    });
                }

                return new WaveQueryResult(spec, items);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warn("{0} Search | Tier {1} ({2}) failed -> {3}", Name, spec.Tier, spec.Keyword, ex.Message);
                return new WaveQueryResult(spec, Array.Empty<ThunderCandidate>());
            }
        }
        #endregion

        #region 下载字幕
        public async Task<SubtitleResponse> GetSubtitles(string id, CancellationToken cancellationToken)
        {
            _logger.Info("{0} DownloadSub | Request -> {1}", new object[2] { Name, id });

            return await DownloadSubAsync(id, cancellationToken);
        }

        private async Task<SubtitleResponse> DownloadSubAsync(string info, CancellationToken cancellationToken)
        {
            try
            {
                var downloadSub = _jsonSerializer.DeserializeFromString<DownloadSubInfo>(Base64Decode(info));

                if (downloadSub == null)
                {
                    return new SubtitleResponse();
                }

                _logger.Info("{0} DownloadSub | Url -> {1}  |  Format -> {2} |  Language -> {3} ",
                    new object[4] { Name, downloadSub.Url, downloadSub.Format, downloadSub.Language });

                var response = await _httpClient.GetResponse(new HttpRequestOptions
                {
                    Url = downloadSub.Url,
                    UserAgent = $"{Name}",
                    TimeoutMs = 30000,
                    AcceptHeader = "*/*",
                });

                _logger.Info("{0} DownloadSub | Response -> {1}", new object[2] { Name, response.StatusCode });

                if (response.StatusCode == HttpStatusCode.OK)
                {
                    var format = NormalizeFormat(downloadSub.Format)
                        ?? throw new InvalidDataException($"Unsupported subtitle format: {downloadSub.Format}");
                    var stream = new MemoryStream();
                    using (var content = response.Content)
                    {
                        await content.CopyToAsync(stream, 81920, cancellationToken);
                    }
                    var data = SanitizeUtf16LeOddTrailingByte(stream.ToArray());
                    stream.Dispose();
                    var utf8Data = SubtitleContentValidator.ValidateAndConvertToUtf8(data, format, response.ContentType);

                    return new SubtitleResponse()
                    {
                        Language = downloadSub.Language,
                        IsForced = downloadSub.IsForced ?? false,
                        Format = format,
                        Stream = new MemoryStream(utf8Data, writable: false),
                    };
                }
            }
            catch (Exception ex)
            {
                _logger.Error("{0} DownloadSub | Error -> {1}", Name, ex.Message);
            }

            throw new InvalidDataException($"{Name} subtitle download failed.");
        }
        #endregion

        #region 内部方法与 NFO 读取

        public static string Base64Encode(string plainText)
        {
            var plainTextBytes = Encoding.UTF8.GetBytes(plainText);
            return Convert.ToBase64String(plainTextBytes);
        }

        public static string Base64Decode(string base64EncodedData)
        {
            var base64EncodedBytes = Convert.FromBase64String(base64EncodedData);
            return Encoding.UTF8.GetString(base64EncodedBytes);
        }

        protected string ExtractFormat(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            text = text.ToLower();
            if (text.Contains(ASS)) return ASS;
            if (text.Contains(SSA)) return SSA;
            if (text.Contains(SRT)) return SRT;

            return null;
        }

        private static string NormalizeFormat(string format)
        {
            var value = format?.Trim().TrimStart('.').ToLowerInvariant();
            return value == SRT || value == ASS || value == SSA ? value : null;
        }

        private static string NormalizeLanguage(string language)
        {
            if (string.IsNullOrEmpty(language)) return language;

            if (language.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) ||
                language.Equals("zh-TW", StringComparison.OrdinalIgnoreCase) ||
                language.Equals("zh-HK", StringComparison.OrdinalIgnoreCase) ||
                language.Equals("zh", StringComparison.OrdinalIgnoreCase) ||
                language.Equals("zho", StringComparison.OrdinalIgnoreCase) ||
                language.Equals("chi", StringComparison.OrdinalIgnoreCase))
            {
                return "chi";
            }
            if (language.Equals("en", StringComparison.OrdinalIgnoreCase) ||
                language.Equals("eng", StringComparison.OrdinalIgnoreCase))
            {
                return "eng";
            }
            return language;
        }

        private static bool IsNetworkPath(string filePath)
        {
            return string.IsNullOrEmpty(filePath) ||
                   filePath.Contains("://") ||
                   filePath.StartsWith("smb://", StringComparison.OrdinalIgnoreCase) ||
                   filePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   filePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        private List<string> TryReadNfoActors(string mediaPath)
        {
            var actors = new List<string>();
            if (IsNetworkPath(mediaPath))
            {
                return actors;
            }

            try
            {
                var candidateNfoPaths = new List<string>();
                var sameNameNfo = Path.ChangeExtension(mediaPath, ".nfo");
                if (!string.IsNullOrEmpty(sameNameNfo))
                {
                    candidateNfoPaths.Add(sameNameNfo);
                }

                var dir = Path.GetDirectoryName(mediaPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    candidateNfoPaths.Add(Path.Combine(dir, "movie.nfo"));
                }

                var nfoPath = candidateNfoPaths.FirstOrDefault(File.Exists);
                if (string.IsNullOrEmpty(nfoPath))
                {
                    return actors;
                }

                var rawXml = File.ReadAllText(nfoPath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(rawXml))
                {
                    return actors;
                }

                var sanitizedXml = Regex.Replace(rawXml, @"[\x00-\x08\x0B\x0C\x0E-\x1F]", string.Empty);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                try
                {
                    var doc = XDocument.Parse(sanitizedXml);
                    foreach (var actorEl in doc.Descendants().Where(e => e.Name.LocalName.Equals("actor", StringComparison.OrdinalIgnoreCase)))
                    {
                        var nameEl = actorEl.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("name", StringComparison.OrdinalIgnoreCase));
                        var actorName = NormalizeActorName(nameEl?.Value);
                        if (!string.IsNullOrEmpty(actorName) && seen.Add(actorName))
                        {
                            actors.Add(actorName);
                            if (actors.Count >= 5) break;
                        }
                    }
                }
                catch
                {
                    var matches = Regex.Matches(
                        sanitizedXml,
                        @"<actor\b[^>]*>[\s\S]*?<name\b[^>]*>\s*([^<]{2,60}?)\s*</name>",
                        RegexOptions.IgnoreCase);

                    foreach (Match m in matches)
                    {
                        var actorName = NormalizeActorName(WebUtility.HtmlDecode(m.Groups[1].Value));
                        if (!string.IsNullOrEmpty(actorName) && seen.Add(actorName))
                        {
                            actors.Add(actorName);
                            if (actors.Count >= 5) break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warn("{0} Search | Read NFO actors failed -> {1}", Name, ex.Message);
            }

            return actors;
        }

        private static string NormalizeActorName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var cleaned = Regex.Replace(raw.Trim(), @"\s+", " ");
            if (cleaned.Length < 2 || cleaned.Length > 50 || Regex.IsMatch(cleaned, @"^\d+$"))
            {
                return string.Empty;
            }
            return cleaned;
        }

        private static long? TryGetRuntimeTicks(SubtitleSearchRequest request)
        {
            if (request == null) return null;
            var type = request.GetType();
            var prop = type.GetProperty("RuntimeTicks") ?? type.GetProperty("RunTimeTicks");
            if (prop == null) return null;
            var value = prop.GetValue(request);
            if (value is long ticks && ticks > 0)
            {
                return ticks;
            }
            return null;
        }

        private static bool TryGetIsAutomated(SubtitleSearchRequest request)
        {
            if (request == null) return false;
            var prop = request.GetType().GetProperty("IsAutomated");
            if (prop != null && prop.GetValue(request) is bool automated)
            {
                return automated;
            }
            return false;
        }

        private async Task<string> GetCidByFileAsync(string filePath, CancellationToken cancellationToken)
        {
            if (IsNetworkPath(filePath))
            {
                _logger.Warn("Network path detected, skip hash calculation: {0}", filePath);
                return string.Empty;
            }

            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous))
            {
                var fileSize = new FileInfo(filePath).Length;
                using (var sha1 = SHA1.Create())
                {
                    var buffer = new byte[0xf000];
                    if (fileSize < 0xf000)
                    {
                        await ReadFullAsync(stream, buffer, 0, (int)fileSize, cancellationToken);
                        buffer = sha1.ComputeHash(buffer, 0, (int)fileSize);
                    }
                    else
                    {
                        await ReadFullAsync(stream, buffer, 0, 0x5000, cancellationToken);
                        stream.Seek(fileSize / 3, SeekOrigin.Begin);
                        await ReadFullAsync(stream, buffer, 0x5000, 0x5000, cancellationToken);
                        stream.Seek(fileSize - 0x5000, SeekOrigin.Begin);
                        await ReadFullAsync(stream, buffer, 0xa000, 0x5000, cancellationToken);

                        buffer = sha1.ComputeHash(buffer, 0, 0xf000);
                    }
                    var result = "";
                    foreach (var i in buffer)
                    {
                        result += string.Format("{0:X2}", i);
                    }
                    return result;
                }
            }
        }

        private static async Task ReadFullAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            while (count > 0)
            {
                var read = await stream.ReadAsync(buffer, offset, count, cancellationToken);
                if (read == 0)
                {
                    throw new EndOfStreamException();
                }

                offset += read;
                count -= read;
            }
        }
        #endregion

        #region 字幕正文语言与文件大小分析器

        private enum SubtitleLangCategory
        {
            Unknown,
            Invalid,
            Chinese,
            ChineseEnglish,
            ChineseJapanese,
            English,
            Japanese,
            Korean,
            Russian,
            Other
        }

        private sealed class SubtitleProbeInfo
        {
            public bool ProbeSucceeded { get; set; }
            public long SizeBytes { get; set; }
            public bool SizeTruncated { get; set; }
            public string SizeDisplay { get; set; } = string.Empty;
            public SubtitleLangCategory LanguageCategory { get; set; } = SubtitleLangCategory.Unknown;
            public string LanguageLabel { get; set; } = "未知";

            public bool IsChinese =>
                ProbeSucceeded &&
                (LanguageCategory == SubtitleLangCategory.Chinese ||
                 LanguageCategory == SubtitleLangCategory.ChineseEnglish ||
                 LanguageCategory == SubtitleLangCategory.ChineseJapanese);

            public bool IsInvalid =>
                ProbeSucceeded && LanguageCategory == SubtitleLangCategory.Invalid;

            public bool IsConfirmedNonChinese =>
                ProbeSucceeded &&
                LanguageCategory != SubtitleLangCategory.Unknown &&
                LanguageCategory != SubtitleLangCategory.Invalid &&
                !IsChinese;
        }

        private static class SubtitleContentAnalyzer
        {
            private static readonly Regex SrtTagRegex = new Regex(@"<[^>]{1,60}>|\{[^}]{1,80}\}", RegexOptions.Compiled);
            private static readonly Regex AssOverrideRegex = new Regex(@"\{[^}]{0,120}\}|\\[Nnh]", RegexOptions.Compiled);
            private static readonly Regex HtmlPageRegex = new Regex(@"^\s*(?:<!doctype\s+html|<html\b|<head\b|<\?xml\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
            private static readonly Regex DigitsOnlyRegex = new Regex(@"^\d+$", RegexOptions.Compiled);

            public static SubtitleProbeInfo Analyze(long sizeBytes, bool truncated, string decodedText, string format)
            {
                var info = new SubtitleProbeInfo
                {
                    ProbeSucceeded = true,
                    SizeBytes = sizeBytes,
                    SizeTruncated = truncated,
                    SizeDisplay = FormatFileSize(sizeBytes, truncated)
                };

                if (sizeBytes < 64 || string.IsNullOrWhiteSpace(decodedText) || HtmlPageRegex.IsMatch(decodedText))
                {
                    info.LanguageCategory = SubtitleLangCategory.Invalid;
                    info.LanguageLabel = "无效";
                    return info;
                }

                var dialogueSample = ExtractDialogueSample(decodedText, format);

                int hanzi = 0;
                int kana = 0;
                int hangul = 0;
                int latin = 0;
                int cyrillic = 0;

                for (int i = 0; i < dialogueSample.Length; i++)
                {
                    var c = dialogueSample[i];
                    if ((c >= 0x4E00 && c <= 0x9FFF) || (c >= 0x3400 && c <= 0x4DBF))
                    {
                        hanzi++;
                    }
                    else if ((c >= 0x3040 && c <= 0x309F) || (c >= 0x30A0 && c <= 0x30FF))
                    {
                        kana++;
                    }
                    else if ((c >= 0xAC00 && c <= 0xD7AF) || (c >= 0x1100 && c <= 0x11FF))
                    {
                        hangul++;
                    }
                    else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
                    {
                        latin++;
                    }
                    else if (c >= 0x0400 && c <= 0x04FF)
                    {
                        cyrillic++;
                    }
                }

                var totalChars = hanzi + kana + hangul + latin + cyrillic;
                if (totalChars < 15)
                {
                    info.LanguageCategory = SubtitleLangCategory.Invalid;
                    info.LanguageLabel = "无效";
                    return info;
                }

                // 优先区分日文与中日双语（日文字幕同样包含大量汉字，必须结合假名比例判断）
                if (kana >= 15 && (double)kana / (hanzi + kana) >= 0.10)
                {
                    if (hanzi >= 40 && hanzi > kana * 2.2)
                    {
                        info.LanguageCategory = SubtitleLangCategory.ChineseJapanese;
                        info.LanguageLabel = "中日双语";
                    }
                    else
                    {
                        info.LanguageCategory = SubtitleLangCategory.Japanese;
                        info.LanguageLabel = "日文";
                    }
                    return info;
                }

                if (hanzi >= 15)
                {
                    if (latin >= 80 && (double)latin / hanzi >= 1.2)
                    {
                        info.LanguageCategory = SubtitleLangCategory.ChineseEnglish;
                        info.LanguageLabel = "中英双语";
                    }
                    else
                    {
                        info.LanguageCategory = SubtitleLangCategory.Chinese;
                        info.LanguageLabel = "中文";
                    }
                    return info;
                }

                if (hangul >= 20)
                {
                    info.LanguageCategory = SubtitleLangCategory.Korean;
                    info.LanguageLabel = "韩文";
                    return info;
                }

                if (cyrillic >= 20)
                {
                    info.LanguageCategory = SubtitleLangCategory.Russian;
                    info.LanguageLabel = "俄文";
                    return info;
                }

                if (latin >= 30)
                {
                    info.LanguageCategory = SubtitleLangCategory.English;
                    info.LanguageLabel = "英文";
                    return info;
                }

                info.LanguageCategory = SubtitleLangCategory.Other;
                info.LanguageLabel = "其他";
                return info;
            }

            private static string ExtractDialogueSample(string text, string format)
            {
                const int maxSampleChars = 24000;
                var sb = new StringBuilder();
                var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

                var isAssLike = string.Equals(format, ASS, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(format, SSA, StringComparison.OrdinalIgnoreCase) ||
                                lines.Take(40).Any(l => l.StartsWith("[Script Info]", StringComparison.OrdinalIgnoreCase) ||
                                                        l.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase));

                if (isAssLike)
                {
                    foreach (var rawLine in lines)
                    {
                        if (!rawLine.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var parts = rawLine.Split(new[] { ',' }, 10);
                        if (parts.Length < 10) continue;

                        var cleaned = AssOverrideRegex.Replace(parts[9], " ");
                        if (!string.IsNullOrWhiteSpace(cleaned))
                        {
                            sb.Append(cleaned).Append(' ');
                            if (sb.Length >= maxSampleChars) break;
                        }
                    }

                    if (sb.Length > 0)
                    {
                        return sb.ToString();
                    }
                }

                foreach (var rawLine in lines)
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0) continue;
                    if (line.IndexOf("-->", StringComparison.Ordinal) >= 0) continue;
                    if (DigitsOnlyRegex.IsMatch(line)) continue;
                    if (line.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase)) continue;

                    var cleaned = SrtTagRegex.Replace(line, " ");
                    if (!string.IsNullOrWhiteSpace(cleaned))
                    {
                        sb.Append(cleaned).Append(' ');
                        if (sb.Length >= maxSampleChars) break;
                    }
                }

                return sb.ToString();
            }

            private static string FormatFileSize(long bytes, bool truncated)
            {
                var suffix = truncated ? "+" : string.Empty;
                if (bytes < 1024)
                {
                    return $"{bytes}B{suffix}";
                }
                if (bytes < 1024 * 1024)
                {
                    return $"{bytes / 1024.0:0.0}KB{suffix}";
                }
                return $"{bytes / (1024.0 * 1024.0):0.00}MB{suffix}";
            }
        }
        #endregion

        #region 欧美精准匹配与时长重排引擎（含 NFO 演员与日期 ±1 天容错）

        private sealed class ThunderSearchResponse
        {
            public int Code { get; set; }
            public List<ThunderSearchItem> Data { get; set; }
        }

        private sealed class ThunderSearchItem
        {
            public string Cid { get; set; }
            public string Url { get; set; }
            public string Ext { get; set; }
            public string Name { get; set; }
            public double Duration { get; set; }
            public List<string> Languages { get; set; }
            public string Langs { get; set; }
            public double Score { get; set; }
        }

        private sealed class ParsedMediaInfo
        {
            public string RawFileName { get; set; } = string.Empty;
            public string CleanedTitle { get; set; } = string.Empty;
            public string Studio { get; set; } = string.Empty;
            public string StudioSpaced { get; set; } = string.Empty;
            public DateTime? ReleaseDate { get; set; }
            public string ReleaseDateShort { get; set; } = string.Empty;
            public string ReleaseDateFull { get; set; } = string.Empty;
            public string ReleaseDateCompact { get; set; } = string.Empty;
            public List<string> CoreTokens { get; set; } = new List<string>();
            public List<string> NfoActors { get; set; } = new List<string>();
            public bool IsWesternPattern { get; set; }
        }

        private sealed class ThunderQuerySpec
        {
            public string Keyword { get; set; } = string.Empty;
            public int Tier { get; set; }
            public bool IncludeCid { get; set; }
        }

        private sealed class QueryPlan
        {
            public List<ThunderQuerySpec> FirstWave { get; set; } = new List<ThunderQuerySpec>();
            public List<ThunderQuerySpec> SecondWave { get; set; } = new List<ThunderQuerySpec>();
        }

        private sealed class ThunderCandidate
        {
            public string Cid { get; set; } = string.Empty;
            public string Url { get; set; } = string.Empty;
            public string Name { get; set; } = string.Empty;
            public string Ext { get; set; } = string.Empty;
            public long DurationMs { get; set; }
            public string LangsText { get; set; } = string.Empty;
            public double NativeScore { get; set; }
            public int MatchedTier { get; set; }
        }

        private sealed class WaveQueryResult
        {
            public ThunderQuerySpec Spec { get; }
            public IReadOnlyList<ThunderCandidate> Items { get; }

            public WaveQueryResult(ThunderQuerySpec spec, IReadOnlyList<ThunderCandidate> items)
            {
                Spec = spec;
                Items = items;
            }
        }

        private sealed class RankedCandidate
        {
            public ThunderCandidate Candidate { get; }
            public double BaseScore { get; set; }
            public double FinalScore { get; set; }
            public bool IsCidMatch { get; set; }
            public bool IsHighConfidence { get; set; }
            public bool FinalHashMatch { get; set; }
            public bool DateConflicted { get; set; }
            public bool DurationHardConflict { get; set; }
            public double? DurationDiffSeconds { get; set; }
            public string ShortBadge { get; set; } = string.Empty;
            public string SummaryNote { get; set; } = string.Empty;
            public SubtitleProbeInfo ProbeInfo { get; set; }

            public RankedCandidate(ThunderCandidate candidate)
            {
                Candidate = candidate;
            }
        }

        private static class WesternMatcher
        {
            private static readonly Regex BracketNoiseRegex = new Regex(
                @"[\[\(【][^\]\)】]{1,40}[\]\)】]",
                RegexOptions.Compiled);

            private static readonly Regex NonWesternPatternRegex = new Regex(
                @"(?:\bS\d{1,2}E\d{1,3}\b|^[A-Za-z]{2,6}-\d{2,5}\b|[\u4e00-\u9fff]{3,})",
                RegexOptions.Compiled | RegexOptions.IgnoreCase);

            private static readonly Regex ReleaseDateRegex = new Regex(
                @"(?<![0-9])(?<year>(?:19|20)?\d{2})[.\-_](?<month>0[1-9]|1[0-2])[.\-_](?<day>0[1-9]|[12]\d|3[01])(?![0-9])",
                RegexOptions.Compiled);

            private static readonly Regex ReleaseGroupSuffixRegex = new Regex(
                @"-(?:[A-Za-z0-9]{2,14})$",
                RegexOptions.Compiled);

            private static readonly Regex TechnicalNoiseRegex = new Regex(
                @"(?<![A-Za-z0-9])(?:xxx|2160p|1080p|720p|540p|480p|360p|4k|8k|uhd|fhd|hd|sd|mp4|mkv|avi|wmv|mov|flv|webm|" +
                @"x264|x265|h264|h265|hevc|avc|vp9|av1|aac|ac3|dts|webrip|web-dl|webdl|web|dvdrip|bdrip|bluray|remux|hdrip|" +
                @"60fps|30fps|uncensored|subbed|vr|180x180|3dh|sbs|lr|tb|oculus|gearvr|full|complete|splits?|scenes?|" +
                @"rq|ktr|wrb|gush|nby|vsex|prt|kleenex|pornolization|swe6rus|pr0nstar)(?![A-Za-z0-9])",
                RegexOptions.Compiled | RegexOptions.IgnoreCase);

            private static readonly Regex CjkNoiseRegex = new Regex(
                @"(?:中文字幕|中英双字|中英字幕|双语字幕|中字|无码|有码|高清|未删减|流出|破解)",
                RegexOptions.Compiled);

            private static readonly Regex CamelCaseSplitRegex = new Regex(
                @"(?<=[a-z])(?=[A-Z])",
                RegexOptions.Compiled);

            private static readonly HashSet<string> StopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "in", "on", "at", "to", "of", "by", "as", "is", "it", "be", "my", "me", "up", "no", "so", "an", "or",
                "the", "and", "for", "with", "from", "into", "that", "this", "your", "her", "his",
                "she", "him", "you", "are", "was", "not", "but", "all", "new", "hot", "big", "part", "vol"
            };

            public static ParsedMediaInfo ParseFilename(string fileNameOrPath)
            {
                var rawName = Path.GetFileName(fileNameOrPath ?? string.Empty);
                var stem = Path.GetFileNameWithoutExtension(rawName);
                var info = new ParsedMediaInfo { RawFileName = rawName };

                if (string.IsNullOrWhiteSpace(stem))
                {
                    return info;
                }

                var working = BracketNoiseRegex.Replace(stem, " ");
                working = CjkNoiseRegex.Replace(working, " ");
                working = ReleaseGroupSuffixRegex.Replace(working, string.Empty);

                var isNonWestern = NonWesternPatternRegex.IsMatch(working);

                var dateMatch = ReleaseDateRegex.Match(working);
                var beforeDate = string.Empty;
                var afterDate = working;

                if (dateMatch.Success)
                {
                    var parsedDate = TryParseDateFromMatch(dateMatch);
                    var y = dateMatch.Groups["year"].Value;
                    var m = dateMatch.Groups["month"].Value;
                    var d = dateMatch.Groups["day"].Value;

                    var shortYear = y.Length == 4 ? y.Substring(2, 2) : y;
                    var fullYear = y.Length == 2
                        ? (int.Parse(y, CultureInfo.InvariantCulture) >= 70 ? "19" + y : "20" + y)
                        : y;

                    info.ReleaseDate = parsedDate;
                    info.ReleaseDateShort = $"{shortYear}.{m}.{d}";
                    info.ReleaseDateFull = $"{fullYear}.{m}.{d}";
                    info.ReleaseDateCompact = $"{shortYear}{m}{d}";

                    beforeDate = working.Substring(0, dateMatch.Index).Trim(' ', '.', '_', '-');
                    afterDate = working.Substring(dateMatch.Index + dateMatch.Length).Trim(' ', '.', '_', '-');
                }

                if (!isNonWestern && !string.IsNullOrWhiteSpace(beforeDate))
                {
                    var cleanedStudio = NormalizeSeparators(TechnicalNoiseRegex.Replace(beforeDate, " "));
                    if (!string.IsNullOrWhiteSpace(cleanedStudio) && cleanedStudio.Length <= 40)
                    {
                        info.Studio = cleanedStudio;
                        info.StudioSpaced = CamelCaseSplitRegex.Replace(cleanedStudio, " ");
                    }
                }

                var bodyWithoutNoise = TechnicalNoiseRegex.Replace(dateMatch.Success ? afterDate : working, " ");
                var normalizedBody = NormalizeSeparators(bodyWithoutNoise);
                var tokens = TokenizeMeaningfulWords(normalizedBody);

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

                var titleParts = new List<string>();
                if (!string.IsNullOrEmpty(info.Studio)) titleParts.Add(info.Studio);
                if (!string.IsNullOrEmpty(info.ReleaseDateShort)) titleParts.Add(info.ReleaseDateShort);
                if (info.CoreTokens.Count > 0) titleParts.Add(string.Join(" ", info.CoreTokens));

                info.CleanedTitle = string.Join(" ", titleParts).Trim();
                if (string.IsNullOrEmpty(info.CleanedTitle))
                {
                    info.CleanedTitle = NormalizeSeparators(TechnicalNoiseRegex.Replace(working, " "));
                }

                info.IsWesternPattern = !isNonWestern &&
                    (!string.IsNullOrEmpty(info.ReleaseDateShort) ||
                     Regex.IsMatch(stem, @"\bxxx\b", RegexOptions.IgnoreCase) ||
                     (!string.IsNullOrEmpty(info.Studio) && info.CoreTokens.Count >= 2));

                return info;
            }

            public static void AttachNfoActors(ParsedMediaInfo info, List<string> nfoActors)
            {
                if (info == null || nfoActors == null || nfoActors.Count == 0) return;

                info.NfoActors = nfoActors;

                var actorTokenSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var actor in nfoActors)
                {
                    foreach (var part in TokenizeMeaningfulWords(NormalizeSeparators(actor)))
                    {
                        actorTokenSet.Add(part);
                    }
                }

                if (actorTokenSet.Count > 0 && info.CoreTokens.Count > 0)
                {
                    info.CoreTokens = info.CoreTokens
                        .Where(t => !actorTokenSet.Contains(t))
                        .ToList();
                }
            }

            public static QueryPlan BuildQueryPlan(ParsedMediaInfo info, string fallbackMovieName, bool hasCid)
            {
                var plan = new QueryPlan();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                void TryAdd(List<ThunderQuerySpec> target, string keyword, int tier, bool includeCid)
                {
                    var k = Regex.Replace(keyword ?? string.Empty, @"\s+", " ").Trim();
                    var dedupeKey = $"{k}|{(includeCid ? "1" : "0")}";
                    if (k.Length < 2 || !seen.Add(dedupeKey))
                    {
                        return;
                    }
                    target.Add(new ThunderQuerySpec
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
                    var compactStudio = hasStudio ? info.Studio.Replace(" ", ".") : string.Empty;
                    var primaryActor = info.NfoActors.FirstOrDefault();
                    var secondaryActor = info.NfoActors.Skip(1).FirstOrDefault();

                    // ===== 第一波 =====
                    if (hasStudio && hasDate)
                    {
                        var exactKey = $"{compactStudio}.{info.ReleaseDateShort}";
                        TryAdd(plan.FirstWave, exactKey, 1, false);
                        if (hasCid) TryAdd(plan.FirstWave, exactKey, 1, true);
                    }

                    if (hasStudio && hasDate && !string.IsNullOrEmpty(primaryActor))
                    {
                        TryAdd(plan.FirstWave, $"{info.Studio} {info.ReleaseDateShort} {primaryActor}", 2, false);
                    }
                    else if (hasStudio && !string.IsNullOrEmpty(primaryActor))
                    {
                        TryAdd(plan.FirstWave, $"{info.Studio} {primaryActor}", 2, false);
                        if (hasCid && plan.FirstWave.All(q => !q.IncludeCid))
                        {
                            TryAdd(plan.FirstWave, $"{info.Studio} {primaryActor}", 1, true);
                        }
                    }
                    else if (hasStudio && hasDate && info.CoreTokens.Count >= 1)
                    {
                        var hint = string.Join(" ", info.CoreTokens.Take(2));
                        TryAdd(plan.FirstWave, $"{info.Studio} {info.ReleaseDateShort} {hint}", 2, false);
                    }

                    // ===== 第二波（日期 ±1 天 + NFO 演员兜底）=====
                    if (hasStudio && info.ReleaseDate.HasValue)
                    {
                        var prevDate = info.ReleaseDate.Value.AddDays(-1).ToString("yy.MM.dd", CultureInfo.InvariantCulture);
                        var nextDate = info.ReleaseDate.Value.AddDays(1).ToString("yy.MM.dd", CultureInfo.InvariantCulture);
                        TryAdd(plan.SecondWave, $"{compactStudio}.{prevDate}", 2, false);
                        TryAdd(plan.SecondWave, $"{compactStudio}.{nextDate}", 2, false);
                    }

                    if (hasStudio && !string.IsNullOrEmpty(primaryActor))
                    {
                        TryAdd(plan.SecondWave, $"{info.Studio} {primaryActor}", 3, false);
                    }

                    if (hasStudio && !string.IsNullOrEmpty(secondaryActor))
                    {
                        TryAdd(plan.SecondWave, $"{info.Studio} {secondaryActor}", 3, false);
                    }

                    if (hasStudio && !string.Equals(info.Studio, info.StudioSpaced, StringComparison.OrdinalIgnoreCase))
                    {
                        if (hasDate)
                        {
                            TryAdd(plan.SecondWave, $"{info.StudioSpaced} {info.ReleaseDateShort}", 3, false);
                        }
                        else if (!string.IsNullOrEmpty(primaryActor))
                        {
                            TryAdd(plan.SecondWave, $"{info.StudioSpaced} {primaryActor}", 3, false);
                        }
                    }

                    if (hasStudio && info.CoreTokens.Count >= 1)
                    {
                        var titleHint = string.Join(" ", info.CoreTokens.Take(3));
                        TryAdd(plan.SecondWave, $"{info.Studio} {titleHint}", 4, false);
                    }

                    if (!string.IsNullOrEmpty(info.CleanedTitle))
                    {
                        if (plan.FirstWave.Count == 0)
                        {
                            TryAdd(plan.FirstWave, info.CleanedTitle, 1, false);
                            if (hasCid) TryAdd(plan.FirstWave, info.CleanedTitle, 1, true);
                        }
                        else
                        {
                            TryAdd(plan.SecondWave, info.CleanedTitle, 4, false);
                        }
                    }

                    plan.SecondWave = plan.SecondWave.Take(6).ToList();
                }
                else
                {
                    var primary = !string.IsNullOrWhiteSpace(fallbackMovieName) ? fallbackMovieName : info.RawFileName;
                    if (!string.IsNullOrWhiteSpace(primary))
                    {
                        TryAdd(plan.FirstWave, primary, 1, false);
                        if (hasCid) TryAdd(plan.FirstWave, primary, 1, true);
                    }

                    if (!string.IsNullOrWhiteSpace(info.CleanedTitle) &&
                        !string.Equals(info.CleanedTitle, primary, StringComparison.OrdinalIgnoreCase))
                    {
                        TryAdd(plan.SecondWave, info.CleanedTitle, 2, false);
                    }
                }

                return plan;
            }

            public static List<RankedCandidate> RankCandidates(
                IEnumerable<ThunderCandidate> candidates,
                ParsedMediaInfo parsedInfo,
                string localVideoCid,
                long? videoDurationMs)
            {
                var ranked = new List<RankedCandidate>();

                foreach (var item in candidates)
                {
                    double score = 0;
                    var reasons = new List<string>();
                    var badges = new List<string>();
                    var subNameRaw = item.Name ?? string.Empty;
                    var subNameNormalized = NormalizeForCompare(subNameRaw);

                    // 1. CID 精确哈希匹配
                    var isCidMatch = !string.IsNullOrEmpty(localVideoCid) &&
                                     !string.IsNullOrEmpty(item.Cid) &&
                                     string.Equals(localVideoCid, item.Cid, StringComparison.OrdinalIgnoreCase);
                    if (isCidMatch)
                    {
                        score += 100;
                        reasons.Add("CID精确匹配");
                        badges.Add("CID");
                    }

                    // 2. 视频时长比对加权
                    double? durationDiffSec = null;
                    var durationHardConflict = false;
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
                            badges.Add($"时长{signedDiffSec:+0;-0;0}s");
                        }
                        else if (absDiffSec <= 15)
                        {
                            score += 35;
                            reasons.Add($"时长吻合({signedDiffSec:+0;-0;0}s)");
                            badges.Add($"时长{signedDiffSec:+0;-0;0}s");
                        }
                        else if (absDiffSec <= 35)
                        {
                            score += 18;
                            reasons.Add($"时长接近({signedDiffSec:+0;-0;0}s)");
                            badges.Add($"时长{signedDiffSec:+0;-0;0}s");
                        }
                        else if (absDiffSec <= 75)
                        {
                            score += 4;
                            reasons.Add($"时长偏差({signedDiffSec:+0;-0;0}s)");
                            badges.Add($"差{absDiffSec:0}s");
                        }
                        else if (signedDiffSec > 75)
                        {
                            score -= signedDiffSec > 180 ? 60 : 35;
                            durationHardConflict = signedDiffSec > 180;
                            reasons.Add($"字幕超长(+{signedDiffSec:0}s)");
                            badges.Add($"超长+{signedDiffSec:0}s");
                        }
                        else
                        {
                            if (ratio < 0.25)
                            {
                                score -= 55;
                                durationHardConflict = true;
                                reasons.Add($"疑似片段({signedDiffSec:0}s)");
                                badges.Add("疑似片段");
                            }
                            else if (ratio < 0.70)
                            {
                                score -= 30;
                                reasons.Add($"时长偏短({signedDiffSec:0}s)");
                                badges.Add($"偏短{signedDiffSec:0}s");
                            }
                            else
                            {
                                score -= 8;
                                reasons.Add($"末尾略短({signedDiffSec:0}s)");
                            }
                        }
                    }

                    // 3. 厂牌命中核对
                    var studioMatched = false;
                    if (!string.IsNullOrEmpty(parsedInfo.Studio))
                    {
                        var studioCompact = NormalizeForCompare(parsedInfo.Studio);
                        var studioSpaced = NormalizeForCompare(parsedInfo.StudioSpaced);
                        studioMatched =
                            IsStudioMatched(subNameNormalized, studioCompact) ||
                            (!string.Equals(studioCompact, studioSpaced, StringComparison.Ordinal) && IsStudioMatched(subNameNormalized, studioSpaced));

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

                    // 4. 发布日期核对（±1 天容错）
                    var dateExactMatched = false;
                    var dateNearMatched = false;
                    var dateConflicted = false;
                    if (!string.IsNullOrEmpty(parsedInfo.ReleaseDateShort))
                    {
                        var subDateMatch = ReleaseDateRegex.Match(subNameRaw);
                        if (subNameRaw.IndexOf(parsedInfo.ReleaseDateShort, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            subNameRaw.IndexOf(parsedInfo.ReleaseDateFull, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            subNameNormalized.IndexOf(parsedInfo.ReleaseDateCompact, StringComparison.Ordinal) >= 0)
                        {
                            dateExactMatched = true;
                            score += 35;
                            reasons.Add("日期命中");
                            badges.Add("日期准");
                        }
                        else if (subDateMatch.Success)
                        {
                            var subDate = TryParseDateFromMatch(subDateMatch);
                            if (parsedInfo.ReleaseDate.HasValue && subDate.HasValue)
                            {
                                var dayDiff = Math.Abs((subDate.Value.Date - parsedInfo.ReleaseDate.Value.Date).TotalDays);
                                if (dayDiff <= 1.0)
                                {
                                    dateNearMatched = true;
                                    score += 22;
                                    reasons.Add($"日期±1天({subDate.Value:yy.MM.dd})");
                                    badges.Add("日期±1天");
                                }
                                else
                                {
                                    dateConflicted = true;
                                    score -= 45;
                                    reasons.Add($"日期冲突({subDate.Value:yy.MM.dd})");
                                    badges.Add("日期冲突");
                                }
                            }
                            else
                            {
                                dateConflicted = true;
                                score -= 45;
                                reasons.Add($"日期冲突({subDateMatch.Value})");
                                badges.Add("日期冲突");
                            }
                        }
                    }

                    // 5. NFO 演员名命中核对
                    var actorMatched = false;
                    if (parsedInfo.NfoActors.Count > 0)
                    {
                        var fullActorHits = 0;
                        var partialActorHits = 0;

                        foreach (var actor in parsedInfo.NfoActors)
                        {
                            var actorCompact = NormalizeForCompare(actor);
                            if (actorCompact.Length >= 3 && subNameNormalized.IndexOf(actorCompact, StringComparison.Ordinal) >= 0)
                            {
                                fullActorHits++;
                                continue;
                            }

                            var parts = TokenizeMeaningfulWords(NormalizeSeparators(actor));
                            if (parts.Count >= 2 && parts.All(p => subNameNormalized.IndexOf(p.ToLowerInvariant(), StringComparison.Ordinal) >= 0))
                            {
                                fullActorHits++;
                            }
                            else if (parts.Any(p => p.Length >= 4 && subNameNormalized.IndexOf(p.ToLowerInvariant(), StringComparison.Ordinal) >= 0))
                            {
                                partialActorHits++;
                            }
                        }

                        if (fullActorHits > 0)
                        {
                            actorMatched = true;
                            score += Math.Min(34.0, 28.0 + (fullActorHits - 1) * 6.0);
                            reasons.Add($"NFO演员全中({fullActorHits})");
                            badges.Add("演员准");
                        }
                        else if (partialActorHits > 0)
                        {
                            actorMatched = true;
                            score += Math.Min(16.0, partialActorHits * 10.0);
                            reasons.Add("NFO演员部分命中");
                            badges.Add("演员近");
                        }
                    }

                    // 6. 文件名剩余核心词重合度
                    if (parsedInfo.CoreTokens.Count > 0)
                    {
                        var hitCount = 0;
                        foreach (var token in parsedInfo.CoreTokens)
                        {
                            if (subNameNormalized.IndexOf(token.ToLowerInvariant(), StringComparison.Ordinal) >= 0)
                            {
                                hitCount++;
                            }
                        }

                        if (hitCount > 0)
                        {
                            var hitRatio = (double)hitCount / parsedInfo.CoreTokens.Count;
                            var tokenScore = Math.Min(26.0, hitRatio * 20.0 + Math.Min(hitCount, 3) * 2.0);
                            score += tokenScore;
                            reasons.Add($"词命中{hitCount}/{parsedInfo.CoreTokens.Count}");
                        }
                    }

                    // 7. 基础加分
                    if (item.LangsText.IndexOf("简体", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        score += 12;
                    }
                    else if (IsChineseHint(item.LangsText) || IsChineseHint(subNameRaw))
                    {
                        score += 8;
                    }

                    var extLower = (item.Ext ?? string.Empty).TrimStart('.').ToLowerInvariant();
                    if (extLower == ASS || extLower == SRT)
                    {
                        score += 2;
                    }

                    if (item.NativeScore > 0)
                    {
                        score += Math.Min(5.0, item.NativeScore * 0.5);
                    }

                    if (item.MatchedTier == 1)
                    {
                        score += 3;
                    }

                    var isHighConfidence = isCidMatch ||
                        (!dateConflicted && !durationHardConflict &&
                         ((dateExactMatched && studioMatched && (!durationDiffSec.HasValue || durationDiffSec.Value <= 35)) ||
                          (dateNearMatched && studioMatched && (actorMatched || (durationDiffSec.HasValue && durationDiffSec.Value <= 20))) ||
                          (studioMatched && actorMatched && durationDiffSec.HasValue && durationDiffSec.Value <= 20) ||
                          (score >= 78 && durationDiffSec.HasValue && durationDiffSec.Value <= 15)));

                    var rounded = Math.Round(score, 1);
                    ranked.Add(new RankedCandidate(item)
                    {
                        BaseScore = rounded,
                        FinalScore = rounded,
                        IsCidMatch = isCidMatch,
                        IsHighConfidence = isHighConfidence,
                        FinalHashMatch = isCidMatch || isHighConfidence,
                        DateConflicted = dateConflicted,
                        DurationHardConflict = durationHardConflict,
                        DurationDiffSeconds = durationDiffSec,
                        ShortBadge = string.Join(" ", badges.Take(3)),
                        SummaryNote = $"初评:{rounded:0} ({(reasons.Count > 0 ? string.Join(", ", reasons) : "模糊匹配")})"
                    });
                }

                return ranked
                    .OrderByDescending(r => r.IsCidMatch)
                    .ThenByDescending(r => r.IsHighConfidence)
                    .ThenByDescending(r => r.BaseScore)
                    .ThenBy(r => r.DurationDiffSeconds ?? double.MaxValue)
                    .ToList();
            }

            /// <summary>
            /// 结合正文探测结果（文件大小 + 真实语言）进行二次加权、过滤与最终排序
            /// </summary>
            public static List<RankedCandidate> ApplyProbeResults(
                List<RankedCandidate> candidates,
                Dictionary<string, SubtitleProbeInfo> probeCache,
                bool isWesternPattern,
                bool isAutomatedSearch)
            {
                var output = new List<RankedCandidate>(candidates.Count);

                foreach (var item in candidates)
                {
                    SubtitleProbeInfo probe;
                    probeCache.TryGetValue(item.Candidate.Url, out probe);
                    item.ProbeInfo = probe;

                    var adjustedScore = item.BaseScore;
                    var finalHashMatch = item.IsCidMatch || item.IsHighConfidence;

                    if (probe != null && probe.ProbeSucceeded)
                    {
                        if (probe.IsInvalid)
                        {
                            adjustedScore -= 80;
                            finalHashMatch = false;
                        }
                        else if (probe.IsChinese)
                        {
                            adjustedScore += 25;
                            // 小于 1KB 的字幕通常是缺字或仅含广告行的残缺文件
                            if (probe.SizeBytes < 1024)
                            {
                                adjustedScore -= 15;
                            }
                        }
                        else if (probe.IsConfirmedNonChinese)
                        {
                            // Emby 请求中文时，实测非中文字幕重度降权且禁止触发自动下载哈希匹配
                            adjustedScore -= 60;
                            finalHashMatch = false;
                        }
                    }

                    item.FinalScore = Math.Round(adjustedScore, 1);
                    item.FinalHashMatch = finalHashMatch;

                    // 自动下载模式下：拦截无效文件、实测非中文字幕、以及欧美明显冲突项
                    if (isAutomatedSearch)
                    {
                        if (probe != null && (probe.IsInvalid || probe.IsConfirmedNonChinese))
                        {
                            continue;
                        }

                        if (isWesternPattern && !item.IsCidMatch)
                        {
                            if (item.DateConflicted || item.DurationHardConflict || item.BaseScore < 30)
                            {
                                continue;
                            }
                        }
                    }

                    output.Add(item);
                }

                return output
                    .OrderByDescending(r => r.ProbeInfo != null && r.ProbeInfo.IsChinese)
                    .ThenByDescending(r => r.FinalHashMatch)
                    .ThenByDescending(r => r.FinalScore)
                    .ThenBy(r => r.DurationDiffSeconds ?? double.MaxValue)
                    .ToList();
            }

            private static bool IsStudioMatched(string subNameNormalized, string studioCompact)
            {
                if (string.IsNullOrEmpty(studioCompact) || string.IsNullOrEmpty(subNameNormalized))
                {
                    return false;
                }

                var searchStart = 0;
                var studioEndsWithRaw = studioCompact.EndsWith("raw", StringComparison.Ordinal);

                while (searchStart < subNameNormalized.Length)
                {
                    var idx = subNameNormalized.IndexOf(studioCompact, searchStart, StringComparison.Ordinal);
                    if (idx < 0) return false;

                    var afterIdx = idx + studioCompact.Length;
                    if (!studioEndsWithRaw &&
                        afterIdx + 3 <= subNameNormalized.Length &&
                        string.Equals(subNameNormalized.Substring(afterIdx, 3), "raw", StringComparison.Ordinal))
                    {
                        searchStart = afterIdx;
                        continue;
                    }

                    return true;
                }

                return false;
            }

            private static DateTime? TryParseDateFromMatch(Match match)
            {
                if (match == null || !match.Success) return null;

                var y = match.Groups["year"].Value;
                var m = match.Groups["month"].Value;
                var d = match.Groups["day"].Value;
                var fullYear = y.Length == 2
                    ? (int.Parse(y, CultureInfo.InvariantCulture) >= 70 ? "19" + y : "20" + y)
                    : y;

                DateTime parsed;
                if (DateTime.TryParseExact(
                    $"{fullYear}-{m}-{d}",
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out parsed))
                {
                    return parsed;
                }

                return null;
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
                    if (Regex.IsMatch(token, @"^\d{1,4}$")) continue;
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
        #endregion
    }
}
