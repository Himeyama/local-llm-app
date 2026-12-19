using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace LocalLlm.Gui.Services;

sealed class McpHttpServer
{
    public const int Port = 18765;
    public static string Endpoint => $"http://127.0.0.1:{Port}/mcp";
    const string LatestVersion = "2025-11-25";
    static readonly string[] versions = [LatestVersion, "2025-06-18"];
    readonly WebApplication web;
    readonly byte[] authorization;
    readonly SemaphoreSlim requests = new(16);
    readonly FixedWindowRateLimiter toolCalls = new(new FixedWindowRateLimiterOptions {
        PermitLimit = 120, Window = TimeSpan.FromMinutes(1), AutoReplenishment = true, QueueLimit = 0
    });
    readonly Func<string, JsonObject, CancellationToken, Task<object>> callTool;

    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    McpHttpServer(WebApplication web, Func<string, JsonObject, CancellationToken, Task<object>> callTool)
    {
        this.web = web;
        this.callTool = callTool;
        authorization = Encoding.ASCII.GetBytes(Token);
        web.Run(HandleAsync);
    }

    public static async Task<McpHttpServer> StartAsync(Func<string, JsonObject, CancellationToken, Task<object>> callTool,
        CancellationToken cancellationToken = default, int port = Port)
    {
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(3));
        builder.WebHost.UseKestrelCore();
        builder.WebHost.ConfigureKestrel(options => {
            options.AddServerHeader = false;
            options.Listen(IPAddress.Loopback, port, listen => listen.Protocols = HttpProtocols.Http1);
            options.Limits.MaxRequestBodySize = 256 * 1024;
            options.Limits.MaxConcurrentConnections = 32;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
        });
        WebApplication web = builder.Build();
        McpHttpServer server = new(web, callTool);
        try { await web.StartAsync(cancellationToken); }
        catch
        {
            server.toolCalls.Dispose();
            await web.DisposeAsync();
            throw;
        }
        return server;
    }

    public async Task StopAsync()
    {
        try { await web.StopAsync(); }
        finally
        {
            toolCalls.Dispose();
            await web.DisposeAsync();
        }
    }

    async Task HandleAsync(HttpContext context)
    {
        HttpRequest request = context.Request;
        HttpResponse response = context.Response;
        response.Headers.CacheControl = "no-store";
        string authority = $"127.0.0.1:{context.Connection.LocalPort}";
        if (request.Headers.TryGetValue("Origin", out Microsoft.Extensions.Primitives.StringValues origin) &&
            (origin.Count != 1 || origin[0] != "http://" + authority))
        {
            response.StatusCode = 403;
            return;
        }
        if (request.Host.Value != authority) { response.StatusCode = 403; return; }
        if (request.Path != "/mcp" || request.QueryString.HasValue) { response.StatusCode = 404; return; }
        string supplied = request.Headers.Authorization.ToString();
        const string bearer = "Bearer ";
        if (supplied.Length != bearer.Length + authorization.Length ||
            !supplied.StartsWith(bearer, StringComparison.OrdinalIgnoreCase) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied[bearer.Length..]), authorization))
        {
            response.StatusCode = 401;
            response.Headers.WWWAuthenticate = "Bearer";
            return;
        }
        if (request.Headers.TryGetValue("MCP-Protocol-Version", out Microsoft.Extensions.Primitives.StringValues protocol) &&
            (protocol.Count != 1 || !versions.Contains(protocol[0])))
        {
            response.StatusCode = 400;
            return;
        }
        if (!HttpMethods.IsPost(request.Method))
        {
            response.StatusCode = 405;
            response.Headers.Allow = "POST";
            return;
        }
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out MediaTypeHeaderValue? mediaType) ||
            !mediaType.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = 415;
            return;
        }
        if (!requests.Wait(0)) { response.StatusCode = 503; return; }
        try
        {
            using CancellationTokenSource readTimeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            readTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            JsonNode? input = await JsonNode.ParseAsync(request.Body, cancellationToken: readTimeout.Token);
            await DispatchAsync(context, input);
        }
        catch (JsonException) when (!response.HasStarted)
        {
            await ErrorAsync(response, null, -32700, "Parse error", 400);
        }
        catch (ArgumentException) when (!response.HasStarted)
        {
            await ErrorAsync(response, null, -32600, "Invalid request", 400);
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex) when (!response.HasStarted) { response.StatusCode = ex.StatusCode; }
        catch (OperationCanceledException) when (!response.HasStarted) { response.StatusCode = 408; }
        catch (IOException) when (context.RequestAborted.IsCancellationRequested) { }
        finally { requests.Release(); }
    }

    async Task DispatchAsync(HttpContext context, JsonNode? input)
    {
        HttpResponse response = context.Response;
        if (input is not JsonObject message || StringValue(message["jsonrpc"]) != "2.0" ||
            StringValue(message["method"]) is not { Length: > 0 } method)
        {
            await ErrorAsync(response, null, -32600, "Invalid request", 400);
            return;
        }
        if (!message.ContainsKey("id"))
        {
            if (!method.StartsWith("notifications/", StringComparison.Ordinal))
                await ErrorAsync(response, null, -32600, "Invalid notification", 400);
            else response.StatusCode = 202;
            return;
        }
        JsonNode? id = message["id"];
        if (id?.GetValueKind() is not (JsonValueKind.String or JsonValueKind.Number))
        {
            await ErrorAsync(response, null, -32600, "Invalid request ID", 400);
            return;
        }
        JsonObject? parameters = message["params"] as JsonObject;
        if (message.ContainsKey("params") && parameters == null)
        {
            await ErrorAsync(response, id, -32602, "Invalid params");
            return;
        }

        object result;
        switch (method)
        {
            case "initialize":
                if (StringValue(parameters?["protocolVersion"]) is not { Length: > 0 } offered ||
                    parameters?["capabilities"] is not JsonObject || parameters["clientInfo"] is not JsonObject client ||
                    StringValue(client["name"]) == null || StringValue(client["version"]) == null)
                {
                    await ErrorAsync(response, id, -32602, "Invalid initialize params");
                    return;
                }
                result = new {
                    protocolVersion = versions.Contains(offered) ? offered : LatestVersion,
                    capabilities = new { tools = new { listChanged = false } },
                    serverInfo = new {
                        name = "local-llm-gui",
                        version = typeof(McpHttpServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"
                    }
                };
                break;
            case "ping":
                result = new { };
                break;
            case "tools/list":
                result = new { tools = McpTools.Definitions };
                break;
            case "tools/call":
                if (StringValue(parameters?["name"]) is not { } name ||
                    (parameters!.ContainsKey("arguments") && parameters["arguments"] is not JsonObject))
                {
                    await ErrorAsync(response, id, -32602, "Invalid tool call params");
                    return;
                }
                if (!McpTools.IsKnown(name))
                {
                    await ErrorAsync(response, id, -32602, "Unknown tool");
                    return;
                }
                using (RateLimitLease permit = toolCalls.AttemptAcquire())
                {
                    if (!permit.IsAcquired)
                    {
                        response.StatusCode = 429;
                        response.Headers.RetryAfter = "60";
                        return;
                    }
                }
                JsonObject arguments = parameters["arguments"] as JsonObject ?? new();
                try
                {
                    McpTools.Validate(name, arguments);
                    // An HTTP disconnect does not cancel app operations. Shutdown still cancels pending calls.
                    CancellationToken shutdown = web.Lifetime.ApplicationStopping;
                    object value = await callTool(name, arguments, shutdown);
                    string text = value as string ?? JsonSerializer.Serialize(value);
                    result = new { content = new[] { new { type = "text", text } } };
                }
                catch (OperationCanceledException)
                {
                    result = ToolError("処理は中止されました。");
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    result = ToolError(ex.Message);
                }
                catch (Exception)
                {
                    result = ToolError("アプリで操作を完了できませんでした。");
                }
                break;
            default:
                await ErrorAsync(response, id, -32601, "Method not found");
                return;
        }
        await response.WriteAsJsonAsync(new { jsonrpc = "2.0", id, result });
    }

    static object ToolError(string text) => new { isError = true, content = new[] { new { type = "text", text } } };

    static Task ErrorAsync(HttpResponse response, JsonNode? id, int code, string message, int status = 200)
    {
        response.StatusCode = status;
        return response.WriteAsJsonAsync(new { jsonrpc = "2.0", id, error = new { code, message } });
    }

    static string? StringValue(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue(out string? text) ? text : null;
}
