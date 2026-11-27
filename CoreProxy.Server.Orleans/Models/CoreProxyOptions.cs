using Microsoft.Extensions.Configuration;

namespace CoreProxy.Server.Orleans.Models
{
    /// <summary>
    /// 服务端启动配置的类型化视图。手工解析 IConfiguration（不使用 ConfigurationBinder），
    /// 解析与容错规则与原先散落在 Program/TunnelGrpcService 里的 int.TryParse 判断逐条一致。
    /// </summary>
    public sealed record CoreProxyOptions(
        TimeSpan ConnectTimeout,
        TimeSpan DnsCacheTtl,
        TimeSpan AdminInvokeTimeout,
        int? Http2MaxStreamsPerConnection)
    {
        private const int DefaultConnectTimeoutSeconds = 20;
        private const int DefaultDnsCacheTtlSeconds = 60;

        /// <summary>未指定 /api/invoke 的 timeoutSeconds 时的默认等待上限。管理 API 也引用这一个常量。</summary>
        public const int DefaultAdminInvokeTimeoutSeconds = 900;

        public static CoreProxyOptions FromConfiguration(IConfiguration configuration)
        {
            // dnsCacheTtl 最低为 0：0 合法，表示禁用 DNS 缓存（每次建连都重新解析）。
            return new CoreProxyOptions(
                ParseSeconds(configuration, "ConnectTimeoutSeconds", minValue: 1, DefaultConnectTimeoutSeconds),
                ParseSeconds(configuration, "TargetDnsCacheTtlSeconds", minValue: 0, DefaultDnsCacheTtlSeconds),
                ParseSeconds(configuration, "AdminInvokeTimeoutSeconds", minValue: 1, DefaultAdminInvokeTimeoutSeconds),
                ParsePositiveInt(configuration, "Http2MaxStreamsPerConnection"));
        }

        /// <summary>读秒数配置：缺失、非法或低于 <paramref name="minValue"/> 时回落到 <paramref name="fallbackSeconds"/>。</summary>
        private static TimeSpan ParseSeconds(IConfiguration configuration, string key, int minValue, int fallbackSeconds) =>
            int.TryParse(configuration[key], out var seconds) && seconds >= minValue
                ? TimeSpan.FromSeconds(seconds)
                : TimeSpan.FromSeconds(fallbackSeconds);

        /// <summary>读正整数配置：缺失或非正数返回 null，表示"不设置，用 Kestrel 默认值"。</summary>
        private static int? ParsePositiveInt(IConfiguration configuration, string key) =>
            int.TryParse(configuration[key], out var value) && value > 0 ? value : null;
    }
}
