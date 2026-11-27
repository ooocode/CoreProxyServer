using CoreProxy.Server.Orleans.Internal;
using Hello;
using Microsoft.AspNetCore.SignalR;

namespace CoreProxy.Server.Orleans.Services
{
    /// <summary>
    /// 设备在线表维护。设备连上来时在 query 的 info 里带一段【明文 JSON】（见 DeviceInfo），
    /// 解析后映射成 proto SignalrOnlineClient 存入 DeviceRegistry（gRPC GetSignalrOnlineClients 仍按该 proto 返回）。
    /// 在线表以 ConnectionId 为键：同一个 DeviceId 允许多条连接同时在线，互不覆盖。
    /// </summary>
    public partial class ChatHub(DeviceRegistry devices, ILogger<TunnelGrpcService> logger) : Hub
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "设备上线: {deviceId} {connectionId} 可调用方法[{methods}]")]
        private partial void LogDeviceOnline(string deviceId, string connectionId, string methods);

        [LoggerMessage(Level = LogLevel.Information, Message = "设备离线: {deviceId} {connectionId}")]
        private partial void LogDeviceOffline(string deviceId, string connectionId);

        public override Task OnConnectedAsync()
        {
            var device = DeviceInfo.Parse(RequireInfo());

            var client = new SignalrOnlineClient
            {
                DeviceId = device.DeviceId,
                MachineName = device.MachineName ?? string.Empty,
                UserName = device.UserName ?? string.Empty,
                ConnectionId = Context.ConnectionId,
            };
            if (device.Methods is { Count: > 0 })
            {
                client.Methods.AddRange(device.Methods);
            }

            // ConnectionId 由 SignalR 为每条连接唯一分配，因此同一 DeviceId 重复上线不会冲突。
            devices.TryAdd(client.ConnectionId, client);

            // 一并记下设备上报的可调用方法，便于排查 /api/invoke 的 409（未上报该方法）。
            // string.Join 只在日志真的要输出时才执行（生成代码内部先判级别）。
            if (logger.IsEnabled(LogLevel.Information))
            {
                LogDeviceOnline(client.DeviceId, client.ConnectionId, string.Join(",", client.Methods));
            }

            return base.OnConnectedAsync();
        }

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            // 只移除这条连接自己。同一 DeviceId 的其它在线连接不受影响。
            // 不再依赖 query 里的 info：即便断开时取不到/解析不了 info，也不会漏清理。
            // 正常离线（客户端关闭/重连）不是故障，用 Information 记录，避免淹没真实错误
            if (devices.TryRemove(Context.ConnectionId, out var d))
            {
                LogDeviceOffline(d.DeviceId, d.ConnectionId);
            }

            await base.OnDisconnectedAsync(exception);
        }

        private string RequireInfo()
        {
            string? info = Context.GetHttpContext()?.Request.Query["info"].ToString().Trim();
            if (string.IsNullOrWhiteSpace(info))
            {
                throw new Exception("缺少info");
            }
            return info;
        }
    }
}
