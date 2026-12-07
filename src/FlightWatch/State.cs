using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FlightWatch;

public sealed class State : IDisposable
{
    private readonly SqliteConnection connection;

    public State(string path)
    {
        connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            DefaultTimeout = 30,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS searches (day TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS searches_day ON searches(day);
            CREATE TABLE IF NOT EXISTS checks (key TEXT PRIMARY KEY, checked_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS alerts (key TEXT PRIMARY KEY, price TEXT NOT NULL, sent_at TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    public bool ReserveSearch(DateOnly today, int daily, int monthly, bool bypassQuota = false)
    {
        string day = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var count = connection.CreateCommand();
        count.Transaction = transaction;
        count.CommandText = """
            SELECT COUNT(*) FILTER (WHERE day = $day),
                   COUNT(*) FILTER (WHERE substr(day, 1, 7) = $month),
                   COUNT(*) FILTER (WHERE day >= $start AND day <= $day)
            FROM searches
            """;
        count.Parameters.AddWithValue("$day", day);
        count.Parameters.AddWithValue("$month", day[..7]);
        count.Parameters.AddWithValue("$start", today.AddDays(-30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        using (var reader = count.ExecuteReader())
        {
            reader.Read();
            if (!bypassQuota &&
                (reader.GetInt64(0) >= daily || reader.GetInt64(1) >= monthly || reader.GetInt64(2) >= monthly))
                return false;
        }
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO searches(day) VALUES ($day)";
        insert.Parameters.AddWithValue("$day", day);
        insert.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }

    public string CheckedAt(string key)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT checked_at FROM checks WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string ?? "";
    }

    public void MarkChecked(string key, DateTimeOffset now)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO checks VALUES ($key, $time)";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$time", now.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    public bool ShouldAlert(string key, decimal price, DateTimeOffset now, Configuration config)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT price, sent_at FROM alerts WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return true;
        decimal previous = decimal.Parse(reader.GetString(0), CultureInfo.InvariantCulture);
        DateTimeOffset sent = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture);
        return (price < previous && previous - price >= config.PriceDropPhp) ||
            now - sent >= TimeSpan.FromDays(config.ResendAfterDays);
    }

    public void MarkSent(IEnumerable<(string Key, decimal Price)> items, DateTimeOffset now)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR REPLACE INTO alerts VALUES ($key, $price, $time)";
        var key = command.Parameters.Add("$key", SqliteType.Text);
        var price = command.Parameters.Add("$price", SqliteType.Text);
        command.Parameters.AddWithValue("$time", now.ToString("O", CultureInfo.InvariantCulture));
        foreach (var item in items)
        {
            key.Value = item.Key;
            price.Value = item.Price.ToString(CultureInfo.InvariantCulture);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void Dispose() => connection.Dispose();
}
