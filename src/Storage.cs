using Microsoft.Data.Sqlite;

namespace ChatOnLAN;

public record Attachment(string Name, long Size, string Digest)
{
    internal bool Valid => Name is { Length: > 0 and <= 255 } && Name is not "." and not ".." &&
        Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !Name.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) &&
        Size >= 0 && Digest is { Length: 64 } && Digest.All(Uri.IsHexDigit);
}

public record Message(Guid Id, Guid AuthorId, string Nickname, string Ip, DateTimeOffset SentAt, string Body, Attachment? File = null);

public sealed class MessageStore
{
    private readonly string connectionString;
    private readonly string directory;
    internal string ContentPath(Guid id) => Path.Combine(directory, id.ToString("N"));
    public MessageStore(string path)
    {
        directory = Path.GetFullPath(path) + ".files";
        connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE IF NOT EXISTS messages (id TEXT PRIMARY KEY, author TEXT NOT NULL, nickname TEXT NOT NULL, ip TEXT NOT NULL, sent TEXT NOT NULL, body TEXT NOT NULL); CREATE INDEX IF NOT EXISTS ix_sent ON messages(sent); CREATE TABLE IF NOT EXISTS attachments (id TEXT PRIMARY KEY REFERENCES messages(id), name TEXT NOT NULL, size INTEGER NOT NULL, digest TEXT NOT NULL);";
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
        using var tx = connection.BeginTransaction();
        command.Transaction = tx;
        command.CommandText = "INSERT OR IGNORE INTO messages VALUES ($id,$author,$name,$ip,$sent,$body)";
        command.Parameters.AddWithValue("$id", message.Id.ToString());
        command.Parameters.AddWithValue("$author", message.AuthorId.ToString());
        command.Parameters.AddWithValue("$name", message.Nickname);
        command.Parameters.AddWithValue("$ip", message.Ip);
        command.Parameters.AddWithValue("$sent", message.SentAt.UtcDateTime.ToString("O"));
        command.Parameters.AddWithValue("$body", message.Body);
        if (command.ExecuteNonQuery() != 1) return false;
        if (message.File is { } file)
        {
            command.CommandText = "INSERT INTO attachments VALUES ($id,$filename,$size,$digest)";
            command.Parameters.AddWithValue("$filename", file.Name);
            command.Parameters.AddWithValue("$size", file.Size);
            command.Parameters.AddWithValue("$digest", file.Digest);
            command.ExecuteNonQuery();
        }
        tx.Commit();
        return true;
    }
    public List<Message> Read(DateTimeOffset? since = null, DateTimeOffset? before = null, Guid? id = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT m.*, a.name, a.size, a.digest FROM messages m LEFT JOIN attachments a ON m.id=a.id WHERE sent >= $since AND sent < $before " +
            (id.HasValue ? "AND m.id=$id " : "") + "ORDER BY sent,m.id";
        if (id.HasValue) command.Parameters.AddWithValue("$id", id.Value.ToString());
        command.Parameters.AddWithValue("$since", (since ?? DateTimeOffset.MinValue).UtcDateTime.ToString("O"));
        command.Parameters.AddWithValue("$before", (before ?? DateTimeOffset.MaxValue).UtcDateTime.ToString("O"));
        using var reader = command.ExecuteReader();
        var result = new List<Message>();
        while (reader.Read()) result.Add(new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3), DateTimeOffset.Parse(reader.GetString(4)), reader.GetString(5),
            reader.IsDBNull(6) ? null : new Attachment(reader.GetString(6), reader.GetInt64(7), reader.GetString(8))));
        return result;
    }
}
