using System;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Flurl.Http;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SKIT.FlurlHttpClient.ByteDance.DouyinOpen
{
    internal sealed class DouyinOpenHttpLoggingInterceptor : HttpInterceptor
    {
        private readonly ILogger _logger;
        private readonly ConditionalWeakTable<IFlurlRequest, string> _requestSnapshots = new();

        /// <summary>使用调用方提供的日志记录器初始化抖音 HTTP 日志拦截器。</summary>
        /// <param name="logger">记录 HTTP 调用结果的日志记录器。</param>
        public DouyinOpenHttpLoggingInterceptor(ILogger logger) => _logger = logger;

        /// <summary>捕获 SDK 请求对象的脱敏 JSON 快照，并与当前 HTTP 请求关联。</summary>
        /// <param name="httpRequest">用于关联快照与响应的 Flurl 请求。</param>
        /// <param name="sdkRequest">发送前的抖音 SDK 请求对象，不会被此方法修改。</param>
        internal void CaptureRequest(IFlurlRequest httpRequest, DouyinOpenRequest sdkRequest)
        {
            if (!_logger.IsEnabled(LogLevel.Information) && !_logger.IsEnabled(LogLevel.Warning))
                return;

            try
            {
                var snapshot = JObject.FromObject(sdkRequest);
                var sensitiveFields = snapshot.Descendants().OfType<JProperty>()
                    .Where(property => IsSensitive(property.Name)).ToArray();
                foreach (var field in sensitiveFields)
                    field.Value = "[REDACTED]";
                _requestSnapshots.Add(httpRequest, snapshot.ToString(Formatting.None));
            }
            catch (JsonException)
            {
                // An unserializable diagnostic snapshot must not prevent the HTTP request.
            }
        }

        /// <summary>根据字段名判断该字段是否需要在请求快照中遮盖。</summary>
        /// <param name="name">JSON 字段名，匹配时忽略大小写、下划线和连字符。</param>
        /// <returns>字段需要遮盖时返回 <see langword="true"/>。</returns>
        private static bool IsSensitive(string name)
        {
            var key = name.Replace("_", "").Replace("-", "").ToLowerInvariant();
            return key.Contains("token") || key.Contains("secret") || key.Contains("password") ||
                   key.Contains("signature") ||
                   key is "authorization" or "code" or "encrypteddata" or "encryptedcode";
        }

        /// <summary>在 HTTP 调用结束后统一输出脱敏请求快照、响应正文、状态码、耗时及异常类型。</summary>
        /// <param name="context">包含 HTTP 请求、响应及调用结果的拦截上下文。</param>
        /// <param name="cancellationToken">已取消时跳过响应正文读取。</param>
        public override async Task AfterCallAsync(HttpInterceptorContext context, CancellationToken cancellationToken = default)
        {
            var call = context.FlurlCall;
            var request = call.HttpRequestMessage;
            var response = call.HttpResponseMessage;
            var uri = response?.RequestMessage?.RequestUri ?? request?.RequestUri;
            var level = call.Exception != null || (response != null && !response.IsSuccessStatusCode)
                ? LogLevel.Warning : LogLevel.Information;
            if (uri == null || !_logger.IsEnabled(level))
                return;

            string? responseBody = null;
            string? responseReadError = null;
            try
            {
                if (response?.Content != null && !cancellationToken.IsCancellationRequested)
                {
                    // HttpContent buffers this read for the SDK's subsequent deserialization.
                    responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is InvalidOperationException ||
                ex is System.IO.IOException || ex is OperationCanceledException)
            {
                responseReadError = ex.GetType().Name;
            }

            _requestSnapshots.TryGetValue(context.FlurlRequest, out var requestModel);

            _logger.Log(level,
                "[抖音SDK接口调用] method={Method} url={Url} requestModel={requestModel} status={HttpStatus} response={Response} elapsedMs={ElapsedMs} exceptionType={ExceptionType} responseReadError={ResponseReadError}",
                request?.Method.Method, uri.GetLeftPart(UriPartial.Path), requestModel, response == null ? (int?)null : (int)response.StatusCode, responseBody,
                call.Duration?.TotalMilliseconds, call.Exception?.GetType().Name, responseReadError);
        }
    }
}
