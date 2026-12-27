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

namespace Emby.MeiamSub.Thunder
{
    /// <summary>
    /// 迅雷看看字幕提供程序
    /// 负责与迅雷 API 进行交互，通过 CID (Content ID)、多级清洗关键词与视频时长比对精准匹配并下载字幕。
    /// </summary>
    public class ThunderProvider : ISubtitleProvider, IHasOrder
    {
        #region 变量声明
        public const string ASS = "ass";
        public const string SSA = "ssa";
        public const string SRT = "srt";

        protected readonly ILogger _logger;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly IHttpClient _httpClient;
        private readonly IServiceRoot _serviceRoot;

        private Plugin MainPlugin { get; set; }

        public int Order => 100;

        public string Name => "MeiamSub.Thunder";

        /// <summary>
        /// 支持电影、剧集
        /// </summary>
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

                // 1) 解析文件名特征：若原文件名符合欧美 Scene 命名，优先用原文件名解析（防止被中文刮削元数据覆盖）
                var parsedFromFile = WesternMatcher.ParseFilename(rawFileName);
                var parsedInfo = parsedFromFile.IsWesternPattern
                    ? parsedFromFile
                    : WesternMatcher.ParseFilename(movieName);

                var runtimeTicks = TryGetRuntimeTicks(request);
                var isAutomated = TryGetIsAutomated(request);

                _logger.Info(
                    "{0} Search | Parsed -> Western={1}, Studio={2}, Date={3}, Cleaned={4}, RuntimeSec={5}",
                    Name,
                    parsedInfo.IsWesternPattern,
                    parsedInfo.Studio,
                    parsedInfo.ReleaseDateShort,
                    parsedInfo.CleanedTitle,
                    runtimeTicks.HasValue ? (runtimeTicks.Value / TimeSpan.TicksPerSecond).ToString(CultureInfo.InvariantCulture) : "N/A");

                // 2) 生成多级查询列表（欧美片自动拆分为 厂牌.日期 / 厂牌+演员 / 清洗全名；普通片保持原有查询）
                var querySpecs = WesternMatcher.BuildMultiLevelQueries(parsedInfo, movieName, !string.IsNullOrEmpty(cid));

                // 3) 分两波并发查询并按时长与特征重排（命中高置信度时自动早停）
                var rankedResults = await SearchAndRankAsync(
                    querySpecs,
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

                    var langsDisplay = string.IsNullOrWhiteSpace(item.LangsText) ? "未知" : item.LangsText;

                    remoteSubtitles.Add(new RemoteSubtitleInfo()
                    {
                        Id = Base64Encode(_jsonSerializer.SerializeToString(new DownloadSubInfo
                        {
                            Url = item.Url,
                            Format = format,
                            Language = request.Language,
                            IsForced = request.IsForced
                        })),
                        Name = $"[MEIAMSUB] {item.Name} | {langsDisplay} | 迅雷",
                        Language = request.Language,
                        Author = "Meiam ",
                        ProviderName = $"{Name}",
                        Format = format,
                        Comment = $"Format : {format} | {ranked.SummaryNote}",
                        IsHashMatch = ranked.IsCidMatch || ranked.IsHighConfidence,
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

        private async Task<List<RankedCandidate>> SearchAndRankAsync(
            List<ThunderQuerySpec> querySpecs,
            ParsedMediaInfo parsedInfo,
            string localVideoCid,
            long? videoRuntimeTicks,
            bool isAutomatedSearch,
            CancellationToken cancellationToken)
        {
            var mergedByUrl = new Dictionary<string, ThunderCandidate>(StringComparer.OrdinalIgnoreCase);
            long? videoDurationMs = (videoRuntimeTicks.HasValue && videoRuntimeTicks.Value > 0)
                ? (long?)(videoRuntimeTicks.Value / TimeSpan.TicksPerMillisecond)
                : null;

            // 第一波：前 3 个高优先级查询（含纯片名 + CID 辅助）并发执行
            var firstWave = querySpecs.Take(3).ToList();
            var secondWave = querySpecs.Skip(3).ToList();

            await ExecuteWaveAsync(firstWave, localVideoCid, mergedByUrl, cancellationToken);

            var currentRanked = WesternMatcher.RankCandidates(
                mergedByUrl.Values, parsedInfo, localVideoCid, videoDurationMs, isAutomatedSearch);

            // 若第一波已经命中 CID 或高置信度匹配，直接早停，不再发多余请求
            var hasStrongHit = currentRanked.Any(r => r.IsCidMatch || r.IsHighConfidence);
            if (!hasStrongHit && secondWave.Count > 0)
            {
                await ExecuteWaveAsync(secondWave, localVideoCid, mergedByUrl, cancellationToken);
                currentRanked = WesternMatcher.RankCandidates(
                    mergedByUrl.Values, parsedInfo, localVideoCid, videoDurationMs, isAutomatedSearch);
            }

            return currentRanked;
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
                    var data = stream.ToArray();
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

        #region 内部方法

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
            if (string.IsNullOrEmpty(filePath) ||
                filePath.Contains("://") ||
                filePath.StartsWith("smb://", StringComparison.OrdinalIgnoreCase) ||
                filePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                filePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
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

        #region 欧美精准匹配与时长重排引擎（内置，免改 csproj）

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
            public string ReleaseDateShort { get; set; } = string.Empty;
            public string ReleaseDateFull { get; set; } = string.Empty;
            public string ReleaseDateCompact { get; set; } = string.Empty;
            public List<string> CoreTokens { get; set; } = new List<string>();
            public bool IsWesternPattern { get; set; }
        }

        private sealed class ThunderQuerySpec
        {
            public string Keyword { get; set; } = string.Empty;
            public int Tier { get; set; }
            public bool IncludeCid { get; set; }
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
            public double FinalScore { get; set; }
            public bool IsCidMatch { get; set; }
            public bool IsHighConfidence { get; set; }
            public double? DurationDiffSeconds { get; set; }
            public string SummaryNote { get; set; } = string.Empty;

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
                    var y = dateMatch.Groups["year"].Value;
                    var m = dateMatch.Groups["month"].Value;
                    var d = dateMatch.Groups["day"].Value;

                    var shortYear = y.Length == 4 ? y.Substring(2, 2) : y;
                    var fullYear = y.Length == 2
                        ? (int.Parse(y, CultureInfo.InvariantCulture) >= 70 ? "19" + y : "20" + y)
                        : y;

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

            public static List<ThunderQuerySpec> BuildMultiLevelQueries(ParsedMediaInfo info, string fallbackMovieName, bool hasCid)
            {
                var queries = new List<ThunderQuerySpec>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                void TryAdd(string keyword, int tier, bool includeCid)
                {
                    var k = Regex.Replace(keyword ?? string.Empty, @"\s+", " ").Trim();
                    var dedupeKey = $"{k}|{(includeCid ? "1" : "0")}";
                    if (k.Length < 2 || !seen.Add(dedupeKey))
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

                    // Tier 1：最精准的 厂牌.YY.MM.DD（同时发纯名称与带 CID 两条，互不干扰）
                    if (hasStudio && hasDate)
                    {
                        var compactStudio = info.Studio.Replace(" ", ".");
                        var t1 = $"{compactStudio}.{info.ReleaseDateShort}";
                        TryAdd(t1, 1, false);
                        if (hasCid) TryAdd(t1, 1, true);
                    }

                    // Tier 2：厂牌 + 日期 + 主演员名
                    if (hasStudio && hasDate && info.CoreTokens.Count >= 1)
                    {
                        var actorHint = string.Join(" ", info.CoreTokens.Take(2));
                        TryAdd($"{info.Studio} {info.ReleaseDateShort} {actorHint}", 2, false);
                    }

                    // Tier 3：厂牌 + 演员名（应对上传者未写日期或改写年份的情况）
                    if (hasStudio && info.CoreTokens.Count >= 1)
                    {
                        var actorHint = string.Join(" ", info.CoreTokens.Take(3));
                        TryAdd($"{info.Studio} {actorHint}", 3, false);

                        if (!string.Equals(info.Studio, info.StudioSpaced, StringComparison.OrdinalIgnoreCase))
                        {
                            TryAdd(hasDate
                                ? $"{info.StudioSpaced} {info.ReleaseDateShort}"
                                : $"{info.StudioSpaced} {actorHint}", 3, false);
                        }
                    }

                    // Tier 4：清洗后完整标题兜底
                    if (!string.IsNullOrEmpty(info.CleanedTitle))
                    {
                        TryAdd(info.CleanedTitle, 4, false);
                        if (hasCid && queries.All(q => !q.IncludeCid))
                        {
                            TryAdd(info.CleanedTitle, 1, true);
                        }
                    }
                }
                else
                {
                    // 非欧美片：优先保持与原版完全一致的查询词，仅补充清洗词和 CID 兜底
                    var primary = !string.IsNullOrWhiteSpace(fallbackMovieName) ? fallbackMovieName : info.RawFileName;
                    if (!string.IsNullOrWhiteSpace(primary))
                    {
                        TryAdd(primary, 1, false);
                        if (hasCid) TryAdd(primary, 1, true);
                    }

                    if (!string.IsNullOrWhiteSpace(info.CleanedTitle) &&
                        !string.Equals(info.CleanedTitle, primary, StringComparison.OrdinalIgnoreCase))
                    {
                        TryAdd(info.CleanedTitle, 2, false);
                    }
                }

                return queries.Take(6).ToList();
            }

            public static List<RankedCandidate> RankCandidates(
                IEnumerable<ThunderCandidate> candidates,
                ParsedMediaInfo parsedInfo,
                string localVideoCid,
                long? videoDurationMs,
                bool isAutomatedSearch)
            {
                var ranked = new List<RankedCandidate>();

                foreach (var item in candidates)
                {
                    double score = 0;
                    var reasons = new List<string>();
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
                            score -= signedDiffSec > 180 ? 60 : 35;
                            durationHardConflict = signedDiffSec > 180;
                            reasons.Add($"字幕超长(+{signedDiffSec:0}s)");
                        }
                        else
                        {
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

                    // 3. 厂牌命中核对
                    var studioMatched = false;
                    if (!string.IsNullOrEmpty(parsedInfo.Studio))
                    {
                        var studioCompact = NormalizeForCompare(parsedInfo.Studio);
                        var studioSpaced = NormalizeForCompare(parsedInfo.StudioSpaced);
                        studioMatched =
                            (!string.IsNullOrEmpty(studioCompact) && subNameNormalized.IndexOf(studioCompact, StringComparison.Ordinal) >= 0) ||
                            (!string.IsNullOrEmpty(studioSpaced) && subNameNormalized.IndexOf(studioSpaced, StringComparison.Ordinal) >= 0);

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

                    // 4. 发布日期核对（命中重奖，冲突重罚）
                    var dateMatched = false;
                    var dateConflicted = false;
                    if (!string.IsNullOrEmpty(parsedInfo.ReleaseDateShort))
                    {
                        var subDateMatch = ReleaseDateRegex.Match(subNameRaw);
                        if (subNameRaw.IndexOf(parsedInfo.ReleaseDateShort, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            subNameRaw.IndexOf(parsedInfo.ReleaseDateFull, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            subNameNormalized.IndexOf(parsedInfo.ReleaseDateCompact, StringComparison.Ordinal) >= 0)
                        {
                            dateMatched = true;
                            score += 35;
                            reasons.Add("日期命中");
                        }
                        else if (subDateMatch.Success)
                        {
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

                    // 5. 演员名与场景标题核心词重合度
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
                            var tokenScore = Math.Min(30.0, hitRatio * 24.0 + Math.Min(hitCount, 3) * 2.0);
                            score += tokenScore;
                            reasons.Add($"词命中{hitCount}/{parsedInfo.CoreTokens.Count}");
                        }
                    }

                    // 6. 语言、格式与原生评分微调（保留原版偏好简体中文习惯）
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

                    // 欧美片在自动下载模式下过滤掉明确日期冲突、时长严重冲突或低分误匹配
                    if (isAutomatedSearch && parsedInfo.IsWesternPattern && !isCidMatch)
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

                    ranked.Add(new RankedCandidate(item)
                    {
                        FinalScore = Math.Round(score, 1),
                        IsCidMatch = isCidMatch,
                        IsHighConfidence = isHighConfidence,
                        DurationDiffSeconds = durationDiffSec,
                        SummaryNote = $"匹配分:{score:0} ({(reasons.Count > 0 ? string.Join(", ", reasons) : "模糊匹配")})"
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
