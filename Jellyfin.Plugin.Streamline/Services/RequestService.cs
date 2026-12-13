using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Streamline.Services;

/// <summary>
/// Requesting from inside Jellyfin: searching Seerr for titles that aren't on the server, sending a
/// request to Seerr on the signed-in user's behalf, and emailing them once (only when they ticked
/// the box) when the title has arrived in Jellyfin. Seerr's own notifications are per user and can't
/// be switched on per request, so the opt-ins and the mail live here.
/// </summary>
public sealed class RequestService : IHostedService, IDisposable
{
    private const string TmdbImage = "https://image.tmdb.org/t/p/";
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(365);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<RequestService> _logger;
    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private readonly SemaphoreSlim _checking = new(1, 1);
    private Timer? _timer;
    private Dictionary<string, int>? _seerrUsers;
    private DateTime _seerrUsersAt;

    /// <summary>
    /// Initializes a new instance of the <see cref="RequestService"/> class.
    /// </summary>
    /// <param name="httpClientFactory">HTTP client factory.</param>
    /// <param name="libraryManager">Jellyfin's library manager.</param>
    /// <param name="logger">Logger.</param>
    public RequestService(IHttpClientFactory httpClientFactory, ILibraryManager libraryManager, ILogger<RequestService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>
    /// Gets a value indicating whether requesting from Jellyfin is switched on and Seerr is set up.
    /// </summary>
    public static bool Enabled
    {
        get
        {
            var config = Plugin.Instance?.Configuration;
            return config is not null && config.RequestsEnabled && !string.IsNullOrWhiteSpace(config.SeerrUrl) && !string.IsNullOrWhiteSpace(config.SeerrApiKey);
        }
    }

    /// <summary>
    /// Gets a value indicating whether mail can be sent (SMTP filled in).
    /// </summary>
    public static bool CanMail
    {
        get
        {
            var config = Plugin.Instance?.Configuration;
            return config is not null && !string.IsNullOrWhiteSpace(config.SmtpHost) && !string.IsNullOrWhiteSpace(config.SmtpFrom);
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _timer = new Timer(_ => _ = CheckArrivalsAsync(CancellationToken.None), null, TimeSpan.FromMinutes(2), Interval);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _timer?.Dispose();
        _stateLock.Dispose();
        _checking.Dispose();
    }

    /// <summary>
    /// Searches Seerr (TMDb) for movies and shows that aren't on the server yet.
    /// </summary>
    /// <param name="user">The signed-in user.</param>
    /// <param name="query">What they typed.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Titles not on Jellyfin, best match first.</returns>
    public async Task<IReadOnlyList<RequestCandidate>> SearchAsync(Jellyfin.Database.Implementations.Entities.User user, string query, CancellationToken cancellationToken)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        using var json = await SendAsync(HttpMethod.Get, $"api/v1/search?query={Uri.EscapeDataString(query.Trim())}&page=1&language=en", null, cancellationToken).ConfigureAwait(false);
        var pending = await PendingFor(user.Id).ConfigureAwait(false);
        var list = new List<RequestCandidate>();
        if (!json.RootElement.TryGetProperty("results", out var results))
        {
            return list;
        }

        foreach (var r in results.EnumerateArray())
        {
            var type = Str(r, "mediaType");
            if (type is not ("movie" or "tv") || !r.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            var tmdbId = idValue.GetInt32();
            var status = r.TryGetProperty("mediaInfo", out var info) && info.ValueKind == JsonValueKind.Object && info.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0;
            var inLibrary = FindInLibrary(type, tmdbId);

            // What's on the server is already in Jellyfin's own results: only a show that's
            // partly here (more seasons can be requested) is worth listing.
            if (inLibrary is not null && !(type == "tv" && status == 4))
            {
                continue;
            }

            var date = Str(r, type == "tv" ? "firstAirDate" : "releaseDate");
            var poster = Str(r, "posterPath");
            list.Add(new RequestCandidate
            {
                TmdbId = tmdbId,
                MediaType = type,
                Title = Str(r, type == "tv" ? "name" : "title") ?? string.Empty,
                Year = date is { Length: >= 4 } ? date[..4] : null,
                Overview = Str(r, "overview"),
                Poster = string.IsNullOrEmpty(poster) ? null : TmdbImage + "w342" + poster,
                Status = StatusName(status, inLibrary is not null),
                Notifying = pending.Any(p => p.MediaType == type && p.TmdbId == tmdbId)
            });
            if (list.Count >= 12)
            {
                break;
            }
        }

        return list;
    }

    /// <summary>
    /// Requests a title in Seerr as the signed-in user, and optionally signs them up for a mail.
    /// A title someone else already requested isn't requested again, but they can still get the mail.
    /// </summary>
    /// <param name="user">The signed-in user.</param>
    /// <param name="body">What to request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The outcome, in words for the person.</returns>
    public async Task<RequestOutcome> RequestAsync(Jellyfin.Database.Implementations.Entities.User user, RequestBody body, CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            return RequestOutcome.Fail("Requests aren't set up on this server.");
        }

        if (body.MediaType is not ("movie" or "tv") || body.TmdbId <= 0)
        {
            return RequestOutcome.Fail("That title can't be requested.");
        }

        string? email = null;
        if (body.Notify)
        {
            if (!CanMail)
            {
                return RequestOutcome.Fail("Email isn't set up on this server, so we can't send you a message. Untick the box to request anyway.");
            }

            email = CleanEmail(body.Email);
            if (email is null)
            {
                return RequestOutcome.Fail("That email address doesn't look right.");
            }
        }

        var seerrUserId = await SeerrUserFor(user, cancellationToken).ConfigureAwait(false);
        if (seerrUserId is null)
        {
            return RequestOutcome.Fail("Your account isn't linked in Seerr yet. Sign in to Seerr once with your Jellyfin account, then try again.");
        }

        var payload = new Dictionary<string, object> { ["mediaType"] = body.MediaType, ["mediaId"] = body.TmdbId, ["userId"] = seerrUserId.Value };
        if (body.MediaType == "tv")
        {
            payload["seasons"] = "all";
        }

        string message;
        using (var response = await SendRawAsync(HttpMethod.Post, "api/v1/request", JsonSerializer.Serialize(payload), cancellationToken).ConfigureAwait(false))
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var approved = false;
                try
                {
                    using var created = JsonDocument.Parse(text);
                    approved = created.RootElement.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Number && st.GetInt32() == 2;
                }
                catch (JsonException)
                {
                    // Seerr took it; just not sure whether it's approved yet.
                }

                message = approved ? "Requested. It's on its way." : "Requested. It'll be downloaded once it's approved.";
            }
            else if (response.StatusCode == HttpStatusCode.Conflict || text.Contains("already", StringComparison.OrdinalIgnoreCase))
            {
                message = "Someone already requested this. It's on its way.";
            }
            else if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                return RequestOutcome.Fail("Your account isn't allowed to request (or has reached its limit). Ask the admin.");
            }
            else
            {
                _logger.LogWarning("Seerr refused a request for {Type} {Tmdb} by {User}: {Status} {Body}", body.MediaType, body.TmdbId, user.Username, (int)response.StatusCode, text.Length > 300 ? text[..300] : text);
                return RequestOutcome.Fail("Seerr couldn't take the request right now. Try again later.");
            }
        }

        if (email is not null)
        {
            await UpdateState(state =>
            {
                state.Emails[user.Id.ToString("N", CultureInfo.InvariantCulture)] = email;
                state.Pending.RemoveAll(p => p.UserId == user.Id && p.MediaType == body.MediaType && p.TmdbId == body.TmdbId);
                state.Pending.Add(new Subscription
                {
                    UserId = user.Id,
                    Email = email,
                    MediaType = body.MediaType,
                    TmdbId = body.TmdbId,
                    Title = string.IsNullOrWhiteSpace(body.Title) ? null : body.Title.Trim(),
                    Since = DateTime.UtcNow
                });
            }).ConfigureAwait(false);
            message += $" We'll email {email} when it's on Jellyfin.";
            _logger.LogInformation("{User} will be emailed when {Type} {Tmdb} arrives.", user.Username, body.MediaType, body.TmdbId);
        }

        return new RequestOutcome { Ok = true, Message = message };
    }

    /// <summary>
    /// Gets the email address a user last left for these messages.
    /// </summary>
    /// <param name="userId">The user.</param>
    public async Task<string?> GetEmail(Guid userId)
    {
        var state = await Load().ConfigureAwait(false);
        return state.Emails.TryGetValue(userId.ToString("N", CultureInfo.InvariantCulture), out var email) ? email : null;
    }

    /// <summary>
    /// Looks for requested titles that have arrived and mails whoever asked for it.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task CheckArrivalsAsync(CancellationToken cancellationToken)
    {
        if (!Enabled || !CanMail || !await _checking.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var state = await Load().ConfigureAwait(false);
            var done = new List<Subscription>();
            foreach (var sub in state.Pending.ToList())
            {
                if (DateTime.UtcNow - sub.Since > GiveUpAfter)
                {
                    done.Add(sub);
                    continue;
                }

                var item = FindInLibrary(sub.MediaType, sub.TmdbId);
                if (item is null)
                {
                    continue;
                }

                // A show counts once Seerr sees (part of) it in Jellyfin, so the mail doesn't go
                // out for a folder that's still empty.
                var partial = false;
                if (sub.MediaType == "tv")
                {
                    var status = await SeerrStatus(sub.MediaType, sub.TmdbId, cancellationToken).ConfigureAwait(false);
                    if (status is not (4 or 5) && !HasEpisodes(item))
                    {
                        continue;
                    }

                    partial = status == 4;
                }

                try
                {
                    await SendMailAsync(sub, item, partial, cancellationToken).ConfigureAwait(false);
                    done.Add(sub);
                    _logger.LogInformation("Emailed {Email}: \"{Name}\" is on Jellyfin.", sub.Email, item.Name);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Couldn't email {Email} about \"{Name}\"; trying again later.", sub.Email, item.Name);
                }
            }

            if (done.Count > 0)
            {
                await UpdateState(s => s.Pending.RemoveAll(p => done.Any(d => d.Id == p.Id))).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Checking requested titles for emails failed.");
        }
        finally
        {
            _checking.Release();
        }
    }

    /// <summary>
    /// Sends a test message with the current mail settings.
    /// </summary>
    /// <param name="to">Where to.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<string> TestMailAsync(string to, CancellationToken cancellationToken)
    {
        var email = CleanEmail(to);
        if (email is null)
        {
            return "Fill in a valid address to send the test to.";
        }

        if (!CanMail)
        {
            return "Fill in the mail server and sender first.";
        }

        try
        {
            using var message = NewMessage(email, "Test from Jellyfin (Streamline)", "<p>Mail from Streamline works.</p>", "Mail from Streamline works.");
            await SendAsync(message, cancellationToken).ConfigureAwait(false);
            return $"Sent a test message to {email}.";
        }
        catch (Exception ex)
        {
            return "Sending failed: " + ex.Message;
        }
    }

    private static string? CleanEmail(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 254)
        {
            return null;
        }

        try
        {
            var address = new MailAddress(value.Trim());
            return address.Address.Contains('.', StringComparison.Ordinal) && address.Address == value.Trim() ? address.Address : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string StatusName(int seerrStatus, bool inLibrary) => seerrStatus switch
    {
        2 => "pending",
        3 => "processing",
        4 => "partial",
        5 => inLibrary ? "available" : "processing",
        _ => "none"
    };

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Html(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);

    private bool HasEpisodes(BaseItem series) => _libraryManager.GetItemList(new InternalItemsQuery
    {
        AncestorIds = [series.Id],
        IncludeItemTypes = [BaseItemKind.Episode],
        Recursive = true,
        Limit = 1
    }).Count > 0;

    private BaseItem? FindInLibrary(string mediaType, int tmdbId) => _libraryManager.GetItemList(new InternalItemsQuery
    {
        IncludeItemTypes = [mediaType == "tv" ? BaseItemKind.Series : BaseItemKind.Movie],
        Recursive = true,
        HasAnyProviderId = new Dictionary<string, string> { [MetadataProvider.Tmdb.ToString()] = tmdbId.ToString(CultureInfo.InvariantCulture) }
    }).FirstOrDefault();

    private async Task<int?> SeerrStatus(string mediaType, int tmdbId, CancellationToken cancellationToken)
    {
        try
        {
            using var json = await SendAsync(HttpMethod.Get, $"api/v1/{mediaType}/{tmdbId}", null, cancellationToken).ConfigureAwait(false);
            return json.RootElement.TryGetProperty("mediaInfo", out var info) && info.ValueKind == JsonValueKind.Object
                && info.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<int?> SeerrUserFor(Jellyfin.Database.Implementations.Entities.User user, CancellationToken cancellationToken)
    {
        var key = user.Id.ToString("N", CultureInfo.InvariantCulture);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (_seerrUsers is null || attempt == 1 || DateTime.UtcNow - _seerrUsersAt > TimeSpan.FromHours(1))
            {
                var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                using var json = await SendAsync(HttpMethod.Get, "api/v1/user?take=1000&skip=0", null, cancellationToken).ConfigureAwait(false);
                foreach (var u in json.RootElement.GetProperty("results").EnumerateArray())
                {
                    var id = u.GetProperty("id").GetInt32();
                    if (Guid.TryParse(Str(u, "jellyfinUserId"), out var jellyfinId))
                    {
                        map[jellyfinId.ToString("N", CultureInfo.InvariantCulture)] = id;
                    }

                    foreach (var field in new[] { "jellyfinUsername", "username" })
                    {
                        var name = Str(u, field);
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            map.TryAdd("name:" + name, id);
                        }
                    }
                }

                _seerrUsers = map;
                _seerrUsersAt = DateTime.UtcNow;
            }

            if (_seerrUsers.TryGetValue(key, out var found) || _seerrUsers.TryGetValue("name:" + user.Username, out found))
            {
                return found;
            }
        }

        return null;
    }

    private async Task SendMailAsync(Subscription sub, BaseItem item, bool partial, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        var name = item.Name ?? sub.Title ?? "Your request";
        var year = item.ProductionYear is > 0 ? $" ({item.ProductionYear})" : string.Empty;
        var kind = sub.MediaType == "tv" ? "show" : "movie";
        var link = string.IsNullOrWhiteSpace(config.JellyfinPublicUrl)
            ? null
            : $"{config.JellyfinPublicUrl.TrimEnd('/')}/web/#/details?id={item.Id.ToString("N", CultureInfo.InvariantCulture)}";
        var poster = await PosterFor(sub, cancellationToken).ConfigureAwait(false);
        var extra = partial ? "The first episodes are in; the rest follow as they arrive." : null;

        var html = new StringBuilder();
        html.Append("<div style=\"font-family:Arial,Helvetica,sans-serif;max-width:520px;margin:0 auto;color:#222\">");
        html.Append("<h2 style=\"margin:0 0 12px\">").Append(Html(name)).Append(Html(year)).Append(" is on Jellyfin</h2>");
        if (poster is not null)
        {
            html.Append("<img src=\"").Append(Html(poster)).Append("\" alt=\"\" width=\"200\" style=\"display:block;border-radius:8px;margin:0 0 16px\">");
        }

        html.Append("<p>Good news: the ").Append(kind).Append(" you requested is now available on Jellyfin.</p>");
        if (extra is not null)
        {
            html.Append("<p>").Append(Html(extra)).Append("</p>");
        }

        if (link is not null)
        {
            html.Append("<p style=\"margin:24px 0\"><a href=\"").Append(Html(link))
                .Append("\" style=\"background:#aa5cc3;color:#fff;padding:12px 22px;border-radius:999px;text-decoration:none;font-weight:bold\">Watch on Jellyfin</a></p>");
        }

        html.Append("<p style=\"color:#888;font-size:12px;margin-top:32px\">You're getting this one-time email because you asked to be notified when you requested this title on Jellyfin.</p></div>");

        var text = new StringBuilder();
        text.Append(name).Append(year).Append(" is on Jellyfin\n\nGood news: the ").Append(kind).Append(" you requested is now available on Jellyfin.\n");
        if (extra is not null)
        {
            text.Append(extra).Append('\n');
        }

        if (link is not null)
        {
            text.Append("\nWatch it here: ").Append(link).Append('\n');
        }

        text.Append("\nYou're getting this one-time email because you asked to be notified when you requested this title on Jellyfin.\n");

        using var message = NewMessage(sub.Email, $"{name}{year} is now on Jellyfin", html.ToString(), text.ToString());
        await SendAsync(message, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> PosterFor(Subscription sub, CancellationToken cancellationToken)
    {
        try
        {
            using var json = await SendAsync(HttpMethod.Get, $"api/v1/{sub.MediaType}/{sub.TmdbId}", null, cancellationToken).ConfigureAwait(false);
            var path = Str(json.RootElement, "posterPath");
            return string.IsNullOrEmpty(path) ? null : TmdbImage + "w342" + path;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static MailMessage NewMessage(string to, string subject, string html, string text)
    {
        var config = Plugin.Instance!.Configuration;
        var message = new MailMessage
        {
            From = new MailAddress(config.SmtpFrom.Trim(), string.IsNullOrWhiteSpace(config.SmtpFromName) ? "Jellyfin" : config.SmtpFromName.Trim()),
            Subject = subject,
            SubjectEncoding = Encoding.UTF8,
            BodyEncoding = Encoding.UTF8,
            Body = text,
            IsBodyHtml = false
        };
        message.To.Add(to);
        message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(html, Encoding.UTF8, "text/html"));
        return message;
    }

    private static async Task SendAsync(MailMessage message, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        using var client = new SmtpClient(config.SmtpHost.Trim(), config.SmtpPort > 0 ? config.SmtpPort : 587)
        {
            EnableSsl = config.SmtpUseSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Timeout = 30000
        };
        if (!string.IsNullOrWhiteSpace(config.SmtpUsername))
        {
            client.Credentials = new NetworkCredential(config.SmtpUsername.Trim(), config.SmtpPassword);
        }

        await client.SendMailAsync(message, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpMethod method, string path, string? body, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance!.Configuration;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var message = new HttpRequestMessage(method, config.SeerrUrl.TrimEnd('/') + "/" + path);
        message.Headers.Add("X-Api-Key", config.SeerrApiKey.Trim());
        if (body is not null)
        {
            message.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return await _httpClientFactory.CreateClient().SendAsync(message, timeout.Token).ConfigureAwait(false);
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, string? body, CancellationToken cancellationToken)
    {
        using var response = await SendRawAsync(method, path, body, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
    }

    private async Task<List<Subscription>> PendingFor(Guid userId) => (await Load().ConfigureAwait(false)).Pending.Where(p => p.UserId == userId).ToList();

    private static string StateFile() => Path.Combine(Plugin.Instance!.DataFolderPath, "requests.json");

    private async Task<NotifyState> Load()
    {
        await _stateLock.WaitAsync().ConfigureAwait(false);
        try
        {
            return ReadState();
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private async Task UpdateState(Action<NotifyState> change)
    {
        await _stateLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = ReadState();
            change(state);
            Directory.CreateDirectory(Plugin.Instance!.DataFolderPath);
            var temp = StateFile() + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(state)).ConfigureAwait(false);
            File.Move(temp, StateFile(), true);
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private NotifyState ReadState()
    {
        try
        {
            return File.Exists(StateFile()) ? JsonSerializer.Deserialize<NotifyState>(File.ReadAllText(StateFile())) ?? new NotifyState() : new NotifyState();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the request mail list; starting over.");
            return new NotifyState();
        }
    }

    private sealed class NotifyState
    {
        public Dictionary<string, string> Emails { get; set; } = [];

        public List<Subscription> Pending { get; set; } = [];
    }

    private sealed class Subscription
    {
        public Guid Id { get; set; } = Guid.NewGuid();

        public Guid UserId { get; set; }

        public string Email { get; set; } = string.Empty;

        public string MediaType { get; set; } = string.Empty;

        public int TmdbId { get; set; }

        public string? Title { get; set; }

        public DateTime Since { get; set; }
    }
}

/// <summary>
/// A title from Seerr's search that isn't (fully) on the server.
/// </summary>
public sealed class RequestCandidate
{
    /// <summary>Gets or sets the TMDb id.</summary>
    public int TmdbId { get; set; }

    /// <summary>Gets or sets "movie" or "tv".</summary>
    public string MediaType { get; set; } = string.Empty;

    /// <summary>Gets or sets the title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the year.</summary>
    public string? Year { get; set; }

    /// <summary>Gets or sets the summary.</summary>
    public string? Overview { get; set; }

    /// <summary>Gets or sets the poster URL (TMDb).</summary>
    public string? Poster { get; set; }

    /// <summary>Gets or sets where it stands: none, pending, processing, partial, available.</summary>
    public string Status { get; set; } = "none";

    /// <summary>Gets or sets a value indicating whether the caller already gets a mail for it.</summary>
    public bool Notifying { get; set; }
}

/// <summary>
/// A request from the client.
/// </summary>
public sealed class RequestBody
{
    /// <summary>Gets or sets "movie" or "tv".</summary>
    public string MediaType { get; set; } = string.Empty;

    /// <summary>Gets or sets the TMDb id.</summary>
    public int TmdbId { get; set; }

    /// <summary>Gets or sets the title (for the mail, should Jellyfin's name differ).</summary>
    public string? Title { get; set; }

    /// <summary>Gets or sets a value indicating whether to email when it's on Jellyfin.</summary>
    public bool Notify { get; set; }

    /// <summary>Gets or sets where to.</summary>
    public string? Email { get; set; }
}

/// <summary>
/// What happened to a request, for the person.
/// </summary>
public sealed class RequestOutcome
{
    /// <summary>Gets or sets a value indicating whether it worked.</summary>
    public bool Ok { get; set; }

    /// <summary>Gets or sets the message.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Makes a failure.</summary>
    /// <param name="message">What went wrong.</param>
    /// <returns>The outcome.</returns>
    public static RequestOutcome Fail(string message) => new() { Ok = false, Message = message };
}
