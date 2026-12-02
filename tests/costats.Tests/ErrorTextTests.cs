using System.Net.Http;
using System.Net.Sockets;
using costats.Application;

namespace costats.Tests;

public class ErrorTextTests
{
    [Fact]
    public void NetworkFailuresAreDescribedInChinese()
    {
        Assert.Equal("无法解析 claude.ai 的地址，请检查网络连接",
            ErrorText.Network("claude.ai", new HttpRequestException(HttpRequestError.NameResolutionError)));
        Assert.Equal("claude.ai 拒绝了连接",
            ErrorText.Network("claude.ai", new HttpRequestException(HttpRequestError.ConnectionError, null, new SocketException((int)SocketError.ConnectionRefused))));
        Assert.Equal("无法通过代理连接到 claude.ai",
            ErrorText.Network("claude.ai", new HttpRequestException(HttpRequestError.ProxyTunnelError)));
        Assert.Equal("访问 claude.ai 时网络出错", ErrorText.Network("claude.ai", new HttpRequestException("boom")));
    }

    [Fact]
    public void OtherExceptionsNeverLeakTheirEnglishMessage()
    {
        Assert.Equal("读写文件失败（详情见日志）", ErrorText.Describe(new IOException("The process cannot access the file")));
        Assert.Equal("没有访问权限（详情见日志）", ErrorText.Describe(new UnauthorizedAccessException("Access denied")));
        Assert.Equal("发生意外错误（详情见日志）", ErrorText.Describe(new InvalidOperationException("Sequence contains no elements")));
    }
}
