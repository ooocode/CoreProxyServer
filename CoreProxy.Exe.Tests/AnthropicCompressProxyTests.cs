using CoreProxy.Internal;
using CoreProxy.ViewModels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.IO.Compression;
using System.Net;
using System.Text;

namespace CoreProxy.Exe.Tests
{
    /// <summary>
    /// 上行压缩反代的端到端用例：真实 Kestrel 两端（假上游 ← 反代 ← HttpClient），
    /// 不碰 gRPC 隧道、不出网。重点抓「压完解不开」「SSE 被攒成一批」「逐跳头漏透传」。
    /// </summary>
    [TestClass]
    public sealed class AnthropicCompressProxyTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        // ---------------- 请求体压缩 ----------------

        [TestMethod]
        public async Task 大请求体被压缩且上游能解回原文()
        {
            //全中文、可压缩性接近真实 CLAUDE.md；1KB 以上才压
            var payload = string.Concat(Enumerable.Repeat("这是一段用来测试上行压缩的长文本，重复很多遍。", 200));
            var body = Encoding.UTF8.GetBytes(payload);
            Assert.IsTrue(body.Length > 1024);

            await using var upstream = await FakeUpstream.StartAsync(async context =>
            {
                //上游声明收到的是压缩体，必须自己解
                context.Response.ContentType = "application/json";
                var encoding = context.Request.Headers.ContentEncoding.ToString();
                var received = await ReadBodyAsync(context.Request);
                var decoded = await DecompressAsync(received, encoding);
                await context.Response.WriteAsync($"{{\"encoding\":\"{encoding}\",\"length\":{decoded.Length},\"match\":{(decoded.SequenceEqual(body) ? "true" : "false")}}}");
            });

            await using var proxy = await ProxyHost.StartAsync(upstream, mode: AnthropicCompressionMode.Br, minBytes: 1024);
            using var client = new HttpClient { Timeout = Timeout };

            using var response = await client.PostAsync(proxy.Url + "v1/messages", new ByteArrayContent(body));
            var text = await response.Content.ReadAsStringAsync();

            Assert.IsTrue(text.Contains("\"encoding\":\"br\""), text);
            Assert.IsTrue(text.Contains($"\"length\":{body.Length}"), text);
            Assert.IsTrue(text.Contains("\"match\":true"), text);
        }

        [TestMethod]
        public async Task 压缩后ContentLength按压缩体重算()
        {
            var body = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("可压缩文本", 500)));

            await using var upstream = await FakeUpstream.StartAsync(async context =>
            {
                var declared = context.Request.ContentLength;
                var received = await ReadBodyAsync(context.Request);
                await context.Response.WriteAsync($"{declared}:{received.Length}:{context.Request.Headers.ContentEncoding}");
            });

            await using var proxy = await ProxyHost.StartAsync(upstream, mode: AnthropicCompressionMode.Br, minBytes: 1024);
            using var client = new HttpClient { Timeout = Timeout };

            using var response = await client.PostAsync(proxy.Url + "v1/messages", new ByteArrayContent(body));
            var parts = (await response.Content.ReadAsStringAsync()).Split(':');

            //声明的长度、实际收到的长度必须都是压缩体长度，而不是原文长度
            Assert.AreEqual(parts[1], parts[0], "content-length 与实际收到的 body 长度不一致");
            Assert.IsTrue(int.Parse(parts[0]) < body.Length);
            Assert.AreEqual("br", parts[2]);
        }

        [TestMethod]
        public async Task 小于阈值不压缩()
        {
            var body = Encoding.UTF8.GetBytes("短请求");

            await using var upstream = await FakeUpstream.StartAsync(async context =>
            {
                var received = await ReadBodyAsync(context.Request);
                await context.Response.WriteAsync($"{context.Request.Headers.ContentEncoding}|{Encoding.UTF8.GetString(received)}");
            });

            await using var proxy = await ProxyHost.StartAsync(upstream, mode: AnthropicCompressionMode.Br, minBytes: 1024);
            using var client = new HttpClient { Timeout = Timeout };

            using var response = await client.PostAsync(proxy.Url + "v1/messages", new ByteArrayContent(body));

            Assert.AreEqual("|短请求", await response.Content.ReadAsStringAsync());
        }

        [TestMethod]
        public async Task Mode为off时一律不压()
        {
            var body = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("可压缩文本", 500)));

            await using var upstream = await FakeUpstream.StartAsync(async context =>
            {
                var received = await ReadBodyAsync(context.Request);
                await context.Response.WriteAsync($"{context.Request.Headers.ContentEncoding}|{received.Length}");
            });

            await using var proxy = await ProxyHost.StartAsync(upstream, mode: AnthropicCompressionMode.Off, minBytes: 1024);
            using var client = new HttpClient { Timeout = Timeout };

            using var response = await client.PostAsync(proxy.Url + "v1/messages", new ByteArrayContent(body));

            Assert.AreEqual($"|{body.Length}", await response.Content.ReadAsStringAsync());
        }

        [TestMethod]
        public async Task gzip模式下上游收到gzip()
        {
            var body = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("可压缩文本", 500)));

            await using var upstream = await FakeUpstream.StartAsync(async context =>
            {
                var received = await ReadBodyAsync(context.Request);
                var decoded = await DecompressAsync(received, context.Request.Headers.ContentEncoding.ToString());
                await context.Response.WriteAsync($"{context.Request.Headers.ContentEncoding}|{decoded.Length}");
            });

            await using var proxy = await ProxyHost.StartAsync(upstream, mode: AnthropicCompressionMode.Gzip, minBytes: 1024);
            using var client = new HttpClient { Timeout = Timeout };

            using var response = await client.PostAsync(proxy.Url + "v1/messages", new ByteArrayContent(body));

            Assert.AreEqual($"gzip|{body.Length}", await response.Content.ReadAsStringAsync());
        }

        /// <summary>
        /// 请求头 TriAddWithoutValidation 对 Content-Type 会失败（它是内容头），
        /// 必须挂到 Content 上；否则上游收到 octet-stream，网关按 JSON 解析直接失败。
        /// </summary>
        [TestMethod]
        public async Task 压缩后仍保留ContentType()
        {
            var body = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("可压缩内容", 500)));
            string? upstreamContentType = null;

            await using var upstream = await FakeUpstream.StartAsync(async context =>
            {
                upstreamContentType = context.Request.ContentType;
                await ReadBodyAsync(context.Request);
                await context.Response.WriteAsync("ok");
            });

            await using var proxy = await ProxyHost.StartAsync(upstream, mode: AnthropicCompressionMode.Br, minBytes: 1024);
            using var client = new HttpClient { Timeout = Timeout };

            using var content = new ByteArrayContent(body);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            using var request = new HttpRequestMessage(HttpMethod.Post, proxy.Url + "v1/messages") { Content = content };
            await client.SendAsync(request);

            Assert.AreEqual("application/json", upstreamContentType, "压缩后 Content-Type 必须保住");
        }

        // ---------------- 客户端自带压缩 ----------------

        /// <summary>
        /// 客户端自己发 gzip 请求体、且我们的压缩没生效（Mode=Off）时：
        /// 必须把 Content-Encoding: gzip 原样传给上游，否则上游把压缩字节当明文读。
        /// </summary>
        [TestMethod]
        public async Task 客户端自带压缩且不重压时保留其ContentEncoding()
        {
            var plain = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("客户端自己压过的内容", 300)));
            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                gz.Write(plain);
            }

            var gzipped = ms.ToArray();
            string? upstreamEncoding = null;
            byte[]? upstreamBody = null;

            await using var upstream = await FakeUpstream.StartAsync(async context =>
            {
                upstreamEncoding = context.Request.Headers.ContentEncoding.ToString();
                upstreamBody = await ReadBodyAsync(context.Request);
                await context.Response.WriteAsync("ok");
            });

            await using var proxy = await ProxyHost.StartAsync(upstream, mode: AnthropicCompressionMode.Off, minBytes: 1024);
            using var client = new HttpClient { Timeout = Timeout };

            using var content = new ByteArrayContent(gzipped);
            content.Headers.TryAddWithoutValidation("Content-Encoding", "gzip");
            using var request = new HttpRequestMessage(HttpMethod.Post, proxy.Url + "v1/messages") { Content = content };
            await client.SendAsync(request);

            Assert.AreEqual("gzip", upstreamEncoding, "客户端声明的 gzip 必须透传，否则上游读不懂 body");
            CollectionAssert.AreEqual(gzipped, upstreamBody, "body 应当原样转发");
        }

        // ---------------- 透传 ----------------

        [TestMethod]
        public async Task 路径与查询串拼在上游前缀之后()
        {
            await using var upstream = await FakeUpstream.StartAsync(context =>
            {
                context.Response.WriteAsync(context.Request.Path + context.Request.QueryString.ToString());
                return Task.CompletedTask;
            });

            await using var proxy = await ProxyHost.StartAsync(upstream, mode: AnthropicCompressionMode.Off, minBytes: 1024);
            using var client = new HttpClient { Timeout = Timeout };

            var text = await client.GetStringAsync(proxy.Url + "v1/messages?beta=true");
            Assert.AreEqual("/anthropic/v1/messages?beta=true", text);
        }

        [TestMethod]
        public async Task 非逐跳请求头透传而逐跳头不透传()
        {
            await using var upstream = await FakeUpstream.StartAsync(context =>
            {
                context.Response.WriteAsync(
                    $"auth={(string?)context.Request.Headers["x-api-key"]};hop={(context.Request.Headers.ContainsKey("connection") ? 1 : 0)}");
                return Task.CompletedTask;
            });

            await using var proxy = await ProxyHost.StartAsync(upstream, mode: AnthropicCompressionMode.Off, minBytes: 1024);
            using var client = new HttpClient { Timeout = Timeout };

            using var request = new HttpRequestMessage(HttpMethod.Get, proxy.Url + "v1/messages");
            request.Headers.TryAddWithoutValidation("x-api-key", "secret");
            request.Headers.TryAddWithoutValidation("Connection", "keep-alive");

            using var response = await client.SendAsync(request);
            Assert.AreEqual("auth=secret;hop=0", await response.Content.ReadAsStringAsync());
        }

        [TestMethod]
        public async Task 响应头透传且状态码保持()
        {
            await using var upstream = await FakeUpstream.StartAsync(context =>
            {
                context.Response.StatusCode = 429;
                context.Response.Headers["anthropic-ratelimit-requests-remaining"] = "0";
                context.Response.ContentType = "application/json";
                context.Response.WriteAsync("{\"type\":\"error\"}");
                return Task.CompletedTask;
            });

            await using var proxy = await ProxyHost.StartAsync(upstream, mode: AnthropicCompressionMode.Off, minBytes: 1024);
            using var client = new HttpClient { Timeout = Timeout };

            using var response = await client.GetAsync(proxy.Url + "v1/messages");

            Assert.AreEqual((HttpStatusCode)429, response.StatusCode);
            Assert.AreEqual("0", response.Headers.GetValues("anthropic-ratelimit-requests-remaining").Single());
            Assert.AreEqual("{\"type\":\"error\"}", await response.Content.ReadAsStringAsync());
        }

        // ---------------- 流式 ----------------

        /// <summary>SSE 必须边收边发：上游写第一段后卡住，客户端也得立刻拿到第一段</summary>
        [TestMethod]
        public async Task 响应逐段到达而不是攒到最后()
        {
            var firstChunkArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var upstream = await FakeUpstream.StartAsync(async context =>
            {
                context.Response.ContentType = "text/event-stream";
                await context.Response.WriteAsync("event: message_start\ndata: {}\n\n");
                await context.Response.Body.FlushAsync();

                //等测试端确认收到第一段后才继续，证明中间没有被攒住
                await releaseRest.Task;
                await context.Response.WriteAsync("event: message_stop\ndata: {}\n\n");
            });

            await using var proxy = await ProxyHost.StartAsync(upstream, mode: AnthropicCompressionMode.Off, minBytes: 1024);
            using var client = new HttpClient { Timeout = Timeout };

            using var response = await client.GetAsync(proxy.Url + "v1/messages", HttpCompletionOption.ResponseHeadersRead);
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8);

            var firstLine = await reader.ReadLineAsync().WaitAsync(Timeout);
            Assert.AreEqual("event: message_start", firstLine);
            firstChunkArrived.TrySetResult();
            releaseRest.TrySetResult();

            var rest = await reader.ReadToEndAsync().WaitAsync(Timeout);
            StringAssert.Contains(rest, "message_stop");
            Assert.IsTrue(firstChunkArrived.Task.IsCompleted);
        }

        // ---------------- 错误处理 ----------------

        [TestMethod]
        public async Task 上游连不上时返回502和Anthropic形状的JSON()
        {
            //占一个端口再立刻释放：拿到一个确定没人监听的端口
            var deadPort = FakeUpstream.ReserveFreePort();

            var options = new AnthropicProxyOptions
            {
                ListenPort = FakeUpstream.ReserveFreePort(),
                Target = new Uri($"http://127.0.0.1:{deadPort}/anthropic"),
                Mode = AnthropicCompressionMode.Off,
                MinBytes = 1024,
                Verbose = false,
            };

            await using var proxy = await ProxyHost.StartAsync(options);
            using var client = new HttpClient { Timeout = Timeout };

            using var response = await client.PostAsync(proxy.Url + "v1/messages", new ByteArrayContent([1, 2, 3]));

            Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
            var json = await response.Content.ReadAsStringAsync();
            StringAssert.Contains(json, "\"type\":\"error\"");
            StringAssert.Contains(json, "\"api_error\"");
        }

        // ---------------- 客户端中断 ----------------

        /// <summary>
        /// 客户端在发完请求体之前断开（点 ESC、网络抖动）。
        /// 用裸 TCP 复现：发一部分请求体后直接关闭 socket——这才是真实场景，
        /// HttpClient + StreamContent 会在客户端侧消化掉异常，打不到服务端。
        /// 判据：反代不抛异常，且后续请求仍能处理（证明进程没有被异常带崩）。
        /// </summary>
        [TestMethod]
        public async Task 客户端发送请求体途中断开不抛异常()
        {
            await using var upstream = await FakeUpstream.StartAsync(context =>
            {
                context.Response.WriteAsync("ok");
                return Task.CompletedTask;
            });

            await using var proxy = await ProxyHost.StartAsync(upstream, mode: AnthropicCompressionMode.Br, minBytes: 1024);
            using var client = new HttpClient { Timeout = Timeout };

            var port = new Uri(proxy.Url).Port;
            using (var tcp = new System.Net.Sockets.TcpClient())
            {
                await tcp.ConnectAsync(System.Net.IPAddress.Loopback, port);
                await using var stream = tcp.GetStream();

                //声明 10000 字节，只发 100 字节，然后直接关连接（FIN，不是正常结束）
                var head = System.Text.Encoding.ASCII.GetBytes("POST /v1/messages HTTP/1.1\r\nHost: x\r\nContent-Type: application/json\r\nContent-Length: 10000\r\n\r\n");
                await stream.WriteAsync(head);
                await stream.WriteAsync(new byte[100]);
                await stream.FlushAsync();
                //不发剩下 9900 字节，直接关
            }

            //给反代一点时间处理断开
            await Task.Delay(500);

            //反代必须还活着：新请求能正常处理
            using var followUp = await client.GetAsync(proxy.Url + "v1/messages").WaitAsync(Timeout);
            Assert.IsTrue(followUp.IsSuccessStatusCode, "断开之后代理仍然要能处理新请求");

            //断开时 Kestrel 把请求体读成 0 字节并取消请求，反代应当安静地什么都不做：
            //不转发脏请求、不写响应、不抛异常
            Assert.AreEqual(0, upstream.RequestLog.Count, "被截断的请求不应该转发给上游");
        }

        // ---------------- 统计口径 ----------------

        /// <summary>
        /// 汇总统计的分母必须包含「没压缩的请求」。Node 版就是这样计账的：
        /// 只累加压缩成功的字节，会把节省率分母缩小、把百分比报高。
        /// </summary>
        [TestMethod]
        public async Task 统计把未压缩请求也算进上行总量()
        {
            await using var upstream = await FakeUpstream.StartAsync(context =>
            {
                context.Response.WriteAsync("ok");
                return Task.CompletedTask;
            });

            await using var proxy = await ProxyHost.StartAsync(upstream, mode: AnthropicCompressionMode.Br, minBytes: 1024);
            using var client = new HttpClient { Timeout = Timeout };

            //1) 一个大请求：会被压缩
            var big = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("可压缩文本", 500)));
            await client.PostAsync(proxy.Url + "v1/messages", new ByteArrayContent(big));

            //2) 一个小请求：低于阈值，不压，但也要计入上行总量
            var small = Encoding.UTF8.GetBytes("tiny");
            await client.PostAsync(proxy.Url + "v1/messages", new ByteArrayContent(small));

            var stats = proxy.Snapshot();

            Assert.AreEqual(2, stats.Requests);
            Assert.AreEqual(1, stats.Compressed);
            Assert.AreEqual(big.Length + small.Length, stats.RawBytes,
                "未压缩请求的字节数也必须计入上行总量，否则节省率被报高");
            Assert.IsTrue(stats.SentBytes < stats.RawBytes);
            Assert.IsTrue(stats.SentBytes >= small.Length, "未压缩请求的字节数也要计入发送量");
        }

        // ---------------- 响应体所有权 ----------------

        /// <summary>
        /// 中间件不能 Dispose 框架拥有的 HttpResponse.Body。
        /// 用会记账的假 Body 验证：请求结束后它不该被 Dispose 过。
        /// （走真实 Kestrel 测不出来：它的 HttpResponseStream.Dispose 只 flush 不关闭。）
        /// </summary>
        [TestMethod]
        public async Task 不Dispose框架的响应体()
        {
            await using var upstream = await FakeUpstream.StartAsync(context =>
            {
                context.Response.WriteAsync("hello");
                return Task.CompletedTask;
            });

            var tracking = new TrackingResponseBody();
            using var proxy = new AnthropicCompressProxy(
                new AnthropicProxyOptions
                {
                    ListenPort = FakeUpstream.ReserveFreePort(),
                    Target = new Uri(upstream.BaseUri, "anthropic"),
                    Mode = AnthropicCompressionMode.Off,
                    MinBytes = 1024,
                    Verbose = false,
                },
                NullLogger<AnthropicCompressProxy>.Instance);

            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Path = "/v1/messages";
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("127.0.0.1");
            context.Response.Body = tracking;

            await proxy.HandleAsync(context);

            Assert.IsFalse(tracking.Disposed, "反代不应该 Dispose 框架拥有的 HttpResponse.Body");
            Assert.AreEqual("hello", System.Text.Encoding.UTF8.GetString(tracking.ToArray()));
        }

        // ---------------- 辅助 ----------------

        /// <summary>会记录「有没有被 Dispose」的响应体，用来验证中间件不越权释放框架对象</summary>
        private sealed class TrackingResponseBody : MemoryStream
        {
            public bool Disposed { get; private set; }

            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
            }

            public override ValueTask DisposeAsync()
            {
                Disposed = true;
                return base.DisposeAsync();
            }
        }

        /// <summary>只吐一半内容就抛 IOException，模拟客户端发到一半断线</summary>
        private sealed class HalfThenFailStream(byte[] data, int halfLength) : Stream
        {
            private int _position;

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => data.Length;

            public override long Position
            {
                get => _position;
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_position >= halfLength)
                {
                    throw new IOException("模拟客户端断开");
                }

                var take = Math.Min(count, halfLength - _position);
                Array.Copy(data, _position, buffer, offset, take);
                _position += take;
                return take;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                try
                {
                    return Task.FromResult(Read(buffer, offset, count));
                }
                catch (IOException ex)
                {
                    return Task.FromException<int>(ex);
                }
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                var array = new byte[buffer.Length];
                try
                {
                    var read = Read(array, 0, buffer.Length);
                    array.AsMemory(0, read).CopyTo(buffer);
                    return new ValueTask<int>(read);
                }
                catch (IOException ex)
                {
                    return ValueTask.FromException<int>(ex);
                }
            }

            public override void Flush() { }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private static async Task<byte[]> ReadBodyAsync(HttpRequest request)
        {
            using var buffer = new MemoryStream();
            await request.Body.CopyToAsync(buffer);
            return buffer.ToArray();
        }

        private static async Task<byte[]> DecompressAsync(byte[] body, string encoding)
        {
            await using var input = new MemoryStream(body);
            await using Stream decoder = encoding switch
            {
                "br" => new BrotliStream(input, CompressionMode.Decompress),
                "gzip" => new GZipStream(input, CompressionMode.Decompress),
                "" => new MemoryStream(body),
                _ => throw new InvalidOperationException($"不认识的编码：{encoding}"),
            };
            using var output = new MemoryStream();
            await decoder.CopyToAsync(output);
            return output.ToArray();
        }

        /// <summary>假上游：真实 Kestrel，端口同进程</summary>
        private sealed class FakeUpstream : IAsyncDisposable
        {
            private readonly WebApplication _app;

            private FakeUpstream(WebApplication app) => _app = app;

            public Uri BaseUri { get; private init; } = null!;

            /// <summary>上游收到的请求记录（方法/长度/编码），用来验证截断请求有没有被转发出去</summary>
            public List<string> RequestLog { get; } = [];

            public static async Task<FakeUpstream> StartAsync(RequestDelegate handler)
            {
                var builder = WebApplication.CreateSlimBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(x => x.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http1));

                var app = builder.Build();
                app.Run(handler);
                await app.StartAsync();

                var address = app.Urls.Single();
                return new FakeUpstream(app) { BaseUri = new Uri(address.TrimEnd('/') + "/") };
            }

            /// <summary>拿一个确定空闲的回环端口（释放后立刻占用有小概率被抢，测试里够用）</summary>
            public static int ReserveFreePort()
            {
                using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
                return port;
            }

            public async ValueTask DisposeAsync()
            {
                await _app.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
                await _app.DisposeAsync();
            }
        }

        /// <summary>被测反代：独立 Kestrel，只绑回环；与生产一样用 Http1 且不挂 SOCKS5 嗅探</summary>
        private sealed class ProxyHost : IAsyncDisposable
        {
            private readonly WebApplication _app;
            private readonly AnthropicCompressProxy _proxy;

            private ProxyHost(WebApplication app, AnthropicCompressProxy proxy)
            {
                _app = app;
                _proxy = proxy;
            }

            public string Url { get; private init; } = null!;

            /// <summary>当前累计统计快照</summary>
            public ProxyStats Snapshot() => _proxy.Snapshot();


            public static Task<ProxyHost> StartAsync(FakeUpstream upstream, AnthropicCompressionMode mode, int minBytes)
            {
                return StartAsync(new AnthropicProxyOptions
                {
                    ListenPort = FakeUpstream.ReserveFreePort(),
                    Target = new Uri(upstream.BaseUri, "anthropic"),
                    Mode = mode,
                    MinBytes = minBytes,
                    Verbose = false,
                });
            }

            public static async Task<ProxyHost> StartAsync(AnthropicProxyOptions options)
            {
                var proxy = new AnthropicCompressProxy(options, NullLogger<AnthropicCompressProxy>.Instance);

                var builder = WebApplication.CreateSlimBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(x => x.Listen(
                    IPAddress.Loopback,
                    options.ListenPort,
                    o => o.Protocols = HttpProtocols.Http1));

                var app = builder.Build();
                app.Run(proxy.HandleAsync);
                await app.StartAsync();

                var host = new ProxyHost(app, proxy)
                {
                    Url = $"http://127.0.0.1:{options.ListenPort}/",
                };
                return host;
            }

            public async ValueTask DisposeAsync()
            {
                await _app.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
                await _app.DisposeAsync();
                _proxy.Dispose();
            }
        }
    }
}
