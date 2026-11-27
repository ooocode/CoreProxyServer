using CoreProxy.ViewModels;

namespace CoreProxy
{
    public static class Program
    {
        public static async Task Main(string[] args)
        {
            //https://github.com/dotnet/runtime/pull/103351
            //服务器列表来自 exe 同目录下的 appsettings.json（Servers 节点）；
            //AnthropicProxy 节点同样读这份 appsettings.json，节点缺省 = 不启用上行压缩反代
            var configuration = ServerConfig.LoadConfiguration(AppContext.BaseDirectory);
            var serverItems = ServerConfig.Load(configuration);
            var anthropicProxyOptions = AnthropicProxyOptions.Load(configuration);

            await MainFunc.StartMain(serverItems, anthropicProxyOptions, args);
        }
    }
}