using Microsoft.Data.Sqlite;
using Ncw.Agent.Storage;

namespace Ncw.Agent.Storage.Tests;

public sealed class DatabaseTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ncws-{Guid.NewGuid():N}");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static long Count(SqliteConnection c, string sql)
    {
        using var command = c.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var command = c.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>1–37 是 2.x 原样的迁移,38 起是 3.0 的;版本号连续。</summary>
    private const int Latest = 40;

    [Fact]
    public void Migrations_are_the_37_from_2x_then_3x_and_contiguous()
    {
        Assert.Equal(Latest, AgentDatabase.LatestVersion);
        Assert.Equal("core", AgentDatabase.Migrations[0].Name);
        Assert.Equal("message-fts-rowid", AgentDatabase.Migrations[36].Name);
        Assert.Equal("controller-trust", AgentDatabase.Migrations[37].Name);
        Assert.Equal("message-meta", AgentDatabase.Migrations[38].Name);
        Assert.Equal("workflows", AgentDatabase.Migrations[39].Name);
    }

    [Fact]
    public void Fresh_database_gets_full_2x_schema_and_reopening_is_idempotent()
    {
        using (var db = AgentDatabase.Open(_root))
        {
            Assert.Equal(Latest, db.UserVersion());
            Assert.Equal(Latest, Count(db.Connection, "SELECT count(*) FROM migrations"));
            Assert.Equal(1, Count(db.Connection, "SELECT count(*) FROM sqlite_master WHERE name = 'workspaces'"));
            Assert.Equal(1, Count(db.Connection, "PRAGMA foreign_keys"));
            Assert.Equal("wal", (string)AgentDatabaseTestHelpers.Scalar(db.Connection, "PRAGMA journal_mode")!);
        }

        using var again = AgentDatabase.Open(_root);
        Assert.Equal(Latest, Count(again.Connection, "SELECT count(*) FROM migrations"));
    }

    [Fact]
    public void Newer_database_is_refused()
    {
        using (var db = AgentDatabase.Open(_root))
        {
            Exec(db.Connection, "INSERT INTO migrations (version, name, applied_at) VALUES (99, 'from-the-future', 0)");
        }

        Assert.Throws<StorageException>(() => AgentDatabase.Open(_root));
    }

    /// <summary>直接接管一个停在 2.x 中间版本的库:补跑剩下的迁移,并按第 29 条重建全文索引。</summary>
    [Fact]
    public void Old_2x_database_is_upgraded_and_v29_reindexes_existing_messages()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, AgentDatabase.FileName);
        using (var legacy = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            legacy.Open();
            Exec(legacy, "CREATE TABLE migrations (version INTEGER PRIMARY KEY, name TEXT NOT NULL, applied_at INTEGER NOT NULL)");
            foreach (var m in AgentDatabase.Migrations.Where(m => m.Version <= 20))
            {
                Exec(legacy, m.Sql);
                Exec(legacy, $"INSERT INTO migrations VALUES ({m.Version}, '{m.Name}', 0)");
            }

            Exec(legacy, "PRAGMA user_version = 20");
            Exec(legacy, """
                INSERT INTO sessions (id, workspace_id, title, model, mode, thinking, root_path_at_creation, status, archived, created_at, updated_at, json)
                VALUES ('s1', 'ws1', '旧会话', 'm', 'code', 'auto', '/tmp', 'idle', 0, 0, 0, '{}')
                """);
            Exec(legacy, """
                INSERT INTO messages (id, session_id, ordinal, role, parts, schema_version, created_at)
                VALUES ('m1', 's1', 0, 'user', '[{"type":"text","text":"重构 avalonia 外壳"}]', 1, 0)
                """);
        }

        using var db = AgentDatabase.Open(_root);

        Assert.Equal(Latest, db.UserVersion());
        Assert.Equal(1, Count(db.Connection, "SELECT count(*) FROM messages_fts WHERE messages_fts MATCH 'avalonia'"));
        Assert.Equal(1, Count(db.Connection, "SELECT count(*) FROM messages_fts_rowid WHERE message_id = 'm1'"));
    }


    [Fact]
    public void Wal_left_by_a_process_kill_is_recovered_on_the_next_open()
    {
        var source = Path.Combine(_root, "source");
        var copy = Path.Combine(_root, "copy");
        Directory.CreateDirectory(copy);
        var db = AgentDatabase.Open(source); // 先不关闭:复制的那一刻相当于进程被杀,已提交的写还在 WAL 里
        Exec(db.Connection, "INSERT INTO kv (key, json) VALUES ('wal-survivor', '{}')");
        var sourceDb = Path.Combine(source, AgentDatabase.FileName);
        Assert.True(File.Exists(sourceDb + "-wal"));
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            if (File.Exists(sourceDb + suffix))
            {
                File.Copy(sourceDb + suffix, Path.Combine(copy, AgentDatabase.FileName + suffix));
            }
        }

        db.Dispose(); // 只清理本测试的连接;副本保持「主库 + WAL/SHM 残留」的形态

        using var reopened = AgentDatabase.Open(copy);

        Assert.Equal(1, Count(reopened.Connection, "SELECT count(*) FROM kv WHERE key = 'wal-survivor'"));
    }

    [Fact]
    public void Sqlite_startup_errors_are_classified_into_stable_kinds_even_when_migration_wraps_them()
    {
        Assert.Equal(DatabaseFailureKind.Locked, DatabaseFailureClassifier.Classify(new SqliteException("locked", 5, 5)));
        Assert.Equal(DatabaseFailureKind.Locked, DatabaseFailureClassifier.Classify(new SqliteException("busy", 6, 6)));
        Assert.Equal(DatabaseFailureKind.Access, DatabaseFailureClassifier.Classify(new SqliteException("readonly", 8, 8)));
        Assert.Equal(DatabaseFailureKind.Access, DatabaseFailureClassifier.Classify(new SqliteException("cantopen", 14, 14)));
        Assert.Equal(DatabaseFailureKind.Corrupt, DatabaseFailureClassifier.Classify(new SqliteException("corrupt", 11, 11)));
        Assert.Equal(DatabaseFailureKind.Corrupt, DatabaseFailureClassifier.Classify(new SqliteException("notadb", 26, 26)));
        Assert.Equal(DatabaseFailureKind.Io, DatabaseFailureClassifier.Classify(new SqliteException("io", 10, 10)));
        Assert.Equal(DatabaseFailureKind.Locked, DatabaseFailureClassifier.Classify(new SqliteException("io lock", 10, 10 | (15 << 8))));
        Assert.Equal(DatabaseFailureKind.Access, DatabaseFailureClassifier.Classify(new SqliteException("io access", 10, 10 | (13 << 8))));
        Assert.Equal(DatabaseFailureKind.Full, DatabaseFailureClassifier.Classify(new SqliteException("full", 13, 13)));
        Assert.Equal(DatabaseFailureKind.Locked,
            DatabaseFailureClassifier.Classify(new StorageException("migration failed", new SqliteException("busy", 5, 5))));
        Assert.Null(DatabaseFailureClassifier.Classify(new SqliteException("constraint", 19, 19)));
    }

    [Fact]
    public void A_write_lock_fails_after_a_bounded_wait_instead_of_repeating_for_the_ado_default_timeout()
    {
        SeedLegacy(20);
        var path = Path.Combine(_root, AgentDatabase.FileName);
        using var blocker = new SqliteConnection($"Data Source={path};Pooling=False");
        blocker.Open();
        Exec(blocker, "BEGIN IMMEDIATE");
        var started = Environment.TickCount64;

        var error = Record.Exception(() => AgentDatabase.Open(_root));

        var elapsed = TimeSpan.FromMilliseconds(Environment.TickCount64 - started);
        Assert.True(elapsed < TimeSpan.FromSeconds(10), $"locked open took {elapsed}");
        var sqlite = error switch
        {
            SqliteException direct => direct,
            StorageException { InnerException: SqliteException wrapped } => wrapped,
            _ => null,
        };
        Assert.NotNull(sqlite);
        Assert.Contains(sqlite.SqliteErrorCode, new[] { 5, 6 });
    }

    [Fact]
    public void A_damaged_database_file_is_classified_as_corrupt()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, AgentDatabase.FileName), "this is not a sqlite database");

        var error = Record.Exception(() => AgentDatabase.Open(_root));

        Assert.Equal(DatabaseFailureKind.Corrupt, DatabaseFailureClassifier.Classify(error!));
    }

    private void SeedLegacy(int throughVersion)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, AgentDatabase.FileName);
        using var legacy = new SqliteConnection($"Data Source={path};Pooling=False");
        legacy.Open();
        Exec(legacy, "PRAGMA journal_mode = WAL");
        Exec(legacy, "CREATE TABLE migrations (version INTEGER PRIMARY KEY, name TEXT NOT NULL, applied_at INTEGER NOT NULL)");
        foreach (var migration in AgentDatabase.Migrations.Where(m => m.Version <= throughVersion))
        {
            Exec(legacy, migration.Sql);
            Exec(legacy, $"INSERT INTO migrations VALUES ({migration.Version}, '{migration.Name}', 0)");
        }

        Exec(legacy, $"PRAGMA user_version = {throughVersion}");
    }

    [Theory]
    [InlineData("""[{"type":"text","text":"a"},{"type":"thinking","text":"b"}]""", "a\nb")]
    [InlineData("""[{"type":"tool_call","name":"Read","input":{"path":"x"}}]""", "Read\n{\"path\":\"x\"}")]
    [InlineData("""[{"type":"tool_result","output":{"content":"ok"}},{"type":"subagent","summary":"done"}]""", "ok\ndone")]
    [InlineData("""[{"type":"error","error":{"message":"boom"}},{"type":"image"},42]""", "boom")]
    [InlineData("""{"not":"an array"}""", "")]
    [InlineData("not json", "")]
    public void Searchable_text_matches_2x_rules(string parts, string expected)
    {
        Assert.Equal(expected, MessageFts.SearchableText(parts));
    }
}

internal static class AgentDatabaseTestHelpers
{
    public static object? Scalar(SqliteConnection c, string sql)
    {
        using var command = c.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
