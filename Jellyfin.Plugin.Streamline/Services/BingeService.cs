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
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Streamline.Services;

/// <summary>
/// Also the "Hidden Gems" row: well rated shows (up to 50 hours) and movies that fewer people
/// know, from TMDb's lists with a capped number of votes; anime by AniList (see AniListService).
/// The "Binge-Worthy" row: shows on the server that are popular right now out in the world
/// (TMDb's popular and trending lists, via Seerr, so not what's watched here) and well rated,
/// each with a short highlight and how much time it takes to watch everything that's here.
/// The same list for everyone (cut down to what each person can see); the page puts the ones in
/// the person's own recommendations first and leaves out what they already started or finished. Worked out in the background twice a day, and 20 minutes after new titles arrive.
/// </summary>
public sealed class BingeService
{
    private const int PopularPages = 25;
    private const int TrendingPages = 5;
    private const int AnimePages = 5;
    private const int MinEpisodes = 3;
    private const double MinRating = 7.4;
    private const int MinVotes = 150;

    // Hidden Gems: well rated, but known by fewer people (a capped number of TMDb votes), and
    // short enough to finish: shows up to 50 hours.
    private const int GemPages = 25;
    private const int GemAnimePages = 8;
    private const double GemMinRating = 7.4;
    private const int GemShowMinVotes = 50;
    private const int GemShowMaxVotes = 1500;
    private const double GemMovieMinRating = 7.2;
    private const int GemMovieMinVotes = 150;
    private const int GemMovieMaxVotes = 3000;
    private const int GemMaxMinutes = 50 * 60;

    // Movie marathons in Binge-Worthy: a TMDb movie series with 2+ of its movies here, rated
    // 7.2+ on average and well known (every one of them 1000+ votes).
    private const int SeriesMinMovies = 2;
    private const double SeriesMinRating = 7.2;
    private const int SeriesMinVotes = 1000;
    private const int SeriesMaxLookups = 250;

    // Anime go by AniList instead (TMDb's vote counts say little for anime: Your Lie in April has
    // 1200 there, 630,000 people have it on AniList). 200,000+ people and a 78+ score: well known
    // and loved, Binge-Worthy. Fewer people (not so few that the score means little) and 80+:
    // a Hidden Gem, but not a sequel.
    private const int AnimeKnownMembers = 200_000;
    private const int AnimeGemMinMembers = 8_000;
    private const int AnimeMinScore = 78;
    private const int AnimeGemMinScore = 80;

    // TMDb's "anime" keyword, with the animation genre: the anime lists.
    private const string AnimeFilter = "genre=16&keywords=210024";
    private static readonly TimeSpan RebuildEvery = TimeSpan.FromHours(12);
    private static readonly TimeSpan VisibleLifetime = TimeSpan.FromMinutes(15);

    // TMDb genres that don't binge: kids, news, reality, soap, talk.
    private static readonly HashSet<int> SkipGenres = [10762, 10763, 10764, 10766, 10767];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly AniListService _aniList;
    private readonly ILogger<BingeService> _logger;
    private readonly ConcurrentDictionary<Guid, (DateTime At, HashSet<Guid> Ids)> _visible = new();
    private readonly SemaphoreSlim _buildLock = new(1, 1);
    private readonly Lazy<Dictionary<string, string>> _highlights;
    private (DateTime At, List<BingeItem> Items) _list = (DateTime.MinValue, []);
    private List<BingeItem> _gems = [];
    private int _rebuildPending;

    /// <summary>
    /// Initializes a new instance of the <see cref="BingeService"/> class.
    /// </summary>
    /// <param name="httpClientFactory">HTTP client factory.</param>
    /// <param name="libraryManager">Jellyfin's library manager.</param>
    /// <param name="aniList">AniList lookups for anime.</param>
    /// <param name="logger">Logger.</param>
    public BingeService(IHttpClientFactory httpClientFactory, ILibraryManager libraryManager, AniListService aniList, ILogger<BingeService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
        _aniList = aniList;
        _logger = logger;
        _highlights = new Lazy<Dictionary<string, string>>(LoadHighlights);
        _libraryManager.ItemAdded += OnItemAdded;

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
            await RebuildAsync(CancellationToken.None).ConfigureAwait(false);
        });
    }

    // New shows, movies or episodes: worked out again 20 minutes later (once for a whole batch),
    // so new titles join the rows when they fit, and shows' hours stay right.
    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is not (Series or Movie or Episode) || Interlocked.Exchange(ref _rebuildPending, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMinutes(20)).ConfigureAwait(false);
            Interlocked.Exchange(ref _rebuildPending, 0);
            await RebuildAsync(CancellationToken.None).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Gets the row for this user, most popular first. Never waits for Seerr.
    /// </summary>
    /// <param name="user">The user.</param>
    public IReadOnlyList<BingeItem> Get(User user) => Visible(user, _list.Items);

    /// <summary>
    /// Gets the Hidden Gems row for this user, best rated first. Never waits for Seerr.
    /// </summary>
    /// <param name="user">The user.</param>
    public IReadOnlyList<BingeItem> GetGems(User user) => Visible(user, _gems);

    private List<BingeItem> Visible(User user, List<BingeItem> list)
    {
        var config = Plugin.Instance!.Configuration;
        if (string.IsNullOrWhiteSpace(config.SeerrUrl) || string.IsNullOrWhiteSpace(config.SeerrApiKey))
        {
            return [];
        }

        var at = _list.At;
        if (DateTime.UtcNow - at > RebuildEvery && _buildLock.CurrentCount > 0)
        {
            _ = Task.Run(() => RebuildAsync(CancellationToken.None));
        }

        var visible = VisibleIds(user);
        var seen = new HashSet<string>();
        return list
            .Where(item => visible.Contains(Guid.Parse(item.ItemId)))
            .Where(item => seen.Add(item.ItemType + item.TmdbId))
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

            // Hidden Gems leave out what's in the popular lists.
            var gemShows = await GemsAsync("tv", cancellationToken).ConfigureAwait(false);
            var gemMovies = await GemsAsync("movies", cancellationToken).ConfigureAwait(false);
            foreach (var id in popular.Keys)
            {
                gemShows.Remove(id);
            }

            // Every show here by TMDb id (a show can be in two libraries: both are kept, the
            // page gets the one the person can see).
            var all = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Series],
                Recursive = true,
                DtoOptions = new DtoOptions(false) { Fields = [MediaBrowser.Model.Querying.ItemFields.ProviderIds] }
            }).OfType<Series>()
                .Select(series => (Series: series, Tmdb: series.GetProviderId(MetadataProvider.Tmdb)))
                .Where(entry => !string.IsNullOrEmpty(entry.Tmdb))
                .ToList();

            // Anime by AniList: how many people know it decides Binge-Worthy or Hidden Gem.
            var anime = await _aniList.GetAsync(
                all.Where(entry => IsAnime(entry.Series))
                    .GroupBy(entry => entry.Tmdb!)
                    .Select(group => (
                        group.Key,
                        (IReadOnlyList<string>)new[] { group.First().Series.OriginalTitle, group.First().Series.Name }.Where(title => !string.IsNullOrWhiteSpace(title)).ToList(),
                        group.First().Series.PremiereDate?.Year ?? group.First().Series.ProductionYear)),
                cancellationToken).ConfigureAwait(false);
            var animeRank = anime.OrderByDescending(pair => pair.Value.Members)
                .Select((pair, index) => (pair.Key, index))
                .ToDictionary(pair => pair.Key, pair => 200 + pair.index);

            var shows = all.Where(entry => popular.ContainsKey(entry.Tmdb!) || gemShows.ContainsKey(entry.Tmdb!) || anime.ContainsKey(entry.Tmdb!)).ToList();
            var items = new List<BingeItem>();
            var gems = new List<BingeItem>();
            foreach (var (series, tmdb) in shows)
            {
                bool isPopular;
                Candidate info;
                if (anime.TryGetValue(tmdb!, out var animeInfo))
                {
                    // Known and loved: Binge-Worthy; loved by fewer: a gem; otherwise neither.
                    isPopular = animeInfo.Members >= AnimeKnownMembers && animeInfo.Score >= AnimeMinScore;
                    if (!isPopular && (animeInfo.Members < AnimeGemMinMembers || animeInfo.Members >= AnimeKnownMembers || animeInfo.Score < AnimeGemMinScore || animeInfo.Sequel))
                    {
                        continue;
                    }

                    var tmdbInfo = popular.TryGetValue(tmdb!, out var p) ? p : gemShows.TryGetValue(tmdb!, out var g) ? g : default;
                    info = new Candidate(animeRank[tmdb!], animeInfo.Score / 10.0, tmdbInfo.Votes);
                }
                else
                {
                    // Anime AniList doesn't know: only Binge-Worthy by TMDb, never a gem (TMDb's
                    // low anime vote counts would let well-known ones through).
                    isPopular = popular.TryGetValue(tmdb!, out info);
                    if (!isPopular && (IsAnime(series) || !gemShows.TryGetValue(tmdb!, out info)))
                    {
                        continue;
                    }

                    if ((series.CommunityRating ?? info.Rating) < (isPopular ? MinRating : GemMinRating))
                    {
                        continue;
                    }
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
                if (episodes.Count < (isPopular ? MinEpisodes : 1))
                {
                    continue;
                }

                // Episodes without a known length count as the show's average.
                var known = episodes.Where(episode => episode.RunTimeTicks is > 0).Select(episode => episode.RunTimeTicks!.Value).ToList();
                var average = known.Count > 0 ? known.Average() : TimeSpan.FromMinutes(45).Ticks;
                var ticks = known.Sum() + ((episodes.Count - known.Count) * average);
                var minutes = (int)Math.Round(TimeSpan.FromTicks((long)ticks).TotalMinutes);
                if (!isPopular && minutes > GemMaxMinutes)
                {
                    continue;
                }

                (isPopular ? items : gems).Add(new BingeItem
                {
                    ItemId = series.Id.ToString("N"),
                    ItemType = "Series",
                    TmdbId = tmdb!,
                    Title = series.Name,
                    Highlight = HighlightFor(tmdb!, series.Overview),
                    Minutes = minutes,
                    Episodes = episodes.Count,
                    Seasons = episodes.Select(episode => episode.ParentIndexNumber ?? 1).Distinct().Count(),
                    Ended = series.Status == SeriesStatus.Ended,
                    Rank = info.Rank,
                    Rating = Math.Round(info.Rating, 1),
                    Votes = info.Votes,
                    Year = series.ProductionYear,
                    Libraries = LibrariesOf(series)
                });
            }

            var movies = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Movie],
                Recursive = true,
                DtoOptions = new DtoOptions(false) { Fields = [MediaBrowser.Model.Querying.ItemFields.ProviderIds] }
            }).OfType<Movie>();
            foreach (var movie in movies)
            {
                var tmdb = movie.GetProviderId(MetadataProvider.Tmdb);
                if (string.IsNullOrEmpty(tmdb) || !gemMovies.TryGetValue(tmdb, out var info)
                    || (movie.CommunityRating ?? info.Rating) < GemMovieMinRating)
                {
                    continue;
                }

                gems.Add(new BingeItem
                {
                    ItemId = movie.Id.ToString("N"),
                    ItemType = "Movie",
                    TmdbId = tmdb,
                    Title = movie.Name,
                    Highlight = HighlightFor("movie:" + tmdb, movie.Overview),
                    Minutes = (int)Math.Round(TimeSpan.FromTicks(movie.RunTimeTicks ?? 0).TotalMinutes),
                    Ended = true,
                    Rank = info.Rank,
                    Rating = Math.Round(info.Rating, 1),
                    Votes = info.Votes,
                    Year = movie.ProductionYear,
                    Libraries = LibrariesOf(movie)
                });
            }

            items.AddRange(await MovieSeriesAsync(cancellationToken).ConfigureAwait(false));

            // All of them: the page puts what fits each person's recommendations first.
            _gems = gems.OrderByDescending(item => item.Rating).ThenBy(item => item.Rank).ToList();
            _list = (DateTime.UtcNow, items.OrderBy(item => item.Rank).ToList());
            _logger.LogInformation(
                "Binge-Worthy: {Count} shows and {Series} movie series from {Popular} popular ones; Hidden Gems: {Gems} ({Movies} movies).",
                items.Count(item => item.ItemType == "Series"),
                items.Count(item => item.ItemType == "Collection"),
                popular.Count,
                gems.Count,
                gems.Count(item => item.ItemType == "Movie"));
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

    // TMDb's popular shows and this week's trending ones, best place first; then the popular
    // anime (behind the rest, so they don't crowd out everything else on Home).
    private async Task<Dictionary<string, Candidate>> PopularAsync(CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, Candidate>();
        void Add(JsonElement show, int rank) => AddCandidate(result, show, rank, "tv", MinVotes, int.MaxValue, 0);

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

        for (var page = 1; page <= AnimePages; page++)
        {
            using var anime = await GetJsonAsync($"api/v1/discover/tv?page={page}&{AnimeFilter}&sortBy=popularity.desc", cancellationToken).ConfigureAwait(false);
            AddResults(anime, page, (show, rank) => AddCandidate(result, show, rank + 200, "tv", MinVotes, int.MaxValue, 0));
        }

        return result;
    }

    // Well rated but less known: the best rated first and the most popular of those, for shows
    // ("tv") or movies ("movies"); plus the best rated anime.
    private async Task<Dictionary<string, Candidate>> GemsAsync(string kind, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, Candidate>();
        var movie = kind == "movies";
        var (minVotes, maxVotes, minRating) = movie
            ? (GemMovieMinVotes, GemMovieMaxVotes, GemMovieMinRating)
            : (GemShowMinVotes, GemShowMaxVotes, GemMinRating);
        var filter = $"voteCountGte={minVotes}&voteCountLte={maxVotes}&voteAverageGte={minRating.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        var type = movie ? "movie" : "tv";
        void Add(JsonElement item, int rank) => AddCandidate(result, item, rank, type, minVotes, maxVotes, minRating);

        foreach (var sort in new[] { "vote_average.desc", "popularity.desc" })
        {
            for (var page = 1; page <= GemPages; page++)
            {
                using var json = await GetJsonAsync($"api/v1/discover/{kind}?page={page}&sortBy={sort}&{filter}", cancellationToken).ConfigureAwait(false);
                if (json is null)
                {
                    break;
                }

                AddResults(json, page, Add);
            }
        }

        if (!movie)
        {
            for (var page = 1; page <= GemAnimePages; page++)
            {
                using var json = await GetJsonAsync($"api/v1/discover/tv?page={page}&sortBy=vote_average.desc&{AnimeFilter}&{filter}", cancellationToken).ConfigureAwait(false);
                AddResults(json, page, Add);
            }
        }

        return result;
    }

    private static void AddCandidate(Dictionary<string, Candidate> result, JsonElement show, int rank, string type, int minVotes, int maxVotes, double minRating)
    {
        if (!show.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.Number)
        {
            return;
        }

        if (show.TryGetProperty("mediaType", out var mediaType) && mediaType.ValueKind == JsonValueKind.String && mediaType.GetString() != type)
        {
            return;
        }

        var rating = show.TryGetProperty("voteAverage", out var vote) && vote.ValueKind == JsonValueKind.Number ? vote.GetDouble() : 0;
        var votes = show.TryGetProperty("voteCount", out var count) && count.ValueKind == JsonValueKind.Number ? count.GetInt32() : 0;
        var genres = show.TryGetProperty("genreIds", out var ids) && ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.Number).Select(id => id.GetInt32()).ToList()
            : [];
        if (votes < minVotes || votes > maxVotes || rating < minRating || genres.Any(SkipGenres.Contains))
        {
            return;
        }

        var id = idValue.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!result.TryGetValue(id, out var known) || known.Rank > rank)
        {
            result[id] = new Candidate(rank, rating, votes);
        }
    }

    // Movie series here (TMDb collections with 2+ of their movies on the server) that are well
    // rated and well known, as one Binge-Worthy entry each: its movies in release order, the
    // time they take together, most voted (best known) first.
    private async Task<List<BingeItem>> MovieSeriesAsync(CancellationToken cancellationToken)
    {
        var groups = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie],
            Recursive = true,
            DtoOptions = new DtoOptions(false) { Fields = [MediaBrowser.Model.Querying.ItemFields.ProviderIds] }
        }).OfType<Movie>()
            .Select(movie => (Movie: movie, Collection: movie.GetProviderId(MetadataProvider.TmdbCollection), Tmdb: movie.GetProviderId(MetadataProvider.Tmdb)))
            .Where(entry => !string.IsNullOrEmpty(entry.Collection) && !string.IsNullOrEmpty(entry.Tmdb))
            .GroupBy(entry => entry.Collection!)
            .Where(group => group.Select(entry => entry.Tmdb).Distinct().Count() >= SeriesMinMovies)
            .OrderByDescending(group => group.Count())
            .Take(SeriesMaxLookups)
            .ToList();

        var result = new List<BingeItem>();
        foreach (var group in groups)
        {
            using var json = await GetJsonAsync($"api/v1/collection/{group.Key}", cancellationToken).ConfigureAwait(false);
            if (json is null || !json.RootElement.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var votes = new Dictionary<string, (double Rating, int Votes)>();
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number)
                {
                    votes[id.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture)] = (
                        part.TryGetProperty("voteAverage", out var average) && average.ValueKind == JsonValueKind.Number ? average.GetDouble() : 0,
                        part.TryGetProperty("voteCount", out var count) && count.ValueKind == JsonValueKind.Number ? count.GetInt32() : 0);
                }
            }

            // One copy of each movie (the first found), in release order.
            var movies = group.DistinctBy(entry => entry.Tmdb)
                .Where(entry => votes.ContainsKey(entry.Tmdb!))
                .OrderBy(entry => entry.Movie.PremiereDate ?? DateTime.MaxValue)
                .ThenBy(entry => entry.Movie.ProductionYear ?? int.MaxValue)
                .ToList();
            if (movies.Count < SeriesMinMovies || movies.Any(entry => votes[entry.Tmdb!].Votes < SeriesMinVotes))
            {
                continue;
            }

            var rating = movies.Average(entry => votes[entry.Tmdb!].Rating);
            if (rating < SeriesMinRating)
            {
                continue;
            }

            var name = json.RootElement.TryGetProperty("name", out var nameValue) && nameValue.ValueKind == JsonValueKind.String
                ? CleanSeriesName(nameValue.GetString()!)
                : movies[0].Movie.Name;
            var overview = json.RootElement.TryGetProperty("overview", out var overviewValue) && overviewValue.ValueKind == JsonValueKind.String
                ? overviewValue.GetString()
                : null;
            var first = movies[0].Movie;
            result.Add(new BingeItem
            {
                ItemId = first.Id.ToString("N"),
                ItemType = "Collection",
                TmdbId = group.Key,
                Title = name,
                Highlight = HighlightFor("collection:" + group.Key, string.IsNullOrWhiteSpace(overview) ? first.Overview : overview),
                Minutes = (int)Math.Round(movies.Sum(entry => TimeSpan.FromTicks(entry.Movie.RunTimeTicks ?? 0).TotalMinutes)),
                Episodes = movies.Count,
                Seasons = 1,
                Ended = true,
                Rank = -movies.Sum(entry => votes[entry.Tmdb!].Votes),
                Rating = Math.Round(rating, 1),
                Votes = movies.Sum(entry => votes[entry.Tmdb!].Votes),
                Year = first.ProductionYear,
                Libraries = LibrariesOf(first),
                ItemIds = movies.Select(entry => entry.Movie.Id.ToString("N")).ToList()
            });
        }

        return result.OrderBy(item => item.Rank).ToList();
    }

    // "The Lord of the Rings Collection" -> "The Lord of the Rings".
    private static string CleanSeriesName(string name)
    {
        foreach (var suffix in new[] { " Collection", " Series" })
        {
            name = name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? name[..^suffix.Length] : name;
        }

        var bracket = name.LastIndexOf(" (", StringComparison.Ordinal);
        return (bracket > 0 && name.EndsWith(')') ? name[..bracket] : name).Trim();
    }

    // The libraries (as the Jellyfin ids the pages use) an item is in.
    private List<string> LibrariesOf(BaseItem item)
    {
        try
        {
            return _libraryManager.GetCollectionFolders(item).Select(folder => folder.Id.ToString("N")).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Libraries of {Name} unknown.", item.Name);
            return [];
        }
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

    // Anime: tagged so by TMDb, or animation with a different original (Japanese) title.
    private static bool IsAnime(Series series) =>
        series.Genres.Contains("Anime", StringComparer.OrdinalIgnoreCase)
        || (series.Genres.Contains("Animation", StringComparer.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(series.OriginalTitle)
            && !string.Equals(series.OriginalTitle, series.Name, StringComparison.OrdinalIgnoreCase));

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
            IncludeItemTypes = [BaseItemKind.Series, BaseItemKind.Movie],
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

    private readonly record struct Candidate(int Rank, double Rating, int Votes);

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

    /// <summary>Gets or sets the kind of item: Series or Movie.</summary>
    public string ItemType { get; set; } = "Series";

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

    /// <summary>Gets or sets the TMDb rating.</summary>
    public double Rating { get; set; }

    /// <summary>Gets or sets the number of TMDb votes.</summary>
    public int Votes { get; set; }

    /// <summary>Gets or sets the year it came out.</summary>
    public int? Year { get; set; }

    /// <summary>Gets or sets, for a movie series, its movies here in release order (Jellyfin ids).</summary>
    public List<string> ItemIds { get; set; } = [];

    /// <summary>Gets or sets the libraries it's in (Jellyfin ids, no dashes).</summary>
    public List<string> Libraries { get; set; } = [];
}
