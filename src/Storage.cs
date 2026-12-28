using Microsoft.Data.Sqlite;

namespace ChatOnLAN;

public record Message(Guid Id, Guid AuthorId, string Nickname, string Ip, DateTimeOffset SentAt, string Body);

public sealed class MessageStore
{
    private readonly string connectionString;
    public MessageStore(string path)
    {
        connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE IF NOT EXISTS messages (id TEXT PRIMARY KEY, author TEXT NOT NULL, nickname TEXT NOT NULL, ip TEXT NOT NULL, sent TEXT NOT NULL, body TEXT NOT NULL); CREATE INDEX IF NOT EXISTS ix_sent ON messages(sent);";
        command.ExecuteNonQuery();
    }
    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }
    public bool Add(Message message)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO messages VALUES ($id,$author,$name,$ip,$sent,$body)";
        command.Parameters.AddWithValue("$id", message.Id.ToString());
        command.Parameters.AddWithValue("$author", message.AuthorId.ToString());
        command.Parameters.AddWithValue("$name", message.Nickname);
        command.Parameters.AddWithValue("$ip", message.Ip);
        command.Parameters.AddWithValue("$sent", message.SentAt.UtcDateTime.ToString("O"));
        command.Parameters.AddWithValue("$body", message.Body);
        return command.ExecuteNonQuery() == 1;
    }
    public List<Message> Read(DateTimeOffset? since = null, DateTimeOffset? before = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM messages WHERE sent >= $since AND sent < $before ORDER BY sent,id";
        command.Parameters.AddWithValue("$since", (since ?? DateTimeOffset.MinValue).UtcDateTime.ToString("O"));
        command.Parameters.AddWithValue("$before", (before ?? DateTimeOffset.MaxValue).UtcDateTime.ToString("O"));
        using var reader = command.ExecuteReader();
        var result = new List<Message>();
        while (reader.Read()) result.Add(new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3), DateTimeOffset.Parse(reader.GetString(4)), reader.GetString(5)));
        return result;
    }
}
