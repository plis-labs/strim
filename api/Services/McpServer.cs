using System.Globalization;
using System.Text.Json.Nodes;
using Api.Data;
using Api.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace Api.Services;

/// <summary>
/// The agent-facing MCP surface: JSON-RPC 2.0 answers for one connected Strim account, read-only. Every answer carries
/// titles, kinds, years, groups and the caller's own marks; provider addresses, share codes, Library keys, cache paths
/// and other people's marks never leave the server.
/// </summary>
public sealed class McpServer(AppDbContext db, PlaylistPipeline pipeline, PlaylistJobGate jobGate, ILogger<McpServer> logger, string userId)
{
  public const string ProtocolVersion = "2025-06-18";

  /// <summary>The most titles one page of a tool answer returns.</summary>
  public const int MaxPageSize = 20;

  private const string Missing = "No playlist with that id is available to this account.";
  private const string Busy = "Strim is busy reading playlists. Try again shortly.";

  private static readonly HashSet<string> NoHiddenGroups = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>The tools published by <c>tools/list</c>: name, description and the input schema an agent needs.</summary>
  public static readonly JsonArray Tools = JsonNode.Parse("""
    [
      {
        "name": "playlists_list",
        "description": "List the Strim playlists this account can read: the ones it owns and the ones shared with it. Call it first; the other tools take a playlistId from the answer. Lists with similar names are told apart by id, role and ownerName.",
        "inputSchema": { "type": "object", "properties": {}, "additionalProperties": false }
      },
      {
        "name": "titles_search",
        "description": "Search the films, series and channels of one accessible playlist with Strim's own title search, as its Library does. Each title carries its kind, year when known, group, whether the group is on, the caller's own marks, and a titleKey later calls can reuse. Film variants and series episodes collapse into one title; total counts titles, not entries. Switched-off groups are left out unless the owner asks for them.",
        "inputSchema": {
          "type": "object",
          "properties": {
            "playlistId": { "type": "string", "description": "A playlistId from playlists_list." },
            "query": { "type": "string", "description": "Two or more letters or digits; case and accents are ignored." },
            "kinds": { "type": "array", "items": { "type": "string", "enum": ["Live", "Movies", "Series"] }, "description": "Keep only these kinds; leave it out for all." },
            "offset": { "type": "integer", "minimum": 0, "description": "Titles to skip, for the next page." },
            "limit": { "type": "integer", "minimum": 1, "maximum": 20, "description": "Titles per page, 20 at most." },
            "includeDisabledGroups": { "type": "boolean", "description": "Owner only: also answer titles of switched-off groups, marked enabled false. A viewer is never shown them." }
          },
          "required": ["playlistId", "query"],
          "additionalProperties": false
        }
      },
      {
        "name": "watchlist_search",
        "description": "Search the caller's own watchlist of films and series, whether or not a playlist holds them. Filter by title text with query. Give a playlistId to learn for each title whether it is available there: available, switched-off or absent. A title the list does not hold stays on the watchlist.",
        "inputSchema": {
          "type": "object",
          "properties": {
            "playlistId": { "type": "string", "description": "Optional playlistId from playlists_list, to report availability." },
            "query": { "type": "string", "description": "Optional text to filter watchlisted titles by name; case and accents are ignored." },
            "offset": { "type": "integer", "minimum": 0 },
            "limit": { "type": "integer", "minimum": 1, "maximum": 20 }
          },
          "additionalProperties": false
        }
      }
    ]
    """)!.AsArray();

  /// <summary>
  /// Answers one JSON-RPC message. Null means no answer at all: a notification, as the protocol asks.
  /// </summary>
  public async Task<JsonObject?> HandleAsync(JsonNode? request, CancellationToken cancellationToken)
  {
    if (request is not JsonObject message) return Failure(null, -32600, "Invalid Request: send one JSON-RPC 2.0 object.");
    var id = message["id"];
    if (message["method"] is not JsonValue methodValue || !methodValue.TryGetValue<string>(out var method))
      return Failure(id, -32600, "Invalid Request: method must be a string.");

    if (method.StartsWith("notifications/", StringComparison.Ordinal)) return null;

    switch (method)
    {
      case "initialize":
        return Success(id, new JsonObject
        {
          ["protocolVersion"] = ProtocolVersion,
          ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
          ["serverInfo"] = new JsonObject { ["name"] = "strim", ["version"] = "1.0.0" },
          ["instructions"] = "Strim answers the films, series and channels of this account's playlists. Call playlists_list first, then titles_search or watchlist_search. Everything is read-only.",
        });
      case "ping":
        return Success(id, new JsonObject());
      case "tools/list":
        return Success(id, new JsonObject { ["tools"] = Tools.DeepClone() });
      case "tools/call":
        return await CallAsync(id, message["params"] as JsonObject, cancellationToken);
      default:
        return Failure(id, -32601, $"Method not found: {method}.");
    }
  }

  private async Task<JsonObject> CallAsync(JsonNode? id, JsonObject? parameters, CancellationToken cancellationToken)
  {
    if (parameters?["name"] is not JsonValue nameValue || !nameValue.TryGetValue<string>(out var name))
      return Failure(id, -32602, "Invalid params: name must be the tool name.");
    var arguments = parameters["arguments"] as JsonObject ?? new JsonObject();

    ToolAnswer answer;
    try
    {
      answer = name switch
      {
        "playlists_list" => await PlaylistsAsync(cancellationToken),
        "titles_search" => await TitlesAsync(arguments, cancellationToken),
        "watchlist_search" => await WatchlistAsync(arguments, cancellationToken),
        _ => new ToolAnswer(null, null),
      };
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      // Never log the exception object: its message can name a provider host, a cache path or a share code.
      logger.LogError("MCP tool {Tool} failed ({ErrorType})", name, ex.GetType().Name);
      return ToolFailure(id, "Strim could not answer that request right now.");
    }

    if (answer.Data is null && answer.Error is null)
      return Failure(id, -32602, $"Unknown tool {name}. Call tools/list for the available tools.");
    if (answer.Data is null) return ToolFailure(id, answer.Error!);
    return Success(id, new JsonObject
    {
      ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = answer.Data.ToJsonString() }),
      ["structuredContent"] = answer.Data.DeepClone(),
      ["isError"] = false,
    });
  }

  private async Task<ToolAnswer> PlaylistsAsync(CancellationToken cancellationToken)
  {
    var owned = await db.Playlists.AsNoTracking().Where(p => p.OwnerId == userId)
      .Select(p => new { p.Id, p.Name, p.GroupCount, p.TotalChannels, p.DisabledGroups })
      .ToListAsync(cancellationToken);
    var sharedRows = await (
      from share in db.PlaylistShares.AsNoTracking()
      where share.ViewerUserId == userId
      join playlist in db.Playlists on share.PlaylistId equals playlist.Id
      select new
      {
        playlist.Id,
        playlist.Name,
        playlist.GroupCount,
        playlist.TotalChannels,
        playlist.OwnerId,
      }).ToListAsync(cancellationToken);
    var ownerIds = sharedRows.Select(r => r.OwnerId).Distinct().ToList();
    var owners = await db.Users.AsNoTracking()
      .Where(u => ownerIds.Contains(u.Id))
      .Select(u => new
      {
        u.Id,
        u.UserName,
        DisplayName = EF.Property<string?>(u, AppDbContext.DisplayNameProperty),
        Avatar = EF.Property<string?>(u, AppDbContext.AvatarProperty),
      })
      .ToListAsync(cancellationToken);
    var shared = sharedRows.Select(r =>
    {
      var owner = owners.FirstOrDefault(o => o.Id == r.OwnerId);
      return new
      {
        r.Id,
        r.Name,
        r.GroupCount,
        r.TotalChannels,
        Owner = owner is null ? null : new SharePerson(owner.UserName, owner.DisplayName, owner.Avatar),
      };
    }).ToList();

    var lists = new JsonArray();
    foreach (var playlist in owned.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id))
      lists.Add(new JsonObject
      {
        ["playlistId"] = playlist.Id.ToString(),
        ["name"] = playlist.Name,
        ["role"] = "owner",
        ["groups"] = playlist.GroupCount,
        ["groupsOn"] = GroupsOn(playlist.GroupCount, playlist.DisabledGroups),
        ["titles"] = playlist.TotalChannels,
      });
    foreach (var playlist in shared.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id))
      lists.Add(new JsonObject
      {
        ["playlistId"] = playlist.Id.ToString(),
        ["name"] = playlist.Name,
        ["role"] = "viewer",
        ["ownerName"] = playlist.Owner?.Name,
        ["groups"] = playlist.GroupCount,
        ["titles"] = playlist.TotalChannels,
      });

    return new ToolAnswer(new JsonObject { ["playlists"] = lists }, null);
  }

  /// <summary>
  /// The caller's authorized read of one playlist in a single query: the source, the role and the switched-off groups
  /// come from the same row, so a concurrent playlist update cannot mix an old source with new groups or vice versa.
  /// </summary>
  private async Task<PlaylistReadAccess?> LoadReadAccessAsync(Guid playlistId, CancellationToken cancellationToken) =>
    await db.Playlists.AsNoTracking()
      .Where(p => p.Id == playlistId && (p.OwnerId == userId || db.PlaylistShares.Any(s => s.PlaylistId == p.Id && s.ViewerUserId == userId)))
      .Select(p => new PlaylistReadAccess(p.Id, userId, p.OwnerId != userId, p.DisabledGroups, p.SourceUrl))
      .FirstOrDefaultAsync(cancellationToken);

  private async Task<ToolAnswer> TitlesAsync(JsonObject arguments, CancellationToken cancellationToken)
  {
    if (!Guid.TryParse(Text(arguments, "playlistId"), out var playlistId))
      return new ToolAnswer(null, "Give a playlistId from playlists_list.");
    var query = Text(arguments, "query") ?? string.Empty;
    if (query.Length > Limits.MaxSearchQueryLength)
      return new ToolAnswer(null, $"The search must be {Limits.MaxSearchQueryLength} characters or less.");
    if (PlaylistSearchText.Fold(query).Length < Limits.MinSearchQueryLength)
      return new ToolAnswer(null, $"The search needs at least {Limits.MinSearchQueryLength} letters or digits.");
    if (!Kinds(arguments, out var kinds, out var kindError)) return new ToolAnswer(null, kindError);
    var (offset, limit) = Page(arguments);
    var wantedDisabled = Flag(arguments, "includeDisabledGroups");

    var access = await LoadReadAccessAsync(playlistId, cancellationToken);
    if (access is null) return new ToolAnswer(null, Missing);

    // The read and the index scan are one heavyweight operation: hold the job gate until the page is built.
    var job = await jobGate.TryEnterAsync(cancellationToken);
    if (job is null) return new ToolAnswer(null, Busy);
    await using (job)
    {
      // The authorized source, role and switched-off groups are read again in one query now the gate is held: a share
      // revoked, or the source and its groups replaced, while this call waited must not let it read a mix of the old
      // and new list.
      access = await LoadReadAccessAsync(playlistId, cancellationToken);
      if (access is null) return new ToolAnswer(null, Missing);
      // Only an owner may reveal a switched-off group; a viewer's hidden groups come from the database and stay hidden.
      var includeDisabled = wantedDisabled && !access.IsViewer;
      var hideDisabled = !includeDisabled;

      var read = await ReadAsync(access, cancellationToken);
      if (read.Index is not { } index) return new ToolAnswer(null, read.Error);

      // Every match of the query is scanned, then the entries collapse into one title per mark key: variants, episodes,
      // one title in several groups and a duplicated population all answer once, and an enabled copy supplies the group.
      // Paging then walks those stable titles instead of entries.
      var titles = Collapse(Scan(index, query, read.Disabled, hideDisabled, kinds, cancellationToken), read.Marks);
      var kept = new List<McpTitle>();
      foreach (var title in titles)
      {
        cancellationToken.ThrowIfCancellationRequested();
        if (kinds.Count > 0 && !kinds.Contains(title.Kind)) continue;
        kept.Add(title);
      }

      var page = new JsonArray();
      foreach (var title in kept.Skip(offset).Take(limit))
      {
        cancellationToken.ThrowIfCancellationRequested();
        page.Add(new JsonObject
        {
          // The Library's own display title and year: they already strip an episode marker, a language tag, a variant
          // and the year, and leave a legitimate name such as "Ant-Man" whole.
          ["title"] = title.Title,
          ["titleKey"] = title.Key,
          ["year"] = title.Year,
          ["kind"] = title.Kind.ToString(),
          ["playlistId"] = playlistId.ToString(),
          ["groupId"] = title.GroupKey,
          ["group"] = title.Group,
          ["enabled"] = title.Enabled,
          ["seen"] = title.Seen,
          ["rating"] = title.Rating,
          ["watchlist"] = title.Watchlist,
        });
      }

      var returned = page.Count;
      var hasMore = offset + returned < kept.Count;
      return new ToolAnswer(new JsonObject
      {
        ["playlistId"] = playlistId.ToString(),
        ["query"] = query,
        ["offset"] = offset,
        ["limit"] = limit,
        ["returned"] = returned,
        ["total"] = kept.Count,
        ["hasMore"] = hasMore,
        ["nextOffset"] = hasMore ? offset + returned : null,
        ["titles"] = page,
      }, null);
    }
  }

  private async Task<ToolAnswer> WatchlistAsync(JsonObject arguments, CancellationToken cancellationToken)
  {
    var (offset, limit) = Page(arguments);
    var query = Text(arguments, "query");
    var rows = await db.TitleMarks.AsNoTracking().Where(m => m.UserId == userId && m.Watchlist)
      .Select(m => new { m.TitleKey, m.DisplayTitle, m.Year, m.WatchlistedUtc }).ToListAsync(cancellationToken);

    var filtered = rows.AsEnumerable();
    if (!string.IsNullOrWhiteSpace(query))
    {
      var folded = PlaylistSearchText.Fold(query);
      filtered = filtered.Where(r => PlaylistSearchText.Fold(r.DisplayTitle).Contains(folded, StringComparison.Ordinal));
    }

    // SQLite cannot order by DateTimeOffset, so the newest first order is taken in memory.
    var ordered = filtered
      .OrderByDescending(r => r.WatchlistedUtc ?? DateTimeOffset.MinValue)
      .ThenBy(r => r.TitleKey, StringComparer.Ordinal)
      .ToList();

    var playlistId = Text(arguments, "playlistId");
    ReadScope? read = null;
    PlaylistSearchIndex? index = null;
    HashSet<string>? disabledGroups = null;
    LibraryMarks? marks = null;
    var viewer = true;

    // The gate is held from the read through the availability lookups, and the finally releases it however this call
    // ends: a cancelled or failed read must never keep the one shared permit.
    PlaylistJobLease? lease = null;
    try
    {
      if (!string.IsNullOrWhiteSpace(playlistId))
      {
        if (!Guid.TryParse(playlistId, out var id)) return new ToolAnswer(null, "Give a playlistId from playlists_list.");
        var access = await LoadReadAccessAsync(id, cancellationToken);
        if (access is null) return new ToolAnswer(null, Missing);
        lease = await jobGate.TryEnterAsync(cancellationToken);
        if (lease is null) return new ToolAnswer(null, Busy);
        // Read the authorized source, role and switched-off groups again in one query now the gate is held: a share
        // revoked, or the source and its groups replaced, while this call waited must not let it read a mix of the old
        // and new list.
        access = await LoadReadAccessAsync(id, cancellationToken);
        if (access is null) return new ToolAnswer(null, Missing);
        viewer = access.IsViewer;
        read = await ReadAsync(access, cancellationToken);
        index = read.Index;
        disabledGroups = read.Disabled;
        marks = read.Marks;
      }

      var page = ordered.Skip(offset).Take(limit).ToList();
      var titles = new JsonArray();
      foreach (var row in page)
      {
        cancellationToken.ThrowIfCancellationRequested();
        var kind = KindOfKey(row.TitleKey);
        string? availability = null;
        string? group = null;
        if (index is not null && marks is not null && disabledGroups is not null && kind is { } contentKind)
        {
          var found = Locate(index, disabledGroups, row.TitleKey, row.DisplayTitle, row.Year, contentKind, marks, cancellationToken);
          if (found.Found)
          {
            availability = "available";
            group = found.Group;
          }
          else if (!viewer)
          {
            var off = Locate(index, NoHiddenGroups, row.TitleKey, row.DisplayTitle, row.Year, contentKind, marks, cancellationToken);
            if (off.Found)
            {
              availability = "switched-off";
              group = off.Group;
            }
          }

          availability ??= "absent";
        }

        titles.Add(new JsonObject
        {
          ["title"] = row.DisplayTitle,
          ["titleKey"] = row.TitleKey,
          ["year"] = row.Year ?? YearOfKey(row.TitleKey),
          ["kind"] = kind?.ToString(),
          ["availability"] = availability,
          ["group"] = group,
          ["watchlistedUtc"] = row.WatchlistedUtc?.ToString("O", CultureInfo.InvariantCulture),
        });
      }

      var hasMore = offset + page.Count < ordered.Count;
      return new ToolAnswer(new JsonObject
      {
        ["returned"] = page.Count,
        ["total"] = ordered.Count,
        ["offset"] = offset,
        ["limit"] = limit,
        ["hasMore"] = hasMore,
        ["nextOffset"] = hasMore ? offset + page.Count : null,
        ["playlistId"] = playlistId,
        ["playlistStatus"] = read is null ? "not asked" : index is null ? "unavailable" : "ok",
        ["notice"] = read?.Error,
        ["titles"] = titles,
      }, null);
    }
    finally
    {
      if (lease is not null) await lease.DisposeAsync();
    }
  }

  /// <summary>One playlist read for the caller: its search index, its hidden groups and the caller's marks.
  /// The caller holds the job gate for the read and every index scan that follows.</summary>
  private sealed record ReadScope(PlaylistSearchIndex? Index, LibraryMarks Marks, HashSet<string> Disabled, string? Error);

  /// <summary>The authorized source, role and switched-off groups of one playlist, read in a single query.</summary>
  private sealed record PlaylistReadAccess(Guid PlaylistId, string UserId, bool IsViewer, List<string>? DisabledGroups, string? SourceUrl);

  private sealed record ToolAnswer(JsonObject? Data, string? Error);

  /// <summary>One title of a playlist answer, collapsed from every entry that shares its mark key.</summary>
  private sealed record McpTitle(
    string? Key, string Title, int? Year, PlaylistContentType Kind, string? GroupKey, string? Group, bool Enabled,
    bool? Seen, int? Rating, bool? Watchlist);

  private async Task<ReadScope> ReadAsync(PlaylistReadAccess access, CancellationToken cancellationToken)
  {
    var marks = await LibraryMarks.LoadAsync(db, access.UserId, cancellationToken);
    var disabled = access.DisabledGroups is null
      ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
      : new HashSet<string>(access.DisabledGroups, StringComparer.OrdinalIgnoreCase);
    // The source comes from the same authorized snapshot as the role and the switched-off groups.
    var sourceUrl = access.SourceUrl;
    if (string.IsNullOrWhiteSpace(sourceUrl)) return new ReadScope(null, marks, disabled, "This playlist has no readable source right now.");

    try
    {
      var source = await pipeline.GetSourceAsync(sourceUrl, cancellationToken);
      var analysis = await pipeline.GetAnalysisAsync(source, cancellationToken);
      return analysis.SearchIndex is { } index
        ? new ReadScope(index, marks, disabled, null)
        : new ReadScope(null, marks, disabled, "This playlist is too large to search.");
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      // Never log the exception object: its message can name the provider's host or a private cache
      // path. Only the exception type and the playlist id go to the log.
      logger.LogWarning("MCP could not read playlist {PlaylistId} ({ErrorType})", access.PlaylistId, ex.GetType().Name);
      return new ReadScope(null, marks, disabled, "This playlist cannot be read right now.");
    }
  }

  /// <summary>
  /// Every match of one query. The index answers at most a window of matches per call, so the window grows until the
  /// index has nothing left to give, and the entries of every window are kept: a duplicated population, a title far past
  /// the first window and a title behind a population of another kind all stay reachable. Restricting the index to
  /// <paramref name="kinds"/> keeps one kind's population from filling every window the caller asked another kind for.
  /// </summary>
  private static List<PlaylistSearchMatch> Scan(
    PlaylistSearchIndex index, string query, HashSet<string> disabled, bool hideDisabled,
    IReadOnlySet<PlaylistContentType> kinds, CancellationToken cancellationToken)
  {
    var window = (long)Limits.MaxSearchResults;
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var matches = new List<PlaylistSearchMatch>();
    while (true)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var result = index.Search(
        query, disabled, (int)window, hideDisabled, new HashSet<PlaylistContentType>(kinds), Array.Empty<string>(), null);
      // A wider window answers the same population in the index's own order, so each window's entries are added to the
      // ones already kept instead of replacing them: a collapsed duplicate population cannot end the scan before a
      // later title is reached, and no kind's population can push another kind's title out of the answer. An entry is
      // told apart by its place in the playlist, its name and its group.
      var added = 0;
      foreach (var match in result.Matches)
      {
        if (!seen.Add($"{match.Position}|{match.Name}|{match.GroupKey}")) continue;
        matches.Add(match);
        added++;
      }

      var pastWindow = (long)result.Total > window;
      if ((!result.HasMore && !pastWindow) || window == int.MaxValue) return matches;
      // An answer that adds nothing and no longer fills the window means the index cannot give more.
      if (added == 0 && result.Matches.Count < window) return matches;
      window = Math.Min(int.MaxValue, Math.Max(Math.Max(window * 4, (long)result.Total), result.Matches.Count + 1L));
    }
  }

  /// <summary>
  /// The matches of one playlist answer as titles: entries that share a mark key are one title, in the order the index
  /// returned them, and an enabled copy supplies the group of a title that sits in several groups. A live channel has no
  /// mark key, so its entry name is its identity.
  /// </summary>
  private static List<McpTitle> Collapse(IReadOnlyList<PlaylistSearchMatch> matches, LibraryMarks marks)
  {
    var titles = new List<McpTitle>(matches.Count);
    var byKey = new Dictionary<string, int>(StringComparer.Ordinal);
    var byName = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var match in matches)
    {
      var kind = match.ContentType;
      // The entry name itself: LibraryMarks.Lookup gives the key the Library's titles path gives this name, so a mark
      // lands on the title the Library names and two titles that merely start alike stay apart.
      var name = match.Name;
      var (key, seen, rating, watchlist) = marks.Lookup(name, kind);

      if (key is null)
      {
        if (byName.TryGetValue(name, out var seenName))
        {
          titles[seenName] = PreferEnabled(titles[seenName], match);
          continue;
        }

        byName[name] = titles.Count;
        titles.Add(new McpTitle(null, name, null, kind, match.GroupKey, match.OutputGroup, match.Enabled, seen, rating, watchlist));
        continue;
      }

      if (byKey.TryGetValue(key, out var seenKey))
      {
        titles[seenKey] = PreferEnabled(titles[seenKey], match);
        continue;
      }

      var mark = kind switch
      {
        PlaylistContentType.Movies => MarkKey.From(name, MarkKind.Film),
        PlaylistContentType.Series => MarkKey.From(name, MarkKind.Series),
        _ => null,
      };
      byKey[key] = titles.Count;
      titles.Add(new McpTitle(key, mark?.DisplayTitle ?? name, mark?.Year, kind, match.GroupKey, match.OutputGroup, match.Enabled, seen, rating, watchlist));
    }

    return titles;
  }

  /// <summary>The same title, taking the group of the copy that is on when the copy already seen is switched off.</summary>
  private static McpTitle PreferEnabled(McpTitle title, PlaylistSearchMatch match) =>
    title.Enabled || !match.Enabled
      ? title
      : title with { GroupKey = match.GroupKey, Group = match.OutputGroup, Enabled = true };

  /// <summary>Where a marked title sits in the list, matched by its mark key, or not at all.</summary>
  private static (bool Found, string? Group) Locate(
    PlaylistSearchIndex index, HashSet<string> disabled, string titleKey, string displayTitle, int? year,
    PlaylistContentType kind, LibraryMarks marks, CancellationToken cancellationToken)
  {
    var parsed = ParseKey(titleKey);
    var keyTitle = parsed.Title is { Length: > 0 } title ? title : titleKey;
    var wanted = titleKey;
    // Try the title and year the watchlist stores first, then the key's own title and its longest word: a narrower
    // query still reaches an entry however the provider spaced or decorated its name. Only the entry's own mark key
    // proves availability, so a differently named title that merely reads alike never answers for this one.
    var longest = keyTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
      .Where(word => word.Length >= Limits.MinSearchQueryLength)
      .OrderByDescending(word => word.Length)
      .ThenBy(word => word, StringComparer.Ordinal)
      .FirstOrDefault();
    var withYear = year is { } knownYear && !string.IsNullOrWhiteSpace(displayTitle)
      ? $"{displayTitle} {knownYear.ToString(CultureInfo.InvariantCulture)}"
      : null;
    // The entry's own shape, "Heat (1995)", names that one entry, so it is tried first: a population of names that
    // only start alike can then never hide the title behind it.
    var entryTitle = year is { } entryYear && !string.IsNullOrWhiteSpace(displayTitle)
      ? $"{displayTitle} ({entryYear.ToString(CultureInfo.InvariantCulture)})"
      : null;
    var onlyKind = new HashSet<PlaylistContentType> { kind };

    var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var query in new[] { entryTitle, withYear, displayTitle, keyTitle, longest })
    {
      if (string.IsNullOrWhiteSpace(query) || !tried.Add(query)) continue;
      foreach (var match in Scan(index, query, disabled, disabled.Count > 0, onlyKind, cancellationToken))
      {
        cancellationToken.ThrowIfCancellationRequested();
        if (match.ContentType != kind) continue;
        if (string.Equals(marks.Lookup(match.Name, match.ContentType).Key, wanted, StringComparison.Ordinal))
          return (true, match.OutputGroup);
      }
    }

    return (false, null);
  }

  private static int? GroupsOn(int? groups, List<string>? disabled)
  {
    if (groups is not { } total) return null;
    var hidden = disabled is null ? 0 : disabled.Distinct(StringComparer.OrdinalIgnoreCase).Count();
    return Math.Max(0, total - hidden);
  }

  /// <summary>
  /// The parts of a mark key, <c>film:1995|heat</c>: the kind before the first colon, then the optional year and the
  /// title. A key without a year keeps its whole remainder as the title.
  /// </summary>
  private static (string Kind, int? Year, string Title) ParseKey(string titleKey)
  {
    var colon = titleKey.IndexOf(':');
    var bar = titleKey.IndexOf('|');
    var separator = colon < 0 ? bar : bar < 0 ? colon : Math.Min(colon, bar);
    var kind = separator < 0 ? titleKey : titleKey[..separator];
    var rest = separator < 0 ? string.Empty : titleKey[(separator + 1)..];
    var digits = 0;
    while (digits < rest.Length && char.IsAsciiDigit(rest[digits])) digits++;
    var year = digits > 0 && int.TryParse(rest[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
      ? parsed
      : (int?)null;
    return (kind, year, rest[digits..].TrimStart(':', '|', ' '));
  }

  private static PlaylistContentType? KindOfKey(string titleKey) =>
    ParseKey(titleKey).Kind.ToLowerInvariant() switch
    {
      "film" or "movie" or "movies" => PlaylistContentType.Movies,
      "series" or "show" or "shows" => PlaylistContentType.Series,
      _ => null,
    };

  private static int? YearOfKey(string? titleKey) => titleKey is null ? null : ParseKey(titleKey).Year;

  private static bool Kinds(JsonObject arguments, out HashSet<PlaylistContentType> kinds, out string? error)
  {
    kinds = new HashSet<PlaylistContentType>();
    error = null;
    if (arguments["kinds"] is not JsonArray requested) return true;
    var known = Enum.GetNames<PlaylistContentType>();
    foreach (var item in requested)
    {
      var name = item is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
      var match = name is null ? null : known.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
      if (match is null)
      {
        error = $"Unknown kind. Use {string.Join(", ", known)}.";
        return false;
      }

      kinds.Add(Enum.Parse<PlaylistContentType>(match));
    }

    return true;
  }

  private static (int Offset, int Limit) Page(JsonObject arguments) =>
    (Math.Max(0, Number(arguments, "offset")), Math.Clamp(Number(arguments, "limit", MaxPageSize), 1, MaxPageSize));

  private static string? Text(JsonObject arguments, string name) =>
    arguments[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

  private static bool Flag(JsonObject arguments, string name) =>
    arguments[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

  private static int Number(JsonObject arguments, string name, int fallback = 0) =>
    arguments[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : fallback;

  private static JsonObject Success(JsonNode? id, JsonNode result) =>
    new()
    {
      ["jsonrpc"] = "2.0",
      ["id"] = id?.DeepClone(),
      ["result"] = result,
    };

  private static JsonObject Failure(JsonNode? id, int code, string message) =>
    new()
    {
      ["jsonrpc"] = "2.0",
      ["id"] = id?.DeepClone(),
      ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

  private static JsonObject ToolFailure(JsonNode? id, string message) =>
    Success(id, new JsonObject
    {
      ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message }),
      ["isError"] = true,
    });
}
