#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using VPet.Plugin.LLMEP.Utils;

namespace VPet.Plugin.LLMEP.Services
{
    /// <summary>
    /// 在线网络表情包库服务
    /// 基于 StickerPlugin 的 API 实现
    /// </summary>
    public class OnlineStickerService : IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly string _baseUrl;
        private readonly string? _apiKey;
        private readonly bool _useBuiltInCredentials;
        private volatile bool _preferBearer;
        private List<string>? _cachedTags;
        private DateTime _cacheTime = DateTime.MinValue;

        public string? LastError { get; private set; }

        public OnlineStickerService(string baseUrl, string? apiKey = null, bool useBuiltInCredentials = true)
        {
            _baseUrl = NormalizeServiceUrl(baseUrl);
            _apiKey = apiKey?.Trim();
            _useBuiltInCredentials = useBuiltInCredentials;
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

            if (!string.IsNullOrEmpty(_apiKey) && _useBuiltInCredentials)
            {
                _httpClient.DefaultRequestHeaders.Add("X-API-Key", _apiKey);
            }
        }

        internal static string NormalizeServiceUrl(string? baseUrl)
        {
            var url = (baseUrl ?? "").Trim().TrimEnd('/');
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)) return url;
            var path = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            return uri.AbsolutePath.TrimEnd('/').EndsWith("/api", StringComparison.Ordinal)
                ? path[..^4] : path;
        }

        private async Task<HttpResponseMessage> SendAsync(string endpoint, string json)
        {
            async Task<HttpResponseMessage> SendOnceAsync(bool bearer)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + endpoint)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                if (_useBuiltInCredentials)
                    return await AuthenticatedServiceTransport.SendAsync(_httpClient, request);

                if (!string.IsNullOrEmpty(_apiKey))
                {
                    if (bearer) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                    else request.Headers.Add("X-API-Key", _apiKey);
                }
                return await _httpClient.SendAsync(request);
            }

            bool bearer = _preferBearer;
            var response = await SendOnceAsync(bearer);
            if (_useBuiltInCredentials || bearer || string.IsNullOrEmpty(_apiKey) || response.StatusCode != HttpStatusCode.Unauthorized)
                return response;

            try
            {
                // IVS 启用管理面板登录时也会用 LOGIN_REQUIRED 表示未收到凭证。
                if (await ReadErrorCodeAsync(response) is not ("AUTH_REQUIRED" or "LOGIN_REQUIRED")) return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }

            response.Dispose();
            response = await SendOnceAsync(true);
            if (response.IsSuccessStatusCode) _preferBearer = true;
            return response;
        }

        /// <summary>
        /// 用真实的受权限控制接口检查连接，兼容只开放搜索或随机取图的自定义密钥。
        /// </summary>
        public async Task<bool> HealthCheckAsync()
        {
            try
            {
                LastError = null;
                var (stats, status) = await PostWithStatusAsync<object, StatsResponse>("/api/stats", new { });
                if (stats?.Success == true) return true;
                if (_useBuiltInCredentials || !IsUnavailableEndpoint(status))
                {
                    LastError ??= string.IsNullOrEmpty(stats?.Error) ? "服务返回失败" : stats.Error;
                    return false;
                }

                var (search, searchStatus) = await PostWithStatusAsync<SearchRequest, SearchResponse>("/api/search",
                    new SearchRequest { Query = "表情包", Limit = 1 });
                if (search?.Success == true)
                {
                    LastError = null;
                    return true;
                }
                if (!IsUnavailableEndpoint(searchStatus)) return false;

                if ((await GetRandomAsync(includeBase64: false))?.Success != true) return false;
                LastError = null;
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error("OnlineStickerService", $"健康检查失败: {ex.Message}");
                return false;
            }
        }

        private static bool IsUnavailableEndpoint(HttpStatusCode? status) => status is
            HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed;

        /// <summary>
        /// 搜索表情包
        /// 不请求 Base64 数据，避免服务端把图片内联进搜索响应造成额外带宽消耗；
        /// 命中结果后按 <see cref="GetImageAsync"/> 用 id 单独获取原始二进制数据
        /// </summary>
        public async Task<SearchResponse?> SearchAsync(string query, int limit = 1, double minScore = 0.2, bool includeBase64 = false)
        {
            try
            {
                var request = new SearchRequest
                {
                    Query = query,
                    Limit = limit,
                    MinScore = minScore,
                    IncludeBase64 = includeBase64,
                    Random = _useBuiltInCredentials && !includeBase64
                };

                Logger.Debug("OnlineStickerService", $"搜索表情包: {query}, 限制: {limit}, 最小分数: {minScore}");
                var response = await PostAsync<SearchRequest, SearchResponse>("/api/search", request);

                if (response?.Success == true)
                {
                    Logger.Info("OnlineStickerService", $"搜索成功，找到 {response.Results?.Count ?? 0} 个结果");
                }
                else
                {
                    Logger.Warning("OnlineStickerService", $"搜索失败: {response?.Error ?? "未知错误"}");
                }

                return response;
            }
            catch (Exception ex)
            {
                Logger.Error("OnlineStickerService", $"搜索表情包失败: {ex.Message}");
                return null;
            }
        }

        internal Task<SearchResponse?> GetRandomAsync(bool includeBase64 = true)
            => PostAsync<object, SearchResponse>("/api/random", new { limit = 1, includeBase64 });

        /// <summary>
        /// 获取所有标签
        /// </summary>
        public async Task<TagsResponse?> GetTagsAsync()
        {
            try
            {
                Logger.Debug("OnlineStickerService", "获取标签列表");
                var response = await PostAsync<object, TagsResponse>("/api/tags", new { });

                if (response?.Success == true)
                {
                    Logger.Info("OnlineStickerService", $"获取标签成功，共 {response.Tags?.Count ?? 0} 个标签");
                }
                else
                {
                    Logger.Warning("OnlineStickerService", $"获取标签失败: {response?.Error ?? "未知错误"}");
                }

                return response;
            }
            catch (Exception ex)
            {
                Logger.Error("OnlineStickerService", $"获取标签失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 获取缓存的标签（带缓存机制）
        /// </summary>
        public async Task<List<string>> GetCachedTagsAsync(TimeSpan cacheDuration)
        {
            if (_cachedTags != null && DateTime.Now - _cacheTime < cacheDuration)
            {
                Logger.Debug("OnlineStickerService", $"使用缓存的标签，共 {_cachedTags.Count} 个");
                return _cachedTags;
            }

            var response = await GetTagsAsync();
            if (response?.Success == true)
            {
                _cachedTags = (response.Tags ?? Enumerable.Empty<string>())
                    .Concat(response.Characters ?? Enumerable.Empty<string>())
                    .Where(tag => !string.IsNullOrWhiteSpace(tag))
                    .Select(tag => tag.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                _cacheTime = DateTime.Now;
                Logger.Info("OnlineStickerService", $"标签缓存已更新，共 {_cachedTags.Count} 个");
                return _cachedTags;
            }

            return _cachedTags ?? new List<string>();
        }

        /// <summary>
        /// 清除标签缓存
        /// </summary>
        public void InvalidateCache()
        {
            _cachedTags = null;
            _cacheTime = DateTime.MinValue;
            Logger.Debug("OnlineStickerService", "标签缓存已清除");
        }

        /// <summary>
        /// 获取统计信息
        /// </summary>
        public async Task<StatsResponse?> GetStatsAsync()
        {
            try
            {
                Logger.Debug("OnlineStickerService", "获取统计信息");
                var response = await PostAsync<object, StatsResponse>("/api/stats", new { });

                if (response?.Success == true)
                {
                    Logger.Info("OnlineStickerService", $"获取统计信息成功: 总图片 {response.TotalImages}, 已索引 {response.IndexedImages}");
                }

                return response;
            }
            catch (Exception ex)
            {
                Logger.Error("OnlineStickerService", $"获取统计信息失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 按 id（或 filename）获取单张图片的原始二进制数据
        /// 相比 includeBase64 内联返回，省去了 Base64 编码带来的约 33% 体积膨胀，
        /// 且只在真正需要展示时才按需下载
        /// </summary>
        public async Task<(byte[]? Bytes, string? ContentType)> GetImageAsync(string id)
        {
            try
            {
                using var response = await SendAsync("/api/image", JsonSerializer.Serialize(new { id }));
                if (!response.IsSuccessStatusCode)
                {
                    await ReportHttpErrorAsync(response);
                    Logger.Error("OnlineStickerService", $"获取图片失败: {LastError}, id: {id}");
                    return (null, null);
                }

                var bytes = await response.Content.ReadAsByteArrayAsync();
                var contentType = response.Content.Headers.ContentType?.MediaType;
                return (bytes, contentType);
            }
            catch (TaskCanceledException)
            {
                LastError = "请求超时";
                Logger.Error("OnlineStickerService", "获取图片超时");
                return (null, null);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Logger.Error("OnlineStickerService", $"获取图片异常: {ex.Message}");
                return (null, null);
            }
        }

        private async Task<TResponse?> PostAsync<TRequest, TResponse>(string endpoint, TRequest request)
            where TResponse : class
            => (await PostWithStatusAsync<TRequest, TResponse>(endpoint, request)).Value;

        private async Task<(TResponse? Value, HttpStatusCode? Status)> PostWithStatusAsync<TRequest, TResponse>(string endpoint, TRequest request)
            where TResponse : class
        {
            try
            {
                using var response = await SendAsync(endpoint, JsonSerializer.Serialize(request));

                if (response.IsSuccessStatusCode)
                {
                    var value = JsonSerializer.Deserialize<TResponse>(await response.Content.ReadAsStringAsync());
                    return (value, response.StatusCode);
                }

                await ReportHttpErrorAsync(response);
                return (null, response.StatusCode);
            }
            catch (TaskCanceledException)
            {
                LastError = "请求超时";
                Logger.Error("OnlineStickerService", "HTTP请求超时");
                return (null, null);
            }
            catch (HttpRequestException ex)
            {
                LastError = ex.Message;
                Logger.Error("OnlineStickerService", $"HTTP请求异常: {ex.Message}");
                return (null, ex.StatusCode);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Logger.Error("OnlineStickerService", $"请求处理异常: {ex.Message}");
                return (null, null);
            }
        }

        private async Task ReportHttpErrorAsync(HttpResponseMessage response)
        {
            var code = await ReadErrorCodeAsync(response);
            LastError = code is null ? $"HTTP {(int)response.StatusCode}" : $"HTTP {(int)response.StatusCode} ({code})";
            Logger.Error("OnlineStickerService", $"HTTP请求失败: {LastError}");
        }

        private static async Task<string?> ReadErrorCodeAsync(HttpResponseMessage response)
        {
            try
            {
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("code", out var property) &&
                    property.ValueKind == JsonValueKind.String && property.GetString() is { Length: > 0 and <= 48 } code &&
                    code.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_')) return code;
            }
            catch (JsonException)
            {
                // 反向代理可能返回纯文本或 HTML。
            }
            return null;
        }

        public void Dispose()
        {
            _httpClient?.Dispose();
        }
    }

    public class SearchRequest
    {
        [JsonPropertyName("query")]
        public string Query { get; set; } = string.Empty;

        [JsonPropertyName("limit")]
        public int Limit { get; set; } = 1;

        [JsonPropertyName("minScore")]
        public double MinScore { get; set; } = 0.2;

        [JsonPropertyName("includeBase64")]
        public bool IncludeBase64 { get; set; } = false;

        [JsonPropertyName("random")]
        public bool Random { get; set; }
    }

    public class SearchResponse
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("results")]
        public List<SearchResult> Results { get; set; } = new();

        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }

    public class SearchResult
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("filename")]
        public string Filename { get; set; } = string.Empty;

        [JsonPropertyName("filepath")]
        public string? Filepath { get; set; }

        [JsonPropertyName("tags")]
        public List<string> Tags { get; set; } = new();

        [JsonPropertyName("characters")]
        public List<StickerCharacter>? Characters { get; set; }

        [JsonPropertyName("score")]
        public double Score { get; set; }

        [JsonPropertyName("created_at")]
        public string? CreatedAt { get; set; }

        [JsonPropertyName("base64")]
        public string? Base64 { get; set; }
    }

    public class StickerCharacter
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }

    public class TagsResponse
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("tags")]
        public List<string> Tags { get; set; } = new();

        [JsonPropertyName("characters")]
        public List<string>? Characters { get; set; }

        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }

    public class StatsResponse
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("totalImages")]
        public int TotalImages { get; set; }

        [JsonPropertyName("indexedImages")]
        public int IndexedImages { get; set; }

        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }
}
