using System.Net;
using System.Net.Sockets;
using Broker.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Unit.Tests.Broker;

public class AgentIngressSocketTests
{
    private static WebApplicationBuilder Builder()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Logging.ClearProviders();
        return builder;
    }

    [Fact]
    public async Task OnlyTheAgentSocketIsRequestedEvenWithConfiguredTcpEndpoints()
    {
        var builder = Builder();
        builder.Configuration["AgentIngress:SocketOnly"] = "true";
        builder.Configuration["AgentIngress:Url"] = "http://127.0.0.1:5999";
        builder.Configuration["Kestrel:Endpoints:Extra:Url"] = "http://127.0.0.1:5998";
        builder.WebHost.UseUrls("http://127.0.0.1:5997").PreferHostingUrls(true);
        var port = AgentIngress.Configure(builder);
        Assert.Equal(-1, port);

        // Redirect only the final bind to a fresh test path, never the production volume.
        var path = Path.Combine(Path.GetTempPath(), $"b4a-{Guid.NewGuid():N}.sock");
        var binds = 0;
        builder.Services.PostConfigure<SocketTransportOptions>(options =>
        {
            var bind = options.CreateBoundListenSocket;
            Assert.Throws<InvalidOperationException>(() => bind(new IPEndPoint(IPAddress.Loopback, 0)));
            Assert.Throws<InvalidOperationException>(() => bind(new UnixDomainSocketEndPoint(path)));
            options.CreateBoundListenSocket = endpoint =>
            {
                Assert.Equal("/run/b4a-agent/broker.sock", Assert.IsType<UnixDomainSocketEndPoint>(endpoint).ToString());
                binds++;
                return SocketTransportOptions.CreateDefaultBoundListenSocket(new UnixDomainSocketEndPoint(path));
            };
        });

        await using var app = builder.Build();
        AgentIngress.Protect(app, port);
        app.Run(ctx => ctx.Response.WriteAsync("allowed"));
        await app.StartAsync();
        try
        {
            Assert.Equal(1, binds);
            Assert.Single(app.Urls);
            using var client = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                ConnectCallback = async (_, ct) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }
            }) { BaseAddress = new Uri("http://broker:5000") };
            Assert.Equal("allowed", await client.GetStringAsync("/api/v1/health"));
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/api/v1/llm/chat", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/line-admin.html")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/v1/agents/spawn", null)).StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task SocketSentinelAppliesTheWhitelistRegardlessOfLocalPort()
    {
        await using var app = Builder().Build();
        AgentIngress.Protect(app, -1);
        app.Run(ctx => Task.CompletedTask);
        var pipeline = ((IApplicationBuilder)app).Build();
        foreach (var port in new[] { 0, 5000, 5361 })
        {
            foreach (var route in new[] { "sessions/register", "sessions/heartbeat", "sessions/close",
                         "capabilities/list", "grants/list", "runtime/spec", "llm/health", "llm/models",
                         "llm/chat", "execution-requests/submit" })
            {
                Assert.Equal(200, await Status(pipeline, port, "POST", "/api/v1/" + route));
                Assert.Equal(404, await Status(pipeline, port, "GET", "/api/v1/" + route));
            }
            Assert.Equal(200, await Status(pipeline, port, "GET", "/api/v1/health"));
            Assert.Equal(404, await Status(pipeline, port, "POST", "/api/v1/health"));
            Assert.Equal(404, await Status(pipeline, port, "GET", "/api/v1/admin"));
            Assert.Equal(404, await Status(pipeline, port, "POST", "/api/v1/llm/chat/"));
            Assert.Equal(404, await Status(pipeline, port, "POST", "/api/v1/workers/spawn"));
            Assert.Equal(404, await Status(pipeline, port, "HEAD", "/api/v1/health"));
        }
    }

    [Fact]
    public async Task LegacyPortModeStillProtectsOnlyTheDesignatedPort()
    {
        var builder = Builder();
        Assert.Equal(0, AgentIngress.Configure(builder));
        builder.WebHost.UseUrls("http://127.0.0.1:5361");
        builder.Configuration["AgentIngress:Url"] = "http://127.0.0.1:5362";
        var port = AgentIngress.Configure(builder);
        Assert.Equal(5362, port);
        await using var app = builder.Build();
        AgentIngress.Protect(app, port);
        app.Run(ctx => Task.CompletedTask);
        var pipeline = ((IApplicationBuilder)app).Build();
        Assert.Equal(404, await Status(pipeline, port, "GET", "/line-admin.html"));
        Assert.Equal(200, await Status(pipeline, 5361, "GET", "/line-admin.html"));
    }

    private static async Task<int> Status(RequestDelegate pipeline, int port, string method, string path)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.LocalPort = port;
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        await pipeline(ctx);
        return ctx.Response.StatusCode;
    }
}
