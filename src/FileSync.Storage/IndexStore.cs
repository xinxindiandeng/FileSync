using System.Collections.Concurrent;
using FileSync.Core;
using Microsoft.Data.Sqlite;

namespace FileSync.Storage;

/// <summary>
/// 索引库入口（STOR-M01）：打开连接、跑迁移、提供 <c>BEGIN IMMEDIATE</c>。
///
/// 单写连接（D1-01）：M01 只有一个连接；M03 的异步批量写会在其上加
/// <c>SemaphoreSlim(1)</c> 串行化——现在还没有异步写方法，加锁只会是死代码。
/// 查询方法（STOR-M02）以 <c>partial</c> 的另一个文件加进来，保持每个文件都在可控行数内。
/// </summary>
public sealed partial class IndexStore : IDisposable
{
    /// <summary>
    /// 同一索引库的写闸（按库路径），进程内共享。实例级闸只能管住自己那条连接；
    /// Host 里不同组件各 <see cref="Open"/> 一次，实例级闸等于没有。
    /// 闸本身不在 <see cref="Dispose"/> 里释放：它是共享的，先关的实例不能把后开的废掉。
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly SqliteConnection _write;
    private bool _disposed;

    private IndexStore(SqliteConnection write, SemaphoreSlim writeGate)
    {
        _write = write;
        WriteGate = writeGate;
    }

    /// <summary>
    /// 同程序集内的共享写入口（JournalStore / EntryBatchWriter 用）。
    /// 不允许绕过 <see cref="WriteGate"/> 直接开事务，否则"单写连接"就名存实亡。
    /// </summary>
    internal SqliteConnection Connection => _write;

    /// <summary>全库（同路径）唯一写锁。批写、journal、冲突等所有写入口都过它。</summary>
    internal SemaphoreSlim WriteGate { get; }

    /// <summary>
    /// 打开（或创建）索引库并设好固定 PRAGMA。打不开 → <see cref="StorageException"/>。
    /// 不替调用方建目录：数据目录的生命周期属于 Host 组合根。
    /// </summary>
    public static IndexStore Open(string dbPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // 单写者 + 测试会立刻删目录：池化只会让文件句柄多活一会儿。
            Pooling = false,
            // 与 busy_timeout 对齐，避免连接层和 SQLite 层各等一个不同的超时。
            DefaultTimeout = 30,
        }.ToString();

        var writeGate = Gates.GetOrAdd(dbPath, _ => new SemaphoreSlim(1, 1));
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            ApplyPragmas(connection);
            return new IndexStore(connection, writeGate);
        }
        catch (SqliteException ex)
        {
            connection.Dispose();
            throw new StorageException($"打开索引失败：{PathGuard.SanitizeForLog(dbPath)}", ex);
        }
    }

    /// <summary>
    /// 把库迁移到 <see cref="Migrator.CurrentVersion"/>。库版本高于代码 → 拒绝启动（D1-07）。
    /// 幂等：已是最新版直接返回。
    /// </summary>
    public void Migrate() => Migrator.Migrate(_write);

    /// <summary>
    /// 取写事务。显式 <c>BEGIN IMMEDIATE</c>（D1-02）：先拿写锁再干活，
    /// 不允许读事务在提交时隐式升级——那正是 <c>SQLITE_BUSY</c> 扩散的根源。
    /// 忙等由 <c>busy_timeout=30000</c> 处理，超时 → <see cref="StorageException"/>。
    /// </summary>
    public SqliteTransaction BeginImmediate()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            return _write.BeginTransaction(deferred: false);
        }
        catch (SqliteException ex)
        {
            throw new StorageException("获取写事务失败（可能被其他进程占用超过 30 秒）", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _write.Dispose();
    }

    /// <summary>
    /// 固定 PRAGMA，全部集中在打开处（不散落到各查询里）。
    /// 文档写"4 条"是旧数字，以清单的 5 条为准，其中 WAL 决定崩溃一致性、cache_size 对应内存预算。
    /// </summary>
    private static void ApplyPragmas(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous  = NORMAL;
            PRAGMA busy_timeout = 30000;
            PRAGMA foreign_keys = ON;
            PRAGMA cache_size   = -65536;
            """;
        command.ExecuteNonQuery();
    }
}

/// <summary>
/// <c>PRAGMA user_version</c> 阶梯迁移。每一版一个私有方法，DDL 全部 <c>IF NOT EXISTS</c>，
/// 因此重复执行不会改变已有库（幂等）；版本号只在 DDL 成功后随事务提交。
/// 不引迁移框架：这里只有一条向前的阶梯，一个整数比一张迁移表更难写错。
/// </summary>
public static class Migrator
{
    /// <summary>本程序期望的库版本。加一版 = 加一个 <c>case</c> 和一个 <c>V*Schema</c> 常量。</summary>
    public const int CurrentVersion = 7;

    public static void Migrate(SqliteConnection connection)
    {
        var current = ReadUserVersion(connection);

        if (current > CurrentVersion)
        {
            // D1-07：旧程序碰上新库会读错数据，宁可不启动。
            throw new StorageException($"索引版本 {current} 高于程序支持的 {CurrentVersion}，拒绝启动");
        }

        for (var target = current + 1; target <= CurrentVersion; target++)
        {
            try
            {
                using var transaction = connection.BeginTransaction();
                Apply(connection, transaction, target);

                using var setVersion = connection.CreateCommand();
                setVersion.Transaction = transaction;
                setVersion.CommandText = $"PRAGMA user_version = {target}"; // PRAGMA 不接受参数
                setVersion.ExecuteNonQuery();

                transaction.Commit();
            }
            catch (SqliteException ex)
            {
                throw new StorageException($"索引迁移到版本 {target} 失败", ex);
            }
        }
    }

    private static void Apply(SqliteConnection connection, SqliteTransaction transaction, int version)
    {
        var sql = version switch
        {
            1 => V1Schema,
            2 => V2Schema,
            3 => V3Schema,
            4 => V4Schema,
            5 => V5Schema,
            6 => V6Schema,
            7 => V7Schema,
            _ => throw new StorageException($"没有版本 {version} 的迁移步骤"),
        };

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static int ReadUserVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 架构 §5.2/5.3 的完整 schema。一次建全，避免 M02/M03/M08/M09 各自再改表。
    /// 路径不入库：<c>entry</c> 只存 <c>(parent_id, name)</c>，这是 USN 重命名 O(1) 的前提。
    /// </summary>
    private const string V1Schema = """
        CREATE TABLE IF NOT EXISTS entry (
          id            INTEGER PRIMARY KEY,
          parent_id     INTEGER NOT NULL,
          name          TEXT    NOT NULL,
          type          INTEGER NOT NULL,
          size          INTEGER NOT NULL,
          mtime_utc     INTEGER NOT NULL,
          fs_file_id    BLOB,
          version       BLOB    NOT NULL,
          deleted       INTEGER NOT NULL DEFAULT 0,
          seq           INTEGER NOT NULL,
          block_size    INTEGER NOT NULL,
          UNIQUE(parent_id, name)
        );
        CREATE INDEX IF NOT EXISTS ix_entry_seq ON entry(seq);
        CREATE INDEX IF NOT EXISTS ix_entry_fsid ON entry(fs_file_id);
        CREATE INDEX IF NOT EXISTS ix_entry_parent ON entry(parent_id);

        CREATE TABLE IF NOT EXISTS block (
          entry_id INTEGER NOT NULL,
          idx      INTEGER NOT NULL,
          off      INTEGER NOT NULL,
          len      INTEGER NOT NULL,
          hash     BLOB    NOT NULL,
          PRIMARY KEY(entry_id, idx)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_block_hash8 ON block(substr(hash,1,8));

        CREATE TABLE IF NOT EXISTS folder (
          id           TEXT PRIMARY KEY,
          label        TEXT NOT NULL,
          local_path   TEXT NOT NULL,
          type         INTEGER NOT NULL,
          block_policy INTEGER NOT NULL,
          index_id     BLOB NOT NULL,
          paused       INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS peer_folder_state (
          folder_id       TEXT NOT NULL,
          device_id       BLOB NOT NULL,
          remote_seq      INTEGER NOT NULL,
          remote_index_id BLOB NOT NULL,
          PRIMARY KEY(folder_id, device_id)
        );

        CREATE TABLE IF NOT EXISTS journal (
          id         INTEGER PRIMARY KEY,
          folder_id  TEXT NOT NULL,
          entry_id   INTEGER,
          action     INTEGER NOT NULL,
          state      INTEGER NOT NULL,
          attempts   INTEGER NOT NULL DEFAULT 0,
          not_before INTEGER NOT NULL DEFAULT 0,
          payload    BLOB
        );
        CREATE INDEX IF NOT EXISTS ix_journal_todo ON journal(state, not_before);

        CREATE TABLE IF NOT EXISTS conflict (
          id           INTEGER PRIMARY KEY,
          folder_id    TEXT NOT NULL,
          path         TEXT NOT NULL,
          loser_path   TEXT NOT NULL,
          detected_utc INTEGER NOT NULL,
          resolved     INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS path_cache (
          entry_id  INTEGER PRIMARY KEY,
          full_path TEXT NOT NULL
        );
        """;

    /// <summary>
    /// V2：<c>journal.last_error</c>。架构 §5.3 的 journal 没有错误列，但 STOR-M08 的
    /// <c>SettleAsync</c> 明确要持久化 <c>error</c> —— 没有列，这个参数就只能丢进日志，
    /// 死信原因无法在 Web/CLI 里看到。SQLite 的 ADD COLUMN 是 O(1)，不重写表。
    /// </summary>
    private const string V2Schema = """
        ALTER TABLE journal ADD COLUMN last_error TEXT;
        """;

    /// <summary>
    /// V3：文件异常与隔离（§11.5）。<c>stale</c>=不可读但未删除、<c>blocked</c>=隔离中禁推送；
    /// 两者分开是因为"读不到"和"被隔离"的解除条件不同（前者 ACL 恢复即可，后者要走 resolve）。
    /// </summary>
    private const string V3Schema = """
        CREATE TABLE IF NOT EXISTS file_failure (
          id             INTEGER PRIMARY KEY,
          folder_id      TEXT    NOT NULL,
          rel_path       TEXT    NOT NULL,
          file_id        INTEGER,
          code           TEXT    NOT NULL,
          phase          TEXT    NOT NULL,
          attempts       INTEGER NOT NULL DEFAULT 0,
          first_seen_utc INTEGER NOT NULL,
          last_seen_utc  INTEGER NOT NULL,
          next_retry_utc INTEGER,
          state          TEXT    NOT NULL,
          detail         TEXT
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_failure ON file_failure(folder_id, rel_path, code);
        CREATE INDEX IF NOT EXISTS ix_failure_due ON file_failure(state, next_retry_utc);

        ALTER TABLE entry ADD COLUMN stale INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE entry ADD COLUMN blocked INTEGER NOT NULL DEFAULT 0;
        """;

    /// <summary>
    /// V4：<c>meta</c> 标量表，首个用途是 <c>next_entry_id</c>。
    ///
    /// 为什么不用 <c>MAX(id)+1</c>：id 一旦被 <c>block</c> / <c>path_cache</c> / <c>journal</c> 引用，
    /// 复用就意味着"旧文件的块挂到新文件上"。用 <c>MAX(id)+1</c> 时，只要有人硬删除最大的那行
    /// （清理脚本、测试、将来的人工修复），下一个新文件就会拿到刚释放的 id。
    /// 单独发号器只会向前走，空洞无所谓，复用是事故。
    ///
    /// 回填语句覆盖两种库：新建库（entry 为空 → 保持 1）与 V3 升级库（entry 已有行 → max+1）。
    /// </summary>
    private const string V4Schema = """
        CREATE TABLE IF NOT EXISTS meta (
          key   TEXT    PRIMARY KEY,
          value INTEGER NOT NULL
        ) WITHOUT ROWID;

        INSERT OR IGNORE INTO meta(key, value) VALUES ('next_entry_id', 1);

        UPDATE meta
           SET value = (SELECT COALESCE(MAX(id), 0) + 1 FROM entry)
         WHERE key = 'next_entry_id'
           AND value < (SELECT COALESCE(MAX(id), 0) + 1 FROM entry);

        -- 根条目指针。没它就是"每个文件夹的根 = (parent_id 0, name = folder.id)"，
        -- 每次查根都要在 entry 里按名探测一次；存下来只是一次 O(1) 读，且不与 entry 重复存数据。
        ALTER TABLE folder ADD COLUMN root_entry_id INTEGER NOT NULL DEFAULT 0;
        """;

    /// <summary>
    /// V5：<c>entry.folder_id</c>（ADR-016）。
    ///
    /// 为什么加列而不是每次走递归 CTE：**子树永不跨文件夹**是这套设计的不变量
    /// （根条目按 <c>folder.id</c> 命名，<c>UNIQUE(parent_id,name)</c> 天然按树隔离，没有任何
    /// 一条路径会把子树搬到另一棵树）。既然它是不变量，冗余就没有"漂移"风险，只有收益：
    /// 状态查询从"每次遍历整棵子树"变成一次索引查找。反过来说，若哪天要做"跨文件夹移动"，
    /// 这条冗余就必须配一个搬迁动作 —— 所以把它写进 ADR，而不是留在脑子里。
    ///
    /// 回填两段：
    /// 1. 根条目按 <c>folder.root_entry_id</c> 直接认领（旧库有指针，不用猜）；
    /// 2. 其余行从根出发按 <c>parent_id</c> 递归展开。
    /// <c>depth &lt; 512</c> 是环路保险：父指针一旦被写坏成环，递归 CTE 会一直跑到内存耗尽，
    /// 而"深度 512 的目录树"在 Windows 上已超过 MAX_PATH 数倍，截断不会漏掉真实数据。
    /// </summary>
    private const string V5Schema = """
        ALTER TABLE entry ADD COLUMN folder_id TEXT NOT NULL DEFAULT '';

        CREATE INDEX IF NOT EXISTS ix_entry_folder ON entry(folder_id, deleted, type);

        UPDATE entry
           SET folder_id = (SELECT f.id FROM folder f WHERE f.root_entry_id = entry.id)
         WHERE folder_id = ''
           AND EXISTS (SELECT 1 FROM folder f WHERE f.root_entry_id = entry.id);

        WITH RECURSIVE tree(folder_id, id, depth) AS (
          SELECT f.id, f.root_entry_id, 0 FROM folder f WHERE f.root_entry_id <> 0
          UNION ALL
          SELECT t.folder_id, e.id, t.depth + 1
            FROM entry e JOIN tree t ON e.parent_id = t.id
           WHERE t.depth < 512
        )
        UPDATE entry SET folder_id = t.folder_id
          FROM tree t
         WHERE entry.id = t.id AND entry.folder_id = '';
        """;

    /// <summary>
    /// V6：冲突两侧证据。旧表只有路径与时间，UI 只能展示"哪里冲突了"，
    /// 说不出"两边各是什么（设备/大小/时间/全文哈希）"。
    ///
    /// 哈希存 BLOB（32 字节）而不是 HEX 文本：HEX 翻倍占空间，且比较/展示都可在读取时再做。
    /// <c>local_*</c> 是**改名前的败方**，<c>remote_*</c> 是**胜方**；不是"本地/远端"的字面方向，
    /// 而是"被改名的一方/保留原名的一方"，两端读同一行时含义一致。
    /// </summary>
    private const string V6Schema = """
        ALTER TABLE conflict ADD COLUMN local_device TEXT NOT NULL DEFAULT '';
        ALTER TABLE conflict ADD COLUMN local_size INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE conflict ADD COLUMN local_mtime_utc INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE conflict ADD COLUMN local_hash BLOB;
        ALTER TABLE conflict ADD COLUMN remote_device TEXT NOT NULL DEFAULT '';
        ALTER TABLE conflict ADD COLUMN remote_size INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE conflict ADD COLUMN remote_mtime_utc INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE conflict ADD COLUMN remote_hash BLOB;
        """;

    /// <summary>
    /// V7：删掉 <c>path_cache</c>（审计 P1-5）。
    ///
    /// 它从 V1 就存在，但**全库没有任何 INSERT**：只有两处 <c>SELECT entry_id FROM path_cache</c>。
    /// 于是 <c>StaleMarker</c> 的置位与 <c>ResolveAsync</c> 的清位恒更新 0 行 —— 静默失效，
    /// 连测试都必须手工 <c>INSERT INTO path_cache</c> 才能让断言成立（这就是它被发现的线索）。
    ///
    /// 修法不是在写入侧补 INSERT（那要给每次改名加一条 upsert，换来的只是省下 O(深度) 次点查），
    /// 而是**删掉这张表**：路径按 <c>(parent_id, name)</c> 逐段下探，见 <c>IndexStore.Paths.cs</c>。
    ///
    /// 旧版本是向前阶梯，V1 里那句 <c>CREATE TABLE path_cache</c> 保持原样不动
    /// （改历史迁移 = 已经升到 V6 的库与新建库走两条不同的路），新库会先建再在这里删掉。
    /// </summary>
    private const string V7Schema = """
        DROP TABLE IF EXISTS path_cache;
        """;
}
