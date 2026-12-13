using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using System.Net.Sockets;
using FediProfile.Models;
using FediProfile.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FediProfile.Tests;

public sealed class GitHubActivityTests : IClassFixture<GitHubActivityTests.DatabaseFixture>
{
    public sealed class DatabaseFixture : IDisposable
    {
        private readonly string? _previous = Environment.GetEnvironmentVariable("DB_DATA");
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "fediprofile-test-" + Guid.NewGuid().ToString("N"));

        public DatabaseFixture()
        {
            Directory.CreateDirectory(_directory);
            Environment.SetEnvironmentVariable("DB_DATA", _directory);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("DB_DATA", _previous);
            System.Data.SQLite.SQLiteConnection.ClearAllPools();
            foreach (var file in Directory.EnumerateFiles(_directory))
                File.Delete(file);
            Directory.Delete(_directory);
        }
    }

    [Fact]
    public void GivenTagLimits_WhenParsing_AcceptsBoundariesAndNormalizesEquivalentUnicode()
    {
        var input = string.Join(" ", Enumerable.Range(0, 10).Select(index => new string('a', 29) + index));

        var tags = ProfileTags.Parse(input);

        Assert.Equal(10, tags.Count);
        Assert.All(tags, tag => Assert.Equal(30, tag.EnumerateRunes().Count()));
        Assert.Equal(new[] { "café" }, ProfileTags.Parse("#CAFÉ cafe\u0301"));
        var unicodeTag = string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x10428), 30));
        Assert.Equal(new[] { unicodeTag }, ProfileTags.Parse(unicodeTag));
    }

    [Fact]
    public async Task GivenMastodonActor_WhenImportingHashtags_ExtractsAndIndexesValidPublicTags()
    {
        using var actor = JsonDocument.Parse("""
            {
              "tag": [
                { "type": "Hashtag", "name": "#Design" },
                { "type": "Emoji", "name": ":art:" },
                { "type": "Hashtag", "name": "#abcdefghijklmnopqrstuvwxyz12345" }
              ],
              "summary": "<p>Community <a href=\"https://example.com/tags/fediverse\" class=\"hashtag\">#<span>Fediverse</span></a> &amp; #café</p><p>#DESIGN #東京</p><a href=\"https://example.com/#not-a-tag\">website</a>"
            }
            """);
        var domain = "import-tags-" + Guid.NewGuid().ToString("N");
        var domainDb = new DomainScopedDb(domain);
        await domainDb.CreateOrGetUserAsync("alice", "Alice", "alice", "example.com");
        var user = new UserScopedDb(domain, "alice");

        var tags = ProfileTags.FromActivityPub(actor.RootElement);
        await user.UpsertSettingsAsync(profileTags: string.Join(" ", tags));

        Assert.Equal(new[] { "design", "fediverse", "café", "東京" }, tags);
        Assert.Contains(await domainDb.GetProfilesByTagAsync("fediverse", 0, 30), profile => profile.Slug == "alice");
    }

    [Fact]
    public void GivenManyBioHashtags_WhenImporting_LimitsToTenDistinctTags()
    {
        using var actor = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            summary = string.Join(" ", Enumerable.Range(0, 12).Select(index => $"#tag{index}"))
        }));

        var tags = ProfileTags.FromActivityPub(actor.RootElement);

        Assert.Equal(10, tags.Count);
        Assert.Equal("tag9", tags[^1]);
    }

    [Fact]
    public void GivenSupplementaryUnicodeBioHashtag_WhenImporting_PreservesWholeTag()
    {
        var hashtag = char.ConvertFromUtf32(0x10428) + "community";
        using var actor = JsonDocument.Parse(JsonSerializer.Serialize(new { summary = $"<p>#{hashtag}</p>" }));

        Assert.Equal(new[] { hashtag }, ProfileTags.FromActivityPub(actor.RootElement));
    }

    [Fact]
    public async Task GivenProfileTags_WhenSaved_ReplacesBothCopiesAndPreservesTagsOnOtherSettingsSaves()
    {
        var domain = "tags-" + Guid.NewGuid().ToString("N");
        var domainDb = new DomainScopedDb(domain);
        await domainDb.CreateOrGetUserAsync("alice", "Alice", "alice", "example.com");
        await domainDb.CreateOrGetUserAsync("bob", "Bob", "bob", "example.com");
        var alice = new UserScopedDb(domain, "alice");
        var bob = new UserScopedDb(domain, "bob");

        await alice.UpsertSettingsAsync(profileTags: "#Design, #DESIGN café 東京 _community");
        await bob.UpsertSettingsAsync(profileTags: "design");
        Assert.Equal(new[] { "_community", "café", "design", "東京" }, await alice.GetProfileTagsAsync());
        await alice.UpsertSettingsAsync(actorBio: "Updated bio");
        Assert.Contains("design", await alice.GetProfileTagsAsync());

        await alice.UpsertSettingsAsync(profileTags: "#OpenSource");
        using var connection = domainDb.GetConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT group_concat(UserSlug || ':' || Tag, ',') FROM (SELECT UserSlug, Tag FROM ProfileTags ORDER BY UserSlug, Tag);";
        Assert.Equal("alice:opensource,bob:design", await command.ExecuteScalarAsync());
        Assert.Equal(new[] { "opensource" }, await new UserScopedDb(domain, "alice").GetProfileTagsAsync());

        await alice.UpsertSettingsAsync(profileTags: "");
        Assert.Empty(await alice.GetProfileTagsAsync());
        Assert.Equal("bob:design", await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task GivenTaggedProfile_WhenNameAndAvatarChange_UpdatesDomainDirectoryIndex()
    {
        var domain = "tag-profile-details-" + Guid.NewGuid().ToString("N");
        var domainDb = new DomainScopedDb(domain);
        await domainDb.CreateOrGetUserAsync("maho", "badgefed (mastodon.social)", "badgefed", "mastodon.social");
        var user = new UserScopedDb(domain, "maho");
        await user.UpsertSettingsAsync(
            actorUsername: "badgefed (mastodon.social)",
            actorAvatarUrl: "https://cdn.example/old-avatar.png",
            profileTags: "fediverse");

        await user.UpsertSettingsAsync(
            actorUsername: "Maho Pacheco",
            actorAvatarUrl: "https://cdn.example/maho-avatar.png");

        var profile = Assert.Single(await domainDb.GetProfilesByTagAsync("fediverse", 0, 30));
        Assert.Equal("Maho Pacheco", profile.DisplayName);
        Assert.Equal("https://cdn.example/maho-avatar.png", profile.AvatarUrl);
    }

    [Fact]
    public async Task GivenProfileTagSearch_WhenPaged_ReturnsActiveMatchesInStableOrder()
    {
        var domain = "tag-search-" + Guid.NewGuid().ToString("N");
        var domainDb = new DomainScopedDb(domain);
        for (var index = 0; index < 32; index++)
        {
            var slug = $"user-{index:00}";
            await domainDb.CreateOrGetUserAsync(slug, $"Profile {index:00}", slug, "example.com");
            using var connection = domainDb.GetConnection();
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO ProfileTags (UserSlug, Tag, DisplayName) VALUES (@Slug, 'fediverse', @Name);";
            command.Parameters.AddWithValue("@Slug", slug);
            command.Parameters.AddWithValue("@Name", $"Profile {index:00}");
            await command.ExecuteNonQueryAsync();
        }

        await domainDb.DeleteUserAsync("user-31");

        var firstPage = await domainDb.GetProfilesByTagAsync("#FEDIVERSE", 0, 30);
        var secondPage = await domainDb.GetProfilesByTagAsync("fediverse", 30, 30);

        Assert.Equal(30, firstPage.Count);
        Assert.Equal("user-00", firstPage[0].Slug);
        Assert.Equal("Profile 29", firstPage[^1].DisplayName);
        Assert.Collection(secondPage, profile =>
        {
            Assert.Equal("user-30", profile.Slug);
            Assert.Equal("Profile 30", profile.DisplayName);
            Assert.Null(profile.AvatarUrl);
        });
        Assert.Empty(await domainDb.GetProfilesByTagAsync("unmatched", 0, 30));
    }

    [Fact]
    public async Task GivenLegacyTagIndex_WhenMigrated_PreservesSearchableProfiles()
    {
        var domain = "legacy-tag-search-" + Guid.NewGuid().ToString("N");
        var domainPath = LocalDbService.GetDbPath(domain + ".db");
        using (var connection = new System.Data.SQLite.SQLiteConnection($"Data Source={domainPath};Version=3;"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE Users (
                    Id INTEGER PRIMARY KEY, Slug TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    DisplayName TEXT, MastodonUser TEXT NOT NULL, MastodonServer TEXT NOT NULL,
                    CreatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    UpdatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, DeletedUtc TEXT
                );
                INSERT INTO Users (Slug, DisplayName, MastodonUser, MastodonServer)
                    VALUES ('alice', 'Alice', 'alice', 'example.com');
                CREATE TABLE ProfileTags (UserSlug TEXT NOT NULL COLLATE NOCASE, Tag TEXT NOT NULL, PRIMARY KEY (UserSlug, Tag));
                INSERT INTO ProfileTags (UserSlug, Tag) VALUES ('alice', 'design');
                """;
            await command.ExecuteNonQueryAsync();
        }

        var domainDb = new DomainScopedDb(domain);
        var profiles = await domainDb.GetProfilesByTagAsync("design", 0, 30);

        Assert.Collection(profiles, profile =>
        {
            Assert.Equal("alice", profile.Slug);
            Assert.Equal("Alice", profile.DisplayName);
            Assert.Null(profile.AvatarUrl);
        });
        using var migrated = domainDb.GetConnection();
        await migrated.OpenAsync();
        using var verify = migrated.CreateCommand();
        verify.CommandText = "SELECT COUNT(*) FROM pragma_table_info('ProfileTags') WHERE name IN ('DisplayName', 'AvatarUrl');";
        Assert.Equal(2L, await verify.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData("#")]
    [InlineData("#not-a-tag")]
    [InlineData("<script>")]
    [InlineData("abcdefghijklmnopqrstuvwxyz12345")]
    [InlineData("one two three four five six seven eight nine ten eleven")]
    public async Task GivenInvalidTags_WhenSaving_RejectsWithoutChangingProfileOrIndex(string input)
    {
        var domain = "invalid-tags-" + Guid.NewGuid().ToString("N");
        var domainDb = new DomainScopedDb(domain);
        await domainDb.CreateOrGetUserAsync("alice", "Alice", "alice", "example.com");
        var user = new UserScopedDb(domain, "alice");
        await user.UpsertSettingsAsync(actorBio: "Original", profileTags: "original");

        await Assert.ThrowsAsync<ArgumentException>(() => user.UpsertSettingsAsync(actorBio: "Changed", profileTags: input));

        Assert.Equal("Original", await user.GetActorBioAsync());
        Assert.Equal(new[] { "original" }, await user.GetProfileTagsAsync());
        using var connection = domainDb.GetConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Tag FROM ProfileTags WHERE UserSlug = 'alice';";
        Assert.Equal("original", await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task GivenIndexWriteFailure_WhenSaving_RollsBackBothDatabases()
    {
        var domain = "rollback-tags-" + Guid.NewGuid().ToString("N");
        var domainDb = new DomainScopedDb(domain);
        await domainDb.CreateOrGetUserAsync("alice", "Alice", "alice", "example.com");
        var user = new UserScopedDb(domain, "alice");
        await user.UpsertSettingsAsync(actorBio: "Original", profileTags: "original");
        using var connection = domainDb.GetConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER FailTagInsert BEFORE INSERT ON ProfileTags BEGIN SELECT RAISE(ABORT, 'Index unavailable'); END;";
        await command.ExecuteNonQueryAsync();

        await Assert.ThrowsAsync<System.Data.SQLite.SQLiteException>(
            () => user.UpsertSettingsAsync(actorBio: "Changed", profileTags: "changed"));

        Assert.Equal("Original", await user.GetActorBioAsync());
        Assert.Equal(new[] { "original" }, await user.GetProfileTagsAsync());
        command.CommandText = "SELECT Tag FROM ProfileTags WHERE UserSlug = 'alice';";
        Assert.Equal("original", await command.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenTaggedUser_WhenDeleted_RemovesDomainIndex(bool hardDelete)
    {
        var domain = "deleted-tags-" + Guid.NewGuid().ToString("N");
        var domainDb = new DomainScopedDb(domain);
        await domainDb.CreateOrGetUserAsync("alice", "Alice", "alice", "example.com");
        var user = new UserScopedDb(domain, "alice");
        await user.UpsertSettingsAsync(profileTags: "design");
        System.Data.SQLite.SQLiteConnection.ClearAllPools();

        Assert.True(hardDelete ? await domainDb.HardDeleteUserAsync("alice") : await domainDb.DeleteUserAsync("alice"));

        using var connection = domainDb.GetConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM ProfileTags;";
        Assert.Equal(0L, await command.ExecuteScalarAsync());
        if (!hardDelete)
            await Assert.ThrowsAsync<InvalidOperationException>(() => user.UpsertSettingsAsync(profileTags: "new"));
    }

    [Fact]
    public async Task GivenTags_WhenBuildingActor_PublishesNormalizedTags()
    {
        var domain = "actor-tags-" + Guid.NewGuid().ToString("N");
        var domainDb = new DomainScopedDb(domain);
        await domainDb.CreateOrGetUserAsync("alice", "Alice", "alice", "example.com");
        var user = new UserScopedDb(domain, "alice");
        await user.UpsertSettingsAsync(profileTags: "#OpenSource, #Design");
        var environment = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder().Environment;
        var service = new ActorService(environment, NullLogger<ActorService>.Instance);

        var actor = await service.BuildActorCoreAsync(user, "alice", "https://example.test");
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(actor, ActorService.ActorJsonOptions));

        Assert.Equal(new[] { "design", "opensource" },
            json.RootElement.GetProperty("_fediprofile").GetProperty("tags").EnumerateArray().Select(tag => tag.GetString()));
        await user.UpsertSettingsAsync(profileTags: "");
        actor = await service.BuildActorCoreAsync(user, "alice", "https://example.test");
        Assert.Null(actor.FediProfile?.Tags);
    }

    [Fact]
    public async Task GivenLegacyDatabases_WhenMigrated_AddsTagTablesAndIndexWithoutLosingUsers()
    {
        var domain = "legacy-tags-" + Guid.NewGuid().ToString("N");
        var domainPath = LocalDbService.GetDbPath(domain + ".db");
        var userPath = LocalDbService.GetDbPath(domain + "_alice.db");
        using (var connection = new System.Data.SQLite.SQLiteConnection($"Data Source={domainPath};Version=3;"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE Users (
                    Id INTEGER PRIMARY KEY, Slug TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    DisplayName TEXT, MastodonUser TEXT NOT NULL, MastodonServer TEXT NOT NULL,
                    CreatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    UpdatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, DeletedUtc TEXT
                );
                INSERT INTO Users (Slug, MastodonUser, MastodonServer) VALUES ('alice', 'alice', 'example.com');
                """;
            await command.ExecuteNonQueryAsync();
        }
        using (var connection = new System.Data.SQLite.SQLiteConnection($"Data Source={userPath};Version=3;"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE Settings (
                    Id INTEGER PRIMARY KEY, ActorUsername TEXT NOT NULL, ActorBio TEXT,
                    ActorAvatarUrl TEXT, UiTheme TEXT NOT NULL DEFAULT 'theme-default.css',
                    CreatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    UpdatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                );
                INSERT INTO Settings (Id, ActorUsername, ActorBio) VALUES (1, 'Alice', 'Existing bio');
                """;
            await command.ExecuteNonQueryAsync();
        }
        var domainDb = new DomainScopedDb(domain);
        var user = new UserScopedDb(domain, "alice");
        Assert.Empty(await user.GetProfileTagsAsync());

        await user.UpsertSettingsAsync(profileTags: "#design");

        Assert.Equal("Existing bio", await user.GetActorBioAsync());
        using var migrated = domainDb.GetConnection();
        await migrated.OpenAsync();
        using var verify = migrated.CreateCommand();
        verify.CommandText = "SELECT Tag FROM ProfileTags WHERE UserSlug = 'alice';";
        Assert.Equal("design", await verify.ExecuteScalarAsync());
        verify.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_ProfileTags_Tag';";
        Assert.Equal(1L, await verify.ExecuteScalarAsync());
    }

    [Fact]
    public async Task GivenDomainUsers_WhenLoadingAdminList_CountsFollowingAndVerifiedUrisIndependently()
    {
        var db = new DomainScopedDb("userstats-" + Guid.NewGuid().ToString("N"));
        try
        {
            await db.CreateOrGetUserAsync("alice", "Alice", "alice", "example.com");
            await db.CreateOrGetUserAsync("bob", "Bob", "bob", "example.com");
            await db.CreateOrGetUserAsync("deleted", "Deleted", "deleted", "example.com");
            await db.AddFollowingAsync("ALICE", "https://example.com/one");
            await db.AddFollowingAsync("alice", "https://example.com/two");
            await db.AddVerifiedUriAsync("alice", "https://example.com/a");
            await db.AddVerifiedUriAsync("ALICE", "https://example.com/b");
            await db.AddVerifiedUriAsync("alice", "https://example.com/c");
            using (var connection = db.GetConnection())
            {
                await connection.OpenAsync();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE Users SET CreatedUtc = '2020-01-01 00:00:00', UpdatedUtc = '2021-01-01 00:00:00' WHERE Slug = 'alice'; UPDATE Users SET DeletedUtc = '2022-01-01' WHERE Slug = 'deleted';";
                await command.ExecuteNonQueryAsync();
            }

            var users = await db.GetAllUsersWithAdminAsync();

            Assert.Equal(2, users.Count);
            var alice = Assert.Single(users, user => user.Slug == "alice");
            Assert.Equal(2, alice.FollowingCount);
            Assert.Equal(3, alice.VerifiedUriCount);
            Assert.Equal("2020-01-01 00:00:00", alice.CreatedUtc);
            Assert.Equal("2021-01-01 00:00:00", alice.UpdatedUtc);
            var bob = Assert.Single(users, user => user.Slug == "bob");
            Assert.Equal(0, bob.FollowingCount);
            Assert.Equal(0, bob.VerifiedUriCount);
        }
        finally
        {
            System.Data.SQLite.SQLiteConnection.ClearAllPools();
            File.Delete(db.DbPath);
        }
    }

    [Fact]
    public async Task GivenOlderDomainDatabase_WhenLoadingAdminList_CreatesMissingStatisticsTables()
    {
        var domain = "old-userstats-" + Guid.NewGuid().ToString("N");
        var path = LocalDbService.GetDbPath(domain + ".db");
        try
        {
            using (var connection = new System.Data.SQLite.SQLiteConnection($"Data Source={path};Version=3;"))
            {
                await connection.OpenAsync();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE Users (
                        Id INTEGER PRIMARY KEY, Slug TEXT NOT NULL UNIQUE COLLATE NOCASE,
                        DisplayName TEXT, MastodonUser TEXT NOT NULL, MastodonServer TEXT NOT NULL,
                        CreatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                        UpdatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, DeletedUtc TEXT
                    );
                    INSERT INTO Users (Slug, MastodonUser, MastodonServer) VALUES ('alice', 'alice', 'example.com');
                    """;
                await command.ExecuteNonQueryAsync();
            }

            var db = new DomainScopedDb(domain);
            var user = Assert.Single(await db.GetAllUsersWithAdminAsync());

            Assert.Equal(0, user.FollowingCount);
            Assert.Equal(0, user.VerifiedUriCount);
        }
        finally
        {
            System.Data.SQLite.SQLiteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("https://github.com/alice", true)]
    [InlineData("https://GITHUB.COM/alice-123/", true)]
    [InlineData("http://github.com/alice", false)]
    [InlineData("https://github.com/alice/repo", false)]
    [InlineData("https://github.com.evil.example/alice", false)]
    [InlineData("https://github.com@evil.example/alice", false)]
    [InlineData("https://github.com/alice?x=1", false)]
    [InlineData("https://github.com/alice--bob", false)]
    public void DetectsOnlyGitHubProfileUrls(string url, bool expected)
    {
        Assert.Equal(expected, GitHubActivityService.TryGetUsername(url, out _));
    }

    [Fact]
    public async Task ImportsOnlyMatchingRecentEntriesOnceAndCancelsPendingDelivery()
    {
        var db = CreateDatabase();
        try
        {
            await db.UpsertLinkAsync("GitHub", "https://github.com/alice", autoBoost: true);
            await db.UpsertFollowerAsync("https://social.example/users/bob", "social.example", inbox: "https://social.example/inbox");
            var link = Assert.Single(await db.GetAutoBoostLinksAsync());
            var added = DateTimeOffset.Parse(link.CreatedUtc, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal);
            var feed = Feed(
                Entry("recent", "alice", added.AddDays(-6), "alice pushed &lt;unsafe&gt;"),
                Entry("boundary", "alice", added.AddDays(-7), "alice created a repository"),
                Entry("old", "alice", added.AddDays(-8), "too old"),
                Entry("other", "bob", added, "someone else"));
            var service = Service(feed);

            await service.ImportAsync(db, link, "https://example.com/alice", CancellationToken.None);
            await service.ImportAsync(db, link, "https://example.com/alice", CancellationToken.None);

            var (notes, count) = await GitHubActivityService.GetNotesAsync(db);
            Assert.Equal(2, count);
            Assert.Equal(2, notes.Count);
            Assert.Equal(2, await CountAsync(db, "GitHubDeliveries"));
            Assert.Equal(2, await CountAsync(db, "RecentPosts"));
            var note = notes.Single(item => item.Title.Contains("unsafe"));
            var activity = GitHubActivityService.CreateActivity("https://example.com/alice", note);
            Assert.Equal("Create", activity["type"]!.GetValue<string>());
            Assert.Contains("&lt;unsafe&gt;", activity["object"]!["content"]!.GetValue<string>());
            Assert.Equal(note, await GitHubActivityService.GetNoteAsync(db, note.Id));

            await db.UpdateLinkAsync(link.Id, link.Name, link.Url, autoBoost: false);
            Assert.Equal(0, await CountAsync(db, "GitHubDeliveries"));
            await service.ImportAsync(db, link, "https://example.com/alice", CancellationToken.None);
            Assert.Equal(2, (await GitHubActivityService.GetNotesAsync(db)).Count);
        }
        finally
        {
            DeleteDatabase(db);
        }
    }

    [Fact]
    public async Task GivenGitHubPush_WhenImported_EnrichesNewAndExistingRecentPostsWithoutRedelivery()
    {
        var db = CreateDatabase();
        try
        {
            await db.UpsertLinkAsync("GitHub", "https://github.com/alice", autoBoost: true);
            await db.UpsertFollowerAsync("https://social.example/bob", "social.example", inbox: "https://social.example/inbox");
            var link = Assert.Single(await db.GetAutoBoostLinksAsync());
            var now = DateTimeOffset.UtcNow;
            var oldEntry = GitHubEntry("push/1", now, "");
            await Service(Feed(oldEntry)).ImportAsync(db, link, "https://example.com/alice", CancellationToken.None);
            var markup = """<div><a class="branch-name" href="/org/repo/tree/main">main</a><span>1 commit to</span><div class="commits"><blockquote>Improve &lt;security&gt;</blockquote></div></div>""";
            var richFeed = Feed(GitHubEntry("push/1", now, markup), GitHubEntry("push/2", now, markup));

            var service = Service(richFeed);
            await service.ImportAsync(db, link, "https://example.com/alice", CancellationToken.None);
            await service.ImportAsync(db, link, "https://example.com/alice", CancellationToken.None);

            var notes = (await GitHubActivityService.GetNotesAsync(db)).Notes;
            Assert.Equal(2, notes.Count);
            Assert.Contains(notes, note => note.Title == "alice pushed repo");
            var newNote = Assert.Single(notes, note => note.Title.Contains("1 commit"));
            Assert.Equal("alice pushed 1 commit to org/repo (main)\nImprove <security>", newNote.Title);
            Assert.Contains("&lt;security&gt;", GitHubActivityService.CreateNote("https://example.com/alice", newNote)["content"]!.GetValue<string>());
            var recent = await db.GetRecentPostsAsync();
            Assert.Equal(2, recent.Count);
            Assert.All(recent, post => Assert.Equal(newNote.Title, post.Content));
            Assert.Equal(2, await CountAsync(db, "GitHubDeliveries"));
        }
        finally
        {
            DeleteDatabase(db);
        }
    }

    [Fact]
    public async Task GivenGitHubPullRequest_WhenImported_IncludesRepositoryAndTitle()
    {
        var db = CreateDatabase();
        try
        {
            await db.UpsertLinkAsync("GitHub", "https://github.com/alice", autoBoost: true);
            var link = Assert.Single(await db.GetAutoBoostLinksAsync());
            var html = WebUtility.HtmlEncode("""<div class="Box"><a href="https://github.com/org/repo/pull/42">Improve account settings</a></div>""");
            var feed = Feed($"""<entry><id>tag:github.com,2008:pr_opened/1</id><author><name>alice</name></author><title>alice opened a pull request in repo</title><published>{DateTimeOffset.UtcNow:O}</published><link rel="alternate" href="https://github.com/org/repo/pull/42"/><content type="html">{html}</content></entry>""");

            await Service(feed).ImportAsync(db, link, "https://example.com/alice", CancellationToken.None);

            var note = Assert.Single((await GitHubActivityService.GetNotesAsync(db)).Notes);
            Assert.Contains("(org/repo#42)\nImprove account settings", note.Title);
        }
        finally
        {
            DeleteDatabase(db);
        }
    }

    [Fact]
    public async Task FailedDeliveryIsRetriedAndCannotConnectToLoopback()
    {
        var db = CreateDatabase();
        try
        {
            using var rsa = RSA.Create(2048);
            await db.SetActorKeysAsync(rsa.ExportRSAPublicKeyPem(), rsa.ExportRSAPrivateKeyPem());
            await db.UpsertLinkAsync("GitHub", "https://github.com/alice", autoBoost: true);
            await db.UpsertFollowerAsync("https://example.com/bob", "example.com", inbox: "https://127.0.0.1/inbox");
            var link = Assert.Single(await db.GetAutoBoostLinksAsync());
            var service = Service(Feed(Entry("one", "alice", DateTimeOffset.UtcNow, "alice pushed")));
            await service.ImportAsync(db, link, "https://example.com/alice", CancellationToken.None);

            await service.DeliverAsync(db, "https://example.com/alice", CancellationToken.None);
            await service.DeliverAsync(db, "https://example.com/alice", CancellationToken.None);

            using var connection = db.GetConnection();
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Attempts FROM GitHubDeliveries";
            Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
        }
        finally
        {
            DeleteDatabase(db);
        }
    }

    [Fact]
    public async Task SuccessfulDeliveryIsNotSentAgain()
    {
        var db = CreateDatabase();
        try
        {
            using var rsa = RSA.Create(2048);
            await db.SetActorKeysAsync(rsa.ExportRSAPublicKeyPem(), rsa.ExportRSAPrivateKeyPem());
            await db.UpsertLinkAsync("GitHub", "https://github.com/alice", autoBoost: true);
            await db.UpsertFollowerAsync("https://social.example/bob", "social.example", inbox: "https://social.example/inbox");
            var link = Assert.Single(await db.GetAutoBoostLinksAsync());
            var sender = new RecordingSender();
            var service = Service(Feed(Entry("delivery", "alice", DateTimeOffset.UtcNow, "alice pushed")), sender);
            await service.ImportAsync(db, link, "https://example.com/alice", CancellationToken.None);

            await service.DeliverAsync(db, "https://example.com/alice", CancellationToken.None);
            await service.DeliverAsync(db, "https://example.com/alice", CancellationToken.None);

            Assert.Single(sender.Activities);
            using var activity = JsonDocument.Parse(sender.Activities[0]);
            Assert.Equal("Create", activity.RootElement.GetProperty("type").GetString());
            Assert.Equal(0, await CountAsync(db, "GitHubDeliveries"));
        }
        finally
        {
            DeleteDatabase(db);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FeedImportPublishesRecentEntriesOnlyOnce(bool atom)
    {
        var db = CreateDatabase();
        try
        {
            await db.UpsertLinkAsync("Newsletter", "https://example.com/feed", "/assets/icons/rss.svg", autoBoost: true);
            await db.UpsertFollowerAsync("https://social.example/bob", "social.example", inbox: "https://social.example/inbox");
            var link = Assert.Single(await db.GetAutoBoostLinksAsync());
            var now = DateTimeOffset.UtcNow;
            var feed = atom
                ? $"""<feed xmlns="http://www.w3.org/2005/Atom"><entry><id>one</id><title>News &lt;today&gt;</title><published>{now:O}</published><link href="https://example.com/post"/></entry><entry><id>old</id><title>Old</title><published>{now.AddDays(-8):O}</published><link href="https://example.com/old"/></entry></feed>"""
                : $"""<rss version="2.0"><channel><item><guid>one</guid><title>News &lt;today&gt;</title><pubDate>{now:R}</pubDate><link>https://example.com/post</link></item><item><guid>old</guid><title>Old</title><pubDate>{now.AddDays(-8):R}</pubDate><link>https://example.com/old</link></item></channel></rss>""";
            var sender = new RecordingSender();
            var service = Service(feed, sender);
            using var rsa = RSA.Create(2048);
            await db.SetActorKeysAsync(rsa.ExportRSAPublicKeyPem(), rsa.ExportRSAPrivateKeyPem());

            await service.ImportFeedAsync(db, link, "https://example.com/alice", CancellationToken.None);
            await service.ImportFeedAsync(db, link, "https://example.com/alice", CancellationToken.None);
            var note = Assert.Single((await GitHubActivityService.GetNotesAsync(db)).Notes);
            Assert.Equal("feed", note.SourceType);
            Assert.Equal(1, await CountAsync(db, "GitHubDeliveries"));
            Assert.Equal(1, await CountAsync(db, "RecentPosts"));
            var activity = GitHubActivityService.CreateActivity("https://example.com/alice", note);
            Assert.EndsWith($"/feed/{note.Id}/activity", activity["id"]!.GetValue<string>());
            Assert.Contains("&lt;today&gt;", activity["object"]!["content"]!.GetValue<string>());
            Assert.DoesNotContain("GitHub", activity["object"]!["content"]!.GetValue<string>());
            await service.DeliverAsync(db, "https://example.com/alice", CancellationToken.None);
            Assert.Single(sender.Activities);
            Assert.Equal(0, await CountAsync(db, "GitHubDeliveries"));
        }
        finally
        {
            DeleteDatabase(db);
        }
    }

    [Fact]
    public async Task FeedValidationRejectsUnsafeUrlsAndXmlEntities()
    {
        var service = Service("""<!DOCTYPE rss [<!ENTITY x SYSTEM "file:///etc/passwd">]><rss><channel>&x;</channel></rss>""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ValidateFeedAsync("http://example.com/feed", CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ValidateFeedAsync("https://user@example.com/feed", CancellationToken.None));
        await Assert.ThrowsAsync<System.Xml.XmlException>(() => service.ValidateFeedAsync("https://example.com/feed", CancellationToken.None));
    }

    [Theory]
    [InlineData("http://example.com/feed")]
    [InlineData("https://user@example.com/feed")]
    public async Task GivenUnsafeRedirect_WhenValidatingFeed_RejectsRedirect(string location)
    {
        var handler = new RedirectHandler(location);
        var service = new GitHubActivityService(new RedirectClientFactory(handler),
            new RecordingSender(), NullLogger<GitHubActivityService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ValidateFeedAsync("https://example.com/feed", CancellationToken.None));
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task GivenTitlelessBlueskyFeed_WhenImported_PublishesDescriptionExcerpt()
    {
        var db = CreateDatabase();
        try
        {
            await db.UpsertLinkAsync("Bluesky", "https://bsky.app/profile/example.test/rss", "/assets/icons/rss.svg", autoBoost: true);
            var link = Assert.Single(await db.GetAutoBoostLinksAsync());
            var description = new string('a', 280) + " extra";
            var feed = $"""<rss version="2.0"><channel><item><guid>at://example/post/1</guid><description>{description}</description><pubDate>{DateTimeOffset.UtcNow:dd MMM yyyy HH:mm} +0000</pubDate><link>https://bsky.app/profile/example.test/post/1</link></item></channel></rss>""";

            await Service(feed).ImportFeedAsync(db, link, "https://example.com/alice", CancellationToken.None);

            var note = Assert.Single((await GitHubActivityService.GetNotesAsync(db)).Notes);
            Assert.Equal(new string('a', 280) + "...", note.Title);
        }
        finally
        {
            DeleteDatabase(db);
        }
    }

    [Fact]
    public async Task GivenEnabledFeed_WhenDisabled_PendingDeliveriesAreCancelled()
    {
        var db = CreateDatabase();
        try
        {
            await db.UpsertLinkAsync("Newsletter", "https://example.com/feed", "/assets/icons/rss.svg", autoBoost: true);
            await db.UpsertFollowerAsync("https://social.example/bob", "social.example", inbox: "https://social.example/inbox");
            var link = Assert.Single(await db.GetAutoBoostLinksAsync());
            var feed = $"""<rss version="2.0"><channel><item><guid>one</guid><title>News</title><pubDate>{DateTimeOffset.UtcNow:R}</pubDate><link>https://example.com/post</link></item></channel></rss>""";
            await Service(feed).ImportFeedAsync(db, link, "https://example.com/alice", CancellationToken.None);
            Assert.Equal(1, await CountAsync(db, "GitHubDeliveries"));

            await db.UpdateLinkAsync(link.Id, link.Name, link.Url, link.Icon, autoBoost: false);

            Assert.Equal(0, await CountAsync(db, "GitHubDeliveries"));
            Assert.Single((await GitHubActivityService.GetNotesAsync(db)).Notes);
        }
        finally
        {
            DeleteDatabase(db);
        }
    }

    [Fact]
    public void DetectsRepliesToOwnGitHubNotes()
    {
        var message = new InboxMessage { Object = JsonDocument.Parse("""{"inReplyTo":"https://example.com/alice/github/123"}""").RootElement.Clone() };
        Assert.True(GitHubActivityService.IsReplyToGitHubNote(message, "https://example.com/alice"));
        Assert.False(GitHubActivityService.IsReplyToGitHubNote(message, "https://example.com/bob"));
    }

    [Fact]
    public async Task OutboxAndPublishedNoteAreDereferenceableOverHttp()
    {
        var domain = new DomainScopedDb("localhost");
        UserScopedDb? db = null;
        Process? server = null;
        try
        {
            await domain.CreateOrGetUserAsync("alice", "Alice", "alice", "example.com");
            db = new UserScopedDb("localhost", "alice");
            await db.UpsertLinkAsync("GitHub", "https://github.com/alice", autoBoost: true);
            var link = Assert.Single(await db.GetAutoBoostLinksAsync());
            var entries = Enumerable.Range(0, 101)
                .Select(index => Entry($"endpoint-{index}", "alice", DateTimeOffset.UtcNow, "alice pushed")).ToArray();
            await Service(Feed(entries))
                .ImportAsync(db, link, "http://localhost/alice", CancellationToken.None);
            await db.UpdateLinkAsync(link.Id, link.Name, link.Url, autoBoost: false);
            var note = (await GitHubActivityService.GetNotesAsync(db)).Notes[0];
            await db.UpsertLinkAsync("Newsletter", "https://example.com/feed", "/assets/icons/rss.svg", autoBoost: true);
            var feedLink = Assert.Single(await db.GetAutoBoostLinksAsync());
            var feed = $"""<rss version="2.0"><channel><item><guid>one</guid><title>News</title><pubDate>{DateTimeOffset.UtcNow:R}</pubDate><link>https://example.com/post</link></item></channel></rss>""";
            await Service(feed).ImportFeedAsync(db, feedLink, "http://localhost/alice", CancellationToken.None);
            var allNotes = (await GitHubActivityService.GetNotesAsync(db)).Notes
                .Concat((await GitHubActivityService.GetNotesAsync(db, 2)).Notes);
            var feedNote = Assert.Single(allNotes, item => item.SourceType == "feed");

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var reply = new InboxMessage
            {
                Object = JsonDocument.Parse($$"""{"inReplyTo":"http://localhost:{{port}}/alice/github/{{note.Id}}"}""").RootElement.Clone()
            };
            Assert.True(await GitHubActivityService.IsReplyToLocalGitHubNoteAsync(
                reply, "localhost", $"localhost:{port}", new LocalDbFactory()));
            Assert.False(await GitHubActivityService.IsReplyToLocalGitHubNoteAsync(
                reply, "localhost", "different.example", new LocalDbFactory()));

            var assembly = typeof(GitHubActivityService).Assembly.Location;
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = Path.GetDirectoryName(db.DbPath)!,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add(assembly);
            start.Environment["ASPNETCORE_URLS"] = $"http://localhost:{port}";
            start.Environment["Domains__0"] = $"localhost:{port}";
            server = Process.Start(start)!;
            var output = server.StandardOutput.ReadToEndAsync();
            var errors = server.StandardError.ReadToEndAsync();
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
            {
                BaseAddress = new Uri($"http://localhost:{port}"),
                Timeout = TimeSpan.FromSeconds(10)
            };
            client.DefaultRequestHeaders.Accept.ParseAdd("application/activity+json");

            HttpResponseMessage? response = null;
            for (var attempt = 0; attempt < 10 && response is null && !server.HasExited; attempt++)
            {
                try { response = await client.GetAsync("/alice/outbox"); }
                catch (HttpRequestException) { await Task.Delay(250); }
                catch (TaskCanceledException) { await Task.Delay(250); }
            }
            if (response is null)
                throw new InvalidOperationException($"Test server did not start: {(server.HasExited ? await errors : "timeout")}");
            using (response)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var outbox = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal(102, outbox.RootElement.GetProperty("totalItems").GetInt32());
                Assert.EndsWith("/alice/outbox?page=1", outbox.RootElement.GetProperty("first").GetString());
                Assert.Equal(100, outbox.RootElement.GetProperty("orderedItems").GetArrayLength());
                Assert.Contains(outbox.RootElement.GetProperty("orderedItems").EnumerateArray(),
                    activity => activity.GetProperty("id").GetString()!.Contains("/github/"));
            }

            using var secondPage = await client.GetAsync("/alice/outbox?page=2");
            using var pageJson = JsonDocument.Parse(await secondPage.Content.ReadAsStringAsync());
            Assert.Equal("OrderedCollectionPage", pageJson.RootElement.GetProperty("type").GetString());
            Assert.Equal(2, pageJson.RootElement.GetProperty("orderedItems").GetArrayLength());
            using var noteResponse = await client.GetAsync($"/alice/github/{note.Id}");
            Assert.Equal(HttpStatusCode.OK, noteResponse.StatusCode);
            using var noteJson = JsonDocument.Parse(await noteResponse.Content.ReadAsStringAsync());
            Assert.Equal("Note", noteJson.RootElement.GetProperty("type").GetString());
            using var activityResponse = await client.GetAsync($"/alice/github/{note.Id}/activity");
            Assert.Equal(HttpStatusCode.OK, activityResponse.StatusCode);
            using var activityJson = JsonDocument.Parse(await activityResponse.Content.ReadAsStringAsync());
            Assert.Equal("Create", activityJson.RootElement.GetProperty("type").GetString());
            using var feedResponse = await client.GetAsync($"/alice/feed/{feedNote.Id}");
            Assert.Equal(HttpStatusCode.OK, feedResponse.StatusCode);
            using var feedJson = JsonDocument.Parse(await feedResponse.Content.ReadAsStringAsync());
            Assert.EndsWith($"/feed/{feedNote.Id}", feedJson.RootElement.GetProperty("id").GetString());
            using var feedActivityResponse = await client.GetAsync($"/alice/feed/{feedNote.Id}/activity");
            Assert.Equal(HttpStatusCode.OK, feedActivityResponse.StatusCode);
            using var wrongSourceResponse = await client.GetAsync($"/alice/github/{feedNote.Id}");
            Assert.Equal(HttpStatusCode.NotFound, wrongSourceResponse.StatusCode);
            using var missing = await client.GetAsync("/alice/github/missing");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            using var badPage = await client.GetAsync("/alice/outbox?page=0");
            Assert.Equal(HttpStatusCode.BadRequest, badPage.StatusCode);
            client.DefaultRequestHeaders.Accept.Clear();
            using var browserResponse = await client.GetAsync($"/alice/github/{note.Id}");
            Assert.Equal(HttpStatusCode.Redirect, browserResponse.StatusCode);
            Assert.Equal("https://github.com/alice/repo", browserResponse.Headers.Location?.AbsoluteUri);
            using var feedBrowserResponse = await client.GetAsync($"/alice/feed/{feedNote.Id}");
            Assert.Equal(HttpStatusCode.Redirect, feedBrowserResponse.StatusCode);
            Assert.Equal("https://example.com/post", feedBrowserResponse.Headers.Location?.AbsoluteUri);
        }
        finally
        {
            if (server is { HasExited: false })
            {
                server.Kill();
                await server.WaitForExitAsync();
            }
            server?.Dispose();
            if (db != null)
                DeleteDatabase(db);
            System.Data.SQLite.SQLiteConnection.ClearAllPools();
            File.Delete(domain.DbPath);
        }
    }

    private static UserScopedDb CreateDatabase() =>
        new("githubtest-" + Guid.NewGuid().ToString("N"), "alice");

    private static void DeleteDatabase(UserScopedDb db)
    {
        System.Data.SQLite.SQLiteConnection.ClearAllPools();
        File.Delete(db.DbPath);
    }

    private static async Task<long> CountAsync(UserScopedDb db, string table)
    {
        using var connection = db.GetConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table}";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static GitHubActivityService Service(string feed, IGitHubActivitySender? sender = null) =>
        new(new FeedClientFactory(feed),
            sender ?? new SignedGitHubActivitySender(NullLogger<SignedGitHubActivitySender>.Instance),
            NullLogger<GitHubActivityService>.Instance);

    private static string Feed(params string[] entries) =>
        $"<feed xmlns=\"http://www.w3.org/2005/Atom\">{string.Concat(entries)}</feed>";

    private static string GitHubEntry(string id, DateTimeOffset published, string html) =>
        $"""<entry><id>tag:github.com,2008:{id}</id><author><name>alice</name></author><title>alice pushed repo</title><published>{published:O}</published><link rel="alternate" href="https://github.com/org/repo/compare/old...new"/><content type="html">{WebUtility.HtmlEncode(html)}</content></entry>""";

    private static string Entry(string id, string author, DateTimeOffset published, string title) =>
        $"<entry><id>{id}</id><author><name>{author}</name></author><title>{title}</title>" +
        $"<published>{published.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC</published>" +
        $"<link rel=\"alternate\" href=\"https://github.com/alice/repo\" /></entry>";

    private sealed class FeedClientFactory(string feed) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new FeedHandler(feed));
    }

    private sealed class FeedHandler(string feed) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(feed, Encoding.UTF8, "application/atom+xml") });
    }

    private sealed class RedirectClientFactory(RedirectHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RedirectHandler(string location) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri(location);
            return Task.FromResult(response);
        }
    }

    private sealed class RecordingSender : IGitHubActivitySender
    {
        public List<string> Activities { get; } = [];

        public Task SendAsync(string privateKey, string actorId, Uri inbox, string activity, CancellationToken cancellationToken)
        {
            Activities.Add(activity);
            return Task.CompletedTask;
        }
    }
}
