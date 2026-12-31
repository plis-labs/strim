using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Api.Configuration;
using Api.Data;
using Api.Services;
using Api.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Api.Tests;

/// <summary>
/// The MCP boundary: discovery, playlist and watchlist search, marks, kinds, continuation, permissions, and the promise
/// that a call changes nothing. Fictional titles only; the upstream playlist is the factory's stub. Each fixture uses
/// its own stub URL so the pipeline's URL-keyed cache never mixes two tests' bodies.
/// </summary>
public class McpServerTests(StrimAppFactory factory) : IClassFixture<StrimAppFactory>
{
  private const string Playlist = """
#EXTM3U
#EXTINF:-1 tvg-id="harbour" group-title="Movies · 4K",Harbour Lights (2018)
http://streams.example/harbour
#EXTINF:-1 tvg-id="carbon" group-title="Movies · 4K",Carbon Copy (1999)
http://streams.example/carbon
#EXTINF:-1 tvg-id="marsh" group-title="Series · UK",Marsh Station S01E01
http://streams.example/marsh-1
#EXTINF:-1 tvg-id="marsh" group-title="Series · UK",Marsh Station S01E02
http://streams.example/marsh-2
#EXTINF:-1 tvg-id="comet" group-title="Old Films",Paper Comet (1961)
http://streams.example/comet
""";

  private const string Overlapping = """
#EXTM3U
#EXTINF:-1 group-title="Old Films",Harbour Lights (2018)
http://streams.example/harbour-old
#EXTINF:-1 group-title="Movies · 4K",Harbour Lights (2018)
http://streams.example/harbour
""";

  // The episode marker may carry a gap, as "S01 E01"; the Library recognises both forms. The film copies differ in a
  // leading language tag and a trailing quality marker, which name a variant of one title.
  private const string DisplayFormats = """
#EXTM3U
#EXTINF:-1 group-title="Series · UK",Harbour Lights S01 E01
http://streams.example/harbour-s1e1
#EXTINF:-1 group-title="Series · UK",Harbour Lights S01 E02
http://streams.example/harbour-s1e2
#EXTINF:-1 group-title="Series · UK",FBI - Most Wanted S01 E01
http://streams.example/fbi-mw-s1e1
#EXTINF:-1 group-title="Series · UK",Most Wanted S01 E01
http://streams.example/mw-s1e1
#EXTINF:-1 group-title="Movies · 4K",DE - Heat (1995) 4K
http://streams.example/heat-de
#EXTINF:-1 group-title="Movies · 4K",Heat (1995)
http://streams.example/heat
""";

  private static readonly string Harbour = MarkKey.From("Harbour Lights (2018)", MarkKind.Film)!.Key;
  private static readonly string Carbon = MarkKey.From("Carbon Copy (1999)", MarkKind.Film)!.Key;
  private static readonly string Comet = MarkKey.From("Paper Comet (1961)", MarkKind.Film)!.Key;
  private static readonly string Kiln = MarkKey.From("Kiln (2026)", MarkKind.Film)!.Key;

  private static Task<JsonElement> Json(HttpResponseMessage response) =>
    response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();

  private static McpServer Server(IServiceProvider services, string userId) =>
    new(
      services.GetRequiredService<AppDbContext>(), services.GetRequiredService<PlaylistPipeline>(),
      services.GetRequiredService<PlaylistJobGate>(), NullLogger<McpServer>.Instance, userId);

  private static JsonObject Call(string tool, object arguments) =>
    new()
    {
      ["jsonrpc"] = "2.0",
      ["id"] = 1,
      ["method"] = "tools/call",
      ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = JsonSerializer.SerializeToNode(arguments) },
    };

  /// <summary>The node reached by following property names from <paramref name="node"/>.</summary>
  private static JsonNode? At(JsonNode? node, params string[] path)
  {
    var current = node;
    foreach (var name in path) current = current!.AsObject()[name];
    return current;
  }

  private static string Field(JsonNode? node, string name) =>
    node!.AsObject()[name]!.GetValue<string>();

  private static string? TextField(JsonNode? node, string name) =>
    node!.AsObject()[name] is JsonValue value ? value.GetValue<string>() : null;

  private static int? IntField(JsonNode? node, string name) =>
    node!.AsObject()[name] is JsonValue value ? value.GetValue<int>() : null;

  private static bool? BoolField(JsonNode? node, string name) =>
    node!.AsObject()[name] is JsonValue value ? value.GetValue<bool>() : null;

  private static string? Message(JsonObject result)
  {
    if (result["content"] is not JsonArray content || content.Count == 0) return null;
    return content[0] is JsonObject first && first["text"] is JsonValue text && text.TryGetValue<string>(out var value)
      ? value
      : null;
  }

  private static bool IsError(JsonObject result) =>
    result["isError"] is JsonValue flag && flag.TryGetValue<bool>(out var value) && value;

  private static async Task<JsonObject> StructuredAsync(McpServer server, string tool, object arguments)
  {
    var answer = await server.HandleAsync(Call(tool, arguments), CancellationToken.None);
    var result = answer!["result"]!.AsObject();
    Assert.False(IsError(result), Message(result));
    return result["structuredContent"]!.AsObject();
  }

  private static async Task<bool> FailsAsync(McpServer server, string tool, object arguments)
  {
    var answer = await server.HandleAsync(Call(tool, arguments), CancellationToken.None);
    return IsError(answer!["result"]!.AsObject());
  }

  private static async Task<JsonArray> TitlesAsync(McpServer server, Guid playlistId, string query, object? extra = null)
  {
    var arguments = new JsonObject { ["playlistId"] = playlistId.ToString(), ["query"] = query };
    if (extra is not null)
    {
      foreach (var pair in JsonSerializer.SerializeToNode(extra)!.AsObject())
      {
        arguments[pair.Key] = pair.Value?.DeepClone();
      }
    }

    return (await StructuredAsync(server, "titles_search", arguments))["titles"]!.AsArray();
  }

  private static Task<JsonObject> TitlesPageAsync(McpServer server, object arguments) =>
    StructuredAsync(server, "titles_search", arguments);

  /// <summary>One title of a tool answer, read without assuming which fields the call carries.</summary>
  private static (string Title, string? Key, string? Kind, int? Year, string? Group, bool? Enabled, string? Availability) TitleOf(JsonNode? node) =>
    (
      Field(node, "title"),
      TextField(node, "titleKey"),
      TextField(node, "kind"),
      IntField(node, "year"),
      TextField(node, "group"),
      BoolField(node, "enabled"),
      TextField(node, "availability"));

  /// <summary>The distinct mark keys the Library gives these entry names, in the order they are given.</summary>
  private static List<string> KeysOf(params (string Name, MarkKind Kind)[] entries) =>
    entries.Select(e => MarkKey.From(e.Name, e.Kind)!.Key).Distinct(StringComparer.Ordinal).ToList();

  /// <summary>
  /// Registers the playlist body at a fresh stub URL so the pipeline's URL-keyed source cache can never
  /// serve one test's body to another test sharing this factory.
  /// </summary>
  private string StubUrl(string playlist)
  {
    // Registered where the factory's stub handler reads a whole address, query included, as FetchLoggingTests does:
    // the playlist URL key alone is one key for every fixture this class shares the factory with.
    var separator = StrimAppFactory.UpstreamUrl.Contains('?') ? '&' : '?';
    var url = $"{StrimAppFactory.UpstreamUrl}{separator}fixture={Guid.NewGuid():N}";
    factory.UpstreamResponses[url] = () => new HttpResponseMessage(HttpStatusCode.OK)
    {
      Content = new StringContent(playlist, Encoding.UTF8, "application/x-mpegurl"),
    };
    return url;
  }

  private async Task<(ApiClient Client, Guid Id, string OwnerId)> OwnedAsync(params string[] disabledGroups) =>
    await OwnedFromAsync(Playlist, disabledGroups);

  private async Task<(ApiClient Client, Guid Id, string OwnerId)> OwnedFromAsync(string playlist, params string[] disabledGroups)
  {
    var url = StubUrl(playlist);
    var client = new ApiClient(factory.CreateClient());
    (await client.RegisterAsync("mcp-" + Guid.NewGuid().ToString("N")[..10])).EnsureSuccessStatusCode();
    var created = await client.PostAsync("/api/playlists", new { name = "Home", sourceUrl = url, disabledGroups });
    var id = (await Json(created)).GetProperty("id").GetGuid();
    return (client, id, await OwnerOfAsync(id));
  }

  private async Task<string> OwnerOfAsync(Guid id)
  {
    using var scope = factory.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    return (await db.Playlists.AsNoTracking().Where(p => p.Id == id).Select(p => p.OwnerId).SingleAsync())!;
  }

  private async Task<string> UserIdOfAsync(string userName)
  {
    using var scope = factory.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    return await db.Users.AsNoTracking().Where(u => u.UserName == userName).Select(u => u.Id).FirstAsync();
  }

  private async Task<(ApiClient Viewer, string UserId)> ViewerOfAsync(ApiClient owner, Guid id)
  {
    var token = (await Json(await owner.PostAsync($"/api/playlists/{id}/shares", new { label = "Guest" })))
      .GetProperty("inviteToken").GetString();
    var viewer = new ApiClient(factory.CreateClient());
    var name = "mcp-view-" + Guid.NewGuid().ToString("N")[..8];
    (await viewer.RegisterAsync(name)).EnsureSuccessStatusCode();
    (await viewer.PostAsync("/api/shares/accept", new { token })).EnsureSuccessStatusCode();
    return (viewer, await UserIdOfAsync(name));
  }

  [Fact]
  public async Task McpRoute_IsRegistered_AndAnswersHttpRequests()
  {
    var (client, _, _) = await OwnedAsync();

    var init = await Json(await client.PostAsync("/api/mcp", new { jsonrpc = "2.0", id = 1, method = "initialize" }));
    Assert.Equal(McpServer.ProtocolVersion, init.GetProperty("result").GetProperty("protocolVersion").GetString());
    Assert.True(init.GetProperty("result").GetProperty("capabilities").TryGetProperty("tools", out _));

    var listed = await Json(await client.PostAsync("/api/mcp", new { jsonrpc = "2.0", id = 2, method = "tools/list" }));
    var names = listed.GetProperty("result").GetProperty("tools").EnumerateArray()
      .Select(t => t.GetProperty("name").GetString()).ToArray();
    Assert.Equal(new[] { "playlists_list", "titles_search", "watchlist_search" }, names);

    var called = await Json(await client.PostAsync("/api/mcp", new
    {
      jsonrpc = "2.0", id = 3, method = "tools/call",
      @params = new { name = "playlists_list", arguments = new { } },
    }));
    Assert.False(called.GetProperty("result").GetProperty("isError").GetBoolean());
    Assert.NotEmpty(called.GetProperty("result").GetProperty("structuredContent").GetProperty("playlists").EnumerateArray());

    // An anonymous caller is turned away at the boundary, before any tool runs.
    var anonymous = factory.CreateClient();
    var denied = await anonymous.PostAsJsonAsync("/api/mcp", new { jsonrpc = "2.0", id = 1, method = "initialize" });
    Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

    // A signed-in caller without the antiforgery token is refused, as on every other non-GET API route.
    var withoutToken = await client.PostAsync("/api/mcp", new { jsonrpc = "2.0", id = 4, method = "initialize" }, withCsrf: false);
    Assert.Equal(HttpStatusCode.BadRequest, withoutToken.StatusCode);
  }

  [Fact]
  public async Task Initialize_And_ToolsList_PublishTheSchemas()
  {
    using var scope = factory.Services.CreateScope();
    var server = Server(scope.ServiceProvider, "anonymous-is-not-asked");

    var init = await server.HandleAsync(
      JsonNode.Parse("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"}"), CancellationToken.None);
    Assert.Equal(McpServer.ProtocolVersion, Field(init!["result"], "protocolVersion"));
    Assert.NotNull(At(init!["result"], "capabilities", "tools"));

    var listed = await server.HandleAsync(
      new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "tools/list" }, CancellationToken.None);
    var tools = listed!["result"]!.AsObject()["tools"]!.AsArray();
    Assert.Equal(new[] { "playlists_list", "titles_search", "watchlist_search" },
      tools.Select(t => Field(t, "name")).ToArray());
    Assert.All(tools, t => Assert.Equal("object", Field(At(t, "inputSchema"), "type")));
    Assert.All(tools, t => Assert.False(string.IsNullOrWhiteSpace(Field(t, "description"))));
    var required = At(tools[1], "inputSchema", "required")!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
    Assert.Equal(new[] { "playlistId", "query" }, required);
    // watchlist_search accepts an optional title query.
    Assert.NotNull(At(tools[2], "inputSchema", "properties", "query"));
  }

  [Fact]
  public async Task MalformedCalls_AreUnderstood()
  {
    using var scope = factory.Services.CreateScope();
    var server = Server(scope.ServiceProvider, "anonymous-is-not-asked");

    var unknownMethod = await server.HandleAsync(
      JsonObject.Parse("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/write\"}"), CancellationToken.None);
    Assert.Equal(-32601, At(unknownMethod, "error", "code")!.GetValue<int>());
    var unknownTool = await server.HandleAsync(Call("delete_everything", new { }), CancellationToken.None);
    Assert.Equal(-32602, At(unknownTool, "error", "code")!.GetValue<int>());
    Assert.True(await FailsAsync(server, "titles_search", new { query = "harbour" }));
    Assert.True(await FailsAsync(server, "titles_search", new { playlistId = Guid.NewGuid(), query = "harbour" }));
    Assert.True(await FailsAsync(server, "titles_search", new { playlistId = Guid.NewGuid(), query = "h" }));
    Assert.Null(await server.HandleAsync(
      JsonObject.Parse("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}"), CancellationToken.None));
  }

  [Fact]
  public async Task TitlesSearch_CollapsesEpisodesAndVariants_AndPages()
  {
    var (_, id, ownerId) = await OwnedAsync("Old Films");

    using var scope = factory.Services.CreateScope();
    var server = Server(scope.ServiceProvider, ownerId);

    // Two episodes of one series collapse into a single series title, as the Library's titles path does.
    var marshPage = await TitlesPageAsync(server, new { playlistId = id, query = "Marsh" });
    var series = TitleOf(Assert.Single(marshPage["titles"]!.AsArray()));
    Assert.Equal("Marsh Station", series.Title);
    Assert.Equal("Series", series.Kind);
    Assert.NotNull(series.Key);
    Assert.Equal(1, IntField(marshPage, "total"));

    // One film, one title, with its year apart from the display title.
    var harbourPage = await TitlesPageAsync(server, new { playlistId = id, query = "Harbour" });
    var film = TitleOf(Assert.Single(harbourPage["titles"]!.AsArray()));
    Assert.Equal("Harbour Lights", film.Title);
    Assert.Equal(2018, film.Year);
    Assert.Equal("Movies", film.Kind);
    Assert.Equal(1, IntField(harbourPage, "total"));

    // Switched-off groups stay hidden by default and are marked enabled false when the owner asks.
    Assert.Empty(await TitlesAsync(server, id, "Comet"));
    var shown = await TitlesAsync(server, id, "Comet", new { includeDisabledGroups = true });
    var comet = TitleOf(Assert.Single(shown));
    Assert.False(comet.Enabled);
    Assert.Equal("Old Films", comet.Group);

    // Pagination walks distinct titles without repeats.
    var first = await TitlesPageAsync(server, new { playlistId = id, query = "ar", limit = 2 });
    Assert.Equal(2, first["titles"]!.AsArray().Count);
    Assert.Equal(3, IntField(first, "total"));
    Assert.True(first["hasMore"]!.GetValue<bool>());
    var next = await TitlesPageAsync(server, new
    {
      playlistId = id, query = "ar", limit = 2, offset = first["nextOffset"]!.GetValue<int>(),
    });
    var seenKeys = first["titles"]!.AsArray().Select(t => TitleOf(t).Key).ToHashSet();
    Assert.NotEmpty(next["titles"]!.AsArray());
    Assert.All(next["titles"]!.AsArray(), t => Assert.DoesNotContain(TitleOf(t).Key, seenKeys));

    // No provider address leaks into the answer.
    Assert.DoesNotContain(StrimAppFactory.UpstreamUrl, first.ToJsonString());

    // Kind filter still works.
    var seriesOnly = await TitlesAsync(server, id, "ar", new { kinds = new[] { "Series" } });
    Assert.All(seriesOnly, t => Assert.Equal("Series", TitleOf(t).Kind));
    Assert.True(await FailsAsync(server, "titles_search", new { playlistId = id, query = "ar", kinds = new[] { "Channels" } }));
  }

  [Fact]
  public async Task DisplayTitle_AndGrouping_FollowTheLibrarysMarks()
  {
    var (_, id, ownerId) = await OwnedFromAsync(DisplayFormats);
    using var scope = factory.Services.CreateScope();
    var server = Server(scope.ServiceProvider, ownerId);

    // One title per mark key, as the Library's titles path groups them, and each answer keeps the entry's kind.
    var seriesKeys = KeysOf(("Harbour Lights S01 E01", MarkKind.Series), ("Harbour Lights S01 E02", MarkKind.Series));
    var series = await TitlesAsync(server, id, "Harbour");
    Assert.Equal(seriesKeys.Count, series.Count);
    Assert.All(series, t => Assert.Equal("Series", TitleOf(t).Kind));
    // The answer also carries the keys and the display title the Library gives the name: the spaced episode marker
    // is stripped, exactly as the Library's titles path shows it.
    var seriesReturnedKeys = series.Select(t => TitleOf(t).Key).ToList();
    Assert.All(seriesReturnedKeys, key => Assert.NotNull(key));
    Assert.Equal(seriesKeys.OrderBy(k => k, StringComparer.Ordinal).ToArray(),
      seriesReturnedKeys.Select(k => k!).OrderBy(k => k, StringComparer.Ordinal).ToArray());
    Assert.All(series, t => Assert.Equal("Harbour Lights", TitleOf(t).Title));

    // The year stands apart from the display title, whatever decoration a provider wraps around the name.
    var heatKeys = KeysOf(("DE - Heat (1995) 4K", MarkKind.Film), ("Heat (1995)", MarkKind.Film));
    var plainKey = MarkKey.From("Heat (1995)", MarkKind.Film)!.Key;
    var heat = await TitlesAsync(server, id, "Heat");
    Assert.Equal(heatKeys.Count, heat.Count);
    var plain = TitleOf(Assert.Single(heat.Where(t => TitleOf(t).Key == plainKey).ToList()));
    Assert.Equal("Heat", plain.Title);
    Assert.Equal(1995, plain.Year);
    Assert.Equal("Movies", plain.Kind);

    // Two names that only start alike keep the keys the Library gives them, so neither answer covers the other.
    var fbiMark = MarkKey.From("FBI - Most Wanted S01 E01", MarkKind.Series)!;
    var plainMark = MarkKey.From("Most Wanted S01 E01", MarkKind.Series)!;
    var mostWantedKeys = KeysOf(("FBI - Most Wanted S01 E01", MarkKind.Series), ("Most Wanted S01 E01", MarkKind.Series));
    var mostWanted = await TitlesAsync(server, id, "Most Wanted");
    Assert.Equal(mostWantedKeys.Count, mostWanted.Count);
    // A bare count would let two rows carrying the same or a null key pass, so the returned keys are compared with
    // the distinct keys the Library gives the two names, and each row must carry its own key and display title.
    var returnedKeys = mostWanted.Select(t => TitleOf(t).Key).ToList();
    Assert.All(returnedKeys, key => Assert.NotNull(key));
    Assert.Equal(mostWantedKeys.Count, returnedKeys.Distinct(StringComparer.Ordinal).Count());
    Assert.Equal(mostWantedKeys.OrderBy(k => k, StringComparer.Ordinal).ToArray(),
      returnedKeys.Select(k => k!).OrderBy(k => k, StringComparer.Ordinal).ToArray());
    // Each answer carries the display title the Library gives its own key, with no fallback to the other name's
    // title, so a key that swallowed the other entry cannot pass here.
    Assert.Equal(fbiMark.DisplayTitle, TitleOf(Assert.Single(mostWanted.Where(t => TitleOf(t).Key == fbiMark.Key).ToList())).Title);
    Assert.Equal(plainMark.DisplayTitle, TitleOf(Assert.Single(mostWanted.Where(t => TitleOf(t).Key == plainMark.Key).ToList())).Title);
  }

  [Fact]
  public async Task Search_KeepsATwoLetterPrefixApart()
  {
    // "AI - " belongs to the film's name. The Library's mark key keeps it apart from the film that only shares the
    // rest of the name, so the answer holds both titles and lends neither one's mark to the other.
    var text = new StringBuilder("#EXTM3U\n");
    text.AppendLine("#EXTINF:-1 group-title=\"Movies · 4K\",AI - Harbour Lights (2018)");
    text.AppendLine("http://streams.example/harbour-ai");
    text.AppendLine("#EXTINF:-1 group-title=\"Movies · 4K\",Harbour Lights (2018)");
    text.AppendLine("http://streams.example/harbour");

    var (owner, id, ownerId) = await OwnedFromAsync(text.ToString());
    var prefixed = MarkKey.From("AI - Harbour Lights (2018)", MarkKind.Film)!.Key;
    (await owner.SendAsync(HttpMethod.Put, "/api/marks", new { name = "Harbour Lights (2018)", kind = "film", watchlist = true }))
      .EnsureSuccessStatusCode();

    using var scope = factory.Services.CreateScope();
    var server = Server(scope.ServiceProvider, ownerId);
    var titles = await TitlesAsync(server, id, "Harbour");
    Assert.Equal(new[] { prefixed, Harbour }.Distinct(StringComparer.Ordinal).Count(), titles.Count);
    Assert.True(BoolField(Assert.Single(titles.Where(t => TitleOf(t).Key == Harbour).ToList()), "watchlist"));
    if (prefixed != Harbour)
      Assert.Null(BoolField(Assert.Single(titles.Where(t => TitleOf(t).Key == prefixed).ToList()), "watchlist"));
  }

  [Fact]
  public async Task Watchlist_Availability_FollowsTheLibrarysTitleKey()
  {
    // The list holds one film whose name only starts with the watchlisted title's name.
    var text = new StringBuilder("#EXTM3U\n");
    text.AppendLine("#EXTINF:-1 group-title=\"Movies · 4K\",AI - Kiln (2026)");
    text.AppendLine("http://streams.example/kiln-ai");

    var (owner, id, ownerId) = await OwnedFromAsync(text.ToString());
    (await owner.SendAsync(HttpMethod.Put, "/api/marks", new { name = "Kiln (2026)", kind = "film", watchlist = true }))
      .EnsureSuccessStatusCode();

    using var scope = factory.Services.CreateScope();
    var server = Server(scope.ServiceProvider, ownerId);
    var answer = await StructuredAsync(server, "watchlist_search", new { playlistId = id });
    var only = Assert.Single(answer["titles"]!.AsArray());
    Assert.Equal(Kiln, Field(only, "titleKey"));
    // Available only when the Library gives that entry the watchlisted title's key; otherwise it stays absent and no
    // group answers for it.
    var sameTitle = MarkKey.From("AI - Kiln (2026)", MarkKind.Film)!.Key == Kiln;
    Assert.Equal(sameTitle ? "available" : "absent", Field(only, "availability"));
    if (!sameTitle) Assert.Null(TextField(only, "group"));
  }

  [Fact]
  public async Task ExpandedOwnerSearch_PrefersTheEnabledVersionOfATitle()
  {
    var (_, id, ownerId) = await OwnedFromAsync(Overlapping, "Old Films");
    using var scope = factory.Services.CreateScope();
    var server = Server(scope.ServiceProvider, ownerId);

    var hidden = TitleOf(Assert.Single(await TitlesAsync(server, id, "Harbour")));
    Assert.True(hidden.Enabled);
    Assert.Equal("Movies · 4K", hidden.Group);

    var page = await TitlesPageAsync(server, new { playlistId = id, query = "Harbour", includeDisabledGroups = true });
    var shown = TitleOf(Assert.Single(page["titles"]!.AsArray()));
    Assert.True(shown.Enabled);
    Assert.Equal("Movies · 4K", shown.Group);
    Assert.Equal(1, IntField(page, "total"));
  }

  [Fact]
  public async Task ExpandedOwnerSearch_FindsTheEnabledCopyPastTheScanWindow()
  {
    // 20,000 switched-off copies fill every scan window; the one enabled copy sits behind all of them.
    var text = new StringBuilder("#EXTM3U\n");
    for (var i = 0; i < 20_000; i++)
    {
      text.AppendLine("#EXTINF:-1 group-title=\"Old Films\",Harbour Lights (2018)");
      text.AppendLine($"http://streams.example/harbour-old-{i}");
    }
    text.AppendLine("#EXTINF:-1 group-title=\"Movies · 4K\",Harbour Lights (2018)");
    text.AppendLine("http://streams.example/harbour");

    var (_, id, ownerId) = await OwnedFromAsync(text.ToString(), "Old Films");
    using var scope = factory.Services.CreateScope();
    var server = Server(scope.ServiceProvider, ownerId);

    var page = await TitlesPageAsync(server, new { playlistId = id, query = "Harbour", includeDisabledGroups = true });
    var shown = TitleOf(Assert.Single(page["titles"]!.AsArray()));
    Assert.True(shown.Enabled);
    Assert.Equal("Movies · 4K", shown.Group);
    Assert.Equal(1, IntField(page, "total"));
  }

  [Fact]
  public async Task Search_KeepsTitlesBeyondADuplicatePopulationReachable()
  {
    // 20,000 copies of one film fill every scan window; the second title sits behind all of them.
    var text = new StringBuilder("#EXTM3U\n");
    for (var i = 0; i < 20_000; i++)
    {
      text.AppendLine("#EXTINF:-1 group-title=\"Movies · 4K\",Harbour Lights (2018)");
      text.AppendLine($"http://streams.example/harbour-{i}");
    }
    text.AppendLine($"#EXTINF:-1 group-title=\"Movies · 4K\",Carbon Copy (1999)");
    text.AppendLine("http://streams.example/carbon");

    var (_, id, ownerId) = await OwnedFromAsync(text.ToString());
    using var scope = factory.Services.CreateScope();
    var server = Server(scope.ServiceProvider, ownerId);

    var first = await TitlesPageAsync(server, new { playlistId = id, query = "ar", limit = 1 });
    Assert.Equal("Harbour Lights", TitleOf(Assert.Single(first["titles"]!.AsArray())).Title);
    Assert.Equal(2, IntField(first, "total"));
    Assert.True(BoolField(first, "hasMore"));

    var second = await TitlesPageAsync(server, new
    {
      playlistId = id, query = "ar", limit = 1, offset = first["nextOffset"]!.GetValue<int>(),
    });
    Assert.Equal("Carbon Copy", TitleOf(Assert.Single(second["titles"]!.AsArray())).Title);
    Assert.False(BoolField(second, "hasMore"));
  }

  [Fact]
  public async Task Search_KindFilterReachesTitlesPastTheScanWindow()
  {
    // 20,000 films of another kind fill every scan window; the one series behind them must still be found.
    var text = new StringBuilder("#EXTM3U\n");
    for (var i = 0; i < 20_000; i++)
    {
      text.AppendLine($"#EXTINF:-1 group-title=\"UK · Entertainment\",Ar Film {i:000} (2001)");
      text.AppendLine($"http://streams.example/ar-film-{i}");
    }
    text.AppendLine("#EXTINF:-1 group-title=\"Series · UK\",Ar Harbour S01E01");
    text.AppendLine("http://streams.example/ar-harbour-1");

    var (_, id, ownerId) = await OwnedFromAsync(text.ToString());
    using var scope = factory.Services.CreateScope();
    var server = Server(scope.ServiceProvider, ownerId);

    var page = await TitlesPageAsync(server, new { playlistId = id, query = "ar", kinds = new[] { "Series" } });
    var series = TitleOf(Assert.Single(page["titles"]!.AsArray()));
    Assert.Equal("Series", series.Kind);
    Assert.Equal("Ar Harbour", series.Title);
    Assert.Equal(1, IntField(page, "total"));
  }

  [Fact]
  public async Task Search_PagesAcrossGroupsWithoutShiftingTitles()
  {
    // Two groups whose matches interleave by name; paging must walk every distinct title exactly once,
    // whatever order the index returns them in.
    var text = new StringBuilder("#EXTM3U\n");
    for (var i = 0; i < 30; i++)
    {
      text.AppendLine($"#EXTINF:-1 group-title=\"Group A\",Harbour Film {i:00} (20{i % 10:00})");
      text.AppendLine($"http://streams.example/a-{i}");
      text.AppendLine($"#EXTINF:-1 group-title=\"Group B\",Harbour Film {i:00} (20{i % 10:00})");
      text.AppendLine($"http://streams.example/b-{i}");
    }

    var (_, id, ownerId) = await OwnedFromAsync(text.ToString());
    using var scope = factory.Services.CreateScope();
    var server = Server(scope.ServiceProvider, ownerId);

    var seen = new HashSet<string>(StringComparer.Ordinal);
    var offset = 0;
    for (var page = 0; page < 10; page++)
    {
      var answer = await TitlesPageAsync(server, new { playlistId = id, query = "Harbour", limit = 7, offset });
      var titles = answer["titles"]!.AsArray();
      if (titles.Count == 0) break;
      foreach (var title in titles)
      {
        var key = TitleOf(title).Key ?? TitleOf(title).Title;
        Assert.True(seen.Add(key), $"title {key} appeared twice across pages");
      }
      if (BoolField(answer, "hasMore") != true) break;
      offset = IntField(answer, "nextOffset")!.Value;
    }

    // 30 distinct years across two groups collapse to 30 distinct titles (same name+year in two groups
    // is one title); every one of them was reached.
    Assert.Equal(30, seen.Count);
  }

  [Fact]
  public async Task Watchlist_FindsATitlePastTheSearchWindow()
  {
    // 20,000 near-matches fill every scan window; the exact watchlisted film sits behind all of them.
    var text = new StringBuilder("#EXTM3U\n");
    for (var i = 0; i < 20_000; i++)
    {
      text.AppendLine($"#EXTINF:-1 group-title=\"Movies · 4K\",Kiln Echo {i:000}");
      text.AppendLine($"http://streams.example/kiln-echo-{i}");
    }
    text.AppendLine($"#EXTINF:-1 group-title=\"Movies · 4K\",Kiln (2026)");
    text.AppendLine("http://streams.example/kiln");

    var (owner, id, ownerId) = await OwnedFromAsync(text.ToString());
    (await owner.SendAsync(HttpMethod.Put, "/api/marks", new { name = "Kiln (2026)", kind = "film", watchlist = true }))
      .EnsureSuccessStatusCode();

    using var scope = factory.Services.CreateScope();
    var server = Server(scope.ServiceProvider, ownerId);
    var answer = await StructuredAsync(server, "watchlist_search", new { playlistId = id });
    var only = Assert.Single(answer["titles"]!.AsArray());
    Assert.Equal(Kiln, Field(only, "titleKey"));
    Assert.Equal("available", Field(only, "availability"));
    Assert.Equal("Movies · 4K", Field(only, "group"));
  }

  [Fact]
  public async Task OwnerChoosesSwitchedOffGroups_ButAViewerCannot()
  {
    var (owner, id, ownerId) = await OwnedAsync("Old Films");
    using (var ownerScope = factory.Services.CreateScope())
    {
      var server = Server(ownerScope.ServiceProvider, ownerId);
      Assert.Empty(await TitlesAsync(server, id, "Comet"));
      var shown = await TitlesAsync(server, id, "Comet", new { includeDisabledGroups = true });
      var title = TitleOf(Assert.Single(shown));
      Assert.False(title.Enabled);
      Assert.Equal("Old Films", title.Group);
    }

    var (_, viewerId) = await ViewerOfAsync(owner, id);
    using var viewerScope = factory.Services.CreateScope();
    var viewerServer = Server(viewerScope.ServiceProvider, viewerId);
    Assert.Empty(await TitlesAsync(viewerServer, id, "Comet"));
    Assert.Empty(await TitlesAsync(viewerServer, id, "Comet", new { includeDisabledGroups = true }));
  }

  [Fact]
  public async Task Lists_ShowOwnedAndShared_WithIdsToTellAlikeNamesApart()
  {
    var (owner, id, ownerId) = await OwnedAsync();
    (await owner.PostAsync("/api/playlists", new { name = "Home TV", sourceUrl = StubUrl(Playlist) }))
      .EnsureSuccessStatusCode();
    using (var ownerScope = factory.Services.CreateScope())
    {
      var server = Server(ownerScope.ServiceProvider, ownerId);
      var lists = (await StructuredAsync(server, "playlists_list", new { }))["playlists"]!.AsArray();
      Assert.Equal(2, lists.Count);
      Assert.All(lists, l => Assert.Equal("owner", Field(l, "role")));
      Assert.Equal(new[] { "Home", "Home TV" },
        lists.Select(l => Field(l, "name")).OrderBy(n => n, StringComparer.Ordinal).ToArray());
      Assert.Equal(2, lists.Select(l => Field(l, "playlistId")).Distinct().Count());
    }

    using (var profileScope = factory.Services.CreateScope())
    {
      var db = profileScope.ServiceProvider.GetRequiredService<AppDbContext>();
      var user = await db.Users.SingleAsync(u => u.Id == ownerId);
      user.UserName = "owner@example.invalid";
      user.NormalizedUserName = "OWNER@EXAMPLE.INVALID";
      db.Entry(user).Property(AppDbContext.DisplayNameProperty).CurrentValue = "Pool owner";
      await db.SaveChangesAsync();
    }

    var (_, viewerId) = await ViewerOfAsync(owner, id);
    using var viewerScope = factory.Services.CreateScope();
    var viewerServer = Server(viewerScope.ServiceProvider, viewerId);
    var shared = (await StructuredAsync(viewerServer, "playlists_list", new { }))["playlists"]!.AsArray();
    var only = Assert.Single(shared);
    Assert.Equal(id.ToString(), Field(only, "playlistId"));
    Assert.Equal("viewer", Field(only, "role"));
    Assert.Equal("Home", Field(only, "name"));
    Assert.Equal("Pool owner", Field(only, "ownerName"));
  }

  [Fact]
  public async Task StrangerAndRevokedViewer_CannotReadAPlaylist()
  {
    var (owner, id, _) = await OwnedAsync();

    // An unrelated account gets the same missing-playlist answer as an anonymous one.
    var stranger = new ApiClient(factory.CreateClient());
    var strangerName = "mcp-stranger-" + Guid.NewGuid().ToString("N")[..8];
    (await stranger.RegisterAsync(strangerName)).EnsureSuccessStatusCode();
    var strangerId = await UserIdOfAsync(strangerName);

    using (var scope = factory.Services.CreateScope())
    {
      var server = Server(scope.ServiceProvider, strangerId);
      Assert.True(await FailsAsync(server, "titles_search", new { playlistId = id, query = "harbour" }));
      Assert.True(await FailsAsync(server, "watchlist_search", new { playlistId = id }));
      Assert.Empty((await StructuredAsync(server, "playlists_list", new { }))["playlists"]!.AsArray());
    }

    // A viewer whose share the owner revokes loses access too.
    var (_, viewerId) = await ViewerOfAsync(owner, id);
    Guid shareId;
    using (var lookup = factory.Services.CreateScope())
    {
      var db = lookup.ServiceProvider.GetRequiredService<AppDbContext>();
      shareId = await db.PlaylistShares.AsNoTracking().Where(s => s.PlaylistId == id && s.ViewerUserId == viewerId)
        .Select(s => s.Id).FirstAsync();
    }

    (await owner.SendAsync(HttpMethod.Delete, $"/api/playlists/{id}/shares/{shareId}")).EnsureSuccessStatusCode();

    using (var scope = factory.Services.CreateScope())
    {
      var server = Server(scope.ServiceProvider, viewerId);
      Assert.True(await FailsAsync(server, "titles_search", new { playlistId = id, query = "harbour" }));
      Assert.True(await FailsAsync(server, "watchlist_search", new { playlistId = id }));
      Assert.Empty((await StructuredAsync(server, "playlists_list", new { }))["playlists"]!.AsArray());
    }
  }

  [Fact]
  public async Task Watchlist_IsPersonal_AndReportsAvailability()
  {
    var (owner, id, ownerId) = await OwnedAsync("Old Films");
    foreach (var (name, key) in new[]
      { ("Harbour Lights (2018)", Harbour), ("Kiln (2026)", Kiln), ("Paper Comet (1961)", Comet) })
    {
      Assert.False(string.IsNullOrEmpty(key));
      (await owner.SendAsync(HttpMethod.Put, "/api/marks", new { name, kind = "film", watchlist = true, rating = 1 }))
        .EnsureSuccessStatusCode();
    }

    var (viewer, viewerId) = await ViewerOfAsync(owner, id);
    (await viewer.SendAsync(HttpMethod.Put, "/api/marks", new { name = "Carbon Copy (1999)", kind = "film", watchlist = true }))
      .EnsureSuccessStatusCode();

    using (var ownerScope = factory.Services.CreateScope())
    {
      var server = Server(ownerScope.ServiceProvider, ownerId);
      var answer = await StructuredAsync(server, "watchlist_search", new { playlistId = id });
      var titles = answer["titles"]!.AsArray();
      Assert.Equal(3, titles.Count);
      Assert.Equal("ok", Field(answer, "playlistStatus"));
      var byKey = titles.ToDictionary(t => Field(t, "titleKey"), t => t!.AsObject());
      Assert.Equal("available", Field(byKey[Harbour], "availability"));
      Assert.Equal("Movies · 4K", Field(byKey[Harbour], "group"));
      Assert.Equal("switched-off", Field(byKey[Comet], "availability"));
      Assert.Equal("absent", Field(byKey[Kiln], "availability"));
      Assert.Null(byKey[Kiln]["group"]);

      // The optional query filters the caller's own watchlist by title text.
      var filtered = await StructuredAsync(server, "watchlist_search", new { query = "kiln" });
      var only = Assert.Single(filtered["titles"]!.AsArray());
      Assert.Equal(Kiln, Field(only, "titleKey"));
      Assert.Equal(1, IntField(filtered, "total"));

      var paged = await StructuredAsync(server, "watchlist_search", new { limit = 2 });
      Assert.True(BoolField(paged, "hasMore"));
      Assert.Equal(2, paged["titles"]!.AsArray().Count);
      Assert.All(paged["titles"]!.AsArray(), t => Assert.Null(TextField(t, "availability")));
    }

    using (var viewerScope = factory.Services.CreateScope())
    {
      var server = Server(viewerScope.ServiceProvider, viewerId);
      var titles = (await StructuredAsync(server, "watchlist_search", new { playlistId = id }))["titles"]!.AsArray();
      var only = Assert.Single(titles);
      Assert.Equal(Carbon, Field(only, "titleKey"));
      Assert.Equal("available", Field(only, "availability"));
    }

    var emptyUser = "mcp-empty-" + Guid.NewGuid().ToString("N")[..8];
    using (var emptyScope = factory.Services.CreateScope())
    {
      var server = Server(emptyScope.ServiceProvider, emptyUser);
      var empty = await StructuredAsync(server, "watchlist_search", new { });
      Assert.Equal(0, IntField(empty, "total"));
      Assert.Empty(empty["titles"]!.AsArray());
    }
  }

  [Fact]
  public async Task Search_LeavesThePlaylistAndTheMarksUntouched()
  {
    var (client, id, ownerId) = await OwnedAsync("Old Films");
    (await client.SendAsync(HttpMethod.Put, "/api/marks",
      new { name = "Harbour Lights (2018)", kind = "film", seen = true, rating = 1 })).EnsureSuccessStatusCode();
    var before = await SnapshotAsync(id, ownerId);

    using (var scope = factory.Services.CreateScope())
    {
      var server = Server(scope.ServiceProvider, ownerId);
      await TitlesPageAsync(server, new { playlistId = id, query = "ar", includeDisabledGroups = true });
      await StructuredAsync(server, "watchlist_search", new { playlistId = id });
      await StructuredAsync(server, "playlists_list", new { });
    }

    Assert.Equal(before, await SnapshotAsync(id, ownerId));
  }

  [Fact]
  public void CacheLogScopes_AreRedacted()
  {
    var inner = new CaptureLogger();
    var logger = new PathRedactingCacheLogger(inner);

    logger.BeginScope("/tmp/private-cache");
    logger.LogError(new InvalidOperationException("could not read /tmp/private-cache"), "failed /tmp/private-cache");

    Assert.Equal(2, inner.Entries.Count);
    Assert.All(inner.Entries, entry => Assert.DoesNotContain("/tmp/private-cache", entry));
  }

  private sealed class CaptureLogger : ILogger
  {
    public List<string> Entries { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
      Entries.Add(state.ToString() ?? string.Empty);
      return null;
    }

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
      LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add(formatter(state, exception));
  }

  private async Task<string> SnapshotAsync(Guid id, string ownerId)
  {
    using var scope = factory.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var playlist = await db.Playlists.AsNoTracking().Where(p => p.Id == id).Select(p => new
    {
      p.Name, p.DisabledGroups, p.WatchlistGroup, p.ViewCount, p.UpdatedAt, p.TotalChannels, p.ShareCode, p.SourceUrl,
    }).SingleAsync();
    var marks = await db.TitleMarks.AsNoTracking().Where(m => m.UserId == ownerId)
      .Select(m => new { m.TitleKey, m.Seen, m.Rating, m.Watchlist }).ToListAsync();
    return JsonSerializer.Serialize(new
    {
      playlist,
      marks = marks.OrderBy(m => m.TitleKey, StringComparer.Ordinal).ToList(),
    });
  }
}
