using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;

namespace Broker.Endpoints;

// Optional VM listener or isolated agent socket. Requests still go through
// the regular envelope, session, capability and rate-limit middleware.
internal static class AgentIngress
{
    private const int SocketOnly = -1;
    private const string SocketPath = "/run/b4a-agent/broker.sock";

    private static readonly HashSet<string> PostPaths = new(StringComparer.Ordinal)
    {
        "/api/v1/sessions/register",
        "/api/v1/sessions/heartbeat",
        "/api/v1/sessions/close",
        "/api/v1/capabilities/list",
        "/api/v1/grants/list",
        "/api/v1/runtime/spec",
        "/api/v1/llm/health",
        "/api/v1/llm/models",
        "/api/v1/llm/chat",
        "/api/v1/execution-requests/submit"
    };

    internal static int Configure(WebApplicationBuilder builder)
    {
        if (builder.Configuration.GetValue<bool>("AgentIngress:SocketOnly"))
        {
            builder.WebHost.PreferHostingUrls(false);
            builder.WebHost.ConfigureKestrel(options =>
            {
                // Replace the default reloadable Kestrel:Endpoints loader, not just ASPNETCORE_URLS.
                options.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
                options.ListenUnixSocket(SocketPath, listen => listen.Protocols = HttpProtocols.Http1);
            });
            builder.Services.PostConfigure<SocketTransportOptions>(options =>
                options.CreateBoundListenSocket = BindAgentSocket);
            return SocketOnly;
        }

        var url = builder.Configuration["AgentIngress:Url"];
        if (string.IsNullOrWhiteSpace(url)) return 0;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "http" ||
            !IPAddress.TryParse(uri.Host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            ip.Equals(IPAddress.Any) || uri.Port is < 1 or > 65535 ||
            uri.PathAndQuery != "/" || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
            throw new InvalidOperationException("AgentIngress:Url must be an HTTP URL on a specific IPv4 address and port.");

        var urls = builder.Configuration[WebHostDefaults.ServerUrlsKey];
        if (string.IsNullOrWhiteSpace(urls))
            throw new InvalidOperationException("Set the existing Broker URLs before enabling agent ingress.");
        var addresses = urls.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (addresses.Any(address => Uri.TryCreate(address, UriKind.Absolute, out var existing) && existing.Port == uri.Port))
            throw new InvalidOperationException("Agent ingress requires a separate port from other Broker listeners.");

        builder.WebHost.UseUrls([.. addresses, uri.GetLeftPart(UriPartial.Authority)]);
        return uri.Port;
    }

    private static Socket BindAgentSocket(EndPoint endpoint)
    {
        // Refuse additional listeners even if another startup component calls Listen().
        if (endpoint is not UnixDomainSocketEndPoint unix || unix.ToString() != SocketPath)
            throw new InvalidOperationException("Socket-only agent ingress cannot bind another endpoint.");
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Agent socket permissions require a Unix host.");

        // The dedicated directory is writable only by the Broker. Set 0660 before Listen().
        var socket = SocketTransportOptions.CreateDefaultBoundListenSocket(unix);
        try
        {
            File.SetUnixFileMode(SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                                             UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static void Protect(WebApplication app, int port)
    {
        app.Use(async (context, next) =>
        {
            if (port == SocketOnly || context.Connection.LocalPort == port)
            {
                var request = context.Request;
                var path = request.Path.Value ?? "";
                if (!(HttpMethods.IsGet(request.Method) && path == "/api/v1/health") &&
                    !(HttpMethods.IsPost(request.Method) && PostPaths.Contains(path)))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
            }

            await next(context);
        });
    }
}
