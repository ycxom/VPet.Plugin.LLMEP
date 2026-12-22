#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VPet.Plugin.LLMEP.Utils;

namespace VPet.Plugin.LLMEP.Services
{
    /// <summary>
    /// 在线网络表情包管理器
    /// 负责管理在线表情包的搜索、缓存和显示
    /// </summary>
    public class OnlineStickerManager : IDisposable
    {
        private readonly ImageMgr _imageMgr;
        private sealed record Server(OnlineStickerService Service, OnlineStickerImageCache Cache, string? CacheScope);

        private readonly object _configurationLock = new();
        private volatile Server? _server;
        private bool _disposed;
        private readonly Random _random;

        // 配置参数
        public bool IsEnabled { get; private set; }
        public bool UseBuiltInCredentials { get; private set; }
        public string ServiceUrl { get; private set; } = "";
        public string ApiKey { get; private set; } = "";
        public int TagCount { get; private set; }
        public int CacheDurationMinutes { get; private set; }
        public int DisplayDurationSeconds { get; private set; }

        public OnlineStickerManager(ImageMgr imageMgr) : this(imageMgr, new OnlineStickerSettings())
        {
        }

        internal OnlineStickerManager(ImageMgr imageMgr, OnlineStickerSettings settings)
        {
            _imageMgr = imageMgr ?? throw new ArgumentNullException(nameof(imageMgr));
            _random = new Random();
            UpdateConfiguration(settings);

            Logger.Info("OnlineStickerManager", "在线表情包管理器已初始化");
        }

        /// <summary>
        /// 更新配置
        /// </summary>
        internal void UpdateConfiguration(OnlineStickerSettings settings)
            => UpdateConfiguration(settings.IsEnabled, settings.UseBuiltInCredentials, settings.ServiceUrl,
                settings.ApiKey, settings.TagCount, settings.CacheDurationMinutes, settings.DisplayDurationSeconds);

        public void UpdateConfiguration(bool isEnabled, bool useBuiltInCredentials,
            string serviceUrl, string apiKey, int tagCount, int cacheDurationMinutes, int displayDurationSeconds)
        {
            var normalizedUrl = OnlineStickerService.NormalizeServiceUrl(serviceUrl);
            apiKey = apiKey?.Trim() ?? "";
            Server? retired = null;
            lock (_configurationLock)
            {
                if (_disposed) return;

                var server = _server;
                if (server is null || UseBuiltInCredentials != useBuiltInCredentials ||
                    (!useBuiltInCredentials && (ServiceUrl != normalizedUrl || ApiKey != apiKey)))
                {
                    string? cacheScope = useBuiltInCredentials ? null : normalizedUrl;
                    var cache = server is not null && server.CacheScope == cacheScope
                        ? server.Cache : new OnlineStickerImageCache(cacheScope);
                    var service = new OnlineStickerService(
                        useBuiltInCredentials ? OnlineStickerCredentials.GetBuiltInServiceUrl() : serviceUrl,
                        useBuiltInCredentials ? OnlineStickerCredentials.GetBuiltInApiKey() : apiKey,
                        useBuiltInCredentials);
                    retired = server;
                    server = new Server(service, cache, cacheScope);
                }

                UseBuiltInCredentials = useBuiltInCredentials;
                ServiceUrl = normalizedUrl;
                ApiKey = apiKey;
                TagCount = Math.Clamp(tagCount, 1, 100);
                CacheDurationMinutes = Math.Max(1, cacheDurationMinutes);
                DisplayDurationSeconds = Math.Clamp(displayDurationSeconds, 1, 60);
                IsEnabled = isEnabled;
                _server = server;
            }
            retired?.Service.Dispose();

            Logger.Info("OnlineStickerManager", $"配置已更新: 启用={IsEnabled}, 内置凭证={UseBuiltInCredentials}, 标签数量={TagCount}");
        }

        /// <summary>
        /// 测试服务连接
        /// </summary>
        public async Task<bool> TestConnectionAsync()
        {
            var server = _server;
            if (!IsEnabled || server is null)
            {
                Logger.Warning("OnlineStickerManager", "在线表情包功能未启用");
                return false;
            }

            try
            {
                Logger.Info("OnlineStickerManager", "开始测试服务连接");
                bool result = await server.Service.HealthCheckAsync();
                if (server != _server) return false;

                if (result)
                {
                    Logger.Info("OnlineStickerManager", "服务连接测试成功");
                }
                else
                {
                    Logger.Warning("OnlineStickerManager", $"服务连接测试失败: {server.Service.LastError}");
                }

                return result;
            }
            catch (Exception ex)
            {
                Logger.Error("OnlineStickerManager", $"测试服务连接时出现异常: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 获取可用标签列表
        /// </summary>
        public Task<List<string>> GetAvailableTagsAsync() => GetAvailableTagsAsync(_server);

        private async Task<List<string>> GetAvailableTagsAsync(Server? server)
        {
            if (!IsEnabled || server is null)
            {
                return new List<string>();
            }

            try
            {
                var cacheDuration = TimeSpan.FromMinutes(CacheDurationMinutes);
                var tags = await server.Service.GetCachedTagsAsync(cacheDuration);
                if (server != _server) return new List<string>();

                if (tags.Count > 0)
                {
                    Logger.Debug("OnlineStickerManager", $"获取到 {tags.Count} 个可用标签");
                    return tags;
                }
            }
            catch (Exception ex)
            {
                Logger.Error("OnlineStickerManager", $"获取可用标签失败: {ex.Message}");
            }

            // 服务实例没有缓存的标签时，使用当前图库已下载图片的标签。
            if (server != _server) return new List<string>();
            var offlineTags = server.Cache.GetAllCachedTags();
            if (offlineTags.Count > 0)
            {
                Logger.Debug("OnlineStickerManager", $"服务端不可用，使用离线缓存标签: {offlineTags.Count} 个");
            }
            return offlineTags;
        }

        /// <summary>
        /// 根据情感搜索并显示表情包
        /// </summary>
        /// <param name="interrupt">true=顶掉当前表情包；false=当前有表情包就放弃（自动触发，连搜索都省掉）</param>
        public Task<bool> SearchAndDisplayStickerAsync(string emotion, List<string>? additionalTags = null, bool interrupt = true)
            => SearchAndDisplayStickerAsync(_server, emotion, additionalTags, interrupt);

        private async Task<bool> SearchAndDisplayStickerAsync(Server? server, string emotion, List<string>? additionalTags, bool interrupt)
        {
            if (!IsEnabled || server is null || server != _server)
            {
                Logger.Debug("OnlineStickerManager", "在线表情包功能未启用，跳过搜索");
                return false;
            }

            if (!interrupt && _imageMgr.IsStickerBusy)
            {
                Logger.Debug("OnlineStickerManager", "已有表情包在显示，跳过本次自动搜索");
                return false;
            }

            // 构建搜索查询
            var searchTags = new List<string> { emotion };
            if (additionalTags != null && additionalTags.Count > 0)
            {
                searchTags.AddRange(additionalTags);
            }

            string separator = server.CacheScope is null ? ", " : " ";
            string query = string.Join(separator, searchTags.Where(tag => !string.IsNullOrWhiteSpace(tag)).Select(tag => tag.Trim()));

            try
            {
                Logger.Info("OnlineStickerManager", $"开始搜索表情包: 情感={emotion}");
                Logger.Debug("OnlineStickerManager", $"搜索查询: {query}");

                // 执行搜索
                var response = await server.Service.SearchAsync(query, limit: 1, minScore: 0.2);
                if (server != _server) return false;

                if (response?.Success == true && response.Results?.Count > 0)
                {
                    var result = response.Results.OrderByDescending(r => r.Score).First();
                    Logger.Info("OnlineStickerManager", $"找到匹配的表情包: {result.Id}, 分数: {result.Score:F2}");

                    // 按需获取图片数据（缓存优先，未命中再向服务端请求原始二进制，不走 Base64）
                    if (!string.IsNullOrWhiteSpace(result.Id))
                    {
                        var tags = GetResultTags(result);
                        var imageBytes = await GetImageBytesAsync(server, result.Id, tags);
                        if (server != _server) return false;

                        // /api/image 可能因服务端 API Key 权限未开放该端点而返回 403；
                        // 退化为旧的内联 Base64 方式，保证功能不因服务端权限配置问题而中断
                        if (imageBytes == null)
                        {
                            Logger.Warning("OnlineStickerManager", $"直接下载图片失败，回退到内联 Base64 方式: {result.Id}");
                            imageBytes = await GetImageBytesViaBase64FallbackAsync(server, query, result.Id);
                        }

                        if (server == _server && IsEnabled && imageBytes != null && await DisplayImageBytesAsync(imageBytes, interrupt))
                        {
                            return true;
                        }
                    }
                    else
                    {
                        Logger.Warning("OnlineStickerManager", "搜索结果缺少图片 id");
                    }
                }
                else
                {
                    Logger.Info("OnlineStickerManager", $"未找到匹配的表情包: {response?.Error ?? "无结果"}");
                }
            }
            catch (Exception ex)
            {
                Logger.Error("OnlineStickerManager", $"搜索并显示表情包失败: {ex.Message}");
            }

            // 服务端不可达、无匹配结果或下载失败时，尝试从本地 Temp 缓存离线检索
            return server == _server && IsEnabled && await TryDisplayFromOfflineCacheAsync(server, searchTags, interrupt);
        }

        /// <summary>
        /// 离线兜底：服务端不可用时，按标签在本地磁盘缓存里挑一张之前缓存过的图片显示
        /// </summary>
        private async Task<bool> TryDisplayFromOfflineCacheAsync(Server server, List<string> searchTags, bool interrupt)
        {
            if (!server.Cache.TryFindOffline(searchTags, out var offlineId, out var offlineBytes) || offlineBytes == null || server != _server)
            {
                return false;
            }

            Logger.Info("OnlineStickerManager", $"服务端不可用，命中本地离线缓存: {offlineId}");
            return await DisplayImageBytesAsync(offlineBytes, interrupt);
        }

        /// <summary>
        /// 根据标签搜索并显示表情包
        /// </summary>
        public async Task<bool> SearchAndDisplayStickerByTagsAsync(params string[] tags)
        {
            if (!IsEnabled || tags == null || tags.Length == 0)
            {
                return false;
            }

            string query = string.Join(", ", tags);
            Logger.Info("OnlineStickerManager", $"根据标签搜索表情包: {query}");

            return await SearchAndDisplayStickerAsync(tags[0], tags.Skip(1).ToList());
        }

        /// <summary>
        /// 显示随机表情包
        /// </summary>
        /// <param name="interrupt">true=顶掉当前表情包；false=当前有表情包就放弃</param>
        public async Task<bool> DisplayRandomStickerAsync(bool interrupt = true)
        {
            var server = _server;
            if (!IsEnabled || server is null)
            {
                return false;
            }

            if (!interrupt && _imageMgr.IsStickerBusy)
            {
                Logger.Debug("OnlineStickerManager", "已有表情包在显示，跳过本次随机表情包");
                return false;
            }

            try
            {
                Logger.Info("OnlineStickerManager", "开始显示随机表情包");

                // 自建 IVS 可直接随机取图，只有旧服务或未开放该权限时才走标签搜索。
                if (server.CacheScope is not null)
                {
                    var response = await server.Service.GetRandomAsync();
                    if (server != _server || !IsEnabled) return false;
                    var result = response?.Success == true ? response.Results?.FirstOrDefault() : null;
                    if (result?.Id is { Length: > 0 } id)
                    {
                        var tags = GetResultTags(result);
                        var bytes = CacheInlineImage(server, id, result.Base64, tags)
                            ?? await GetImageBytesAsync(server, id, tags);
                        if (server != _server || !IsEnabled) return false;
                        if (bytes is not null) return await DisplayImageBytesAsync(bytes, interrupt);
                    }
                }

                var availableTags = await GetAvailableTagsAsync(server);
                if (availableTags.Count == 0)
                {
                    Logger.Warning("OnlineStickerManager", "没有可用的标签");
                    return false;
                }

                // 随机选择标签
                var selectedTags = SelectRandomTags(availableTags, Math.Min(3, TagCount));
                if (selectedTags.Count == 0)
                {
                    Logger.Warning("OnlineStickerManager", "未能选择到标签");
                    return false;
                }

                Logger.Debug("OnlineStickerManager", $"随机选择的标签: {string.Join(", ", selectedTags)}");

                // 搜索并显示
                return await SearchAndDisplayStickerAsync(server, selectedTags[0], selectedTags.Skip(1).ToList(), interrupt);
            }
            catch (Exception ex)
            {
                Logger.Error("OnlineStickerManager", $"显示随机表情包失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 按需获取图片数据：本地磁盘缓存命中则直接返回，否则向服务端请求原始二进制并写入缓存
        /// </summary>
        private async Task<byte[]?> GetImageBytesAsync(Server server, string id, List<string>? tags)
        {
            if (server.Cache.TryGet(id, out var cached))
            {
                Logger.Debug("OnlineStickerManager", $"使用本地缓存图片: {id}");
                return cached;
            }

            var (bytes, contentType) = await server.Service.GetImageAsync(id);
            if (server != _server) return null;
            if (bytes == null || bytes.Length == 0)
            {
                Logger.Warning("OnlineStickerManager", $"下载图片失败: {id}, {server.Service.LastError}");
                return null;
            }

            server.Cache.Save(id, bytes, contentType, tags);
            return bytes;
        }

        /// <summary>
        /// 原图下载失败时重新搜索内联图片，优先显示同一图片，其次使用相关的备选结果。
        /// </summary>
        private async Task<byte[]?> GetImageBytesViaBase64FallbackAsync(Server server, string query, string id)
        {
            try
            {
                var response = await server.Service.SearchAsync(query, limit: 5, minScore: 0.2, includeBase64: true);
                if (server != _server || response?.Success != true || response.Results is null)
                    return null;

                foreach (var result in response.Results.OrderByDescending(r => r.Id == id).ThenByDescending(r => r.Score))
                {
                    if (string.IsNullOrWhiteSpace(result.Id) || (result.Id != id && result.Score < 0.2))
                        continue;

                    var bytes = CacheInlineImage(server, result.Id, result.Base64, GetResultTags(result));
                    if (bytes is not null)
                        return bytes;
                }

                Logger.Warning("OnlineStickerManager", $"Base64回退未能取到图片: {id}");
                return null;
            }
            catch (Exception ex)
            {
                Logger.Error("OnlineStickerManager", $"Base64回退失败: {ex.Message}");
                return null;
            }
        }

        private static List<string> GetResultTags(SearchResult result) =>
            (result.Tags ?? Enumerable.Empty<string>())
                .Concat(result.Characters?.Select(character => character.Name).OfType<string>() ?? Enumerable.Empty<string>())
                .Where(tag => !string.IsNullOrWhiteSpace(tag))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        private static byte[]? CacheInlineImage(Server server, string id, string? base64, List<string>? tags)
        {
            if (string.IsNullOrWhiteSpace(base64)) return null;
            var comma = base64.IndexOf(',');
            try
            {
                var bytes = Convert.FromBase64String(base64[(comma + 1)..]);
                if (bytes.Length == 0) return null;
                server.Cache.Save(id, bytes, null, tags);
                return bytes;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        /// <summary>
        /// 显示图片二进制数据。解码、显示、到点隐藏都交给 ImageMgr 的统一入口，
        /// 这里不再自己持有 GIF 流——以前共享的 _currentGifStream 会在两轮显示重叠时互相释放。
        /// </summary>
        private Task<bool> DisplayImageBytesAsync(byte[] imageBytes, bool interrupt)
        {
            Logger.Debug("OnlineStickerManager", $"开始显示图片，字节数: {imageBytes.Length}");
            return _imageMgr.ShowStickerBytesAsync(imageBytes, DisplayDurationSeconds * 1000, interrupt, "在线表情包");
        }

        /// <summary>
        /// 随机选择指定数量的标签
        /// </summary>
        private List<string> SelectRandomTags(List<string> allTags, int count)
        {
            if (allTags.Count <= count)
            {
                return new List<string>(allTags);
            }

            var selected = new HashSet<string>();
            var shuffled = allTags.OrderBy(_ => _random.Next()).ToList();

            foreach (var tag in shuffled)
            {
                if (selected.Count >= count)
                    break;
                selected.Add(tag);
            }

            return selected.ToList();
        }

        /// <summary>
        /// 获取系统提示词补充（用于注入 prompt）
        /// </summary>
        public async Task<string> GetSystemPromptAdditionAsync()
        {
            if (!IsEnabled)
            {
                return string.Empty;
            }

            try
            {
                var availableTags = await GetAvailableTagsAsync();
                if (availableTags.Count == 0)
                {
                    return string.Empty;
                }

                // 随机选择标签用于提示词
                var selectedTags = SelectRandomTags(availableTags, TagCount);
                if (selectedTags.Count == 0)
                {
                    return string.Empty;
                }

                var tagsStr = string.Join(", ", selectedTags);
                return $@"
[在线网络表情包库]
你可以使用在线网络表情包库发送网络表情包来增强对话表现力。
可用标签: {tagsStr}
使用方法: 当需要表达情感时，系统会自动根据情感分析结果搜索合适的在线表情包。
提示: 组合多个标签可以更精准地匹配表情包。在线表情包库包含丰富的网络表情资源。
";
            }
            catch (Exception ex)
            {
                Logger.Error("OnlineStickerManager", $"获取系统提示词补充失败: {ex.Message}");
                return string.Empty;
            }
        }

        /// <summary>
        /// 获取服务统计信息
        /// </summary>
        public async Task<(int totalImages, int indexedImages)> GetStatsAsync()
        {
            var server = _server;
            if (!IsEnabled || server is null)
            {
                return (0, 0);
            }

            try
            {
                var stats = await server.Service.GetStatsAsync();
                if (server == _server && stats?.Success == true)
                {
                    return (stats.TotalImages, stats.IndexedImages);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("OnlineStickerManager", $"获取统计信息失败: {ex.Message}");
            }

            return (0, 0);
        }

        public void Dispose()
        {
            Server? server;
            lock (_configurationLock)
            {
                if (_disposed) return;
                _disposed = true;
                server = _server;
                _server = null;
                IsEnabled = false;
            }
            server?.Service.Dispose();
            Logger.Info("OnlineStickerManager", "在线表情包管理器已释放");
        }
    }
}
