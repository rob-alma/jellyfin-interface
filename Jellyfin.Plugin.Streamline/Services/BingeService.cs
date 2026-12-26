using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Streamline.Services;

/// <summary>
/// The "Binge-Worthy" row: shows on the server that are popular right now out in the world
/// (TMDb's popular and trending lists, via Seerr, so not what's watched here) and well rated,
/// each with a short highlight and how much time it takes to watch everything that's here.
/// The same list for everyone (cut down to what each person can see); the page puts the ones in
/// the person's own recommendations first and leaves out what they already started or finished. Worked out in the background twice a day.
/// </summary>
public sealed class BingeService
{
    private const int PopularPages = 15;
    private const int TrendingPages = 5;
    private const int MinEpisodes = 6;
    private const double MinRating = 7.4;
    private const int MinVotes = 150;
    private static readonly TimeSpan RebuildEvery = TimeSpan.FromHours(12);
    private static readonly TimeSpan VisibleLifetime = TimeSpan.FromMinutes(15);

    // TMDb genres that don't binge: kids, news, reality, soap, talk.
    private static readonly HashSet<int> SkipGenres = [10762, 10763, 10764, 10766, 10767];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<BingeService> _logger;
    private readonly ConcurrentDictionary<Guid, (DateTime At, HashSet<Guid> Ids)> _visible = new();
    private readonly SemaphoreSlim _buildLock = new(1, 1);
    private readonly Lazy<Dictionary<string, string>> _highlights;
    private (DateTime At, List<BingeItem> Items) _list = (DateTime.MinValue, []);

    /// <summary>
    /// Initializes a new instance of the <see cref="BingeService"/> class.
    /// </summary>
    /// <param name="httpClientFactory">HTTP client factory.</param>
    /// <param name="libraryManager">Jellyfin's library manager.</param>
    /// <param name="logger">Logger.</param>
    public BingeService(IHttpClientFactory httpClientFactory, ILibraryManager libraryManager, ILogger<BingeService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
        _logger = logger;
        _highlights = new Lazy<Dictionary<string, string>>(LoadHighlights);

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
            await RebuildAsync(CancellationToken.None).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Gets the row for this user, most popular first. Never waits for Seerr.
    /// </summary>
    /// <param name="user">The user.</param>
    public IReadOnlyList<BingeItem> Get(User user)
    {
        var config = Plugin.Instance!.Configuration;
        if (string.IsNullOrWhiteSpace(config.SeerrUrl) || string.IsNullOrWhiteSpace(config.SeerrApiKey))
        {
            return [];
        }

        var (at, items) = _list;
        if (DateTime.UtcNow - at > RebuildEvery && _buildLock.CurrentCount > 0)
        {
            _ = Task.Run(() => RebuildAsync(CancellationToken.None));
        }

        var visible = VisibleIds(user);
        var seen = new HashSet<string>();
        return items
            .Where(item => visible.Contains(Guid.Parse(item.ItemId)))
            .Where(item => seen.Add(item.TmdbId))
            .ToList();
    }

    /// <summary>
    /// Works the list out again.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task RebuildAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        if (string.IsNullOrWhiteSpace(config.SeerrUrl) || string.IsNullOrWhiteSpace(config.SeerrApiKey)
            || !await _buildLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var popular = await PopularAsync(cancellationToken).ConfigureAwait(false);
            if (popular.Count == 0)
            {
                return;
            }

            // Every show here by TMDb id (a show can be in two libraries: both are kept, the
            // page gets the one the person can see).
            var shows = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Series],
                Recursive = true,
                DtoOptions = new DtoOptions(false) { Fields = [MediaBrowser.Model.Querying.ItemFields.ProviderIds] }
            }).OfType<Series>()
                .Select(series => (Series: series, Tmdb: series.GetProviderId(MetadataProvider.Tmdb)))
                .Where(entry => !string.IsNullOrEmpty(entry.Tmdb) && popular.ContainsKey(entry.Tmdb!))
                .ToList();

            var items = new List<BingeItem>();
            foreach (var (series, tmdb) in shows)
            {
                var info = popular[tmdb!];
                if ((series.CommunityRating ?? info.Rating) < MinRating)
                {
                    continue;
                }

                var episodes = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.Episode],
                    AncestorIds = [series.Id],
                    Recursive = true,
                    IsVirtualItem = false,
                    DtoOptions = new DtoOptions(false)
                }).OfType<Episode>()
                    .Where(episode => (episode.ParentIndexNumber ?? 1) > 0)
                    .ToList();
                if (episodes.Count < MinEpisodes)
                {
                    continue;
                }

                // Episodes without a known length count as the show's average.
                var known = episodes.Where(episode => episode.RunTimeTicks is > 0).Select(episode => episode.RunTimeTicks!.Value).ToList();
                var average = known.Count > 0 ? known.Average() : TimeSpan.FromMinutes(45).Ticks;
                var ticks = known.Sum() + ((episodes.Count - known.Count) * average);

                items.Add(new BingeItem
                {
                    ItemId = series.Id.ToString("N"),
                    TmdbId = tmdb!,
                    Title = series.Name,
                    Highlight = HighlightFor(tmdb!, series.Overview),
                    Minutes = (int)Math.Round(TimeSpan.FromTicks((long)ticks).TotalMinutes),
                    Episodes = episodes.Count,
                    Seasons = episodes.Select(episode => episode.ParentIndexNumber ?? 1).Distinct().Count(),
                    Ended = series.Status == SeriesStatus.Ended,
                    Rank = info.Rank
                });
            }

            // All of them: the page puts what fits each person's recommendations first.
            _list = (DateTime.UtcNow, items.OrderBy(item => item.Rank).ToList());
            _logger.LogInformation("Binge-Worthy: {Count} shows from {Popular} popular ones.", items.Count, popular.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Building Binge-Worthy failed.");
        }
        finally
        {
            _buildLock.Release();
        }
    }

    // TMDb's popular shows and this week's trending ones, best place first.
    private async Task<Dictionary<string, (int Rank, double Rating)>> PopularAsync(CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, (int Rank, double Rating)>();
        void Add(JsonElement show, int rank)
        {
            if (!show.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.Number)
            {
                return;
            }

            if (show.TryGetProperty("mediaType", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() != "tv")
            {
                return;
            }

            var rating = show.TryGetProperty("voteAverage", out var vote) && vote.ValueKind == JsonValueKind.Number ? vote.GetDouble() : 0;
            var votes = show.TryGetProperty("voteCount", out var count) && count.ValueKind == JsonValueKind.Number ? count.GetInt32() : 0;
            var genres = show.TryGetProperty("genreIds", out var ids) && ids.ValueKind == JsonValueKind.Array
                ? ids.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.Number).Select(id => id.GetInt32()).ToList()
                : [];
            if (votes < MinVotes || genres.Any(SkipGenres.Contains))
            {
                return;
            }

            var id = idValue.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!result.TryGetValue(id, out var known) || known.Rank > rank)
            {
                result[id] = (rank, rating);
            }
        }

        // Trending (this week) and popular are interleaved, so both kinds reach the front.
        for (var page = 1; page <= Math.Max(PopularPages, TrendingPages); page++)
        {
            if (page <= TrendingPages)
            {
                using var trending = await GetJsonAsync($"api/v1/discover/trending?page={page}", cancellationToken).ConfigureAwait(false);
                AddResults(trending, page, Add);
            }

            using var popular = await GetJsonAsync($"api/v1/discover/tv?page={page}", cancellationToken).ConfigureAwait(false);
            AddResults(popular, page, Add);
        }

        return result;
    }

    private static void AddResults(JsonDocument? json, int page, Action<JsonElement, int> add)
    {
        if (json is null || !json.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var index = 0;
        foreach (var show in results.EnumerateArray())
        {
            add(show, ((page - 1) * 20) + index++);
        }
    }

    // A hand-written highlight when there is one; else the first sentences of the summary.
    private string HighlightFor(string tmdb, string? overview)
    {
        if (_highlights.Value.TryGetValue(tmdb, out var text))
        {
            return text;
        }

        if (string.IsNullOrWhiteSpace(overview))
        {
            return string.Empty;
        }

        var sentences = Regex.Matches(overview.Trim(), @"[^.!?]+[.!?]+[""')\]]*\s*").Select(match => match.Value).ToList();
        if (sentences.Count == 0)
        {
            return overview.Trim();
        }

        var result = string.Empty;
        foreach (var sentence in sentences.Take(3))
        {
            if (result.Length > 0 && result.Length + sentence.Length > 280)
            {
                break;
            }

            result += sentence;
        }

        return result.Trim();
    }

    private Dictionary<string, string> LoadHighlights()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Jellyfin.Plugin.Streamline.Web.binge-highlights.json");
            if (stream is null)
            {
                return [];
            }

            return JsonSerializer.Deserialize<Dictionary<string, BingeHighlight>>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })?
                .ToDictionary(pair => pair.Key, pair => pair.Value.Text) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            _logger.LogWarning(ex, "Binge highlights couldn't be read.");
            return [];
        }
    }

    private HashSet<Guid> VisibleIds(User user)
    {
        if (_visible.TryGetValue(user.Id, out var known) && DateTime.UtcNow - known.At < VisibleLifetime)
        {
            return known.Ids;
        }

        var ids = _libraryManager.GetItemIds(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Series],
            Recursive = true
        }).ToHashSet();
        _visible[user.Id] = (DateTime.UtcNow, ids);
        return ids;
    }

    private async Task<JsonDocument?> GetJsonAsync(string path, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var message = new HttpRequestMessage(HttpMethod.Get, config.SeerrUrl.TrimEnd('/') + "/" + path);
            message.Headers.Add("X-Api-Key", config.SeerrApiKey.Trim());
            using var response = await _httpClientFactory.CreateClient().SendAsync(message, timeout.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode
                ? JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false))
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogDebug(ex, "Seerr lookup failed: {Path}", path);
            return null;
        }
    }

    private sealed class BingeHighlight
    {
        public string Title { get; set; } = string.Empty;

        public string Text { get; set; } = string.Empty;
    }
}

/// <summary>
/// One show in the Binge-Worthy row.
/// </summary>
public sealed class BingeItem
{
    /// <summary>Gets or sets the show's Jellyfin item id.</summary>
    public string ItemId { get; set; } = string.Empty;

    /// <summary>Gets or sets the TMDb id.</summary>
    public string TmdbId { get; set; } = string.Empty;

    /// <summary>Gets or sets the title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets a few sentences on why it's worth it.</summary>
    public string Highlight { get; set; } = string.Empty;

    /// <summary>Gets or sets how long everything here takes to watch, in minutes.</summary>
    public int Minutes { get; set; }

    /// <summary>Gets or sets the number of episodes here.</summary>
    public int Episodes { get; set; }

    /// <summary>Gets or sets the number of seasons here.</summary>
    public int Seasons { get; set; }

    /// <summary>Gets or sets a value indicating whether the show has ended.</summary>
    public bool Ended { get; set; }

    /// <summary>Gets or sets its place in TMDb's lists (lower is more popular).</summary>
    public int Rank { get; set; }
}
