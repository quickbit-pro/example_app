using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NeoBanking.Api.Controllers;
using NeoBanking.Api.Middleware;
using Xunit;

namespace NeoBanking.Api.Tests;

public class ForwardedClientAddressTests
{
    [Fact]
    public void SpoofedForwardedHeader_FromUntrustedPeer_IsIgnored()
    {
        var context = Context("203.0.113.50", forwardedFor: "198.51.100.7", realIp: "198.51.100.8");

        Assert.Equal("203.0.113.50", new ProbeController(context).ClientIp());
    }

    [Fact]
    public void ForwardedHeader_ViaLoopbackProxy_IsHonoured()
    {
        var context = Context("127.0.0.1", forwardedFor: "198.51.100.7");

        Assert.Equal("198.51.100.7", new ProbeController(context).ClientIp());
    }

    [Theory]
    [InlineData("::1", "198.51.100.7", "198.51.100.7")]
    [InlineData("::ffff:127.0.0.1", "::ffff:198.51.100.7", "198.51.100.7")]
    // A client-written prefix is ignored: nginx appends the address it saw.
    [InlineData("127.0.0.1", "10.9.9.9, 198.51.100.7", "198.51.100.7")]
    [InlineData("127.0.0.1", "198.51.100.7:51234", "198.51.100.7")]
    // Only trusted hops on the right: fall back to the peer.
    [InlineData("127.0.0.1", "127.0.0.1", "127.0.0.1")]
    // An unparsable right-most hop breaks the chain: fall back to the peer.
    [InlineData("127.0.0.1", "198.51.100.7, not-an-ip", "127.0.0.1")]
    public void LoopbackProxy_UsesRightMostUntrustedAddress(string peer, string forwardedFor, string expected)
    {
        Assert.Equal(expected, ForwardedClientAddress.Resolve(Context(peer, forwardedFor), []));
    }

    [Fact]
    public void LoopbackProxy_WithoutForwardedFor_UsesRealIp()
    {
        Assert.Equal("198.51.100.8", ForwardedClientAddress.Resolve(Context("127.0.0.1", realIp: "198.51.100.8"), []));
    }

    [Fact]
    public void ConfiguredProxy_IsTrusted_AndSkippedInTheChain()
    {
        var trusted = ForwardedClientAddress.ParseTrustedProxies(["10.0.0.0/8", "192.0.2.10"]);

        Assert.Equal("198.51.100.7", ForwardedClientAddress.Resolve(Context("10.1.2.3", "198.51.100.7, 192.0.2.10"), trusted));
        Assert.Equal("192.0.2.99", ForwardedClientAddress.Resolve(Context("192.0.2.99", "198.51.100.7"), trusted));
    }

    [Fact]
    public void ConfiguredProxies_AreReadFromConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{ForwardedClientAddress.TrustedProxiesKey}:0"] = "10.0.0.0/8"
            })
            .Build();
        var context = Context("10.1.2.3", forwardedFor: "198.51.100.7");
        context.RequestServices = new ServiceCollection().AddSingleton<IConfiguration>(configuration).BuildServiceProvider();

        Assert.Equal("198.51.100.7", new ProbeController(context).ClientIp());
    }

    [Fact]
    public void WithoutConfiguration_NonLoopbackPeerIsNotTrusted()
    {
        var context = Context("10.1.2.3", forwardedFor: "198.51.100.7");
        context.RequestServices = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .BuildServiceProvider();

        Assert.Equal("10.1.2.3", new ProbeController(context).ClientIp());
    }

    private static DefaultHttpContext Context(string peer, string? forwardedFor = null, string? realIp = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (forwardedFor is not null) context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        if (realIp is not null) context.Request.Headers["X-Real-IP"] = realIp;
        return context;
    }

    private sealed class ProbeController : ApiControllerBase
    {
        public ProbeController(HttpContext context)
        {
            ControllerContext = new ControllerContext { HttpContext = context };
        }

        public string? ClientIp() => GetClientIpAddress();
    }
}
