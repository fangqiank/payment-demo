using System.Globalization;
using Microsoft.Data.Sqlite;

namespace PaymentDemo;

/// <summary>SQLite 落库：Orders（BizNo 主键 = 唯一索引，幂等兜底）+ Ledger 流水</summary>
public class Db
{
    private readonly string _connString;

    public Db(string dbPath)
    {
        _connString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();
        using var conn = Open();
        conn.Exec("""
            CREATE TABLE IF NOT EXISTS Orders(
                BizNo          TEXT PRIMARY KEY,
                Type           TEXT NOT NULL,
                Amount         TEXT NOT NULL,
                Channel        TEXT NOT NULL,
                PrepayId       TEXT NOT NULL DEFAULT '',
                ChannelTradeNo TEXT NOT NULL DEFAULT '',
                Status         TEXT NOT NULL,
                CompAttempts   INTEGER NOT NULL DEFAULT 0);
            """);
        try { conn.Exec("ALTER TABLE Orders ADD COLUMN CompAttempts INTEGER NOT NULL DEFAULT 0"); }
        catch (SqliteException) { } // 老库已有该列，忽略
        try { conn.Exec("ALTER TABLE Orders ADD COLUMN CompStartedAt TEXT NOT NULL DEFAULT ''"); }
        catch (SqliteException) { }
        conn.Exec("""
            CREATE TABLE IF NOT EXISTS Ledger(
                Id     INTEGER PRIMARY KEY AUTOINCREMENT,
                BizNo  TEXT NOT NULL,
                Type   TEXT NOT NULL,
                Amount TEXT NOT NULL,
                Time   TEXT NOT NULL);
            """);
    }

    // ponytail: 每次操作开短连接 + WAL，demo 够用；高并发换连接池/PostgreSQL
    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connString);
        conn.Open();
        conn.Exec("PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;");
        return conn;
    }

    // --- Orders ---

    public void InsertOrder(PaymentOrder o)
    {
        using var conn = Open();
        conn.Exec(
            "INSERT INTO Orders(BizNo, Type, Amount, Channel, PrepayId, ChannelTradeNo, Status) " +
            "VALUES($biz, $type, $amt, $ch, $pre, $trade, $st)",
            ("$biz", o.BizNo), ("$type", o.Type.ToString()),
            ("$amt", o.Amount.ToString(CultureInfo.InvariantCulture)),
            ("$ch", o.Channel), ("$pre", o.PrepayId), ("$trade", o.ChannelTradeNo),
            ("$st", o.Status.ToString()));
    }

    public PaymentOrder? GetOrder(string bizNo)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Orders WHERE BizNo = $biz";
        cmd.Parameters.AddWithValue("$biz", bizNo);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadOrder(r) : null;
    }

    public List<PaymentOrder> GetAllOrders(PayStatus? status = null)
    {
        var list = new List<PaymentOrder>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Orders" + (status is null ? "" : " WHERE Status = $st");
        if (status is not null)
            cmd.Parameters.AddWithValue("$st", status.Value.ToString());
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(ReadOrder(r));
        return list;
    }

    /// <summary>
    /// 原子抢占：状态仍为 PendingComp 时才改成 Compensating 并累加次数、记抢占时间。
    /// 返回 true = 本实例抢到（可调渠道冲正）；false = 已被其他实例/轮次抢走。
    /// </summary>
    public bool ClaimForCompensation(string bizNo)
    {
        using var conn = Open();
        return conn.Exec(
            "UPDATE Orders SET Status = 'Compensating', CompAttempts = CompAttempts + 1, " +
            "CompStartedAt = $now WHERE BizNo = $biz AND Status = 'PendingComp'",
            ("$now", DateTime.UtcNow.ToString("O")), ("$biz", bizNo)) == 1;
    }

    /// <summary>
    /// 超时回收：抢占后进程崩溃会遗留 Compensating 单，
    /// 超过 1 分钟未落终态的重置回 PendingComp，等下一轮重试。返回回收条数。
    /// </summary>
    public int ReclaimStuckCompensating()
    {
        using var conn = Open();
        return conn.Exec(
            "UPDATE Orders SET Status = 'PendingComp' " +
            "WHERE Status = 'Compensating' AND CompStartedAt < $cutoff",
            ("$cutoff", DateTime.UtcNow.AddMinutes(-1).ToString("O")));
    }

    /// <summary>
    /// 人工重放：把 CompFailed 单重置回 PendingComp，等下一轮自动补偿。
    /// 仅限 CompFailed 状态（终态需人工介入才能重试）。返回是否重置成功。
    /// </summary>
    public bool RequeueCompFailed(string bizNo)
    {
        using var conn = Open();
        return conn.Exec(
            "UPDATE Orders SET Status = 'PendingComp' WHERE BizNo = $biz AND Status = 'CompFailed'",
            ("$biz", bizNo)) == 1;
    }

    public void UpdateOrder(PaymentOrder o)
    {
        using var conn = Open();
        conn.Exec(
            "UPDATE Orders SET PrepayId = $pre, ChannelTradeNo = $trade, Status = $st, CompAttempts = $att WHERE BizNo = $biz",
            ("$pre", o.PrepayId), ("$trade", o.ChannelTradeNo), ("$st", o.Status.ToString()),
            ("$att", o.CompAttempts), ("$biz", o.BizNo));
    }

    private static PaymentOrder ReadOrder(SqliteDataReader r) => new()
    {
        BizNo = r.GetString(r.GetOrdinal("BizNo")),
        Type = Enum.Parse<PayType>(r.GetString(r.GetOrdinal("Type"))),
        Amount = decimal.Parse(r.GetString(r.GetOrdinal("Amount")), CultureInfo.InvariantCulture),
        Channel = r.GetString(r.GetOrdinal("Channel")),
        PrepayId = r.GetString(r.GetOrdinal("PrepayId")),
        ChannelTradeNo = r.GetString(r.GetOrdinal("ChannelTradeNo")),
        Status = Enum.Parse<PayStatus>(r.GetString(r.GetOrdinal("Status"))),
        CompAttempts = Convert.ToInt32(r["CompAttempts"]),
    };

    // --- Ledger ---

    public void InsertLedger(LedgerEntry e)
    {
        using var conn = Open();
        conn.Exec(
            "INSERT INTO Ledger(BizNo, Type, Amount, Time) VALUES($biz, $type, $amt, $time)",
            ("$biz", e.BizNo), ("$type", e.Type.ToString()),
            ("$amt", e.Amount.ToString(CultureInfo.InvariantCulture)),
            ("$time", e.Time.ToString("O")));
    }

    public List<LedgerEntry> GetLedger()
    {
        var list = new List<LedgerEntry>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT BizNo, Type, Amount, Time FROM Ledger ORDER BY Id";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new LedgerEntry(
                r.GetString(0), Enum.Parse<PayType>(r.GetString(1)),
                decimal.Parse(r.GetString(2), CultureInfo.InvariantCulture),
                DateTime.Parse(r.GetString(3), CultureInfo.InvariantCulture)));
        return list;
    }
}

internal static class SqliteExts
{
    /// <summary>执行非查询，返回受影响行数</summary>
    public static int Exec(this SqliteConnection conn, string sql, params (string, object)[] ps)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in ps)
            cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteNonQuery();
    }
}
