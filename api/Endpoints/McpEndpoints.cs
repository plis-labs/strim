using System.Text.Json;
using System.Text.Json.Nodes;
using Api.Configuration;
using Api.Data;
using Api.Services;
using Microsoft.AspNetCore.Http.Features;

namespace Api.Endpoints;

/// <summary>
/// The MCP surface at <c>POST /api/mcp</c>: JSON-RPC 2.0 with <c>initialize</c>, <c>tools/list</c> and <c>tools/call</c>,
/// answered as the signed-in Strim account. It changes nothing, but a non-GET API route validates the antiforgery token
/// like every other one, so the caller sends X-CSRF-TOKEN beside the session cookie; the session cookie identifies the
/// caller and the general rate limit bounds it.
/// </summary>
public static class McpEndpoints
{
  public const string Path = "/api/mcp";
  private const long MaxRequestBytes = 256 * 1024;

  public static IEndpointRouteBuilder MapMcpEndpoints(this IEndpointRouteBuilder app)
  {
    app.MapPost(Path, async (HttpContext context, CancellationToken cancellationToken) =>
      {
        var userId = context.User.UserId();
        if (string.IsNullOrEmpty(userId)) return Results.Unauthorized();

        // The server-side limit also covers a body sent without Content-Length.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } maxBodySize)
          maxBodySize.MaxRequestBodySize = MaxRequestBytes;
        if (context.Request.ContentLength is > MaxRequestBytes)
          return Results.Problem("The MCP request is too large.", statusCode: StatusCodes.Status413PayloadTooLarge);

        JsonNode? request;
        try
        {
          request = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
          return Results.Json(new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["id"] = null,
            ["error"] = new JsonObject { ["code"] = -32700, ["message"] = "Parse error: the body must be a JSON-RPC 2.0 object." },
          });
        }

        var services = context.RequestServices;
        var server = new McpServer(
          services.GetRequiredService<AppDbContext>(),
          services.GetRequiredService<PlaylistPipeline>(),
          services.GetRequiredService<PlaylistJobGate>(),
          services.GetRequiredService<ILogger<McpServer>>(),
          userId);

        var answer = await server.HandleAsync(request, cancellationToken);
        // A notification has no answer; the client only needs to know it arrived.
        return answer is null ? Results.Accepted() : Results.Json(answer);
      })
      .RequireCsrfToken()
      .RequireAuthorization()
      .RequireRateLimiting(Security.RateLimits.General);

    return app;
  }
}
