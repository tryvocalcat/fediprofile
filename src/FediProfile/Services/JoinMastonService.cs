using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;

namespace FediProfile.Services
{
    public class JoinMastonService
    {
        private readonly HttpClient _httpClient;
        private readonly IMemoryCache _memoryCache;
        private const string MastodonInstanceCacheKey = "mastodon-instance-cache-key";
        private static SemaphoreSlim semaphoreSlim = new(1, 1);
        public JoinMastonService(HttpClient httpClient, IMemoryCache memoryCache)
        {
            _httpClient = httpClient;
            _memoryCache = memoryCache;
        }

        public async ValueTask<List<MastodonServer>> FetchMastodonInstances()
        {
            if (_memoryCache.TryGetValue(MastodonInstanceCacheKey, out List<MastodonServer>? instances) && instances != null) {
                return instances;
            } else
            {
                await semaphoreSlim.WaitAsync();
                List<MastodonServer>? mastodonServers = null;
                try {
                    if (_memoryCache.TryGetValue(MastodonInstanceCacheKey, out instances) && instances != null)
                    {
                        return instances;
                    }

                    mastodonServers = await _httpClient.GetFromJsonAsync<List<MastodonServer>>("https://api.joinmastodon.org/servers");
                    if (mastodonServers != null) {
                        _memoryCache.Set(MastodonInstanceCacheKey, mastodonServers, DateTimeOffset.Now.AddDays(1)); // expire cache after 1 day
                    }
                } finally
                {
                    semaphoreSlim.Release();
                }
                return mastodonServers ?? [];
            }
        }

        public class MastodonServer
        {
            [JsonPropertyName("domain")]
            public string Domain {get; set;} = null!;
            [JsonPropertyName("total_users")]
            public long TotalUsers {get; set; }
        }
    }
}
