using Microsoft.Data.Sqlite;

namespace Ncw.Agent.Storage;

/// <summary>可归因给数据库文件本身的启动 / 接管失败类别;只包含界面能给用户可操作解释的类别。</summary>
public enum DatabaseFailureKind
{
    /// <summary>文件被另一个进程或 OS 文件锁占用。</summary>
    Locked,

    /// <summary>权限、只读或路径不可打开。</summary>
    Access,

    /// <summary>数据库损坏,或根本不是 SQLite 数据库。</summary>
    Corrupt,

    /// <summary>底层磁盘 I/O 错误。</summary>
    Io,

    /// <summary>磁盘已满。</summary>
    Full,
}

/// <summary>把 SQLite / 文件系统异常映射成稳定的 <see cref="DatabaseFailureKind"/>;不认识的一律返回 null,不猜。</summary>
public static class DatabaseFailureClassifier
{
    internal const int LockTimeoutSeconds = 2;

    private const int SqlitePerm = 3;
    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;
    private const int SqliteReadOnly = 8;
    private const int SqliteIoErr = 10;
    private const int SqliteCorrupt = 11;
    private const int SqliteFull = 13;
    private const int SqliteCantOpen = 14;
    private const int SqliteNotADb = 26;

    /// <summary>尝试把异常归因到数据库文件本身;约束冲突等和启动文件故障无关的 SQLite 错误返回 null。</summary>
    public static DatabaseFailureKind? Classify(Exception error)
    {
        if (FindSqlite(error) is { } sqlite)
        {
            if (sqlite.SqliteErrorCode == SqliteIoErr)
            {
                // SQLITE_IOERR 的扩展码区分「锁 / 权限」和真正的磁盘 I/O;Windows 上旧进程占用经常表现成前者,
                // 只按主码看会退回到一句无法操作的 disk I/O error(SQLite 头文件里的扩展子码,低 8 位是主码)。
                return ((sqlite.SqliteExtendedErrorCode >> 8) & 0xff) switch
                {
                    8 or 9 or 14 or 15 => DatabaseFailureKind.Locked, // IOERR_UNLOCK / RDLOCK / CHECKRESERVEDLOCK / LOCK
                    13 => DatabaseFailureKind.Access, // IOERR_ACCESS
                    _ => DatabaseFailureKind.Io,
                };
            }

            return sqlite.SqliteErrorCode switch
            {
                SqliteBusy or SqliteLocked => DatabaseFailureKind.Locked,
                SqlitePerm or SqliteReadOnly or SqliteCantOpen => DatabaseFailureKind.Access,
                SqliteCorrupt or SqliteNotADb => DatabaseFailureKind.Corrupt,
                SqliteFull => DatabaseFailureKind.Full,
                _ => null,
            };
        }

        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is UnauthorizedAccessException)
            {
                return DatabaseFailureKind.Access;
            }

            if (current is IOException io && SharingViolation(io))
            {
                return DatabaseFailureKind.Locked;
            }
        }

        return null;
    }

    /// <summary>找出异常链里的 SQLite 错误(迁移层常把它包在 <see cref="StorageException"/> 里),用于诊断日志。</summary>
    public static SqliteException? FindSqlite(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite)
            {
                return sqlite;
            }
        }

        return null;
    }

    private static bool SharingViolation(IOException error) =>
        OperatingSystem.IsWindows() && ((error.HResult & 0xFFFF) is 32 or 33 or 212);
}
