// ...existing code...


namespace FediProfile.Services;

using System.Data.SQLite;
using System.Text.Json;
using System.Text.RegularExpressions;
using FediProfile.Models;
using Microsoft.Extensions.Configuration;

/// <summary>
/// DomainScopedDb provides scoped database access for domain-level operations.
/// It handles multi-tenant support with one database per domain (e.g., localhost.db, example.com.db).
/// 
/// This database contains:
/// - Users table: All user accounts (userSlug, displayName) for this domain
/// - Settings table: Instance-level configuration (not per-user)
/// 
/// Scope: One instance per HTTP request, automatically selecting the domain database.
/// </summary>
public class DomainScopedDb : LocalDbService
{
    private readonly string _domain;
    private readonly string _defaultInstanceName = "FediProfile";

    /// <summary>
    /// Constructor that accepts a domain name.
    /// Used for manual instantiation with a specific domain.
    /// </summary>
    public DomainScopedDb(string domain, bool autoCreate = true) 
        : base(LocalDbService.GetDbPath($"{domain}.db"), null, autoCreate)
    {
        _domain = domain;
        if (autoCreate) EnsureCreated();
    }

    /// <summary>
    /// Constructor that automatically determines the domain from the HTTP context.
    /// Extracts the domain from the request host and creates/uses the domain-specific database.
    /// Falls back to localhost if no HTTP context is available.
    /// 
    /// Scope: Injected as scoped in DI, one instance per HTTP request.
    /// </summary>
    public DomainScopedDb(IHttpContextAccessor httpContextAccessor, IConfiguration? configuration = null)
        : base(BuildDbPath(httpContextAccessor))
    {
        _domain = ExtractDomain(httpContextAccessor);
        var configuredInstanceName = configuration?["DefaultInstanceName"] ?? configuration?["InstanceName"];
        if (!string.IsNullOrWhiteSpace(configuredInstanceName))
            _defaultInstanceName = configuredInstanceName.Trim();
        var configuredBio = configuration?["DefaultInstanceBio"];
        if (!string.IsNullOrWhiteSpace(configuredBio))
            DefaultInstanceBio = configuredBio;
        EnsureCreated();
    }

    /// <summary>
    /// Extracts the domain from the HTTP context.
    /// Normalizes domain name and strips port.
    /// </summary>
    private static string ExtractDomain(IHttpContextAccessor httpContextAccessor)
    {
        var domain = httpContextAccessor.HttpContext?.Request?.Host.Host ?? "localhost";
        // Strip port if present (host should already be without port, but handle edge cases)
        domain = domain.Split(':')[0].Trim().ToLowerInvariant();
        return domain;
    }

    /// <summary>
    /// Builds the database path for the domain.
    /// Format: {domain}.db (e.g., localhost.db, example.com.db)
    /// </summary>
    private static string BuildDbPath(IHttpContextAccessor httpContextAccessor)
    {
        var domain = ExtractDomain(httpContextAccessor);
        var dbDataEnv = Environment.GetEnvironmentVariable("DB_DATA");
        var dbFileName = $"{domain}.db";

        if (!string.IsNullOrEmpty(dbDataEnv))
        {
            return Path.Combine(dbDataEnv, dbFileName);
        }

        return LocalDbService.GetDbPath(dbFileName);
    }

    /// <summary>
    /// Gets the domain associated with this database.
    /// </summary>
    public string GetDomain() => _domain;

    /// <summary>
    /// Overrides base initialization to create only domain-level tables.
    /// Domain database contains: Users with OAuth credentials, Settings
    /// Reads schema from domain.sql external file; falls back to inline SQL if file not found.
    /// </summary>
    protected override void InitializeTables(SQLiteConnection connection)
    {
        var sqlFilePath = FindSqlFile("domain.sql");
        if (sqlFilePath != null && File.Exists(sqlFilePath))
        {
            var sql = File.ReadAllText(sqlFilePath);
            // Split on semicolons to execute individual statements, skipping comments-only blocks
            foreach (var statement in SplitSqlStatements(sql))
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = statement;
                cmd.ExecuteNonQuery();
            }
            return;
        }

        // Fallback: inline SQL if domain.sql not found
        using var command = connection.CreateCommand();

        // Create Users table: Domain-level user accounts with Mastodon OAuth info
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS Users (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Slug TEXT NOT NULL UNIQUE COLLATE NOCASE,
                DisplayName TEXT,
                MastodonUser TEXT NOT NULL,
                MastodonServer TEXT NOT NULL,
                IsAdmin INTEGER NOT NULL DEFAULT 0,
                CreatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                UpdatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                DeletedUtc TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_users_slug ON Users(Slug);
        ";
        command.ExecuteNonQuery();

        // Create Settings table: Domain-level configuration (admin credentials, etc.)
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS Settings (
                Id INTEGER PRIMARY KEY,
                ActorUsername TEXT NOT NULL DEFAULT 'profile',
                ActorBio TEXT,
                ActorAvatarUrl TEXT,
                InstanceName TEXT,
                LandingMarkdown TEXT,
                UiTheme TEXT NOT NULL DEFAULT 'theme-default.css',  -- see Themes.DefaultFile
                AdminMastodonUser TEXT,
                AdminMastodonDomain TEXT,
                JoinMastodonUrl TEXT DEFAULT 'https://joinmastodon.org',
                DefaultMastodonServer TEXT,
                DefaultMastodonLabel TEXT,
                NavbarLinks TEXT,
                InstanceLogoUrl TEXT,
                HideFollowersTab INTEGER NOT NULL DEFAULT 0,
                HideRecentPostsTab INTEGER NOT NULL DEFAULT 0,
                HideSettingsTab INTEGER NOT NULL DEFAULT 0,
                AllowedUiThemes TEXT,
                CreatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                UpdatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
            );
            INSERT OR IGNORE INTO Settings (Id, ActorUsername, UiTheme, JoinMastodonUrl)
            VALUES (1, 'profile', 'theme-default.css', 'https://joinmastodon.org');
        ";
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Finds a SQL file relative to the application root.
    /// </summary>
    private static string? FindSqlFile(string fileName)
    {
        // Check relative to current directory
        var path = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(path)) return path;

        // Check in current working directory
        path = Path.Combine(Directory.GetCurrentDirectory(), fileName);
        if (File.Exists(path)) return path;

        return null;
    }

    /// <summary>
    /// Splits a SQL script into individual statements, filtering out empty/comment-only blocks.
    /// </summary>
    private static IEnumerable<string> SplitSqlStatements(string sql)
    {
        var statements = sql.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var stmt in statements)
        {
            var trimmed = stmt.Trim();
            // Skip empty or comment-only statements
            var lines = trimmed.Split('\n').Where(l => !l.TrimStart().StartsWith("--") && !string.IsNullOrWhiteSpace(l));
            if (lines.Any())
            {
                yield return trimmed;
            }
        }
    }

    // ===== MIGRATIONS =====

    protected override void ApplyPendingMigrations()
    {
        using (var connection = GetConnection())
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS ProfileTags (
                    UserSlug TEXT NOT NULL COLLATE NOCASE,
                    Tag TEXT NOT NULL,
                    DisplayName TEXT,
                    AvatarUrl TEXT,
                    PRIMARY KEY (UserSlug, Tag)
                );
                CREATE INDEX IF NOT EXISTS IX_ProfileTags_Tag ON ProfileTags(Tag, UserSlug);
                CREATE TRIGGER IF NOT EXISTS ProfileTags_UserDeleted
                AFTER DELETE ON Users
                BEGIN
                    DELETE FROM ProfileTags WHERE UserSlug = OLD.Slug;
                END;
                CREATE TRIGGER IF NOT EXISTS ProfileTags_UserSoftDeleted
                AFTER UPDATE OF DeletedUtc ON Users WHEN NEW.DeletedUtc IS NOT NULL
                BEGIN
                    DELETE FROM ProfileTags WHERE UserSlug = NEW.Slug;
                END;
                """;
            command.ExecuteNonQuery();
        }
        try
        {
            using var connection = GetConnection();
            connection.Open();
            if (!GetTableColumns(connection, "ProfileTags").Contains("DisplayName"))
            {
                using var command = connection.CreateCommand();
                command.CommandText = "ALTER TABLE ProfileTags ADD COLUMN DisplayName TEXT;";
                command.ExecuteNonQuery();
            }
            if (!GetTableColumns(connection, "ProfileTags").Contains("AvatarUrl"))
            {
                using var command = connection.CreateCommand();
                command.CommandText = "ALTER TABLE ProfileTags ADD COLUMN AvatarUrl TEXT;";
                command.ExecuteNonQuery();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Warning] Error migrating profile tag display names: {ex.Message}");
        }

        try
        {
            using var connection = GetConnection();
            connection.Open();

            using (var ensureSettingsTable = connection.CreateCommand())
            {
                ensureSettingsTable.CommandText = @"
                    CREATE TABLE IF NOT EXISTS Settings (
                        Id INTEGER PRIMARY KEY,
                        ActorUsername TEXT NOT NULL DEFAULT 'profile',
                        ActorBio TEXT,
                        ActorAvatarUrl TEXT,
                        InstanceName TEXT,
                        LandingMarkdown TEXT,
                        UiTheme TEXT NOT NULL DEFAULT 'theme-default.css',
                        AdminMastodonUser TEXT,
                        AdminMastodonDomain TEXT,
                        NavbarLinks TEXT,
                        InstanceLogoUrl TEXT,
                        CreatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                        UpdatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                    );
                    INSERT OR IGNORE INTO Settings (Id, ActorUsername, UiTheme)
                    VALUES (1, 'profile', 'theme-default.css');
                ";
                ensureSettingsTable.ExecuteNonQuery();
            }

            var settingsColumns = GetTableColumns(connection, "Settings");
            var usersColumns = GetTableColumns(connection, "Users");

            if (!settingsColumns.Contains("JoinMastodonUrl"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Settings ADD COLUMN JoinMastodonUrl TEXT DEFAULT 'https://joinmastodon.org';";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!settingsColumns.Contains("DefaultMastodonServer"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Settings ADD COLUMN DefaultMastodonServer TEXT;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!settingsColumns.Contains("DefaultMastodonLabel"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Settings ADD COLUMN DefaultMastodonLabel TEXT;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!settingsColumns.Contains("NavbarLinks"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Settings ADD COLUMN NavbarLinks TEXT;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!settingsColumns.Contains("AdminMastodonUser"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Settings ADD COLUMN AdminMastodonUser TEXT;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!settingsColumns.Contains("InstanceName"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Settings ADD COLUMN InstanceName TEXT;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!settingsColumns.Contains("InstanceLogoUrl"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Settings ADD COLUMN InstanceLogoUrl TEXT;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!settingsColumns.Contains("HideFollowersTab"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Settings ADD COLUMN HideFollowersTab INTEGER NOT NULL DEFAULT 0;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!settingsColumns.Contains("HideRecentPostsTab"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Settings ADD COLUMN HideRecentPostsTab INTEGER NOT NULL DEFAULT 0;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!settingsColumns.Contains("HideSettingsTab"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Settings ADD COLUMN HideSettingsTab INTEGER NOT NULL DEFAULT 0;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!settingsColumns.Contains("LandingMarkdown"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Settings ADD COLUMN LandingMarkdown TEXT;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!settingsColumns.Contains("AllowedUiThemes"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Settings ADD COLUMN AllowedUiThemes TEXT;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!settingsColumns.Contains("AdminMastodonDomain"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Settings ADD COLUMN AdminMastodonDomain TEXT;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!usersColumns.Contains("IsAdmin"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Users ADD COLUMN IsAdmin INTEGER NOT NULL DEFAULT 0;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            EnsureAtLeastOneAdmin(connection);

            // Ensure the Following index table exists
            EnsureFollowingTable();

            using (var ensureVerifiedUris = connection.CreateCommand())
            {
                ensureVerifiedUris.CommandText = @"
                    CREATE TABLE IF NOT EXISTS VerifiedUris (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        UserSlug TEXT NOT NULL COLLATE NOCASE,
                        Uri TEXT NOT NULL,
                        VerifiedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                        UNIQUE (UserSlug, Uri)
                    );
                    CREATE INDEX IF NOT EXISTS IX_VerifiedUris_UserSlug ON VerifiedUris(UserSlug);
                ";
                ensureVerifiedUris.ExecuteNonQuery();
            }

            // Ensure Jobs and JobLogs tables exist
            EnsureJobsTables();

            connection.Close();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Warning] Error applying domain migrations: {ex.Message}");
        }
    }

    // ===== USER MANAGEMENT METHODS =====

    /// <summary>
    /// Creates or gets an existing user by slug.
    /// </summary>
    public async Task<(int Id, string Slug)> CreateOrGetUserAsync(string slug, string? displayName = null, string? mastodonUser = null, string? mastodonServer = null)
    {
        // Validate slug is not reserved
        if (LocalDbService.IsReservedUserSlug(slug))
        {
            throw new ArgumentException($"User slug '{slug}' is reserved and cannot be used.", nameof(slug));
        }

        using var connection = GetConnection();
        await connection.OpenAsync();

        // Check if user exists by slug
        using var selectCommand = connection.CreateCommand();
        selectCommand.CommandText = "SELECT Id FROM Users WHERE Slug = @Slug";
        selectCommand.Parameters.AddWithValue("@Slug", slug);
        
        var existingId = await selectCommand.ExecuteScalarAsync();
        if (existingId != null)
        {
            return ((int)(long)existingId, slug);
        }

        // Check for duplicate Mastodon registration (same mastodonUser+mastodonServer with different slug)
        if (!string.IsNullOrWhiteSpace(mastodonUser) && !string.IsNullOrWhiteSpace(mastodonServer))
        {
            using var dupCheckCommand = connection.CreateCommand();
            dupCheckCommand.CommandText = @"
                SELECT Slug FROM Users 
                WHERE MastodonUser = @MastodonUser AND MastodonServer = @MastodonServer AND DeletedUtc IS NULL
            ";
            dupCheckCommand.Parameters.AddWithValue("@MastodonUser", mastodonUser);
            dupCheckCommand.Parameters.AddWithValue("@MastodonServer", mastodonServer);
            
            var existingSlug = await dupCheckCommand.ExecuteScalarAsync();
            if (existingSlug != null)
            {
                throw new ArgumentException($"Mastodon account {mastodonUser}@{mastodonServer} is already registered as '{existingSlug}'.", nameof(mastodonUser));
            }
        }

        // Create new user
        using var insertCommand = connection.CreateCommand();
        insertCommand.CommandText = @"
            INSERT INTO Users (Slug, DisplayName, MastodonUser, MastodonServer, CreatedUtc, UpdatedUtc)
            VALUES (@Slug, @DisplayName, @MastodonUser, @MastodonServer, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP);
            SELECT last_insert_rowid();
        ";
        insertCommand.Parameters.AddWithValue("@Slug", slug);
        insertCommand.Parameters.AddWithValue("@DisplayName", (object?)displayName ?? DBNull.Value);
        insertCommand.Parameters.AddWithValue("@MastodonUser", (object?)mastodonUser ?? DBNull.Value);
        insertCommand.Parameters.AddWithValue("@MastodonServer", (object?)mastodonServer ?? DBNull.Value);

        var newId = await insertCommand.ExecuteScalarAsync();
        return ((int)(long)newId!, slug);
    }

    /// <summary>
    /// Gets all active users.
    /// </summary>
    public async Task<List<(int Id, string Slug, string? DisplayName, string CreatedUtc)>> GetAllUsersAsync()
    {
        var users = new List<(int, string, string?, string)>();

        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT Id, Slug, DisplayName, CreatedUtc
            FROM Users
            WHERE DeletedUtc IS NULL
            ORDER BY CreatedUtc DESC
        ";

        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var id = reader.GetInt32(0);
            var slug = reader.GetString(1);
            var displayName = reader.IsDBNull(2) ? null : reader.GetString(2);
            var createdUtc = reader.GetString(3);
            users.Add((id, slug, displayName, createdUtc));
        }

        return users;
    }

    /// <summary>Gets active users with domain-indexed following and verified URI counts.</summary>
    /// <returns>The active users and their domain-level statistics.</returns>
    public async Task<List<(int Id, string Slug, string? DisplayName, string CreatedUtc, string UpdatedUtc, bool IsAdmin, long FollowingCount, long VerifiedUriCount)>> GetAllUsersWithAdminAsync()
    {
        var users = new List<(int, string, string?, string, string, bool, long, long)>();

        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT u.Id, u.Slug, u.DisplayName, u.CreatedUtc, u.UpdatedUtc, u.IsAdmin,
                   (SELECT COUNT(*) FROM Following f WHERE f.UserSlug = u.Slug),
                   (SELECT COUNT(*) FROM VerifiedUris v WHERE v.UserSlug = u.Slug)
            FROM Users u
            WHERE u.DeletedUtc IS NULL
            ORDER BY u.CreatedUtc DESC
        ";

        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var id = reader.GetInt32(0);
            var slug = reader.GetString(1);
            var displayName = reader.IsDBNull(2) ? null : reader.GetString(2);
            var createdUtc = reader.GetString(3);
            var updatedUtc = reader.GetString(4);
            var isAdmin = !reader.IsDBNull(5) && reader.GetInt64(5) == 1;
            users.Add((id, slug, displayName, createdUtc, updatedUtc, isAdmin, reader.GetInt64(6), reader.GetInt64(7)));
        }

        return users;
    }

    /// <summary>
    /// Gets a user by slug.
    /// </summary>
    public async Task<(int Id, string Slug, string? DisplayName, string? MastodonUser, string? MastodonServer)?> GetUserBySlugAsync(string slug)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT Id, Slug, DisplayName, MastodonUser, MastodonServer
            FROM Users
            WHERE Slug = @Slug AND DeletedUtc IS NULL
        ";
        command.Parameters.AddWithValue("@Slug", slug);

        using var reader = await command.ExecuteReaderAsync();
        if (await reader.ReadAsync())
        {
            return (
                reader.GetInt32(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)
            );
        }

        return null;
    }

    /// <summary>Finds active profiles matching one normalized public tag.</summary>
    /// <param name="tag">One hashtag, with or without a leading hash.</param>
    /// <param name="offset">Number of matches to skip.</param>
    /// <param name="limit">Maximum number of matches to return.</param>
    /// <returns>Matching profile slugs, public display names, and avatar URLs, ordered for pagination.</returns>
    public async Task<List<(string Slug, string DisplayName, string? AvatarUrl)>> GetProfilesByTagAsync(string tag, int offset, int limit)
    {
        var parsedTags = ProfileTags.Parse(tag);
        if (parsedTags.Count != 1)
            throw new ArgumentException("Search for exactly one tag.", nameof(tag));
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset));
        if (limit is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(limit));

        using var connection = GetConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT u.Slug,
                   COALESCE(NULLIF(TRIM(pt.DisplayName), ''), NULLIF(TRIM(u.DisplayName), ''), '@' || u.Slug),
                   NULLIF(TRIM(pt.AvatarUrl), '')
            FROM ProfileTags pt
            JOIN Users u ON u.Slug = pt.UserSlug COLLATE NOCASE
            WHERE pt.Tag = @Tag AND u.DeletedUtc IS NULL
            ORDER BY LOWER(COALESCE(NULLIF(TRIM(pt.DisplayName), ''), NULLIF(TRIM(u.DisplayName), ''), u.Slug)),
                     u.Slug COLLATE NOCASE
            LIMIT @Limit OFFSET @Offset;
            """;
        command.Parameters.AddWithValue("@Tag", parsedTags[0]);
        command.Parameters.AddWithValue("@Limit", limit);
        command.Parameters.AddWithValue("@Offset", offset);
        using var reader = await command.ExecuteReaderAsync();
        var profiles = new List<(string, string, string?)>();
        while (await reader.ReadAsync())
            profiles.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        return profiles;
    }

    public async Task<int> GetActiveUserCountAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(1) FROM Users WHERE DeletedUtc IS NULL";

        var count = await command.ExecuteScalarAsync();
        return count == null ? 0 : Convert.ToInt32(count);
    }

    public async Task<bool> HasAnyUsersAsync()
    {
        return await GetActiveUserCountAsync() > 0;
    }

    public async Task<(int Id, string Slug, string? DisplayName, string? MastodonUser, string? MastodonServer)?> GetFirstActiveUserAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT Id, Slug, DisplayName, MastodonUser, MastodonServer
            FROM Users
            WHERE DeletedUtc IS NULL
            ORDER BY CreatedUtc ASC, Id ASC
            LIMIT 1
        ";

        using var reader = await command.ExecuteReaderAsync();
        if (await reader.ReadAsync())
        {
            return (
                reader.GetInt32(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)
            );
        }

        return null;
    }

    private async Task EnsureSettingsRowAsync(SQLiteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT OR IGNORE INTO Settings (Id, ActorUsername, UiTheme, CreatedUtc, UpdatedUtc)
            VALUES (1, 'profile', 'theme-default.css', CURRENT_TIMESTAMP, CURRENT_TIMESTAMP)
        ";
        await command.ExecuteNonQueryAsync();
    }

    public async Task<string?> GetStoredInstanceNameAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT InstanceName FROM Settings WHERE Id = 1";

        var result = await command.ExecuteScalarAsync();
        if (result == null || result == DBNull.Value)
            return null;

        var instanceName = Convert.ToString(result)?.Trim();
        return string.IsNullOrWhiteSpace(instanceName) ? null : instanceName;
    }

    public async Task<string> GetInstanceNameAsync()
    {
        var instanceName = await GetStoredInstanceNameAsync();
        return string.IsNullOrWhiteSpace(instanceName) ? _defaultInstanceName : instanceName;
    }

    public async Task SetInstanceNameAsync(string? instanceName)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Settings
            SET InstanceName = @InstanceName,
                UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Id = 1
        ";
        command.Parameters.AddWithValue(
            "@InstanceName",
            string.IsNullOrWhiteSpace(instanceName) ? DBNull.Value : instanceName.Trim());

        await command.ExecuteNonQueryAsync();
    }

    public async Task<string?> GetStoredInstanceLogoUrlAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT InstanceLogoUrl FROM Settings WHERE Id = 1";

        var result = await command.ExecuteScalarAsync();
        if (result == null || result == DBNull.Value)
            return null;

        var logoUrl = Convert.ToString(result)?.Trim();
        return string.IsNullOrWhiteSpace(logoUrl) ? null : logoUrl;
    }

    public async Task SetInstanceLogoUrlAsync(string? logoUrl)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Settings
            SET InstanceLogoUrl = @InstanceLogoUrl,
                UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Id = 1
        ";
        command.Parameters.AddWithValue(
            "@InstanceLogoUrl",
            string.IsNullOrWhiteSpace(logoUrl) ? DBNull.Value : logoUrl.Trim());

        await command.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<string>> GetAllowedUiThemesAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT AllowedUiThemes FROM Settings WHERE Id = 1";

        var result = await command.ExecuteScalarAsync();
        if (result == null || result == DBNull.Value)
            return Array.Empty<string>();

        var configuredValue = Convert.ToString(result)?.Trim();
        return string.IsNullOrWhiteSpace(configuredValue)
            ? Array.Empty<string>()
            : configuredValue
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();
    }

    public async Task SetAllowedUiThemesAsync(IEnumerable<string>? allowedThemes)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        var normalizedThemes = Themes.GetAllowedThemeFiles(allowedThemes);
        var serializedThemes = string.Join(",", normalizedThemes);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Settings
            SET AllowedUiThemes = @AllowedUiThemes,
                UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Id = 1
        ";
        command.Parameters.AddWithValue("@AllowedUiThemes", string.IsNullOrWhiteSpace(serializedThemes) ? DBNull.Value : serializedThemes);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<bool> GetHideFollowersTabAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT HideFollowersTab FROM Settings WHERE Id = 1";
        var result = await command.ExecuteScalarAsync();
        return Convert.ToInt32(result ?? 0) == 1;
    }

    public async Task<bool> GetHideRecentPostsTabAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT HideRecentPostsTab FROM Settings WHERE Id = 1";
        var result = await command.ExecuteScalarAsync();
        return Convert.ToInt32(result ?? 0) == 1;
    }

    public async Task<bool> GetHideSettingsTabAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT HideSettingsTab FROM Settings WHERE Id = 1";
        var result = await command.ExecuteScalarAsync();
        return Convert.ToInt32(result ?? 0) == 1;
    }

    public async Task SetHideFollowersTabAsync(bool hide)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Settings
            SET HideFollowersTab = @HideFollowersTab,
                UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Id = 1
        ";
        command.Parameters.AddWithValue("@HideFollowersTab", hide ? 1 : 0);
        await command.ExecuteNonQueryAsync();
    }

    public async Task SetHideRecentPostsTabAsync(bool hide)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Settings
            SET HideRecentPostsTab = @HideRecentPostsTab,
                UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Id = 1
        ";
        command.Parameters.AddWithValue("@HideRecentPostsTab", hide ? 1 : 0);
        await command.ExecuteNonQueryAsync();
    }

    public async Task SetHideSettingsTabAsync(bool hide)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Settings
            SET HideSettingsTab = @HideSettingsTab,
                UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Id = 1
        ";
        command.Parameters.AddWithValue("@HideSettingsTab", hide ? 1 : 0);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<string?> GetLandingMarkdownAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT LandingMarkdown FROM Settings WHERE Id = 1";

        var result = await command.ExecuteScalarAsync();
        if (result == null || result == DBNull.Value)
            return null;

        var markdown = Convert.ToString(result);
        return string.IsNullOrWhiteSpace(markdown) ? null : markdown;
    }

    public async Task<string?> GetStoredNavbarLinksAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT NavbarLinks FROM Settings WHERE Id = 1";

        var result = await command.ExecuteScalarAsync();
        if (result == null || result == DBNull.Value)
            return null;

        var navbarLinks = Convert.ToString(result)?.Trim();
        return string.IsNullOrWhiteSpace(navbarLinks) ? null : navbarLinks;
    }

    public async Task<string> GetNavbarLinksAsync()
    {
        var navbarLinks = await GetStoredNavbarLinksAsync();
        return string.IsNullOrWhiteSpace(navbarLinks) ? string.Empty : navbarLinks;
    }

    public async Task SetNavbarLinksAsync(string? navbarLinks)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Settings
            SET NavbarLinks = @NavbarLinks,
                UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Id = 1
        ";
        command.Parameters.AddWithValue(
            "@NavbarLinks",
            string.IsNullOrWhiteSpace(navbarLinks) ? DBNull.Value : navbarLinks.Trim());

        await command.ExecuteNonQueryAsync();
    }

    public async Task<string?> GetStoredJoinMastodonUrlAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT JoinMastodonUrl FROM Settings WHERE Id = 1";

        var result = await command.ExecuteScalarAsync();
        if (result == null || result == DBNull.Value)
            return null;

        var url = Convert.ToString(result)?.Trim();
        return string.IsNullOrWhiteSpace(url) ? null : url;
    }

    public async Task<string> GetJoinMastodonUrlAsync()
    {
        var url = await GetStoredJoinMastodonUrlAsync();
        return string.IsNullOrWhiteSpace(url) ? "https://joinmastodon.org" : url;
    }

    public async Task SetJoinMastodonUrlAsync(string? url)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Settings
            SET JoinMastodonUrl = @JoinMastodonUrl,
                UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Id = 1
        ";
        command.Parameters.AddWithValue(
            "@JoinMastodonUrl",
            string.IsNullOrWhiteSpace(url) ? "https://joinmastodon.org" : url.Trim());

        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Gets the featured/default Mastodon (or compatible) server for this instance's login page,
    /// shown as a prominent "sign in" button. Returns null when not configured.
    /// </summary>
    public async Task<string?> GetDefaultMastodonServerAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DefaultMastodonServer FROM Settings WHERE Id = 1";

        var result = await command.ExecuteScalarAsync();
        if (result == null || result == DBNull.Value)
            return null;

        var server = Convert.ToString(result)?.Trim();
        return string.IsNullOrWhiteSpace(server) ? null : server;
    }

    /// <summary>
    /// Gets the display label for the featured/default Mastodon server button. Falls back to
    /// the server domain when no explicit label was configured.
    /// </summary>
    public async Task<string?> GetDefaultMastodonLabelAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DefaultMastodonLabel FROM Settings WHERE Id = 1";

        var result = await command.ExecuteScalarAsync();
        if (result == null || result == DBNull.Value)
            return null;

        var label = Convert.ToString(result)?.Trim();
        return string.IsNullOrWhiteSpace(label) ? null : label;
    }

    /// <summary>
    /// Configures the featured/default Mastodon server shown on the login page.
    /// Pass null/empty values to remove the featured button.
    /// </summary>
    public async Task SetDefaultMastodonServerAsync(string? server, string? label)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        var sanitizedServer = string.IsNullOrWhiteSpace(server) ? null : server.Trim();
        if (sanitizedServer != null)
        {
            if (sanitizedServer.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                sanitizedServer = sanitizedServer.Substring("https://".Length);
            else if (sanitizedServer.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                sanitizedServer = sanitizedServer.Substring("http://".Length);
            sanitizedServer = sanitizedServer.TrimEnd('/');
        }

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Settings
            SET DefaultMastodonServer = @DefaultMastodonServer,
                DefaultMastodonLabel = @DefaultMastodonLabel,
                UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Id = 1
        ";
        command.Parameters.AddWithValue(
            "@DefaultMastodonServer",
            sanitizedServer == null ? DBNull.Value : sanitizedServer);
        command.Parameters.AddWithValue(
            "@DefaultMastodonLabel",
            string.IsNullOrWhiteSpace(label) ? DBNull.Value : label.Trim());

        await command.ExecuteNonQueryAsync();
    }

    public async Task SetLandingMarkdownAsync(string? markdown)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        await EnsureSettingsRowAsync(connection);

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Settings
            SET LandingMarkdown = @LandingMarkdown,
                UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Id = 1
        ";
        command.Parameters.AddWithValue(
            "@LandingMarkdown",
            string.IsNullOrWhiteSpace(markdown) ? DBNull.Value : markdown.Trim());

        await command.ExecuteNonQueryAsync();
    }

    public async Task<int?> GetRootUserIdAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT Id
            FROM Users
            WHERE IsAdmin = 1 AND DeletedUtc IS NULL
            ORDER BY CreatedUtc ASC, Id ASC
            LIMIT 1
        ";

        var result = await command.ExecuteScalarAsync();
        if (result == null || result == DBNull.Value)
            return null;

        return Convert.ToInt32(result);
    }

    public async Task<bool> TrySetRootUserIdAsync(int userId)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var countAdminsCommand = connection.CreateCommand();
        countAdminsCommand.CommandText = "SELECT COUNT(1) FROM Users WHERE IsAdmin = 1 AND DeletedUtc IS NULL";
        var adminCount = Convert.ToInt32(await countAdminsCommand.ExecuteScalarAsync() ?? 0);

        if (adminCount > 0)
        {
            using var alreadyAdminCommand = connection.CreateCommand();
            alreadyAdminCommand.CommandText = @"
                SELECT COUNT(1)
                FROM Users
                WHERE Id = @UserId AND IsAdmin = 1 AND DeletedUtc IS NULL
            ";
            alreadyAdminCommand.Parameters.AddWithValue("@UserId", userId);
            var isAlreadyAdmin = Convert.ToInt32(await alreadyAdminCommand.ExecuteScalarAsync() ?? 0) > 0;
            return isAlreadyAdmin;
        }

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Users
            SET IsAdmin = 1,
                UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Id = @UserId AND DeletedUtc IS NULL
        ";
        command.Parameters.AddWithValue("@UserId", userId);

        var affected = await command.ExecuteNonQueryAsync();
        return affected > 0;
    }

    public async Task SetRootUserIdAsync(int userId)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Users
            SET IsAdmin = 1,
                UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Id = @UserId AND DeletedUtc IS NULL
        ";
        command.Parameters.AddWithValue("@UserId", userId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<(int Id, string Slug, string? DisplayName, string? MastodonUser, string? MastodonServer)?> GetRootUserAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT Id, Slug, DisplayName, MastodonUser, MastodonServer
            FROM Users
            WHERE IsAdmin = 1 AND DeletedUtc IS NULL
            ORDER BY CreatedUtc ASC, Id ASC
            LIMIT 1
        ";

        using var reader = await command.ExecuteReaderAsync();
        if (await reader.ReadAsync())
        {
            return (
                reader.GetInt32(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)
            );
        }

        return null;
    }

    public async Task<bool> IsRootUserAsync(int userId)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT COUNT(1)
            FROM Users
            WHERE Id = @UserId AND IsAdmin = 1 AND DeletedUtc IS NULL
        ";
        command.Parameters.AddWithValue("@UserId", userId);

        return Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
    }

    public async Task<int> GetAdminUserCountAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(1) FROM Users WHERE IsAdmin = 1 AND DeletedUtc IS NULL";
        return Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
    }

    public async Task<(bool Success, string? Error)> SetUserAdminAsync(int targetUserId, bool makeAdmin, int actingUserId)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var existsCommand = connection.CreateCommand();
        existsCommand.CommandText = @"
            SELECT COUNT(1)
            FROM Users
            WHERE Id = @UserId AND DeletedUtc IS NULL
        ";
        existsCommand.Parameters.AddWithValue("@UserId", targetUserId);
        if (Convert.ToInt32(await existsCommand.ExecuteScalarAsync() ?? 0) == 0)
            return (false, "User not found.");

        if (makeAdmin)
        {
            using var makeCommand = connection.CreateCommand();
            makeCommand.CommandText = @"
                UPDATE Users
                SET IsAdmin = 1,
                    UpdatedUtc = CURRENT_TIMESTAMP
                WHERE Id = @UserId AND DeletedUtc IS NULL
            ";
            makeCommand.Parameters.AddWithValue("@UserId", targetUserId);
            await makeCommand.ExecuteNonQueryAsync();
            return (true, null);
        }

        if (targetUserId == actingUserId)
            return (false, "You cannot remove your own admin access.");

        using var isAdminCommand = connection.CreateCommand();
        isAdminCommand.CommandText = @"
            SELECT COUNT(1)
            FROM Users
            WHERE Id = @UserId AND IsAdmin = 1 AND DeletedUtc IS NULL
        ";
        isAdminCommand.Parameters.AddWithValue("@UserId", targetUserId);
        if (Convert.ToInt32(await isAdminCommand.ExecuteScalarAsync() ?? 0) == 0)
            return (true, null);

        var adminCount = await GetAdminUserCountAsync();
        if (adminCount <= 1)
            return (false, "At least one admin must remain.");

        using var removeCommand = connection.CreateCommand();
        removeCommand.CommandText = @"
            UPDATE Users
            SET IsAdmin = 0,
                UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Id = @UserId AND DeletedUtc IS NULL
        ";
        removeCommand.Parameters.AddWithValue("@UserId", targetUserId);
        await removeCommand.ExecuteNonQueryAsync();

        return (true, null);
    }

    public async Task<bool> CanAcceptRegistrationsAsync(bool singleUserInstance, bool registrationOpenConfigured)
    {
        if (!singleUserInstance)
            return registrationOpenConfigured;

        return !await HasAnyUsersAsync();
    }

    /// <summary>
    /// Gets a user by Mastodon credentials.
    /// </summary>
    public async Task<(int Id, string Slug, string? DisplayName, string? MastodonUser, string? MastodonServer)?> GetUserByMastodonAsync(string mastodonUser, string mastodonServer)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT Id, Slug, DisplayName, MastodonUser, MastodonServer
            FROM Users
            WHERE MastodonUser = @MastodonUser AND MastodonServer = @MastodonServer AND DeletedUtc IS NULL
        ";
        command.Parameters.AddWithValue("@MastodonUser", mastodonUser);
        command.Parameters.AddWithValue("@MastodonServer", mastodonServer);

        using var reader = await command.ExecuteReaderAsync();
        if (await reader.ReadAsync())
        {
            return (
                reader.GetInt32(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)
            );
        }

        return null;
    }

    /// <summary>
    /// Soft-deletes a user by slug.
    /// </summary>
    public async Task<bool> DeleteUserAsync(string slug)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE Users
            SET DeletedUtc = CURRENT_TIMESTAMP, UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Slug = @Slug AND DeletedUtc IS NULL
        ";
        command.Parameters.AddWithValue("@Slug", slug);

        var affected = await command.ExecuteNonQueryAsync();
        return affected > 0;
    }

    /// <summary>
    /// Hard-deletes a user by slug: removes the user row, their following entries,
    /// and deletes the user's database file from disk.
    /// </summary>
    public async Task<bool> HardDeleteUserAsync(string slug)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        // Delete following entries for this user
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM Following WHERE UserSlug = @Slug;";
            cmd.Parameters.AddWithValue("@Slug", slug);
            await cmd.ExecuteNonQueryAsync();
        }

        // Delete verified URIs for this user
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM VerifiedUris WHERE UserSlug = @Slug;";
            cmd.Parameters.AddWithValue("@Slug", slug);
            await cmd.ExecuteNonQueryAsync();
        }

        // Hard-delete the user row
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM Users WHERE Slug = @Slug;";
            cmd.Parameters.AddWithValue("@Slug", slug);
            var affected = await cmd.ExecuteNonQueryAsync();
            if (affected == 0) return false;
        }

        // Delete the user's database file
        var userDbPath = LocalDbService.GetDbPath($"{_domain}_{slug}.db");
        if (File.Exists(userDbPath))
        {
            File.Delete(userDbPath);
        }

        return true;
    }

    /// <summary>
    /// Ensures the admin user exists in the main database.
    /// </summary>
    public async Task EnsureAdminUserExistsAsync(string? adminMastodonUser = null, string? adminMastodonDomain = null)
    {
        const string adminSlug = "root";
        string adminDisplayName;
        
        if (!string.IsNullOrWhiteSpace(adminMastodonUser) && !string.IsNullOrWhiteSpace(adminMastodonDomain))
        {
            adminDisplayName = $"Admin ({adminMastodonUser}@{adminMastodonDomain})";
        }
        else
        {
            adminDisplayName = "Administrator";
        }
        
        var existingUser = await GetUserBySlugAsync(adminSlug);
        if (existingUser == null)
        {
            await CreateOrGetUserAsync(adminSlug, adminDisplayName, adminMastodonUser, adminMastodonDomain);
            Console.WriteLine($"[Information] Created admin user: {adminSlug}");
        }
    }

    /// <summary>
    /// Initializes a new user by:
    /// 1. Creating the user entry in the main database (domain.db)
    /// 2. Creating a user-specific database file
    /// 3. Initializing all tables in the user database
    /// </summary>
    public async Task<(int UserId, string UserSlug)> InitializeNewUserAsync(string domain, string userSlug, string? displayName = null, string? mastodonUser = null, string? mastodonServer = null, bool autoPopulate = true)
    {
        // Normalize inputs
        domain = domain.Trim().ToLowerInvariant().TrimEnd('/').Split(':')[0];
        userSlug = userSlug.Trim().ToLowerInvariant();

        if (string.IsNullOrWhiteSpace(domain))
            throw new ArgumentException("Domain must not be null or empty.", nameof(domain));

        if (string.IsNullOrWhiteSpace(userSlug))
            throw new ArgumentException("User slug must not be null or empty.", nameof(userSlug));

        displayName = displayName?.Trim() ?? userSlug;

        Console.WriteLine($"[Information] Initializing new user: {userSlug} on domain {domain}");

        // 1. Create/get user in main database
        var (userId, slug) = await CreateOrGetUserAsync(userSlug, displayName, mastodonUser, mastodonServer);

        // 2. Create user-specific database file
        var userDbFileName = $"{domain}_{userSlug}.db";
        var userDbPath = LocalDbService.GetDbPath(userDbFileName);
        bool userDbExisted = File.Exists(userDbPath);

        Console.WriteLine($"Domain/userslug: {domain}/{userSlug}");

        // 3. Create/initialize user database with all necessary tables
        var userDb = new UserScopedDb(domain, userSlug, autoCreate: true);

        // Verify tables were created
        using var userConnection = userDb.GetConnection();
        await userConnection.OpenAsync();
        var tables = GetTableNames(userConnection);

        if (tables.Count == 0)
        {
            throw new InvalidOperationException($"User database tables were not properly initialized for {userSlug}");
        }

        Console.WriteLine($"[Information] Successfully initialized new user '{userSlug}' with database '{userDbFileName}'. Tables created: {string.Join(", ", tables)}");

        // 4. Generate actor keys if they don't exist yet
        var (existingPubKey, _) = await userDb.GetActorKeysAsync();
        if (string.IsNullOrEmpty(existingPubKey))
        {
            var keyPair = await CryptoService.GenerateKeyPairAsync();
            await userDb.SetActorKeysAsync(keyPair.PublicKeyPem, keyPair.PrivateKeyPem);
            Console.WriteLine($"[Information] Generated actor keys for user '{userSlug}'");
        }

        if (!autoPopulate)
        {
            return (userId, slug);
        }

        // 5. Fetch ActivityPub profile to prepopulate avatar & links
        if (!string.IsNullOrWhiteSpace(mastodonUser) && !string.IsNullOrWhiteSpace(mastodonServer))
        {
            var mastodonUrl = $"https://{mastodonServer}/@{mastodonUser}";

            // Always add the default Mastodon link (we know it's a fediverse account)
            await userDb.UpsertLinkAsync(
                name: "Mastodon",
                url: mastodonUrl,
                autoBoost: false,
                hidden: false,
                isActivityPub: true,
                icon: "/assets/icons/mastodon.svg"
            );
            Console.WriteLine($"[Information] Added default Mastodon link for user '{userSlug}': {mastodonUrl}");

            // Try to fetch the ActivityPub actor to get avatar and attachment links
            try
            {
                var (pubKey, privKey) = await userDb.GetActorKeysAsync();
                if (!string.IsNullOrEmpty(privKey))
                {
                    var actorId = $"https://{domain}/{userSlug}";
                    var keyId = $"{actorId}#main-key";
                    var actorHelper = new FediProfile.Core.ActorHelper(privKey, keyId);

                    Console.WriteLine(mastodonUrl);
                    var jsonContent = await actorHelper.SendGetSignedRequest(new Uri(mastodonUrl));
                    if (!string.IsNullOrWhiteSpace(jsonContent))
                    {
                        
                        using var doc = JsonDocument.Parse(jsonContent);
                        var root = doc.RootElement;

                        if (!userDbExisted)
                        {
                            try
                            {
                                var importedTags = ProfileTags.FromActivityPub(root);
                                if (importedTags.Count > 0)
                                    await userDb.UpsertSettingsAsync(profileTags: string.Join(" ", importedTags));
                            }
                            catch (Exception ex)
                            {
                                Console.WriteLine($"[Warning] Failed to import profile hashtags for '{userSlug}': {ex.Message}");
                            }
                        }

                        // --- Store verified URIs from actor "id" and "url" ---
                        try
                        {
                            var verifiedUris = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                            // The local actor URI is always verified
                            verifiedUris.Add(actorId);

                            if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                            {
                                var idUri = idEl.GetString();
                                if (!string.IsNullOrWhiteSpace(idUri))
                                    verifiedUris.Add(idUri);
                            }

                            if (root.TryGetProperty("url", out var urlEl2) && urlEl2.ValueKind == JsonValueKind.String)
                            {
                                var urlUri = urlEl2.GetString();
                                if (!string.IsNullOrWhiteSpace(urlUri))
                                    verifiedUris.Add(urlUri);
                            }

                            foreach (var uri in verifiedUris)
                            {
                                await AddVerifiedUriAsync(userSlug, uri);
                                Console.WriteLine($"[Information] Added verified URI for user '{userSlug}': {uri}");
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[Warning] Failed to store verified URIs for '{userSlug}': {ex.Message}");
                        }

                        // --- Parse avatar from "icon" ---
                        try
                        {
                            string? avatarUrl = null;
                            if (root.TryGetProperty("icon", out var iconEl))
                            {
                                // icon can be an object with "url" or a string or an array
                                if (iconEl.ValueKind == JsonValueKind.Object)
                                {
                                    if (iconEl.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String)
                                        avatarUrl = urlEl.GetString();
                                }
                                else if (iconEl.ValueKind == JsonValueKind.String)
                                {
                                    avatarUrl = iconEl.GetString();
                                }
                                else if (iconEl.ValueKind == JsonValueKind.Array && iconEl.GetArrayLength() > 0)
                                {
                                    var first = iconEl[0];
                                    if (first.ValueKind == JsonValueKind.Object && first.TryGetProperty("url", out var arrUrl) && arrUrl.ValueKind == JsonValueKind.String)
                                        avatarUrl = arrUrl.GetString();
                                    else if (first.ValueKind == JsonValueKind.String)
                                        avatarUrl = first.GetString();
                                }
                            }

                            var actorUsername = root.TryGetProperty("name", out var nameEl2) && nameEl2.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nameEl2.GetString())
                                    ? nameEl2.GetString()!
                                    : root.TryGetProperty("preferredUsername", out var prefUserEl) && prefUserEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(prefUserEl.GetString())
                                        ? prefUserEl.GetString()!
                                        : userSlug;

                            if (!string.IsNullOrWhiteSpace(avatarUrl))
                            {
                                await userDb.UpsertSettingsAsync(actorUsername: actorUsername, actorAvatarUrl: avatarUrl);
                                Console.WriteLine($"[Information] Set avatar for user '{userSlug}': {avatarUrl}");
                            } else {
                                await userDb.UpsertSettingsAsync(actorUsername: actorUsername);
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[Warning] Failed to parse avatar from AP response for '{userSlug}': {ex}");
                            await userDb.UpsertSettingsAsync(actorUsername: userSlug);
                        }

                        // --- Parse links from "attachment" ---
                        try
                        {
                            if (root.TryGetProperty("attachment", out var attachEl))
                            {
                                var attachments = new List<JsonElement>();
                                if (attachEl.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var item in attachEl.EnumerateArray())
                                        attachments.Add(item);
                                }
                                else if (attachEl.ValueKind == JsonValueKind.Object)
                                {
                                    attachments.Add(attachEl);
                                }

                                foreach (var att in attachments)
                                {
                                    try
                                    {
                                        // Only process PropertyValue types
                                        if (att.ValueKind != JsonValueKind.Object) continue;

                                        var typeStr = "";
                                        if (att.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String)
                                            typeStr = typeEl.GetString() ?? "";

                                        if (!typeStr.Equals("PropertyValue", StringComparison.OrdinalIgnoreCase)) continue;

                                        var linkName = "";
                                        if (att.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                                            linkName = nameEl.GetString()?.Trim() ?? "";

                                        if (string.IsNullOrWhiteSpace(linkName)) continue;

                                        // The value is typically HTML, extract the href
                                        var rawValue = "";
                                        if (att.TryGetProperty("value", out var valEl) && valEl.ValueKind == JsonValueKind.String)
                                            rawValue = valEl.GetString() ?? "";

                                        if (string.IsNullOrWhiteSpace(rawValue)) continue;

                                        // Try to extract URL from href attribute in HTML
                                        string? linkUrl = null;
                                        var hrefMatch = Regex.Match(rawValue, @"href=""([^""]+)""", RegexOptions.IgnoreCase);
                                        if (hrefMatch.Success)
                                        {
                                            linkUrl = hrefMatch.Groups[1].Value;
                                        }
                                        else
                                        {
                                            // Fallback: maybe value is a plain URL
                                            var trimmed = rawValue.Trim();
                                            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                                            {
                                                linkUrl = trimmed;
                                            }
                                        }

                                        if (!string.IsNullOrWhiteSpace(linkUrl))
                                        {
                                            // Probe the link to check if it's a fediverse account
                                            bool isAP = false;

                                            Console.WriteLine($"Testing {linkUrl}");
                                            try
                                            {
                                                var probeJson = await actorHelper.SendGetSignedRequest(new Uri(linkUrl));
                                                Console.WriteLine($"Probe response for {linkUrl}: {probeJson.Substring(0, Math.Min(200, probeJson.Length))}...");

                                                if (!string.IsNullOrWhiteSpace(probeJson))
                                                {
                                                    using var probeDoc = JsonDocument.Parse(probeJson);
                                                    var probeRoot = probeDoc.RootElement;
                                                    // If it has an inbox, it's an ActivityPub actor
                                                    if (probeRoot.TryGetProperty("inbox", out var inboxEl) && 
                                                        inboxEl.ValueKind == JsonValueKind.String &&
                                                        !string.IsNullOrWhiteSpace(inboxEl.GetString()))
                                                    {
                                                        isAP = true;
                                                    }
                                                }
                                            }
                                            catch (Exception e)
                                            {
                                                // Not an AP actor or unreachable, that's fine
                                                Console.WriteLine($"[Information] Probing link for user '{userSlug}' is not an AP actor: {linkUrl}. Exception: {e.Message}");
                                            }

                                            await userDb.UpsertLinkAsync(
                                                name: linkName,
                                                url: linkUrl,
                                                autoBoost: false,
                                                hidden: false,
                                                isActivityPub: isAP
                                            );
                                            Console.WriteLine($"[Information] Added attachment link for user '{userSlug}': {linkName} -> {linkUrl} (ActivityPub: {isAP})");
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        Console.WriteLine($"[Warning] Failed to parse one attachment for '{userSlug}': {ex.Message}");
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[Warning] Failed to parse attachments from AP response for '{userSlug}': {ex.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Don't let AP fetch failure block registration
                Console.WriteLine($"[Warning] Failed to fetch ActivityPub profile for '{userSlug}': {ex.Message}");
            }
        }

        return (userId, slug);
    }

    /// <summary>
    /// Gets the list of table names in the database.
    /// </summary>
    private List<string> GetTableNames(SQLiteConnection connection)
    {
        var tables = new List<string>();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table';";

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                tables.Add(reader.GetString(0));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Error] Error retrieving table names: {ex.Message}");
        }

        return tables;
    }

    public async Task<bool> IsAdminMastodonAsync(string username, string domain)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(domain))
        {
            return false;
        }

        var user = await GetUserByMastodonAsync(username, domain);
        if (!user.HasValue)
            return false;

        return await IsRootUserAsync(user.Value.Id);
    }

    private void EnsureAtLeastOneAdmin(SQLiteConnection connection)
    {
        try
        {
            using var countAdmins = connection.CreateCommand();
            countAdmins.CommandText = "SELECT COUNT(1) FROM Users WHERE IsAdmin = 1 AND DeletedUtc IS NULL";
            var adminCount = Convert.ToInt32(countAdmins.ExecuteScalar() ?? 0);
            if (adminCount > 0)
                return;

            using var promoteRoot = connection.CreateCommand();
            promoteRoot.CommandText = @"
                UPDATE Users
                SET IsAdmin = 1,
                    UpdatedUtc = CURRENT_TIMESTAMP
                WHERE Id = (
                    SELECT Id
                    FROM Users
                    WHERE Slug = 'root' AND DeletedUtc IS NULL
                    ORDER BY CreatedUtc ASC, Id ASC
                    LIMIT 1
                )
            ";
            var promoted = promoteRoot.ExecuteNonQuery();
            if (promoted > 0)
                return;

            using var promoteFirst = connection.CreateCommand();
            promoteFirst.CommandText = @"
                UPDATE Users
                SET IsAdmin = 1,
                    UpdatedUtc = CURRENT_TIMESTAMP
                WHERE Id = (
                    SELECT Id
                    FROM Users
                    WHERE DeletedUtc IS NULL
                    ORDER BY CreatedUtc ASC, Id ASC
                    LIMIT 1
                )
            ";
            promoteFirst.ExecuteNonQuery();
        }
        catch
        {
            // best-effort safeguard; do not block startup
        }
    }

    // ===== FOLLOWING INDEX METHODS =====

    /// <summary>
    /// Ensures the domain-level Following table exists.
    /// Called during startup/migration.
    /// </summary>
    public void EnsureFollowingTable()
    {
        try
        {
            using var connection = GetConnection();
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS Following (
                    UserSlug TEXT NOT NULL COLLATE NOCASE,
                    ActorUrl TEXT NOT NULL,
                    CreatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    PRIMARY KEY (UserSlug, ActorUrl)
                );
                CREATE INDEX IF NOT EXISTS IX_Following_ActorUrl ON Following (ActorUrl);
            ";
            cmd.ExecuteNonQuery();
            connection.Close();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Warning] Error ensuring Following table: {ex.Message}");
        }
    }

    /// <summary>
    /// Ensures the Jobs and JobLogs tables exist.
    /// Called during startup/migration.
    /// </summary>
    public void EnsureJobsTables()
    {
        try
        {
            using var connection = GetConnection();
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS Jobs (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    JobType TEXT NOT NULL,
                    Status TEXT NOT NULL DEFAULT 'pending',
                    Payload TEXT NULL,
                    ActorUri TEXT NULL,
                    MaxRetries INTEGER NOT NULL DEFAULT 3,
                    CurrentRetry INTEGER NOT NULL DEFAULT 0,
                    LastError TEXT NULL,
                    Priority INTEGER NOT NULL DEFAULT 0,
                    CreatedAt DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    ScheduledFor DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    StartedAt DATETIME NULL,
                    CompletedAt DATETIME NULL,
                    ProcessedAt DATETIME NULL,
                    CreatedBy TEXT NULL,
                    Notes TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_Jobs_Status_Created ON Jobs(Status, CreatedAt);
                CREATE INDEX IF NOT EXISTS IX_Jobs_Status_Scheduled ON Jobs(Status, ScheduledFor);
                CREATE INDEX IF NOT EXISTS IX_Jobs_ActorUri ON Jobs(ActorUri);
                CREATE INDEX IF NOT EXISTS IX_Jobs_Type_Actor ON Jobs(JobType, ActorUri);

                CREATE TABLE IF NOT EXISTS JobLogs (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    JobId INTEGER NOT NULL,
                    Message TEXT NOT NULL,
                    CreatedAt DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    FOREIGN KEY (JobId) REFERENCES Jobs(Id)
                );
                CREATE INDEX IF NOT EXISTS IX_JobLogs_JobId ON JobLogs(JobId);
            ";
            cmd.ExecuteNonQuery();
            connection.Close();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Warning] Error ensuring Jobs tables: {ex.Message}");
        }
    }

    /// <summary>
    /// Records that a local user is following a remote actor.
    /// Duplicates are silently ignored (INSERT OR IGNORE).
    /// </summary>
    public async Task AddFollowingAsync(string userSlug, string actorUrl)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT OR IGNORE INTO Following (UserSlug, ActorUrl)
            VALUES (@userSlug, @actorUrl);
        ";
        cmd.Parameters.AddWithValue("@userSlug", userSlug);
        cmd.Parameters.AddWithValue("@actorUrl", actorUrl);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Removes a follow relationship for a local user.
    /// </summary>
    public async Task RemoveFollowingAsync(string userSlug, string actorUrl)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM Following WHERE UserSlug = @userSlug AND ActorUrl = @actorUrl;";
        cmd.Parameters.AddWithValue("@userSlug", userSlug);
        cmd.Parameters.AddWithValue("@actorUrl", actorUrl);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Returns all local user slugs that follow the given remote actor.
    /// Used by the shared inbox to fan-out activities.
    /// </summary>
    public async Task<List<string>> GetFollowersOfActorAsync(string actorUrl)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT UserSlug FROM Following WHERE ActorUrl = @actorUrl;";
        cmd.Parameters.AddWithValue("@actorUrl", actorUrl);
        var result = new List<string>();
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            result.Add(reader.GetString(0));
        return result;
    }

    /// <summary>
    /// Adds a verified URI for a user. Duplicates are silently ignored.
    /// </summary>
    public async Task AddVerifiedUriAsync(string userSlug, string uri)
    {
        Console.WriteLine("[Information] Adding verified URI for user '{0}': {1}", userSlug, uri);
        using var connection = GetConnection();
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT OR IGNORE INTO VerifiedUris (UserSlug, Uri)
            VALUES (@userSlug, @uri);
        ";
        cmd.Parameters.AddWithValue("@userSlug", userSlug);
        cmd.Parameters.AddWithValue("@uri", uri);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Backfills verified URIs for all existing users by fetching their Mastodon ActivityPub actor.
    /// Returns a summary of results per user.
    /// </summary>
    public async Task<List<(string UserSlug, bool Success, string Message)>> BackfillVerifiedUrisAsync()
    {
        var results = new List<(string UserSlug, bool Success, string Message)>();

        // Get all active users with Mastodon info
        using var connection = GetConnection();
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            SELECT Slug, MastodonUser, MastodonServer
            FROM Users
            WHERE DeletedUtc IS NULL AND MastodonUser IS NOT NULL AND MastodonServer IS NOT NULL
        ";

        var users = new List<(string Slug, string MastodonUser, string MastodonServer)>();
        using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                users.Add((
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2)
                ));
            }
        }
        connection.Close();

        foreach (var (slug, mastodonUser, mastodonServer) in users)
        {
            try
            {
                var userDb = new UserScopedDb(_domain, slug, autoCreate: false);
                var (pubKey, privKey) = await userDb.GetActorKeysAsync();
                if (string.IsNullOrEmpty(privKey))
                {
                    results.Add((slug, false, "No actor keys found"));
                    continue;
                }

                var actorId = $"https://{_domain}/{slug}";
                var keyId = $"{actorId}#main-key";
                var actorHelper = new FediProfile.Core.ActorHelper(privKey, keyId);

                var mastodonUrl = $"https://{mastodonServer}/@{mastodonUser}";
                var jsonContent = await actorHelper.SendGetSignedRequest(new Uri(mastodonUrl));

                if (string.IsNullOrWhiteSpace(jsonContent))
                {
                    results.Add((slug, false, "Empty AP response"));
                    continue;
                }

                using var doc = JsonDocument.Parse(jsonContent);
                var root = doc.RootElement;

                var verifiedUris = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // The local actor URI is always verified
                verifiedUris.Add(actorId);

                if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                {
                    var idUri = idEl.GetString();
                    if (!string.IsNullOrWhiteSpace(idUri))
                        verifiedUris.Add(idUri);
                }

                if (root.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String)
                {
                    var urlUri = urlEl.GetString();
                    if (!string.IsNullOrWhiteSpace(urlUri))
                        verifiedUris.Add(urlUri);
                }

                foreach (var uri in verifiedUris)
                {
                    await AddVerifiedUriAsync(slug, uri);
                }

                results.Add((slug, true, $"Added {verifiedUris.Count} URI(s): {string.Join(", ", verifiedUris)}"));
            }
            catch (Exception ex)
            {
                results.Add((slug, false, ex.Message));
            }
        }

        return results;
    }

    // ===== VERIFIED URIS READ =====

    /// <summary>
    /// Gets all verified URIs for a user.
    /// </summary>
    public async Task<List<(int Id, string Uri, string VerifiedUtc)>> GetVerifiedUrisAsync(string userSlug)
    {
        var uris = new List<(int, string, string)>();
        using var connection = GetConnection();
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Id, Uri, VerifiedUtc FROM VerifiedUris WHERE UserSlug = @userSlug ORDER BY VerifiedUtc DESC";
        cmd.Parameters.AddWithValue("@userSlug", userSlug);
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            uris.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
        }
        return uris;
    }

    /// <summary>
    /// Returns all user slugs that have the given URI in their verified URIs.
    /// </summary>
    public async Task<List<string>> GetUserSlugsByVerifiedUriAsync(string uri)
    {
        var slugs = new List<string>();
        using var connection = GetConnection();
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT UserSlug FROM VerifiedUris WHERE Uri = @uri";
        cmd.Parameters.AddWithValue("@uri", uri);
        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            slugs.Add(reader.GetString(0));
        }
        return slugs;
    }

    /// <summary>
    /// Removes a verified URI by Id.
    /// </summary>
    public async Task RemoveVerifiedUriAsync(int id)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM VerifiedUris WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    // ===== BADGE ISSUERS (DOMAIN-LEVEL, GLOBAL) =====

    /// <summary>
    /// Upserts a global badge issuer. Returns the issuer Id.
    /// </summary>
    public async Task<int> UpsertBadgeIssuerAsync(string name, string actorUrl,
        string? avatar = null, string? bio = null, string? domain = null)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO BadgeIssuers (Name, ActorUrl, Avatar, Bio, Domain)
            VALUES (@Name, @ActorUrl, @Avatar, @Bio, @Domain)
            ON CONFLICT(ActorUrl) DO UPDATE SET
                Name = @Name,
                Avatar = @Avatar,
                Bio = @Bio,
                Domain = @Domain;
            SELECT Id FROM BadgeIssuers WHERE ActorUrl = @ActorUrl;
        ";
        cmd.Parameters.AddWithValue("@Name", name);
        cmd.Parameters.AddWithValue("@ActorUrl", actorUrl);
        cmd.Parameters.AddWithValue("@Avatar", avatar ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@Bio", bio ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@Domain", domain ?? (object)DBNull.Value);

        var result = await cmd.ExecuteScalarAsync();
        return result != null ? Convert.ToInt32(result) : 0;
    }

    /// <summary>
    /// Creates or gets a global badge issuer. Returns the issuer Id.
    /// </summary>
    public async Task<int> CreateOrGetBadgeIssuerAsync(string name, string actorUrl, string? avatar = null)
    {
        return await UpsertBadgeIssuerAsync(name, actorUrl, avatar);
    }

    /// <summary>
    /// Gets all global badge issuers.
    /// </summary>
    public async Task<List<BadgeIssuer>> GetBadgeIssuersAsync()
    {
        var issuers = new List<BadgeIssuer>();
        using var connection = GetConnection();
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Id, Name, ActorUrl, Avatar, Bio, Domain, CreatedUtc FROM BadgeIssuers ORDER BY CreatedUtc DESC";

        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            issuers.Add(new BadgeIssuer
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                ActorUrl = reader.GetString(2),
                Avatar = reader.IsDBNull(3) ? null : reader.GetString(3),
                Bio = reader.IsDBNull(4) ? null : reader.GetString(4),
                CreatedUtc = reader.GetString(6)
            });
        }
        return issuers;
    }
}
