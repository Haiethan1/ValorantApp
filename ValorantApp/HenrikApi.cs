using ValorantApp.HenrikJson;
using Microsoft.Extensions.Logging;
using System.Net.Http.Headers;
using ValorantApp.GenericExtensions;
using ValorantApp.Valorant;
using ValorantApp.Valorant.Enums;

namespace ValorantApp
{
    public enum HenrikStatus { ServerError, Ok, NotFound, RateLimited, Timeout }

    public readonly record struct HenrikResult<T>(HenrikStatus Status, T? Data);

    public interface IHenrikApi
    {
        Task<HenrikResult<AccountJson>> AccountQuery(string username, string tagName, CancellationToken cancellationToken = default);
        Task<HenrikResult<MmrV2Json>> Mmr(string affinity, string puuid, CancellationToken cancellationToken = default);
        Task<HenrikResult<List<MmrHistoryJson>>> MmrHistory(string affinity, string puuid, CancellationToken cancellationToken = default);
        Task<HenrikResult<List<MatchJson>>> Match(string affinity, string puuid, Modes mode = Modes.Unknown, Maps map = Maps.Unknown, int size = 1, CancellationToken cancellationToken = default);
    }

    public class HenrikApi : IHenrikApi
    {
        private readonly HttpClient _httpClient;
        private readonly ILogger<BaseValorantProgram> Logger;

        public HenrikApi(HttpClient httpClient, ILogger<BaseValorantProgram> logger)
        {
            _httpClient = httpClient;
            Logger = logger;
        }

        public Task<HenrikResult<AccountJson>> AccountQuery(string username, string tagName, CancellationToken cancellationToken = default)
        {
            // TrimEnd: Uri used to drop whitespace at the end of the path, so a trailing space in the tag still matched.
            string endpoint = $"v2/account/{Uri.EscapeDataString(username)}/{Uri.EscapeDataString(tagName.TrimEnd())}";
            return GetAndParseAsync<AccountJson>(endpoint, nameof(AccountQuery), cancellationToken);
        }

        public async Task<HenrikResult<MmrV2Json>> Mmr(string affinity, string puuid, CancellationToken cancellationToken = default)
        {
            string endpoint = $"v3/by-puuid/mmr/{Uri.EscapeDataString(affinity)}/pc/{Uri.EscapeDataString(puuid)}";
            var result = await GetAndParseAsync<WireMmr>(endpoint, nameof(Mmr), cancellationToken);
            return new(result.Status, result.Data == null ? null : HenrikWireMapper.Mmr(result.Data));
        }

        public async Task<HenrikResult<List<MmrHistoryJson>>> MmrHistory(string affinity, string puuid, CancellationToken cancellationToken = default)
        {
            string endpoint = $"v2/by-puuid/mmr-history/{Uri.EscapeDataString(affinity)}/pc/{Uri.EscapeDataString(puuid)}";
            var result = await GetAndParseAsync<WireHistory>(endpoint, nameof(MmrHistory), cancellationToken);
            return result.Status == HenrikStatus.Ok && result.Data?.History == null ? new(HenrikStatus.ServerError, null) : new(result.Status, result.Data?.History?.Select(HenrikWireMapper.History).ToList());
        }

        public async Task<HenrikResult<List<MatchJson>>> Match(string affinity, string puuid, Modes mode = Modes.Unknown, Maps map = Maps.Unknown, int size = 1, CancellationToken cancellationToken = default)
        {
            List<string> queryParams = new();
            if (mode != Modes.Unknown)
            {
                queryParams.Add($"mode={Uri.EscapeDataString(mode.StringFromMode().ToLower())}");
            }
            if (map != Maps.Unknown)
            {
                queryParams.Add($"map={Uri.EscapeDataString(map.StringFromMap().ToLower())}");
            }
            queryParams.Add($"size={size}");
            string endpoint = $"v4/by-puuid/matches/{Uri.EscapeDataString(affinity)}/pc/{Uri.EscapeDataString(puuid)}?{string.Join("&", queryParams)}";

            var result = await GetAndParseAsync<List<WireMatch>>(endpoint, nameof(Match), cancellationToken);
            return new(result.Status, result.Data?.Select(HenrikWireMapper.Match).ToList());
        }

        private async Task<HenrikResult<T>> GetAndParseAsync<T>(string endpoint, string caller, CancellationToken cancellationToken)
        {
            try
            {
                using HttpResponseMessage response = await _httpClient.GetAsync(endpoint, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    await LogErrorResponseAsync(response, endpoint, caller, cancellationToken);
                    HenrikStatus status = response.StatusCode switch
                    {
                        System.Net.HttpStatusCode.NotFound => HenrikStatus.NotFound,
                        System.Net.HttpStatusCode.TooManyRequests => HenrikStatus.RateLimited,
                        _ => HenrikStatus.ServerError
                    };
                    return new(status, default);
                }

                LogRateLimitWarningAndErrors(response.Headers);
                await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                var parsed = ParseAndLogJson<JsonObjectHenrik<T>>(stream, endpoint, caller);
                return parsed != null && parsed.Data is T data ? new(HenrikStatus.Ok, data) : new(HenrikStatus.ServerError, default);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                Logger.ApiOnlyWarning($"{caller} timed out: {ex} - {endpoint}");
                Logger.LogWarning($"API request failed ({ex.GetType().Name}). See the API log (apilogs.txt) for details.");
                return new(HenrikStatus.Timeout, default);
            }
        }

        // Reads HenrikDev's error envelope (errors: [{code, message, status, details}]) and writes the reason to the
        // API log only (#107: MinimalHttpLogger already warns in the normal log for every non-OK response).
        // Falls back to the HTTP reason phrase when the body has no errors[] (HTML 502, old {status,message} body).
        // Callers receive the corresponding failure status.
        private async Task LogErrorResponseAsync(HttpResponseMessage response, string endpoint, string caller, CancellationToken cancellationToken)
        {
            string reason = "";
            try
            {
                string body = await response.Content.ReadAsStringAsync(cancellationToken);
                var parsed = body.TryParse<JsonObjectHenrik<object>>(out _);
                if (parsed?.Errors != null)
                {
                    reason = string.Join("; ", parsed.Errors
                        .Select(e => e.Code.HasValue ? $"code {e.Code}: {e.Message}" : e.Message)
                        .Where(m => !string.IsNullOrWhiteSpace(m)));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Best-effort: never let reading the reason change the call's outcome.
            }
            if (string.IsNullOrWhiteSpace(reason))
            {
                reason = string.IsNullOrWhiteSpace(response.ReasonPhrase) ? response.StatusCode.ToString() : response.ReasonPhrase;
            }
            Logger.ApiOnlyWarning($"{caller}: HTTP {(int)response.StatusCode} {reason} - {endpoint}");
        }

        private T? ParseAndLogJson<T>(Stream jsonStream, string endpoint, string caller)
        {
            T? jsonObject = jsonStream.TryParse<T>(out string errormsg);

            if (jsonObject == null)
            {
                Logger.ApiError($"JSON parse failed in {caller}: {errormsg} - {endpoint}");
            }

            return jsonObject;
        }

        private void LogRateLimitWarningAndErrors(HttpResponseHeaders responseHeaders)
        {
            // Check if the rate limit headers exist and retrieve them
            if (responseHeaders.TryGetValues("x-ratelimit-limit", out IEnumerable<string>? rateLimitValues) &&
                responseHeaders.TryGetValues("x-ratelimit-remaining", out IEnumerable<string>? rateRemainingValues) &&
                responseHeaders.TryGetValues("x-ratelimit-reset", out IEnumerable<string>? rateResetValues) &&
                int.TryParse(rateLimitValues.FirstOrDefault(), out int rateLimit) &&
                int.TryParse(rateRemainingValues.FirstOrDefault(), out int rateRemaining) &&
                int.TryParse(rateResetValues.FirstOrDefault(), out int rateReset) &&
                rateLimit > 0)
            {
                int rateUsed = rateLimit - rateRemaining;
                int rateLimitTotal = rateLimit;
                double percentRateLimit = rateUsed * 1.0 / rateLimitTotal;
                if (percentRateLimit >= 0.8)
                {
                    Logger.LogError($"Used {rateUsed} / Remaining {rateRemaining}. Usage at {percentRateLimit * 100:00}% - reset in {rateReset}");
                }
                else if (percentRateLimit >= 0.6)
                {
                    Logger.LogWarning($"Used {rateUsed} / Remaining {rateRemaining}. Usage at {percentRateLimit * 100:00}% - reset in {rateReset}");
                }
            }
        }
    }
}
