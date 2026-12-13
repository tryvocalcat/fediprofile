namespace FediProfile.Services;

using System.Data.SQLite;
using FediProfile.Models;

/// <summary>
/// UserScopedDb provides scoped database access for user-level operations.
/// It handles per-user databases, managing profile information for each user within a domain.
/// 
/// This database contains:
/// - User profile information: Links, Badges, Followers, InboxMessages
/// - User ActivityPub actor keys: ActorKeys
/// - Badge issuer information: BadgeIssuers, ReceivedBadges
/// - Named using both domain and userSlug (e.g., localhost_maho.db, example.com_pedro.db)
/// 
/// When instantiated in a user request context:
/// - Automatically selects the user-specific database if the user exists in the domain database
/// - Falls back to the domain database if the user doesn't exist or is not in a user context
///   (in which case domain schema is used, not user schema)
/// 
/// Scope: One instance per HTTP request, automatically selecting the appropriate user database based on context.
/// </summary>
public class UserScopedDb : LocalDbService
{
    private readonly DomainScopedDb _domainDb;
    private readonly string? _userSlug;
    private readonly string _domain;

    /// <summary>
    /// Constructor that accepts a domain and user slug.
    /// Used for manual instantiation with specific domain and user.
    /// </summary>
    public UserScopedDb(string domain, string userSlug, bool autoCreate = true)
        : base(LocalDbService.GetDbPath($"{domain}_{userSlug}.db"), null, autoCreate)
    {
        _domain = domain;
        _userSlug = userSlug;
        _domainDb = null!; // Not needed in manual mode
        if (autoCreate) EnsureCreated();
    }

    /// <summary>
    /// Constructor that automatically determines the user database from HTTP context.
    /// 
    /// Behavior:
    /// - If a user slug is present in the request context AND the user exists in the domain database:
    ///   Returns a scoped instance of the user's specific database (e.g., localhost_maho.db)
    /// - If no user slug is present OR the user doesn't exist in the domain database:
    ///   Returns a scoped instance of the domain database
    /// 
    /// This allows seamless handling of both user-scoped and domain-scoped requests.
    /// 
    /// Scope: Injected as scoped in DI, one instance per HTTP request.
    /// </summary>
    public UserScopedDb(IHttpContextAccessor httpContextAccessor, UserContextAccessor userContextAccessor, DomainScopedDb domainDb)
        : base(BuildDbPath(httpContextAccessor, userContextAccessor, domainDb))
    {
        _domain = ExtractDomain(httpContextAccessor);
        _userSlug = userContextAccessor?.GetUserSlug();
        _domainDb = domainDb;
        EnsureCreated();
    }

    /// <summary>
    /// Extracts the domain from the HTTP context.
    /// Normalizes domain name and strips port.
    /// </summary>
    private static string ExtractDomain(IHttpContextAccessor httpContextAccessor)
    {
        var domain = httpContextAccessor.HttpContext?.Request?.Host.Host ?? "localhost";
        domain = domain.Split(':')[0].Trim().ToLowerInvariant();
        return domain;
    }

    /// <summary>
    /// Builds the database path based on domain and optional user slug.
    /// When a user slug is present, first checks if the user exists in the domain database.
    /// If the user doesn't exist in the main database, returns the domain database path instead.
    /// </summary>
    private static string BuildDbPath(IHttpContextAccessor httpContextAccessor, UserContextAccessor userContextAccessor, DomainScopedDb domainDb)
    {
        var dbDataEnv = Environment.GetEnvironmentVariable("DB_DATA");
        var domain = ExtractDomain(httpContextAccessor);
        var userSlug = userContextAccessor?.GetUserSlug();

        // If no user slug present, return domain database path
        if (string.IsNullOrEmpty(userSlug))
        {
            return domainDb.DbPath;
        }

        // Check if user exists in the domain database
        var userExists = CheckUserExistsSync(domainDb, userSlug);

        if (!userExists)
        {
            // User doesn't exist in domain database, return domain database path
            return domainDb.DbPath;
        }

        // User exists, check if their database file exists
        var userDbFileName = $"{domain}_{userSlug}.db";
        var userDbPath = !string.IsNullOrEmpty(dbDataEnv)
            ? Path.Combine(dbDataEnv, userDbFileName)
            : LocalDbService.GetDbPath(userDbFileName);

        // Only return user DB path if it exists, otherwise fall back to domain DB
        if (File.Exists(userDbPath))
        {
            return userDbPath;
        }
        else
        {
            // User exists in domain DB but their database file doesn't exist yet
            // Return domain DB path (will be auto-created when needed)
            return domainDb.DbPath;
        }
    }

    /// <summary>
    /// Synchronous helper to check if a user exists in the domain database.
    /// </summary>
    private static bool CheckUserExistsSync(DomainScopedDb domainDb, string slug)
    {
        try
        {
            var task = domainDb.GetUserBySlugAsync(slug);
            task.Wait();
            return task.Result.HasValue;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Gets the domain associated with this database.
    /// </summary>
    public string GetDomain() => _domain;

    /// <summary>
    /// Gets the user slug if in a user-scoped context, otherwise null.
    /// </summary>
    public string? GetUserSlug() => _userSlug;

    /// <summary>
    /// Determines if the current context is scoped to a specific user.
    /// </summary>
    public bool HasUserScope => !string.IsNullOrEmpty(_userSlug);

    /// <summary>
    /// Gets a reference to the associated domain database for operations that need access to all users.
    /// </summary>
    public DomainScopedDb GetDomainDatabase() => _domainDb;

    /// <summary>
    /// Overrides base initialization to create only user-level tables.
    /// User database contains: Links, ActorKeys, BadgeIssuers, ReceivedBadges, Followers, InboxMessages, Settings
    /// Reads schema from user.sql external file; falls back to inline SQL if file not found.
    /// 
    /// This is only called when initializing a true user database. If this UserScopedDb instance
    /// has fallen back to the domain database path, InitializeTables will not be called again
    /// since the file already exists with domain schema.
    /// </summary>
    protected override void InitializeTables(SQLiteConnection connection)
    {
        Console.WriteLine($"Initializing tables for UserScopedDb (Domain: {_domain}, User: {_userSlug ?? "N/A"}) {HasUserScope}");

        // Only initialize user tables if this is a true user database (has userSlug)
        if (HasUserScope && !string.IsNullOrEmpty(_userSlug))
        {
            var sqlFilePath = FindSqlFile("user.sql");
            if (sqlFilePath != null && File.Exists(sqlFilePath))
            {
                var sql = File.ReadAllText(sqlFilePath);
                Console.WriteLine($"Initializing user database with schema from {sqlFilePath}");
                foreach (var statement in SplitSqlStatements(sql))
                {
                    Console.WriteLine($"Executing SQL statement:\n{statement}\n");
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = statement;
                    cmd.ExecuteNonQuery();
                }
                return;
            } else
            {
                Console.WriteLine("user.sql schema file not found. Falling back to inline SQL for user database initialization.");
            }

            // Fallback: inline SQL if user.sql not found
            using var command = connection.CreateCommand();

            // Create Links table: User's ActivityPub deliverable links
            command.CommandText = @"
                CREATE TABLE IF NOT EXISTS Links (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL,
                    Icon TEXT,
                    Url TEXT NOT NULL,
                    Description TEXT,
                    AutoBoost INTEGER NOT NULL DEFAULT 0,
                    IsActivityPub INTEGER NOT NULL DEFAULT 0,
                    Category TEXT,
                    Type TEXT,
                    Following INTEGER NOT NULL DEFAULT 0,
                    Hidden INTEGER NOT NULL DEFAULT 0,
                    ActorAPUri TEXT,
                    SortOrder INTEGER NOT NULL DEFAULT 0,
                    CreatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                );
            ";
            command.ExecuteNonQuery();

            // Create ActorKeys table: User's public/private keypair for ActivityPub signing
            command.CommandText = @"
                CREATE TABLE IF NOT EXISTS ActorKeys (
                    Id INTEGER PRIMARY KEY,
                    PublicKeyPem TEXT NOT NULL,
                    PrivateKeyPem TEXT NOT NULL,
                    CreatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                );
            ";
            command.ExecuteNonQuery();

            // Create BadgeIssuers table: Trusted badge issuing actors
            command.CommandText = @"
                CREATE TABLE IF NOT EXISTS BadgeIssuers (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL,
                    ActorUrl TEXT NOT NULL,
                    Avatar TEXT,
                    Bio TEXT,
                    Following INTEGER NOT NULL DEFAULT 0,
                    CreatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                );
            ";
            command.ExecuteNonQuery();

            // Create ReceivedBadges table: OpenBadges received from issuers
            command.CommandText = @"
                CREATE TABLE IF NOT EXISTS ReceivedBadges (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    NoteId TEXT NOT NULL UNIQUE,
                    IssuerId INTEGER NOT NULL,
                    Title TEXT NOT NULL,
                    Image TEXT,
                    Description TEXT,
                    IssuedOn TEXT,
                    AcceptedOn TEXT,
                    Hidden INTEGER NOT NULL DEFAULT 0,
                    ReceivedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    FOREIGN KEY (IssuerId) REFERENCES BadgeIssuers(Id)
                );
            ";
            command.ExecuteNonQuery();

            // Create Followers table: ActivityPub followers following this user
            command.CommandText = @"
                CREATE TABLE IF NOT EXISTS Followers (
                    FollowerUri TEXT NOT NULL PRIMARY KEY,
                    Domain TEXT NOT NULL,
                    AvatarUri TEXT,
                    DisplayName TEXT,
                    Inbox TEXT NOT NULL,
                    Status INTEGER NOT NULL DEFAULT 0,
                    CreatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                );
            ";
            command.ExecuteNonQuery();

            // Create InboxMessages table: ActivityPub activities received in user's inbox
            command.CommandText = @"
                CREATE TABLE IF NOT EXISTS InboxMessages (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    ActivityId TEXT NOT NULL UNIQUE,
                    ActivityType TEXT NOT NULL,
                    ActorUri TEXT NOT NULL,
                    Content TEXT NOT NULL,
                    Processed INTEGER NOT NULL DEFAULT 0,
                    ProcessedAt TEXT,
                    ReceivedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                );
            ";
            command.ExecuteNonQuery();

            // Create Settings table: User-scoped profile configuration (theme, bio, avatar, etc.)
            command.CommandText = @"
                CREATE TABLE IF NOT EXISTS Settings (
                    Id INTEGER PRIMARY KEY,
                    ActorUsername TEXT NOT NULL DEFAULT 'profile',
                    ActorBio TEXT,
                    ActorAvatarUrl TEXT,
                    UiTheme TEXT NOT NULL DEFAULT 'theme-default.css',  -- see Themes.DefaultFile
                    SkipReplies INTEGER NOT NULL DEFAULT 0,
                    ShowRecentPosts INTEGER NOT NULL DEFAULT 1,
                    CreatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                    UpdatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                );
            ";
            command.ExecuteNonQuery();

            // Create RecentPosts table: Rolling window of last N boosted posts for public profile
            command.CommandText = @"
                CREATE TABLE IF NOT EXISTS RecentPosts (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    NoteId TEXT NOT NULL UNIQUE,
                    ActorUri TEXT NOT NULL,
                    ActorName TEXT,
                    ActorAvatar TEXT,
                    Content TEXT,
                    Summary TEXT,
                    Url TEXT,
                    MediaUrls TEXT,
                    PublishedUtc TEXT,
                    BoostedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                );
            ";
            command.ExecuteNonQuery();
        }
        // If HasUserScope is false, this instance is using domain DB path, so don't create user tables
        // The domain schema has already been created by DomainScopedDb
    }

    /// <summary>
    /// Finds a SQL file relative to the application root.
    /// </summary>
    private static string? FindSqlFile(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(path)) return path;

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
        if (HasUserScope && Path.GetFullPath(DbPath) == Path.GetFullPath(LocalDbService.GetDbPath($"{_domain}_{_userSlug}.db")))
        {
            using var connection = GetConnection();
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE IF NOT EXISTS ProfileTags (Tag TEXT NOT NULL PRIMARY KEY);";
            command.ExecuteNonQuery();
        }
        try
        {
            using var connection = GetConnection();
            connection.Open();

            var columns = GetTableColumns(connection, "Links");

            if (!columns.Contains("Following"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Links ADD COLUMN Following INTEGER NOT NULL DEFAULT 0;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!columns.Contains("Hidden"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Links ADD COLUMN Hidden INTEGER NOT NULL DEFAULT 0;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!columns.Contains("IsActivityPub"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Links ADD COLUMN IsActivityPub INTEGER NOT NULL DEFAULT 0;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!columns.Contains("ActorAPUri"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Links ADD COLUMN ActorAPUri TEXT;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (!columns.Contains("SortOrder"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Links ADD COLUMN SortOrder INTEGER NOT NULL DEFAULT 0;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            // ReceivedBadges migrations
            var badgeColumns = GetTableColumns(connection, "ReceivedBadges");

            if (!badgeColumns.Contains("Hidden"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE ReceivedBadges ADD COLUMN Hidden INTEGER NOT NULL DEFAULT 0;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            // Settings migrations
            var settingsColumns = GetTableColumns(connection, "Settings");

            if (settingsColumns.Count > 0 && !settingsColumns.Contains("SkipReplies"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Settings ADD COLUMN SkipReplies INTEGER NOT NULL DEFAULT 0;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            if (settingsColumns.Count > 0 && !settingsColumns.Contains("ShowRecentPosts"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE Settings ADD COLUMN ShowRecentPosts INTEGER NOT NULL DEFAULT 1;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            // RecentPosts table migration (create if missing)
            {
                using var createCmd = connection.CreateCommand();
                createCmd.CommandText = @"
                    CREATE TABLE IF NOT EXISTS RecentPosts (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        NoteId TEXT NOT NULL UNIQUE,
                        ActorUri TEXT NOT NULL,
                        ActorName TEXT,
                        ActorAvatar TEXT,
                        Content TEXT,
                        Summary TEXT,
                        Url TEXT,
                        MediaUrls TEXT,
                        PublishedUtc TEXT,
                        BoostedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
                    );
                ";
                try { createCmd.ExecuteNonQuery(); } catch { }
            }

            // RecentPosts column migration
            var recentPostColumns = GetTableColumns(connection, "RecentPosts");
            if (recentPostColumns.Count > 0 && !recentPostColumns.Contains("MediaUrls"))
            {
                using var alterCommand = connection.CreateCommand();
                alterCommand.CommandText = "ALTER TABLE RecentPosts ADD COLUMN MediaUrls TEXT;";
                try { alterCommand.ExecuteNonQuery(); } catch { }
            }

            using (var githubCmd = connection.CreateCommand())
            {
                githubCmd.CommandText = @"
                    CREATE TABLE IF NOT EXISTS GitHubNotes (
                        Id TEXT PRIMARY KEY, LinkId INTEGER NOT NULL, SourceId TEXT NOT NULL UNIQUE,
                        Username TEXT NOT NULL, SourceUrl TEXT NOT NULL, Title TEXT NOT NULL,
                        PublishedUtc TEXT NOT NULL
                    );
                    CREATE TABLE IF NOT EXISTS GitHubDeliveries (
                        NoteId TEXT NOT NULL, Inbox TEXT NOT NULL, Attempts INTEGER NOT NULL DEFAULT 0,
                        NextUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, PRIMARY KEY (NoteId, Inbox)
                    );";
                githubCmd.ExecuteNonQuery();
            }
            if (!GetTableColumns(connection, "GitHubNotes").Contains("SourceType"))
            {
                using var sourceType = connection.CreateCommand();
                sourceType.CommandText = "ALTER TABLE GitHubNotes ADD COLUMN SourceType TEXT NOT NULL DEFAULT 'github';";
                sourceType.ExecuteNonQuery();
            }

            connection.Close();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Warning] Error applying user migrations: {ex.Message}");
        }
    }

    // ===== LINKS MANAGEMENT =====

    public async Task<int> UpsertLinkAsync(string name, string url, string? icon = null, string? description = null, 
        bool autoBoost = false, string? category = null, string? type = null, bool hidden = false, bool isActivityPub = false,
        string? actorAPUri = null, int sortOrder = 0)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        // If sortOrder is 0, auto-assign next position
        if (sortOrder == 0)
        {
            using var maxCmd = connection.CreateCommand();
            maxCmd.CommandText = "SELECT COALESCE(MAX(SortOrder), 0) + 1 FROM Links";
            var maxResult = await maxCmd.ExecuteScalarAsync();
            sortOrder = maxResult != null ? Convert.ToInt32(maxResult) : 1;
        }

        using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT INTO Links (Name, Url, Icon, Description, AutoBoost, IsActivityPub, Category, Type, Hidden, ActorAPUri, SortOrder)
            VALUES (@Name, @Url, @Icon, @Description, @AutoBoost, @IsActivityPub, @Category, @Type, @Hidden, @ActorAPUri, @SortOrder)
            ON CONFLICT(Url) DO UPDATE SET 
                Name = @Name,
                Icon = @Icon,
                Description = @Description,
                AutoBoost = @AutoBoost,
                IsActivityPub = @IsActivityPub,
                Category = @Category,
                Type = @Type,
                Hidden = @Hidden,
                ActorAPUri = @ActorAPUri,
                SortOrder = @SortOrder;
            SELECT last_insert_rowid();
        ";

        command.Parameters.AddWithValue("@Name", name);
        command.Parameters.AddWithValue("@Url", url);
        command.Parameters.AddWithValue("@Icon", icon ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@Description", description ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@AutoBoost", autoBoost ? 1 : 0);
        command.Parameters.AddWithValue("@IsActivityPub", isActivityPub ? 1 : 0);
        command.Parameters.AddWithValue("@Category", category ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@Type", type ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@Hidden", hidden ? 1 : 0);
        command.Parameters.AddWithValue("@ActorAPUri", actorAPUri ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@SortOrder", sortOrder);

        // log console.writeline the actual SQL
        Console.WriteLine($"Executing SQL:\n{command.CommandText}\nWith parameters: Name={name}, Url={url}, Icon={icon}, Description={description}, AutoBoost={autoBoost}, IsActivityPub={isActivityPub}, Category={category}, Type={type}, Hidden={hidden}");

        var result = await command.ExecuteScalarAsync();
        return result != null ? Convert.ToInt32(result) : 0;
    }

    public async Task<List<Link>> GetLinksAsync(bool? hidden = null)
    {
        var links = new List<Link>();

        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        if (hidden.HasValue)
        {
            command.CommandText = "SELECT Id, Name, Icon, Url, Description, AutoBoost, IsActivityPub, Category, Type, Following, Hidden, CreatedUtc, ActorAPUri, SortOrder FROM Links WHERE Hidden = @Hidden ORDER BY SortOrder ASC, CreatedUtc DESC";
            command.Parameters.AddWithValue("@Hidden", hidden.Value ? 1 : 0);
        }
        else
        {
            command.CommandText = "SELECT Id, Name, Icon, Url, Description, AutoBoost, IsActivityPub, Category, Type, Following, Hidden, CreatedUtc, ActorAPUri, SortOrder FROM Links ORDER BY SortOrder ASC, CreatedUtc DESC";
        }

        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            links.Add(new Link
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                Icon = reader.IsDBNull(2) ? null : reader.GetString(2),
                Url = reader.GetString(3),
                Description = reader.IsDBNull(4) ? null : reader.GetString(4),
                AutoBoost = reader.GetInt64(5) != 0,
                IsActivityPub = reader.GetInt64(6) != 0,
                Category = reader.IsDBNull(7) ? null : reader.GetString(7),
                Type = reader.IsDBNull(8) ? null : reader.GetString(8),
                Following = reader.GetInt64(9) != 0,
                Hidden = reader.GetInt64(10) != 0,
                CreatedUtc = reader.GetString(11),
                ActorAPUri = reader.IsDBNull(12) ? null : reader.GetString(12)
            });
        }

        return links;
    }

    public async Task UpdateLinkAsync(int id, string name, string url, string? icon = null, string? description = null,
        bool autoBoost = false, string? category = null, bool hidden = false, bool isActivityPub = false,
        string? actorAPUri = null, int? sortOrder = null)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"
            UPDATE Links SET
                Name = @Name,
                Url = @Url,
                Icon = @Icon,
                Description = @Description,
                AutoBoost = @AutoBoost,
                IsActivityPub = @IsActivityPub,
                Category = @Category,
                Hidden = @Hidden,
                ActorAPUri = @ActorAPUri,
                SortOrder = CASE WHEN @SortOrder >= 0 THEN @SortOrder ELSE SortOrder END
            WHERE Id = @Id;
        ";

        command.Parameters.AddWithValue("@Id", id);
        command.Parameters.AddWithValue("@Name", name);
        command.Parameters.AddWithValue("@Url", url);
        command.Parameters.AddWithValue("@Icon", icon ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@Description", description ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@AutoBoost", autoBoost ? 1 : 0);
        command.Parameters.AddWithValue("@IsActivityPub", isActivityPub ? 1 : 0);
        command.Parameters.AddWithValue("@Category", category ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@Hidden", hidden ? 1 : 0);
        command.Parameters.AddWithValue("@ActorAPUri", actorAPUri ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@SortOrder", sortOrder ?? -1);

        await command.ExecuteNonQueryAsync();
        if (!autoBoost)
        {
            using var cancel = connection.CreateCommand();
            cancel.Transaction = transaction;
            cancel.CommandText = "DELETE FROM GitHubDeliveries WHERE NoteId IN (SELECT Id FROM GitHubNotes WHERE LinkId=@Id);";
            cancel.Parameters.AddWithValue("@Id", id);
            await cancel.ExecuteNonQueryAsync();
        }
        transaction.Commit();
    }

    public async Task DeleteLinkAsync(int id)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"DELETE FROM GitHubDeliveries WHERE NoteId IN (SELECT Id FROM GitHubNotes WHERE LinkId=@Id);
                                DELETE FROM Links WHERE Id = @Id;";
        command.Parameters.AddWithValue("@Id", id);

        await command.ExecuteNonQueryAsync();
    }

    public async Task UpdateLinkSortOrdersAsync(IEnumerable<(int Id, int SortOrder)> sortOrders)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var transaction = connection.BeginTransaction();
        try
        {
            foreach (var (id, sortOrder) in sortOrders)
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE Links SET SortOrder = @SortOrder WHERE Id = @Id";
                command.Parameters.AddWithValue("@SortOrder", sortOrder);
                command.Parameters.AddWithValue("@Id", id);
                await command.ExecuteNonQueryAsync();
            }
            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public async Task<List<Link>> GetAutoBoostLinksAsync()
    {
        var links = new List<Link>();

        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Name, Icon, Url, Description, AutoBoost, IsActivityPub, Category, Type, Following, Hidden, CreatedUtc, ActorAPUri FROM Links WHERE AutoBoost = 1 ORDER BY CreatedUtc DESC";

        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            links.Add(new Link
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                Icon = reader.IsDBNull(2) ? null : reader.GetString(2),
                Url = reader.GetString(3),
                Description = reader.IsDBNull(4) ? null : reader.GetString(4),
                AutoBoost = reader.GetInt64(5) != 0,
                IsActivityPub = reader.GetInt64(6) != 0,
                Category = reader.IsDBNull(7) ? null : reader.GetString(7),
                Type = reader.IsDBNull(8) ? null : reader.GetString(8),
                Following = reader.GetInt64(9) != 0,
                Hidden = reader.GetInt64(10) != 0,
                CreatedUtc = reader.GetString(11),
                ActorAPUri = reader.IsDBNull(12) ? null : reader.GetString(12)
            });
        }

        return links;
    }

    public async Task<bool> IsFollowingAsync(int linkId)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Following FROM Links WHERE Id = @Id";
        command.Parameters.AddWithValue("@Id", linkId);

        using var reader = await command.ExecuteReaderAsync();
        if (await reader.ReadAsync())
        {
            return reader.GetInt32(0) == 1;
        }

        return false;
    }

    // ===== ACTOR KEYS MANAGEMENT =====

    public async Task<(string? PublicKey, string? PrivateKey)> GetActorKeysAsync()
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT PublicKeyPem, PrivateKeyPem FROM ActorKeys WHERE Id = 1";

        using var reader = await command.ExecuteReaderAsync();
        if (await reader.ReadAsync())
        {
            return (reader.GetString(0), reader.GetString(1));
        }

        return (null, null);
    }

    public async Task SetActorKeysAsync(string publicKeyPem, string privateKeyPem)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT INTO ActorKeys (Id, PublicKeyPem, PrivateKeyPem)
            VALUES (1, @PublicKey, @PrivateKey)
            ON CONFLICT(Id) DO UPDATE SET 
                PublicKeyPem = @PublicKey,
                PrivateKeyPem = @PrivateKey;
        ";

        command.Parameters.AddWithValue("@PublicKey", publicKeyPem);
        command.Parameters.AddWithValue("@PrivateKey", privateKeyPem);

        await command.ExecuteNonQueryAsync();
    }

    // ===== BADGE ISSUERS MANAGEMENT =====

    public async Task<int> UpsertBadgeIssuerAsync(string name, string actorUrl, string? avatar = null, 
        string? bio = null, bool following = false)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT INTO BadgeIssuers (Name, ActorUrl, Avatar, Bio, Following)
            VALUES (@Name, @ActorUrl, @Avatar, @Bio, @Following)
            ON CONFLICT(ActorUrl) DO UPDATE SET 
                Name = @Name,
                Avatar = @Avatar,
                Bio = @Bio,
                Following = @Following;
            SELECT last_insert_rowid();
        ";

        command.Parameters.AddWithValue("@Name", name);
        command.Parameters.AddWithValue("@ActorUrl", actorUrl);
        command.Parameters.AddWithValue("@Avatar", avatar ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@Bio", bio ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@Following", following ? 1 : 0);

        var result = await command.ExecuteScalarAsync();
        return result != null ? Convert.ToInt32(result) : 0;
    }

    public async Task<List<BadgeIssuer>> GetBadgeIssuersAsync(bool? following = null)
    {
        var issuers = new List<BadgeIssuer>();

        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        if (following.HasValue)
        {
            command.CommandText = "SELECT Id, Name, ActorUrl, Avatar, Bio, Following, CreatedUtc FROM BadgeIssuers WHERE Following = @Following ORDER BY CreatedUtc DESC";
            command.Parameters.AddWithValue("@Following", following.Value ? 1 : 0);
        }
        else
        {
            command.CommandText = "SELECT Id, Name, ActorUrl, Avatar, Bio, Following, CreatedUtc FROM BadgeIssuers ORDER BY CreatedUtc DESC";
        }

        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            issuers.Add(new BadgeIssuer
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                ActorUrl = reader.GetString(2),
                Avatar = reader.IsDBNull(3) ? null : reader.GetString(3),
                Bio = reader.IsDBNull(4) ? null : reader.GetString(4),
                Following = reader.GetInt64(5) != 0,
                CreatedUtc = reader.GetString(6)
            });
        }

        return issuers;
    }

    public async Task<int> CreateOrGetBadgeIssuerAsync(string name, string actorUrl, string? avatar = null)
    {
        return await UpsertBadgeIssuerAsync(name, actorUrl, avatar);
    }

    // ===== RECEIVED BADGES MANAGEMENT =====

    public async Task<int> UpsertReceivedBadgeAsync(string noteId, int issuerId, string title, string? image = null, 
        string? description = null, string? issuedOn = null, string? acceptedOn = null)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT INTO ReceivedBadges (NoteId, IssuerId, Title, Image, Description, IssuedOn, AcceptedOn)
            VALUES (@NoteId, @IssuerId, @Title, @Image, @Description, @IssuedOn, @AcceptedOn)
            ON CONFLICT(NoteId) DO UPDATE SET 
                Title = @Title,
                Image = @Image,
                Description = @Description,
                IssuedOn = @IssuedOn,
                AcceptedOn = @AcceptedOn;
            SELECT last_insert_rowid();
        ";

        command.Parameters.AddWithValue("@NoteId", noteId);
        command.Parameters.AddWithValue("@IssuerId", issuerId);
        command.Parameters.AddWithValue("@Title", title);
        command.Parameters.AddWithValue("@Image", image ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@Description", description ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@IssuedOn", issuedOn ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@AcceptedOn", acceptedOn ?? (object)DBNull.Value);

        var result = await command.ExecuteScalarAsync();
        return result != null ? Convert.ToInt32(result) : 0;
    }

    public async Task<List<ReceivedBadge>> GetReceivedBadgesAsync()
    {
        var badges = new List<ReceivedBadge>();

        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, NoteId, IssuerId, Title, Image, Description, IssuedOn, AcceptedOn, Hidden, ReceivedUtc FROM ReceivedBadges ORDER BY ReceivedUtc DESC";

        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            badges.Add(new ReceivedBadge
            {
                Id = reader.GetInt32(0),
                NoteId = reader.GetString(1),
                IssuerId = reader.GetInt32(2),
                Title = reader.GetString(3),
                Image = reader.IsDBNull(4) ? null : reader.GetString(4),
                Description = reader.IsDBNull(5) ? null : reader.GetString(5),
                IssuedOn = reader.IsDBNull(6) ? null : reader.GetString(6),
                AcceptedOn = reader.IsDBNull(7) ? null : reader.GetString(7),
                Hidden = reader.GetInt64(8) != 0,
                ReceivedUtc = reader.GetString(9)
            });
        }

        return badges;
    }

    public async Task SetBadgeHiddenAsync(int badgeId, bool hidden)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE ReceivedBadges SET Hidden = @Hidden WHERE Id = @Id";
        command.Parameters.AddWithValue("@Hidden", hidden ? 1 : 0);
        command.Parameters.AddWithValue("@Id", badgeId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DeleteBadgeAsync(int badgeId)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM ReceivedBadges WHERE Id = @Id";
        command.Parameters.AddWithValue("@Id", badgeId);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<int> StoreBadgeAsync(string noteId, int issuerId, string title, string? image = null, 
        string? description = null, string? issuedOn = null)
    {
        return await UpsertReceivedBadgeAsync(noteId, issuerId, title, image, description, issuedOn);
    }

    // ===== FOLLOWERS MANAGEMENT =====

    public async Task UpsertFollowerAsync(string followerUri, string domain, string? avatarUri = null, 
        string? displayName = null, string? inbox = null, int status = 0)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT INTO Followers (FollowerUri, Domain, AvatarUri, DisplayName, Inbox, Status)
            VALUES (@FollowerUri, @Domain, @AvatarUri, @DisplayName, @Inbox, @Status)
            ON CONFLICT(FollowerUri) DO UPDATE SET 
                Domain = @Domain,
                AvatarUri = @AvatarUri,
                DisplayName = @DisplayName,
                Inbox = @Inbox,
                Status = @Status;
        ";

        command.Parameters.AddWithValue("@FollowerUri", followerUri);
        command.Parameters.AddWithValue("@Domain", domain);
        command.Parameters.AddWithValue("@AvatarUri", avatarUri ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@DisplayName", displayName ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@Inbox", inbox ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@Status", status);

        await command.ExecuteNonQueryAsync();
    }

    public async Task<List<Follower>> GetFollowersAsync()
    {
        var followers = new List<Follower>();

        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT FollowerUri, Domain, AvatarUri, DisplayName, Inbox, Status, CreatedUtc FROM Followers ORDER BY CreatedUtc DESC";

        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            followers.Add(new Follower
            {
                FollowerUri = reader.GetString(0),
                Domain = reader.GetString(1),
                AvatarUri = reader.IsDBNull(2) ? null : reader.GetString(2),
                DisplayName = reader.IsDBNull(3) ? null : reader.GetString(3),
                Inbox = reader.GetString(4),
                Status = reader.GetInt32(5),
                CreatedUtc = reader.GetString(6)
            });
        }

        return followers;
    }

    public async Task DeleteFollowerAsync(string followerUri)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Followers WHERE FollowerUri = @FollowerUri";
        command.Parameters.AddWithValue("@FollowerUri", followerUri);

        await command.ExecuteNonQueryAsync();
    }

    public async Task RemoveFollowerAsync(string followerUri)
    {
        await DeleteFollowerAsync(followerUri);
    }

    public async Task AddFollowerAsync(string followerUri, string domain)
    {
        await UpsertFollowerAsync(followerUri, domain);
    }

    // ===== RECENT POSTS MANAGEMENT =====

    private const int MaxRecentPosts = 10;

    /// <summary>
    /// Stores a recently boosted post. If the NoteId already exists it is updated.
    /// After inserting, trims the table to keep only the last <see cref="MaxRecentPosts"/> entries.
    /// </summary>
    public async Task StoreRecentPostAsync(string noteId, string actorUri, string? actorName,
        string? actorAvatar, string? content, string? summary, string? url, string? mediaUrls, string? publishedUtc)
    {
        using var connection = GetConnection();
        await connection.OpenAsync();

        using var upsert = connection.CreateCommand();
        upsert.CommandText = @"
            INSERT INTO RecentPosts (NoteId, ActorUri, ActorName, ActorAvatar, Content, Summary, Url, MediaUrls, PublishedUtc, BoostedUtc)
            VALUES (@NoteId, @ActorUri, @ActorName, @ActorAvatar, @Content, @Summary, @Url, @MediaUrls, @PublishedUtc, CURRENT_TIMESTAMP)
            ON CONFLICT(NoteId) DO UPDATE SET
                ActorName   = @ActorName,
                ActorAvatar = @ActorAvatar,
                Content     = @Content,
                Summary     = @Summary,
                Url         = @Url,
                MediaUrls   = @MediaUrls,
                PublishedUtc = @PublishedUtc,
                BoostedUtc  = CURRENT_TIMESTAMP;
        ";

        upsert.Parameters.AddWithValue("@NoteId", noteId);
        upsert.Parameters.AddWithValue("@ActorUri", actorUri);
        upsert.Parameters.AddWithValue("@ActorName", (object?)actorName ?? DBNull.Value);
        upsert.Parameters.AddWithValue("@ActorAvatar", (object?)actorAvatar ?? DBNull.Value);
        upsert.Parameters.AddWithValue("@Content", (object?)content ?? DBNull.Value);
        upsert.Parameters.AddWithValue("@Summary", (object?)summary ?? DBNull.Value);
        upsert.Parameters.AddWithValue("@Url", (object?)url ?? DBNull.Value);
        upsert.Parameters.AddWithValue("@MediaUrls", (object?)mediaUrls ?? DBNull.Value);
        upsert.Parameters.AddWithValue("@PublishedUtc", (object?)publishedUtc ?? DBNull.Value);

        await upsert.ExecuteNonQueryAsync();

        // Trim to keep only the most recent N posts
        using var trim = connection.CreateCommand();
        trim.CommandText = @"
            DELETE FROM RecentPosts WHERE Id NOT IN (
                SELECT Id FROM RecentPosts ORDER BY BoostedUtc DESC LIMIT @Limit
            );
        ";
        trim.Parameters.AddWithValue("@Limit", MaxRecentPosts);
        await trim.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Returns the most recent boosted posts, newest first.
    /// </summary>
    public async Task<List<RecentPost>> GetRecentPostsAsync(int limit = 10)
    {
        var posts = new List<RecentPost>();

        using var connection = GetConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT Id, NoteId, ActorUri, ActorName, ActorAvatar, Content, Summary, Url, MediaUrls, PublishedUtc, BoostedUtc
            FROM RecentPosts
            ORDER BY BoostedUtc DESC
            LIMIT @Limit;
        ";
        command.Parameters.AddWithValue("@Limit", limit);

        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            posts.Add(new RecentPost
            {
                Id = reader.GetInt32(0),
                NoteId = reader.GetString(1),
                ActorUri = reader.GetString(2),
                ActorName = reader.IsDBNull(3) ? null : reader.GetString(3),
                ActorAvatar = reader.IsDBNull(4) ? null : reader.GetString(4),
                Content = reader.IsDBNull(5) ? null : reader.GetString(5),
                Summary = reader.IsDBNull(6) ? null : reader.GetString(6),
                Url = reader.IsDBNull(7) ? null : reader.GetString(7),
                MediaUrls = reader.IsDBNull(8) ? null : reader.GetString(8),
                PublishedUtc = reader.IsDBNull(9) ? null : reader.GetString(9),
                BoostedUtc = reader.GetString(10)
            });
        }

        return posts;
    }

    // ===== USER SETTINGS MANAGEMENT =====

    /// <summary>Gets the normalized public tags stored for this profile.</summary>
    /// <returns>Tags without hash prefixes, sorted alphabetically.</returns>
    public async Task<IReadOnlyList<string>> GetProfileTagsAsync()
    {
        if (!HasUserScope || Path.GetFullPath(DbPath) != Path.GetFullPath(LocalDbService.GetDbPath($"{_domain}_{_userSlug}.db")))
            return Array.Empty<string>();

        using var connection = GetConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Tag FROM ProfileTags ORDER BY Tag;";
        using var reader = await command.ExecuteReaderAsync();
        var tags = new List<string>();
        while (await reader.ReadAsync())
            tags.Add(reader.GetString(0));
        return tags;
    }

    public async Task UpsertSettingsAsync(string? actorUsername = null, string? actorBio = null, 
        string? actorAvatarUrl = null, string? uiTheme = null, bool? skipReplies = null, bool? showRecentPosts = null,
        string? profileTags = null)
    {
        var tags = profileTags == null ? null : ProfileTags.Parse(profileTags);
        var mirrorProfileDetails = tags != null || actorUsername != null || actorAvatarUrl != null;
        using var connection = GetConnection();
        await connection.OpenAsync();

        if (mirrorProfileDetails)
        {
            var domainDb = _domainDb ?? new DomainScopedDb(_domain);
            if (!HasUserScope || Path.GetFullPath(DbPath) == Path.GetFullPath(domainDb.DbPath))
                throw new InvalidOperationException("Profile details require a user database.");

            using var attach = connection.CreateCommand();
            attach.CommandText = "ATTACH DATABASE @Path AS domainIndex;";
            attach.Parameters.AddWithValue("@Path", domainDb.DbPath);
            await attach.ExecuteNonQueryAsync();
        }
        using var transaction = connection.BeginTransaction();

        if (tags != null)
        {
            using var check = connection.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = "SELECT COUNT(*) FROM domainIndex.Users WHERE Slug = @Slug AND DeletedUtc IS NULL;";
            check.Parameters.AddWithValue("@Slug", _userSlug);
            if (Convert.ToInt64(await check.ExecuteScalarAsync()) != 1)
                throw new InvalidOperationException("Cannot save tags for a missing or deleted profile.");

            using var clear = connection.CreateCommand();
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM main.ProfileTags; DELETE FROM domainIndex.ProfileTags WHERE UserSlug = @Slug;";
            clear.Parameters.AddWithValue("@Slug", _userSlug);
            await clear.ExecuteNonQueryAsync();
            foreach (var tag in tags)
            {
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO main.ProfileTags (Tag) VALUES (@Tag);
                    INSERT INTO domainIndex.ProfileTags (UserSlug, Tag, DisplayName, AvatarUrl)
                    VALUES (@Slug, @Tag,
                        COALESCE(@DisplayName, (SELECT ActorUsername FROM main.Settings WHERE Id = 1),
                            (SELECT DisplayName FROM domainIndex.Users WHERE Slug = @Slug AND DeletedUtc IS NULL)),
                        COALESCE(@AvatarUrl, (SELECT ActorAvatarUrl FROM main.Settings WHERE Id = 1)));
                    """;
                insert.Parameters.AddWithValue("@Tag", tag);
                insert.Parameters.AddWithValue("@Slug", _userSlug);
                insert.Parameters.AddWithValue("@DisplayName", (object?)actorUsername ?? DBNull.Value);
                insert.Parameters.AddWithValue("@AvatarUrl", (object?)actorAvatarUrl ?? DBNull.Value);
                await insert.ExecuteNonQueryAsync();
            }
        }
        else if (mirrorProfileDetails)
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE domainIndex.ProfileTags
                SET DisplayName = COALESCE(@DisplayName, (SELECT ActorUsername FROM main.Settings WHERE Id = 1)),
                    AvatarUrl = COALESCE(@AvatarUrl, (SELECT ActorAvatarUrl FROM main.Settings WHERE Id = 1))
                WHERE UserSlug = @Slug;
                """;
            update.Parameters.AddWithValue("@Slug", _userSlug);
            update.Parameters.AddWithValue("@DisplayName", (object?)actorUsername ?? DBNull.Value);
            update.Parameters.AddWithValue("@AvatarUrl", (object?)actorAvatarUrl ?? DBNull.Value);
            await update.ExecuteNonQueryAsync();
        }

        // Build the SET clauses dynamically — only update fields the caller explicitly provided
        var setClauses = new List<string>();
        if (actorUsername != null) setClauses.Add("ActorUsername = @ActorUsername");
        if (actorBio != null) setClauses.Add("ActorBio = @ActorBio");
        if (actorAvatarUrl != null) setClauses.Add("ActorAvatarUrl = @ActorAvatarUrl");
        if (uiTheme != null) setClauses.Add("UiTheme = @UiTheme");
        if (skipReplies != null) setClauses.Add("SkipReplies = @SkipReplies");
        if (showRecentPosts != null) setClauses.Add("ShowRecentPosts = @ShowRecentPosts");
        setClauses.Add("UpdatedUtc = CURRENT_TIMESTAMP");

        var updateSet = string.Join(",\n                ", setClauses);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $@"
            INSERT INTO Settings (Id, ActorUsername, ActorBio, ActorAvatarUrl, UiTheme, SkipReplies, ShowRecentPosts, CreatedUtc, UpdatedUtc)
            VALUES (1, @InsertActorUsername, @InsertActorBio, @InsertActorAvatarUrl, @InsertUiTheme, @InsertSkipReplies, @InsertShowRecentPosts, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP)
            ON CONFLICT(Id) DO UPDATE SET
                {updateSet};
        ";

        // INSERT defaults: use provided value or fall back to sensible defaults
        command.Parameters.AddWithValue("@InsertActorUsername", actorUsername ?? "username");
        command.Parameters.AddWithValue("@InsertActorBio", (object?)actorBio ?? DBNull.Value);
        command.Parameters.AddWithValue("@InsertActorAvatarUrl", (object?)actorAvatarUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("@InsertUiTheme", uiTheme ?? "theme-default.css");
        command.Parameters.AddWithValue("@InsertSkipReplies", skipReplies == true ? 1 : 0);
        command.Parameters.AddWithValue("@InsertShowRecentPosts", showRecentPosts != false ? 1 : 0);

        // UPDATE params: only added when the caller provided a non-null value
        if (actorUsername != null) command.Parameters.AddWithValue("@ActorUsername", actorUsername);
        if (actorBio != null) command.Parameters.AddWithValue("@ActorBio", actorBio);
        if (actorAvatarUrl != null) command.Parameters.AddWithValue("@ActorAvatarUrl", actorAvatarUrl);
        if (uiTheme != null) command.Parameters.AddWithValue("@UiTheme", uiTheme);
        if (skipReplies != null) command.Parameters.AddWithValue("@SkipReplies", skipReplies.Value ? 1 : 0);
        if (showRecentPosts != null) command.Parameters.AddWithValue("@ShowRecentPosts", showRecentPosts.Value ? 1 : 0);

        await command.ExecuteNonQueryAsync();
        transaction.Commit();
    }
}
