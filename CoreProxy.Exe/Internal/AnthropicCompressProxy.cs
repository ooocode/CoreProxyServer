using CoreProxy.ViewModels;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.IO.Compression;
using System.Net;
using System.Text.Json;

namespace CoreProxy.Internal
{
    /// <summary>上行反代的累计统计（进程生命周期内）</summary>
    public readonly record struct ProxyStats(long Requests, long Compressed, long RawBytes, long SentBytes);

    /// <summary>
    /// Claude Code 上行压缩反代：本机监听一个端口，读完整请求体 → 超过阈值就压 → 转发给上游网关，
    /// 响应边收边发（SSE 不能被攒住）。
    /// <para>
    /// 只做请求体压缩这一件事，其余头/路径/流式响应全部透传。下行压缩不归它管——网关自己按
    /// Accept-Encoding 处理。存在的理由见 claude-pocket 的 upstream-compress-proxy.mjs：
    /// 上下文长时每轮都要重发整段历史，Claude Code 自己那个请求体压缩开关实测无效。
    /// </para>
    /// <para>
    /// 这条链路**直连上游**，与 gRPC 隧道无关，因此不走 SOCKS5 嗅探中间件（见 MainFunc 的端点配置）。
    /// </para>
    /// </summary>
    public sealed partial class AnthropicCompressProxy : IDisposable
    {
        //逐跳头：不能透传（RFC 9110 8.7.1），否则会破坏上游连接语义
        private static readonly HashSet<string> _hopByHop = new(StringComparer.OrdinalIgnoreCase)
        {
            "connection",
            "keep-alive",
            "proxy-authenticate",
            "proxy-authorization",
            "te",
            "trailer",
            "transfer-encoding",
            "upgrade",
            "host",
            "content-length",
        };

        /// <summary>单次请求体上限。超过直接拒绝，避免把进程撑爆。</summary>
        private const long MaxRequestBodyBytes = 256L * 1024 * 1024;

        private readonly AnthropicProxyOptions _options;
        private readonly ILogger<AnthropicCompressProxy> _logger;

        /// <summary>上游客户端：不自动解压、不跟重定向、不走系统代理、无超时（SSE 长连接）</summary>
        private readonly HttpClient _httpClient;

        //累计统计，进程停止时打一行
        private long _requests;
        private long _compressed;
        private long _rawBytes;
        private long _sentBytes;

        public AnthropicCompressProxy(AnthropicProxyOptions options, ILogger<AnthropicCompressProxy> logger)
        {
            _options = options;
            _logger = logger;
            _httpClient = new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.None,
                AllowAutoRedirect = false,
                UseProxy = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(30),
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            })
            {
                //流式响应可以持续很久，HttpClient 自己的超时会把 SSE 掐断
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }

        /// <summary>上游地址（含路径前缀）+ 原 path/query</summary>
        private Uri BuildTargetUrl(PathString path, QueryString query)
        {
            var prefix = _options.Target.GetLeftPart(UriPartial.Path).TrimEnd('/');
            return new Uri(prefix + path.ToUriComponent() + query.ToUriComponent(), UriKind.Absolute);
        }

        public async Task HandleAsync(HttpContext httpContext)
        {
            var cancellationToken = httpContext.RequestAborted;
            var request = httpContext.Request;

            byte[] raw;
            try
            {
                raw = await ReadRequestBodyAsync(request, cancellationToken);
            }
            catch (BadHttpRequestException ex)
            {
                //请求体超限
                LogReject(_logger, ex.Message);
                httpContext.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            catch (OperationCanceledException)
            {
                //客户端中途断开（Kestrel 把截断请求体读成 0 字节并取消）：安静结束，不转发、不写响应
                return;
            }

            var encoded = raw.Length > 0 ? Encode(raw) : null;

            //统计口径：没压的请求也要计入上行总量与发送量，否则「省了 X%」的分母偏小、百分比被报高
            if (raw.Length > 0)
            {
                Interlocked.Add(ref _rawBytes, raw.Length);
                Interlocked.Add(ref _sentBytes, encoded?.Body.Length ?? raw.Length);
                if (encoded is not null)
                {
                    Interlocked.Increment(ref _compressed);
                }
            }

            using var upstreamRequest = new HttpRequestMessage(new HttpMethod(request.Method), BuildTargetUrl(request.Path, request.QueryString));
            var hasContent = raw.Length > 0;
            if (hasContent)
            {
                //压缩后长度变了，Content-Length 必须重建（拿 body 长度算，不抄原值）
                upstreamRequest.Content = new ByteArrayContent(encoded?.Body ?? raw);
            }

            ForwardRequestHeaders(request, upstreamRequest, hasContent, encoded?.Encoding);

            Interlocked.Increment(ref _requests);

            HttpResponseMessage upstreamResponse;
            try
            {
                upstreamResponse = await _httpClient.SendAsync(
                    upstreamRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                //客户端自己断开，预期的结果，不是故障
                if (_options.Verbose)
                {
                    LogClientGone(_logger, request.Method, request.Path);
                }

                return;
            }
            catch (Exception ex)
            {
                LogUpstreamError(_logger, request.Method, request.Path, ex.Message);
                await WriteUpstreamErrorAsync(httpContext, ex.Message, cancellationToken);
                return;
            }

            using (upstreamResponse)
            {
                await CopyResponseAsync(httpContext, upstreamResponse, cancellationToken);
            }
        }

        /// <summary>读完整个请求体：不读完整条就没法压</summary>
        private static async Task<byte[]> ReadRequestBodyAsync(HttpRequest request, CancellationToken cancellationToken)
        {
            if (request.ContentLength is 0)
            {
                return [];
            }

            if (request.ContentLength is > MaxRequestBodyBytes)
            {
                throw new BadHttpRequestException($"请求体 {request.ContentLength} 超过上限 {MaxRequestBodyBytes}");
            }

            using var buffer = new MemoryStream(
                request.ContentLength is > 0 and <= int.MaxValue ? (int)request.ContentLength.Value : 0);
            await request.Body.CopyToAsync(buffer, cancellationToken);

            if (buffer.Length > MaxRequestBodyBytes)
            {
                throw new BadHttpRequestException($"请求体超过上限 {MaxRequestBodyBytes}");
            }

            return buffer.ToArray();
        }

        /// <summary>压不动就不压：小体量、高熵内容压完更大，还白多一次解压。</summary>
        private (byte[] Body, string Encoding)? Encode(byte[] raw)
        {
            if (_options.Mode is AnthropicCompressionMode.Off || raw.Length < _options.MinBytes)
            {
                return null;
            }

            byte[] compressed;
            string encoding;
            switch (_options.Mode)
            {
                case AnthropicCompressionMode.Br:
                    {
                        var maxLength = BrotliEncoder.GetMaxCompressedLength(raw.Length);
                        var destination = ArrayPool<byte>.Shared.Rent(maxLength);
                        try
                        {
                            //quality 11 + 24 位窗口 = br 的最大压缩率。实测 620KB 文本：
                            //q5 9.4%/3.4ms → q11 8.6%/114ms。多花的 110ms 在一轮请求（秒级）里感知不到，
                            //换来的是每轮再省约 4.5KB。
                            if (!BrotliEncoder.TryCompress(raw, destination, out var written, 11, 24))
                            {
                                return null;
                            }

                            compressed = destination.AsSpan(0, written).ToArray();
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(destination);
                        }

                        encoding = "br";
                        break;
                    }

                case AnthropicCompressionMode.Gzip:
                    {
                        using var output = new MemoryStream();
                        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
                        {
                            gzip.Write(raw);
                        }

                        compressed = output.ToArray();
                        encoding = "gzip";
                        break;
                    }

                default:
                    return null;
            }

            if (compressed.Length >= raw.Length)
            {
                return null;
            }

            //计数统一在 HandleAsync 里做（要覆盖未压缩请求），这里只负责压

            if (_options.Verbose)
            {
                LogCompressed(_logger, raw.Length, compressed.Length, 100.0 * compressed.Length / raw.Length, encoding);
            }

            return (compressed, encoding);
        }

        /// <summary>
        /// 逐跳头不透传；内容头（content-type 等）必须挂到 Content 上，
        /// 而 HttpRequestMessage.Headers 不肯收它们（TryAddWithoutValidation 返回 false）。
        /// </summary>
        private static void ForwardRequestHeaders(HttpRequest request, HttpRequestMessage destination, bool hasContent, string? compressionEncoding)
        {
            //客户端自己已经压过了，别再压第二层
            var alreadyEncoded = hasContent && compressionEncoding is null
                && request.Headers.ContentEncoding.Count > 0;

            foreach (var header in request.Headers)
            {
                if (_hopByHop.Contains(header.Key))
                {
                    continue;
                }

                //压缩/已压缩的请求，编码与长度都由 body 现算，不抄客户端声明的
                if (alreadyEncoded && header.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var values = (IEnumerable<string?>)header.Value;
                //请求头放不下就说明它是内容头（content-type 等），挂到 Content 上
                if (!destination.Headers.TryAddWithoutValidation(header.Key, values) && destination.Content is not null)
                {
                    destination.Content.Headers.TryAddWithoutValidation(header.Key, values);
                }
            }

            if (compressionEncoding is not null)
            {
                //Content-Type 等已由上面透传，这里只覆盖编码声明
                destination.Content!.Headers.TryAddWithoutValidation("Content-Encoding", compressionEncoding);
            }
        }

        private static async Task CopyResponseAsync(HttpContext httpContext, HttpResponseMessage upstreamResponse, CancellationToken cancellationToken)
        {
            var response = httpContext.Response;
            response.StatusCode = (int)upstreamResponse.StatusCode;

            //SSE 必须边收边发：一攒就看不到字
            httpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

            foreach (var header in upstreamResponse.Headers)
            {
                if (_hopByHop.Contains(header.Key))
                {
                    continue;
                }

                response.Headers[header.Key] = header.Value.ToArray();
            }

            foreach (var header in upstreamResponse.Content.Headers)
            {
                if (_hopByHop.Contains(header.Key))
                {
                    continue;
                }

                response.Headers[header.Key] = header.Value.ToArray();
            }

            await using var upstreamBody = await upstreamResponse.Content.ReadAsStreamAsync(cancellationToken);
            //Body 归框架所有：只写、不 Dispose（Kestrel 请求结束后还要用它收尾）
            var body = response.Body;

            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                while (true)
                {
                    var read = await upstreamBody.ReadAsync(buffer, cancellationToken);
                    if (read is 0)
                    {
                        break;
                    }

                    await body.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    //每块都 flush，否则 SSE 的 event 会被 Kestrel 攒成一批
                    await body.FlushAsync(cancellationToken);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private async Task WriteUpstreamErrorAsync(HttpContext httpContext, string message, CancellationToken cancellationToken)
        {
            if (httpContext.Response.HasStarted)
            {
                //已经吐过响应头了，只能截断，没法再改状态码
                httpContext.Abort();
                return;
            }

            httpContext.Response.StatusCode = StatusCodes.Status502BadGateway;
            httpContext.Response.ContentType = "application/json";

            //形状对齐 Anthropic 的错误响应，让 Claude Code 自己显示得正常一点
            var escaped = System.Text.Json.JsonEncodedText.Encode("代理连不上上游: " + message).ToString();
            var json = "{\"type\":\"error\",\"error\":{\"type\":\"api_error\",\"message\":\"" + escaped + "\"}}";
            await httpContext.Response.WriteAsync(json, cancellationToken);
        }

        /// <summary>累计统计快照</summary>
        public ProxyStats Snapshot() => new(
            Interlocked.Read(ref _requests),
            Interlocked.Read(ref _compressed),
            Interlocked.Read(ref _rawBytes),
            Interlocked.Read(ref _sentBytes));

        /// <summary>进程停止时打一行累计统计，确认到底省了多少</summary>
        public void LogSummary()
        {
            var stats = Snapshot();
            var saved = stats.RawBytes - stats.SentBytes;
            var percent = stats.RawBytes > 0 ? 100.0 * saved / stats.RawBytes : 0;
            LogStats(_logger, stats.Requests, stats.Compressed, stats.RawBytes, stats.SentBytes, saved, percent);
        }

        public void Dispose() => _httpClient.Dispose();

        [LoggerMessage(Level = LogLevel.Information, Message = "上行压缩：{rawSize}B → {sentSize}B ({percent:F1}%) [{encoding}]")]
        private static partial void LogCompressed(ILogger logger, int rawSize, int sentSize, double percent, string encoding);

        [LoggerMessage(Level = LogLevel.Information, Message = "客户端已断开，放弃上游请求：{method} {path}")]
        private static partial void LogClientGone(ILogger logger, string method, string path);

        [LoggerMessage(Level = LogLevel.Error, Message = "上游错误：{method} {path} {message}")]
        private static partial void LogUpstreamError(ILogger logger, string method, string path, string message);

        [LoggerMessage(Level = LogLevel.Warning, Message = "拒绝请求：{message}")]
        private static partial void LogReject(ILogger logger, string message);

        [LoggerMessage(Level = LogLevel.Information, Message = "共 {requests} 个请求，其中 {compressed} 个压缩过；上行 {rawTotal}B → {sentTotal}B，省 {saved}B ({percent:F1}%)")]
        private static partial void LogStats(ILogger logger, long requests, long compressed, long rawTotal, long sentTotal, long saved, double percent);
    }
}
