using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Streamline.Services;

/// <summary>
/// How well known and how well liked an anime is, from AniList: the number of people who have it
/// on their list and its average score. TMDb's vote counts say little for anime (few anime fans
/// vote there), so Binge-Worthy and Hidden Gems go by this for anime. Looked up by title and
/// first year, remembered in the plugin's data folder and looked up again after a week.
/// </summary>
public sealed class AniListService
{
    private const string Endpoint = "https://graphql.anilist.co";
    private const string Query = "query($s:String){Page(perPage:8){media(search:$s,type:ANIME,sort:SEARCH_MATCH){id format popularity averageScore seasonYear startDate{year} relations{edges{relationType node{format startDate{year}}}}}}}";
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

    // AniList allows about 30 requests a minute: one every 2.5 seconds stays well under that.
    private static readonly TimeSpan Spacing = TimeSpan.FromSeconds(2.5);
    private static readonly HashSet<string> Formats = ["TV", "TV_SHORT", "ONA", "OVA"];

    // A year in brackets after a title ("Dororo (2019)", also with Japanese brackets): AniList
    // doesn't find those.
    private static readonly Regex YearSuffix = new(@"\s*[(\uFF08]\d{4}[)\uFF09]\s*$", RegexOptions.Compiled);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AniListService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private Dictionary<string, AniListInfo>? _cache;

    /// <summary>
    /// Initializes a new instance of the <see cref="AniListService"/> class.
    /// </summary>
    /// <param name="httpClientFactory">HTTP client factory.</param>
    /// <param name="logger">Logger.</param>
    public AniListService(IHttpClientFactory httpClientFactory, ILogger<AniListService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    private static string CacheFile => Path.Combine(Plugin.Instance!.DataFolderPath, "anilist.json");

    /// <summary>
    /// Gets what AniList knows about these shows (key: an id of the caller's choice), looking up
    /// what isn't known yet or is older than a week. Shows AniList doesn't have are left out.
    /// </summary>
    /// <param name="shows">The shows: key, titles to search for (best first) and first year.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Per key: AniList's numbers.</returns>
    public async Task<Dictionary<string, AniListInfo>> GetAsync(IEnumerable<(string Key, IReadOnlyList<string> Titles, int? Year)> shows, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _cache ??= Read();
            var result = new Dictionary<string, AniListInfo>();
            var changed = 0;
            foreach (var (key, titles, year) in shows)
            {
                if (!_cache.TryGetValue(key, out var info) || DateTime.UtcNow - info.At > KeepFor)
                {
                    var found = await LookUpAsync(titles, year, cancellationToken).ConfigureAwait(false);
                    if (found is null && info is not null && DateTime.UtcNow - info.At < KeepFor * 4)
                    {
                        // AniList didn't answer: the last numbers will do for a while.
                        found = info with { };
                    }

                    info = (found ?? new AniListInfo()) with { At = DateTime.UtcNow };
                    _cache[key] = info;
                    if (++changed % 20 == 0)
                    {
                        Write(_cache);
                    }
                }

                if (info.Id > 0)
                {
                    result[key] = info;
                }
            }

            if (changed > 0)
            {
                Write(_cache);
                _logger.LogInformation("AniList: looked up {Count} anime.", changed);
            }

            return result;
        }
        finally
        {
            _lock.Release();
        }
    }

    // The first title that finds a TV anime from the same year (one off is fine: a show that
    // starts at the end of December) wins. Null when AniList didn't answer.
    private async Task<AniListInfo?> LookUpAsync(IReadOnlyList<string> titles, int? year, CancellationToken cancellationToken)
    {
        var answered = false;
        foreach (var title in titles.Select(title => YearSuffix.Replace(title ?? string.Empty, string.Empty)).Where(title => !string.IsNullOrWhiteSpace(title)).Distinct())
        {
            using var json = await QueryAsync(title, cancellationToken).ConfigureAwait(false);
            if (json is null)
            {
                continue;
            }

            answered = true;
            if (!json.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("Page", out var page)
                || !page.TryGetProperty("media", out var media)
                || media.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in media.EnumerateArray())
            {
                var format = item.TryGetProperty("format", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
                var first = Number(item, "seasonYear") ?? (item.TryGetProperty("startDate", out var start) ? Number(start, "year") : null);
                if (format is null || !Formats.Contains(format) || year is null || first is null || Math.Abs(first.Value - year.Value) > 1)
                {
                    continue;
                }

                return new AniListInfo
                {
                    Id = Number(item, "id") ?? 0,
                    Members = Number(item, "popularity") ?? 0,
                    Score = Number(item, "averageScore") ?? 0,
                    Sequel = IsSequel(item, first.Value)
                };
            }
        }

        return answered ? new AniListInfo() : null;
    }

    private async Task<JsonDocument?> QueryAsync(string title, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await Task.Delay(Spacing, cancellationToken).ConfigureAwait(false);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { query = Query, variables = new { s = title } }),
                        Encoding.UTF8,
                        "application/json")
                };
                message.Headers.Add("Accept", "application/json");

                // AniList turns away requests without a browser-like signature.
                message.Headers.Add("User-Agent", "Streamline-Jellyfin-Plugin");
                using var response = await _httpClientFactory.CreateClient().SendAsync(message, timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    await Task.Delay(TimeSpan.FromSeconds(65), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return response.IsSuccessStatusCode
                    ? JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false))
                    : null;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                _logger.LogDebug(ex, "AniList lookup failed: {Title}", title);
            }
        }

        return null;
    }

    // A sequel or side story: AniList's "prequel" or "parent" is a show that came out earlier
    // (Horimiya: The Missing Pieces). A prequel story made later, like Barakamon's Handa-kun, is
    // also called a prequel there; that one doesn't count.
    private static bool IsSequel(JsonElement item, int year) =>
        item.TryGetProperty("relations", out var relations)
        && relations.TryGetProperty("edges", out var edges)
        && edges.ValueKind == JsonValueKind.Array
        && edges.EnumerateArray().Any(edge =>
            edge.TryGetProperty("relationType", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() is "PREQUEL" or "PARENT"
            && edge.TryGetProperty("node", out var node)
            && node.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String && Formats.Contains(format.GetString()!)
            && node.TryGetProperty("startDate", out var start) && Number(start, "year") is { } earlier && earlier < year);

    private static int? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;

    private Dictionary<string, AniListInfo> Read()
    {
        try
        {
            return File.Exists(CacheFile)
                ? JsonSerializer.Deserialize<Dictionary<string, AniListInfo>>(File.ReadAllText(CacheFile)) ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "AniList cache couldn't be read.");
            return [];
        }
    }

    private void Write(Dictionary<string, AniListInfo> cache)
    {
        try
        {
            Directory.CreateDirectory(Plugin.Instance!.DataFolderPath);
            var temp = CacheFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(cache));
            File.Move(temp, CacheFile, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "AniList cache couldn't be saved.");
        }
    }
}

/// <summary>
/// AniList's numbers for one anime.
/// </summary>
public sealed record AniListInfo
{
    /// <summary>Gets the AniList id (0: AniList doesn't have it).</summary>
    public int Id { get; init; }

    /// <summary>Gets the number of people who have it on their AniList list.</summary>
    public int Members { get; init; }

    /// <summary>Gets the average score, 0 to 100.</summary>
    public int Score { get; init; }

    /// <summary>Gets a value indicating whether it follows on from another anime (a sequel).</summary>
    public bool Sequel { get; init; }

    /// <summary>Gets when it was looked up.</summary>
    public DateTime At { get; init; }
}
