using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using FediProfile.Core;
using FediProfile.Models;

namespace FediProfile.Services;

/// <summary>Imports public GitHub activity and publishes it as local ActivityPub notes.</summary>
public sealed class GitHubActivityService(
    IHttpClientFactory clients,
    IGitHubActivitySender sender,
    ILogger<GitHubActivityService> logger)
{
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private const int MaxFeedCharacters = 2_000_000;

    /// <summary>Extracts a GitHub username from an account profile URL.</summary>
    /// <param name="url">The profile URL.</param>
    /// <param name="username">The validated account name.</param>
    /// <returns>Whether the URL identifies a GitHub account profile.</returns>
    public static bool TryGetUsername(string? url, out string username)
    {
        username = "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            return false;

        var path = uri.AbsolutePath.Trim('/');
        if (!Regex.IsMatch(path, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?\z") ||
            path.Contains("--", StringComparison.Ordinal))
            return false;

        username = path;
        return true;
    }

    /// <summary>Imports one enabled GitHub feed and schedules delivery to current followers.</summary>
    /// <param name="db">The profile database.</param>
    /// <param name="link">The enabled GitHub link.</param>
    /// <param name="actorId">The profile actor URI.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task ImportAsync(UserScopedDb db, Link link, string actorId, CancellationToken cancellationToken)
    {
        if (!link.AutoBoost || !TryGetUsername(link.Url, out var username))
            return;

        if (!DateTimeOffset.TryParse(link.CreatedUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var added))
            throw new InvalidOperationException($"GitHub link {link.Id} has an invalid creation date.");

        var client = clients.CreateClient("github-feed");
        var feedUri = new Uri($"https://github.com/{username}.atom");
        using var response = await client.GetAsync(feedUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxFeedCharacters)
            throw new InvalidOperationException("GitHub activity feed exceeds the size limit.");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxFeedCharacters
        });
        var feed = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken);
        if (feed.Root?.Name != Atom + "feed")
            throw new InvalidOperationException("GitHub returned an invalid Atom feed.");

        var entries = feed.Root.Elements(Atom + "entry")
            .Select(entry => ParseEntry(entry, username))
            .Where(entry => entry is not null && entry.Published >= added.AddDays(-7))
            .Select(entry => entry!)
            .OrderBy(entry => entry.Published)
            .ToList();

        using var connection = db.GetConnection();
        await connection.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entry.SourceId))).ToLowerInvariant();
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = @"
                INSERT OR IGNORE INTO GitHubNotes (Id, LinkId, SourceId, Username, SourceUrl, Title, PublishedUtc)
                SELECT @id, @linkId, @sourceId, @username, @url, @title, @published
                WHERE EXISTS (SELECT 1 FROM Links WHERE Id=@linkId AND AutoBoost=1 AND Url=@linkUrl);";
            insert.Parameters.AddWithValue("@id", id);
            insert.Parameters.AddWithValue("@linkId", link.Id);
            insert.Parameters.AddWithValue("@sourceId", entry.SourceId);
            insert.Parameters.AddWithValue("@username", username);
            insert.Parameters.AddWithValue("@url", entry.Url);
            insert.Parameters.AddWithValue("@title", entry.Title);
            insert.Parameters.AddWithValue("@published", entry.Published.ToUniversalTime().ToString("O"));
            insert.Parameters.AddWithValue("@linkUrl", link.Url);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) == 0)
                continue;

            using var deliveries = connection.CreateCommand();
            deliveries.Transaction = transaction;
            deliveries.CommandText = @"
                INSERT OR IGNORE INTO GitHubDeliveries (NoteId, Inbox)
                SELECT @id, Inbox FROM Followers WHERE Inbox IS NOT NULL AND Inbox <> '';";
            deliveries.Parameters.AddWithValue("@id", id);
            await deliveries.ExecuteNonQueryAsync(cancellationToken);

            using var recent = connection.CreateCommand();
            recent.Transaction = transaction;
            recent.CommandText = @"
                INSERT OR IGNORE INTO RecentPosts
                  (NoteId, ActorUri, ActorName, Content, Url, PublishedUtc)
                VALUES (@note, @actor, @name, @content, @url, @published);
                DELETE FROM RecentPosts WHERE Id NOT IN
                  (SELECT Id FROM RecentPosts ORDER BY BoostedUtc DESC, Id DESC LIMIT 10);";
            recent.Parameters.AddWithValue("@note", $"{actorId}/github/{id}");
            recent.Parameters.AddWithValue("@actor", actorId);
            recent.Parameters.AddWithValue("@name", username);
            recent.Parameters.AddWithValue("@content", entry.Title);
            recent.Parameters.AddWithValue("@url", entry.Url);
            recent.Parameters.AddWithValue("@published", entry.Published.ToUniversalTime().ToString("O"));
            await recent.ExecuteNonQueryAsync(cancellationToken);
        }
        transaction.Commit();
    }

    /// <summary>Delivers queued notes, retrying failed inboxes on later runs.</summary>
    /// <param name="db">The profile database.</param>
    /// <param name="actorId">The profile actor URI.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task DeliverAsync(UserScopedDb db, string actorId, CancellationToken cancellationToken)
    {
        using var connection = db.GetConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT d.NoteId, d.Inbox, d.Attempts, n.SourceUrl, n.Title, n.PublishedUtc
            FROM GitHubDeliveries d
            JOIN GitHubNotes n ON n.Id=d.NoteId
            JOIN Links l ON l.Id=n.LinkId AND l.AutoBoost=1
            WHERE d.NextUtc <= CURRENT_TIMESTAMP
              AND EXISTS (SELECT 1 FROM Followers f WHERE f.Inbox=d.Inbox)
            ORDER BY d.NextUtc LIMIT 100;";
        var pending = new List<(GitHubNote Note, string Inbox, int Attempts)>();
        using (var result = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await result.ReadAsync(cancellationToken))
                pending.Add((new GitHubNote(result.GetString(0), result.GetString(3),
                    result.GetString(4), result.GetString(5)), result.GetString(1), result.GetInt32(2)));
        }

        if (pending.Count == 0)
            return;
        var (_, privateKey) = await db.GetActorKeysAsync();
        if (string.IsNullOrEmpty(privateKey))
            throw new InvalidOperationException($"Profile {actorId} has no ActivityPub private key.");
        var failedInboxes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (failedInboxes.Contains(item.Inbox))
                continue;
            try
            {
                if (!Uri.TryCreate(item.Inbox, UriKind.Absolute, out var inbox) ||
                    inbox.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(inbox.UserInfo))
                    throw new InvalidOperationException("Follower inbox must be an HTTPS URL.");

                await sender.SendAsync(privateKey, actorId, inbox,
                    CreateActivity(actorId, item.Note).ToJsonString(), cancellationToken);
                using var delete = connection.CreateCommand();
                delete.CommandText = "DELETE FROM GitHubDeliveries WHERE NoteId=@id AND Inbox=@inbox;";
                delete.Parameters.AddWithValue("@id", item.Note.Id);
                delete.Parameters.AddWithValue("@inbox", item.Inbox);
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw;
                logger.LogWarning(ex, "GitHub activity delivery to {Inbox} failed; it will be retried", item.Inbox);
                failedInboxes.Add(item.Inbox);
                using var retry = connection.CreateCommand();
                retry.CommandText = "UPDATE GitHubDeliveries SET Attempts=Attempts+1, NextUtc=datetime('now', @delay) WHERE Inbox=@inbox AND NextUtc <= CURRENT_TIMESTAMP;";
                retry.Parameters.AddWithValue("@delay", $"+{Math.Min(60, 1 << Math.Min(item.Attempts, 6))} minutes");
                retry.Parameters.AddWithValue("@inbox", item.Inbox);
                await retry.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    /// <summary>Retrieves a locally published GitHub note.</summary>
    /// <param name="db">The profile database.</param>
    /// <param name="id">The local note identifier.</param>
    /// <returns>The note or null.</returns>
    public static async Task<GitHubNote?> GetNoteAsync(UserScopedDb db, string id)
    {
        using var connection = db.GetConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, SourceUrl, Title, PublishedUtc FROM GitHubNotes WHERE Id=@id;";
        command.Parameters.AddWithValue("@id", id);
        using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new GitHubNote(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3))
            : null;
    }

    /// <summary>Retrieves published GitHub notes for the actor outbox.</summary>
    /// <param name="db">The profile database.</param>
    /// <returns>The latest notes and their total count.</returns>
    public static async Task<(List<GitHubNote> Notes, int Count)> GetNotesAsync(UserScopedDb db, int page = 1)
    {
        using var connection = db.GetConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, SourceUrl, Title, PublishedUtc FROM GitHubNotes ORDER BY PublishedUtc DESC, Id DESC LIMIT 100 OFFSET @offset;";
        command.Parameters.AddWithValue("@offset", ((long)page - 1) * 100);
        var notes = new List<GitHubNote>();
        using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                notes.Add(new GitHubNote(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        command.CommandText = "SELECT COUNT(*) FROM GitHubNotes;";
        return (notes, Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
    }

    /// <summary>Builds a public ActivityPub note.</summary>
    /// <param name="actorId">The profile actor URI.</param>
    /// <param name="note">The stored note.</param>
    /// <returns>The ActivityPub note.</returns>
    public static JsonObject CreateNote(string actorId, GitHubNote note) => new()
    {
        ["id"] = $"{actorId}/github/{note.Id}",
        ["type"] = "Note",
        ["attributedTo"] = actorId,
        ["to"] = new JsonArray("https://www.w3.org/ns/activitystreams#Public"),
        ["cc"] = new JsonArray($"{actorId}/followers"),
        ["published"] = note.PublishedUtc,
        ["url"] = note.SourceUrl,
        ["content"] = $"<p>{WebUtility.HtmlEncode(note.Title)}</p><p><a href=\"{WebUtility.HtmlEncode(note.SourceUrl)}\">View on GitHub</a></p><p>Replies here are not monitored; discuss on GitHub.</p>"
    };

    /// <summary>Builds the Create activity for a public GitHub note.</summary>
    /// <param name="actorId">The profile actor URI.</param>
    /// <param name="note">The stored note.</param>
    /// <returns>The ActivityPub activity.</returns>
    public static JsonObject CreateActivity(string actorId, GitHubNote note) => new()
    {
        ["@context"] = "https://www.w3.org/ns/activitystreams",
        ["id"] = $"{actorId}/github/{note.Id}/activity",
        ["type"] = "Create",
        ["actor"] = actorId,
        ["to"] = new JsonArray("https://www.w3.org/ns/activitystreams#Public"),
        ["cc"] = new JsonArray($"{actorId}/followers"),
        ["published"] = note.PublishedUtc,
        ["object"] = CreateNote(actorId, note)
    };

    /// <summary>Checks whether an incoming activity replies to one of this actor's GitHub notes.</summary>
    /// <param name="message">The incoming activity.</param>
    /// <param name="actorId">The local actor URI.</param>
    /// <returns>Whether the activity is a reply to a GitHub note.</returns>
    public static bool IsReplyToGitHubNote(InboxMessage message, string actorId)
    {
        return ReplyTargets(message).Any(target => target.StartsWith($"{actorId}/github/", StringComparison.Ordinal));
    }

    /// <summary>Checks whether an activity replies to a published GitHub note on this domain.</summary>
    /// <param name="message">The incoming activity.</param>
    /// <param name="domain">The database domain.</param>
    /// <param name="fullDomain">The actor authority including any port.</param>
    /// <param name="factory">The database factory.</param>
    /// <returns>Whether a matching local note exists.</returns>
    public static async Task<bool> IsReplyToLocalGitHubNoteAsync(InboxMessage message, string domain, string fullDomain, LocalDbFactory factory)
    {
        foreach (var target in ReplyTargets(message))
        {
            if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) ||
                !uri.Authority.Equals(fullDomain, StringComparison.OrdinalIgnoreCase))
                continue;
            var parts = uri.AbsolutePath.Trim('/').Split('/');
            if (parts.Length != 3 || parts[1] != "github" ||
                !Regex.IsMatch(parts[2], @"\A[0-9a-f]{64}\z") ||
                await factory.GetInstance(domain).GetUserBySlugAsync(parts[0]) == null)
                continue;
            if (await GetNoteAsync(factory.GetInstance(domain, parts[0]), parts[2]) != null)
                return true;
        }
        return false;
    }

    private static IEnumerable<string> ReplyTargets(InboxMessage message)
    {
        if (message.Object is not JsonElement obj || obj.ValueKind != JsonValueKind.Object ||
            !obj.TryGetProperty("inReplyTo", out var reply))
            yield break;
        if (reply.ValueKind == JsonValueKind.String && reply.GetString() is { } single)
            yield return single;
        else if (reply.ValueKind == JsonValueKind.Array)
            foreach (var item in reply.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } target)
                    yield return target;
    }

    private static FeedEntry? ParseEntry(XElement element, string username)
    {
        var author = element.Element(Atom + "author")?.Element(Atom + "name")?.Value;
        var sourceId = element.Element(Atom + "id")?.Value;
        var title = element.Element(Atom + "title")?.Value.Trim();
        var publishedText = element.Element(Atom + "published")?.Value;
        var url = element.Elements(Atom + "link")
            .FirstOrDefault(link => (string?)link.Attribute("rel") == "alternate")?.Attribute("href")?.Value;
        if (!string.Equals(author, username, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(sourceId) || sourceId.Length > 1024 ||
            string.IsNullOrWhiteSpace(title) || title.Length > 1000 ||
            !Uri.TryCreate(url, UriKind.Absolute, out var sourceUri) ||
            sourceUri.Scheme != Uri.UriSchemeHttps ||
            !sourceUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            !sourceUri.IsDefaultPort || !string.IsNullOrEmpty(sourceUri.UserInfo))
            return null;

        if (!DateTimeOffset.TryParse(publishedText, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var published) &&
            !DateTimeOffset.TryParseExact(publishedText, "yyyy-MM-dd HH:mm:ss 'UTC'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out published))
            return null;
        return new FeedEntry(sourceId, title, sourceUri.AbsoluteUri, published);
    }

    private sealed record FeedEntry(string SourceId, string Title, string Url, DateTimeOffset Published);
}

/// <summary>A public GitHub activity published by a FediProfile actor.</summary>
public sealed record GitHubNote(string Id, string SourceUrl, string Title, string PublishedUtc);

/// <summary>Delivers a signed GitHub activity to a follower's inbox.</summary>
public interface IGitHubActivitySender
{
    Task SendAsync(string privateKey, string actorId, Uri inbox, string activity, CancellationToken cancellationToken);
}

/// <summary>Signs and sends GitHub activities over HTTPS.</summary>
public sealed class SignedGitHubActivitySender(ILogger<SignedGitHubActivitySender> logger) : IGitHubActivitySender
{
    public async Task SendAsync(string privateKey, string actorId, Uri inbox, string activity, CancellationToken cancellationToken)
    {
        var helper = new ActorHelper(privateKey, $"{actorId}#main-key", logger);
        await helper.SendPostSignedRequest(activity, inbox, ensureSuccess: true, cancellationToken);
    }
}
