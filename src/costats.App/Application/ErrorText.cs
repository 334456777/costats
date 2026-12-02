using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;

namespace costats.Application;

/// <summary>
/// Chinese descriptions of low-level exceptions, so .NET's English messages never reach the UI.
/// The full exception still goes to the log.
/// </summary>
public static class ErrorText
{
    /// <summary>Why a request to <paramref name="service"/> failed before any response arrived.</summary>
    public static string Network(string service, HttpRequestException ex) => ex.HttpRequestError switch
    {
        HttpRequestError.NameResolutionError => $"无法解析 {service} 的地址，请检查网络连接",
        HttpRequestError.ConnectionError when ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused }
            => $"{service} 拒绝了连接",
        HttpRequestError.ConnectionError => $"无法连接到 {service}，请检查网络或代理",
        HttpRequestError.SecureConnectionError => $"无法与 {service} 建立安全连接，可能被代理或防火墙拦截",
        HttpRequestError.ProxyTunnelError => $"无法通过代理连接到 {service}",
        HttpRequestError.ResponseEnded or HttpRequestError.InvalidResponse or HttpRequestError.HttpProtocolError
            => $"与 {service} 的连接意外中断",
        _ when ex.InnerException is AuthenticationException => $"无法与 {service} 建立安全连接，可能被代理或防火墙拦截",
        _ => $"访问 {service} 时网络出错"
    };

    public static string Timeout(string service) => $"{service} 请求超时";

    /// <summary>A short Chinese description of any exception, ending with a pointer to the log.</summary>
    public static string Describe(Exception ex) => (ex switch
    {
        HttpRequestException http => Network("服务器", http),
        TimeoutException or TaskCanceledException => "操作超时",
        UnauthorizedAccessException => "没有访问权限",
        FileNotFoundException or DirectoryNotFoundException => "找不到所需的文件",
        IOException => "读写文件失败",
        JsonException => "数据格式无法解析",
        OutOfMemoryException => "内存不足",
        _ => "发生意外错误"
    }) + "（详情见日志）";
}
