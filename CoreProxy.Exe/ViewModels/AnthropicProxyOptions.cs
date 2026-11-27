using Microsoft.Extensions.Configuration;

namespace CoreProxy.ViewModels
{
    /// <summary>请求体压缩算法</summary>
    public enum AnthropicCompressionMode
    {
        /// <summary>brotli（默认）：一次性压整块，比 gzip 小得多；实测 1.38MB 文本 gzip 38.4% vs br 10.3%</summary>
        Br,

        /// <summary>gzip</summary>
        Gzip,

        /// <summary>不压缩，纯转发</summary>
        Off,
    }

    /// <summary>
    /// Claude Code 上行压缩反代（本机直连上游，与 gRPC 隧道无关）的配置来源：
    /// exe 同目录下 appsettings.json 的 AnthropicProxy 节点。
    /// 节点整个缺失 = 不启用；节点在但写错 = 直接抛异常，不带默认值蒙混过去。
    /// </summary>
    public sealed class AnthropicProxyOptions
    {
        public const string SectionName = "AnthropicProxy";

        private static readonly string[] _knownKeys =
        [
            "Enabled",
            "ListenPort",
            "Target",
            "Mode",
            "MinBytes",
            "Verbose",
        ];

        /// <summary>本地监听端口，Claude Code 的 ANTHROPIC_BASE_URL 指向 http://127.0.0.1:ListenPort</summary>
        public required int ListenPort { get; init; }

        /// <summary>上游网关地址（含路径前缀，如 .../anthropic）；请求路径会拼在它后面</summary>
        public required Uri Target { get; init; }

        public required AnthropicCompressionMode Mode { get; init; }

        /// <summary>小于这个字节数不压（压了反而更大，还白多一次解压）</summary>
        public required int MinBytes { get; init; }

        /// <summary>true = 每个压缩过的请求打一行日志</summary>
        public required bool Verbose { get; init; }

        /// <summary>
        /// 读取 AnthropicProxy 节点。节点不存在或 Enabled=false 返回 null（不启用）；
        /// 节点存在但内容不合法则抛异常，错误在启动时暴露而不是静默退化成「转发明文」。
        /// </summary>
        public static AnthropicProxyOptions? Load(IConfiguration configuration)
        {
            var section = configuration.GetSection(SectionName);
            if (!section.Exists())
            {
                return null;
            }

            //拼错属性名会让该项静默变成默认值，这里直接拦下来
            var unknownKey = section.GetChildren()
                .FirstOrDefault(x => !_knownKeys.Contains(x.Key, StringComparer.OrdinalIgnoreCase));
            if (unknownKey is not null)
            {
                throw new InvalidOperationException(
                    $"{SectionName} 里出现未知配置项 {unknownKey.Key}，可用项：{string.Join("、", _knownKeys)}");
            }

            if (!ParseBool(section, "Enabled", fallback: true))
            {
                return null;
            }

            return new AnthropicProxyOptions
            {
                ListenPort = ParsePort(section),
                Target = ParseTarget(section),
                Mode = ParseMode(section),
                MinBytes = ParseMinBytes(section),
                Verbose = ParseBool(section, "Verbose", fallback: true),
            };
        }

        private static int ParsePort(IConfigurationSection section)
        {
            var text = Required(section, "ListenPort");
            if (!int.TryParse(text, out var port) || port is < 1 or > 65535)
            {
                throw new InvalidOperationException($"{SectionName}:ListenPort 不是 1~65535 的整数：{text}");
            }

            return port;
        }

        private static Uri ParseTarget(IConfigurationSection section)
        {
            var text = Required(section, "Target");
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException($"{SectionName}:Target 不是合法的 http/https 绝对地址：{text}");
            }

            return uri;
        }

        private static AnthropicCompressionMode ParseMode(IConfigurationSection section)
        {
            //Mode 可以缺省（默认 br：实测比 gzip 小一个数量级）
            if (section["Mode"] is not { Length: > 0 } text)
            {
                return AnthropicCompressionMode.Br;
            }

            return text.ToLowerInvariant() switch
            {
                "br" or "brotli" => AnthropicCompressionMode.Br,
                "gzip" => AnthropicCompressionMode.Gzip,
                "off" or "none" => AnthropicCompressionMode.Off,
                _ => throw new InvalidOperationException(
                    $"{SectionName}:Mode 只能是 br / gzip / off，实际是：{text}"),
            };
        }

        private static int ParseMinBytes(IConfigurationSection section)
        {
            //MinBytes 可以缺省（默认 1024），其余字段都必须写
            if (section["MinBytes"] is not { Length: > 0 } text)
            {
                return 1024;
            }

            if (!int.TryParse(text, out var minBytes) || minBytes < 0)
            {
                throw new InvalidOperationException($"{SectionName}:MinBytes 不是非负整数：{text}");
            }

            return minBytes;
        }

        private static bool ParseBool(IConfigurationSection section, string key, bool fallback)
        {
            if (section[key] is not { Length: > 0 } text)
            {
                return fallback;
            }

            return bool.TryParse(text, out var value)
                ? value
                : throw new InvalidOperationException($"{SectionName}:{key} 只能是 true / false：{text}");
        }

        private static string Required(IConfigurationSection section, string key)
        {
            return section[key] is { Length: > 0 } value
                ? value
                : throw new InvalidOperationException($"{SectionName} 缺少 {key}");
        }
    }
}
