using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using BadHttpRequestException = Microsoft.AspNetCore.Http.BadHttpRequestException;

namespace Nothing;

internal sealed class LocalServer : IAsyncDisposable
{
    public const int Port = 17870;
    public const string Address = "http://127.0.0.1:17870";
    public const string ApiAddress = Address + "/v1";
    public const string McpAddress = Address + "/mcp";
    public const string HealthAddress = Address + "/health";

    private readonly int _port;
    private readonly SemaphoreSlim _lifecycle = new(1);
    private readonly SemaphoreSlim _work = new(2);
    private readonly SemaphoreSlim _remoteWork = new(4);
    private readonly CancellationTokenSource _ending = new();
    private readonly LocalModelApi _api;
#if NOTHING_LAPTOP
    private readonly LocalImageAccess _images;
    private Nothing.ComputerUse.ComputerUseMcpServer? _cuMcp;
#endif
    private volatile WebApplication? _host;
    private Access? _apiAccess;
    private Access? _mcpAccess;
    private Access? _cuMcpAccess;
    private bool _disposed;

    public int ListeningPort => _port;
    public string ListeningAddress => $"http://127.0.0.1:{_port}";
    public bool Running => _host is not null;
    public bool ApiActive => Volatile.Read(ref _apiAccess) is not null;
    public bool McpActive => Volatile.Read(ref _mcpAccess) is not null;
    public bool CuMcpActive => Volatile.Read(ref _cuMcpAccess) is not null;
    public string? Error { get; private set; }

#if NOTHING_LAPTOP
    public void SetComputerUseMcp(Nothing.ComputerUse.ComputerUseMcpServer? server) => _cuMcp = server;
#endif

    public LocalServer(InferenceEngine engine, Func<LocalModelSnapshot> readModels
#if NOTHING_LAPTOP
        , DiffusionLibrary library, DiffusionEngine diffusion, string workspace
#endif
        , int port = Port)
    {
        _port = port;
#if NOTHING_LAPTOP
        _images = new(library, diffusion, workspace, _work);
        _api = new(engine, readModels, _work, _remoteWork, BuildAuthenticatedHealth,
            () => _images.Models().Select(m => m.Id).ToArray());
#else
        _api = new(engine, readModels, _work, _remoteWork, BuildAuthenticatedHealth);
#endif
    }

    private object BuildAuthenticatedHealth()
    {
        ApiModel[] models = Models();
        return new
        {
            status = "ok",
            service = "nothing",
            version = ServerVersion(),
            busy = _work.CurrentCount == 0,
            remote_active = 4 - _remoteWork.CurrentCount,
            endpoints = new
            {
                api = ApiActive,
                image_mcp = McpActive,
                computer_use_mcp = CuMcpActive,
            },
            models = new
            {
                chat = models.Count(m => m.Kind == "chat"),
                remote = models.Count(m => m.IsRemote),
                image = models.Count(m => m.Kind == "image"),
            },
        };
    }

    private static string ServerVersion() =>
        typeof(LocalServer).Assembly.GetName().Version?.ToString(3) ?? "2.7.0";

    public ApiModel[] Models() =>
#if NOTHING_LAPTOP
        [.. _api.Models(), .. _images.Models()];
#else
        _api.Models();
#endif

    public async Task ApplyAsync(LocalAccessSettings settings)
    {
        await _lifecycle.WaitAsync(_ending.Token).ConfigureAwait(false);
        try
        {
            _ending.Token.ThrowIfCancellationRequested();
            SetAccess(ref _apiAccess, settings.ApiEnabled && LocalAccessSettings.ValidKey(settings.ApiKey) ? settings.ApiKey : null);
#if NOTHING_LAPTOP
            SetAccess(ref _mcpAccess, settings.McpEnabled && LocalAccessSettings.ValidKey(settings.McpKey) ? settings.McpKey : null);
            SetAccess(ref _cuMcpAccess, settings.CuMcpEnabled && LocalAccessSettings.ValidKey(settings.CuMcpKey) ? settings.CuMcpKey : null);
#endif
            if (_apiAccess is null && _mcpAccess is null && _cuMcpAccess is null) await StopHostAsync().ConfigureAwait(false);
            else if (_host is null) await StartHostAsync().ConfigureAwait(false);
        }
        finally { _lifecycle.Release(); }
    }

    private async Task StartHostAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [], ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Production",
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, _port, listener => listener.Protocols = HttpProtocols.Http1);
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentConnections = 32;
            options.Limits.MaxRequestBodySize = 32 * 1024 * 1024;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
        });
#if NOTHING_LAPTOP
        _images.AddMcp(builder.Services);
#endif
        WebApplication app = builder.Build();
        app.Use(AuthorizeAsync);
        app.MapGet("/health", () => Results.Json(new { status = "ok", service = "nothing", version = ServerVersion() }));
        _api.Map(app, Models);
#if NOTHING_LAPTOP
        _images.Map(app);
        app.MapMcp("/mcp");
        _cuMcp?.Map(app, () => ListeningAddress);
#endif
        try
        {
            await app.StartAsync(_ending.Token).ConfigureAwait(false);
            _host = app;
            Error = null;
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            Error = $"Couldn't start the local server on port {_port}. Close the app using that port and save again.";
            await app.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task AuthorizeAsync(HttpContext context, RequestDelegate next)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (!IsLocalRequest(context, out string? allowedOrigin))
        {
            await LocalModelApi.Error(context, "This service accepts local requests.", "invalid_origin", 403).ExecuteAsync(context);
            return;
        }

        if (allowedOrigin is not null)
        {
            context.Response.Headers.AccessControlAllowOrigin = allowedOrigin;
            context.Response.Headers.Append("Vary", "Origin");
            context.Response.Headers["Access-Control-Expose-Headers"] = "Mcp-Session-Id, MCP-Protocol-Version";
        }

        if (HttpMethods.IsOptions(context.Request.Method))
        {
            if (allowedOrigin is not null)
            {
                context.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, DELETE, OPTIONS";
                context.Response.Headers["Access-Control-Allow-Headers"] = "Authorization, Content-Type, Accept, Mcp-Session-Id, MCP-Protocol-Version, Last-Event-ID";
                context.Response.Headers["Access-Control-Max-Age"] = "600";
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        // Loopback-only minimal liveness probe (zero secrets or configuration exposed).
        if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path.Equals("/health", StringComparison.OrdinalIgnoreCase))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        Access? access = context.Request.Path.StartsWithSegments("/mcp/computer-use") ? Volatile.Read(ref _cuMcpAccess)
            : context.Request.Path.StartsWithSegments("/mcp") ? Volatile.Read(ref _mcpAccess)
            : context.Request.Path.StartsWithSegments("/v1") ? Volatile.Read(ref _apiAccess) : null;
        if (access is null)
        {
            await LocalModelApi.Error(context, "This endpoint is unavailable.", "endpoint_unavailable", 404).ExecuteAsync(context);
            return;
        }
        if (!access.Authorizes(context.Request.Headers.Authorization))
        {
            await LocalModelApi.Error(context, "Supply the bearer key from Nothing settings.", "invalid_api_key", 401).ExecuteAsync(context);
            return;
        }

        CancellationToken connection = context.RequestAborted;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(connection, access.Stopped, _ending.Token);
        context.RequestAborted = request.Token;
        try
        {
            request.Token.ThrowIfCancellationRequested();
            await next(context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { context.Abort(); }
        catch (Exception error)
        {
            if (context.Response.HasStarted || request.IsCancellationRequested) context.Abort();
            else
            {
                IResult result = error switch
                {
                    LocalApiException api => LocalModelApi.Error(context, api.Message, api.Code, api.Status),
                    JsonException => LocalModelApi.Error(context, "The request contains malformed JSON or settings.", "invalid_json", 400),
                    BadHttpRequestException bad when bad.StatusCode == 413 => LocalModelApi.Error(context, "The request is too large.", "request_too_large", 413),
                    BadHttpRequestException bad when bad.StatusCode == 415 => LocalModelApi.Error(context, "Unsupported content type.", "unsupported_media_type", 415),
                    InferenceException inf => LocalModelApi.Error(context,
                        string.IsNullOrWhiteSpace(inf.Message) ? "The local model couldn't finish the request. Check the engine and model files in Nothing." : inf.Message,
                        "model_unavailable", 503),
                    _ => LocalModelApi.Error(context, "The local service couldn't complete the request.", "server_error", 500),
                };
                await result.ExecuteAsync(context).ConfigureAwait(false);
            }
        }
        finally { context.RequestAborted = connection; }
    }

    private bool IsLocalRequest(HttpContext context, out string? allowedOrigin)
    {
        allowedOrigin = null;
        HostString host = context.Request.Host;
        if (context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address) ||
            host.Port is not null && host.Port != _port ||
            !(host.Host == "127.0.0.1" || host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
            return false;

        var origin = context.Request.Headers.Origin;
        if (origin.Count == 0) return true;
        if (origin.Count != 1) return false;
        string? candidate = origin[0];
        if (string.Equals(candidate, ListeningAddress, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(candidate, $"http://localhost:{_port}", StringComparison.OrdinalIgnoreCase))
        {
            allowedOrigin = candidate;
            return true;
        }
        return false;
    }

    private static void SetAccess(ref Access? access, string? key)
    {
        if (key is not null && access?.Matches(key) == true) return;
        Access? previous = Interlocked.Exchange(ref access, key is null ? null : new(key));
        previous?.Dispose();
    }

    private async Task StopHostAsync()
    {
        Error = null;
        if (_host is not { } app) return;
        _host = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await app.StopAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        finally { await app.DisposeAsync().ConfigureAwait(false); }
    }

    public void Cancel()
    {
        if (!_disposed)
        {
            try { _ending.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { _ending.Cancel(); } catch (ObjectDisposedException) { }
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            SetAccess(ref _apiAccess, null);
            SetAccess(ref _mcpAccess, null);
            SetAccess(ref _cuMcpAccess, null);
            await StopHostAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
            _ending.Dispose();
            _lifecycle.Dispose();
            _work.Dispose();
            _remoteWork.Dispose();
        }
    }

    private sealed class Access : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly byte[] _digest;
        public CancellationToken Stopped { get; }

        public Access(string key)
        {
            _digest = SHA256.HashData(Encoding.ASCII.GetBytes(key));
            Stopped = _stop.Token;
        }

        public bool Matches(string key) =>
            CryptographicOperations.FixedTimeEquals(_digest, SHA256.HashData(Encoding.ASCII.GetBytes(key)));

        public bool Authorizes(string? header) => AuthenticationHeaderValue.TryParse(header, out var supplied) &&
            supplied.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) && supplied.Parameter is { } key &&
            LocalAccessSettings.ValidKey(key) && Matches(key);

        public void Dispose()
        {
            _stop.Cancel();
            _stop.Dispose();
        }
    }
}
