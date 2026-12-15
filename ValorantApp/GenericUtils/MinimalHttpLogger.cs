/*
 * MIT License
 * 
 * Copyright (c) 2022 John Korsnes
 * 
 * Permission is hereby granted, free of charge, to any person obtaining a copy
 * of this software and associated documentation files (the "Software"), to deal
 * in the Software without restriction, including without limitation the rights
 * to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
 * copies of the Software, and to permit persons to whom the Software is
 * furnished to do so, subject to the following conditions:
 * 
 * The above copyright notice and this permission notice shall be included in all
 * copies or substantial portions of the Software.
 * 
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
 * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
 * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
 * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
 * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
 * OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
 * SOFTWARE.
 */

using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Http.Logging;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using ValorantApp.GenericExtensions;

namespace Microsoft.Extensions.DependencyInjection
{
    public static class ServiceCollectionExtensions
    {
        public static IServiceCollection UseMinimalHttpLogger(this IServiceCollection services)
        {
            services.Replace(ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter, ReplaceLoggingHttpMessageHandlerBuilderFilter>());
            return services;
        }
    }

    internal class ReplaceLoggingHttpMessageHandlerBuilderFilter : IHttpMessageHandlerBuilderFilter
    {
        private readonly ILoggerFactory _loggerFactory;

        public ReplaceLoggingHttpMessageHandlerBuilderFilter(ILoggerFactory loggerFactory)
        {
            _loggerFactory = loggerFactory;
        }

        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next)
        {
            return builder =>
            {
                next(builder);

                var loggerName = !string.IsNullOrEmpty(builder.Name) ? builder.Name : "Default";
                ILogger<RequestEndOnlyLogger> innerLogger = _loggerFactory.CreateLogger<RequestEndOnlyLogger>();
                var toRemove = builder.AdditionalHandlers.Where(h => (h is LoggingHttpMessageHandler) || h is LoggingScopeHttpMessageHandler).Select(h => h).ToList();
                foreach (var delegatingHandler in toRemove)
                {
                    builder.AdditionalHandlers.Remove(delegatingHandler);
                }
                builder.AdditionalHandlers.Add(new RequestEndOnlyLogger(innerLogger));
            };
        }
    }

    internal class RequestEndOnlyLogger : DelegatingHandler
    {
        private readonly ILogger<RequestEndOnlyLogger> _logger;

        public RequestEndOnlyLogger(ILogger<RequestEndOnlyLogger> logger)
        {
            _logger = logger;
        }

        // Requests by endpoint and status (a few series), and latency by endpoint only (histograms are the costly part).
        internal static readonly Meter HttpMeter = new("ValorantApp");
        private static readonly Counter<long> Requests = HttpMeter.CreateCounter<long>("http.requests");
        private static readonly Histogram<double> RequestDuration = HttpMeter.CreateHistogram<double>("http.request.duration", "s");

        private static void RecordRequest(string endpoint, string status, TimeSpan elapsed)
        {
            Requests.Add(1, new KeyValuePair<string, object?>("endpoint", endpoint), new KeyValuePair<string, object?>("status", status));
            RequestDuration.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("endpoint", endpoint));
        }

        /// <summary>Maps a HenrikDev path to one of a few fixed names. Order matters: mmr-history before mmr.</summary>
        internal static string HenrikEndpoint(string? path) => path switch
        {
            null => "other",
            _ when path.Contains("mmr-history", StringComparison.OrdinalIgnoreCase) => "mmr-history",
            _ when path.Contains("/mmr/", StringComparison.OrdinalIgnoreCase) => "mmr",
            _ when path.Contains("by-puuid/matches", StringComparison.OrdinalIgnoreCase) => "matches",
            _ when path.Contains("account/", StringComparison.OrdinalIgnoreCase) => "account",
            _ => "other",
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            // Without the host and "/valorant/", which are the same on every line.
            string? requestUri = request.RequestUri?.PathAndQuery;
            if (requestUri?.StartsWith("/valorant/") == true)
            {
                requestUri = requestUri["/valorant/".Length..];
            }
            // Bounded tags, never the path itself, which holds names and PUUIDs (#235). .NET 8 can't add tags to the built-in HTTP metric.
            string endpoint = HenrikEndpoint(requestUri);
            var stopwatch = ValueStopwatch.StartNew();
            try
            {
                var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                // Buffers the body. Without the token a stalled body outlives HttpClient.Timeout and hangs forever (#158).
                string size;
                try { size = (await response.GetResponseSize(cancellationToken).ConfigureAwait(false)).FormatSize(); }
                catch { response.Dispose(); throw; }
                // After the body, so a slow download shows in the time.
                string elapsedMs = stopwatch.GetElapsedTime().TotalMilliseconds.ToString("0");
                RecordRequest(endpoint, ((int)response.StatusCode).ToString(), stopwatch.GetElapsedTime());
                if (response.StatusCode == System.Net.HttpStatusCode.OK)
                {
                    _logger.ApiInformation($"{request.Method} {requestUri} - {(int)response.StatusCode} {response.StatusCode} in {elapsedMs}ms. ({size})");
                }
                else
                {
                    _logger.ApiWarning($"{request.Method} {requestUri} - {(int)response.StatusCode} {response.StatusCode} in {elapsedMs}ms. ({size})");
                }
                return response;
            }
            catch (Exception ex)
            {
                RecordRequest(endpoint, "error", stopwatch.GetElapsedTime());
                _logger.ApiError($"{request.Method} {requestUri} failed to respond in {stopwatch.GetElapsedTime().TotalMilliseconds:0}ms: {ex.GetType().Name}: {ex.Message}");
                throw;
            }
        }

        internal struct ValueStopwatch
        {
            private static readonly double TimestampToTicks = TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency;

            private long _startTimestamp;

            public bool IsActive => _startTimestamp != 0;

            private ValueStopwatch(long startTimestamp)
            {
                _startTimestamp = startTimestamp;
            }

            public static ValueStopwatch StartNew() => new ValueStopwatch(Stopwatch.GetTimestamp());

            public TimeSpan GetElapsedTime()
            {
                if (!IsActive)
                {
                    throw new InvalidOperationException("An uninitialized, or 'default', ValueStopwatch cannot be used to get elapsed time.");
                }

                long end = Stopwatch.GetTimestamp();
                long timestampDelta = end - _startTimestamp;
                long ticks = (long)(TimestampToTicks * timestampDelta);
                return new TimeSpan(ticks);
            }
        }
    }
}
