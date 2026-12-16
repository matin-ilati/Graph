using System.Text.Json;
using Graph.Core.Crypto;
using Graph.Core.Models;
using Microsoft.Data.Sqlite;

namespace Graph.Core.Storage;

/// <summary>
/// Local-first SQLite database for identity, saved rooms, encrypted/offline chat history, and settings.
/// </summary>
public sealed class LocalStore : IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public LocalStore(string? databasePath = null)
    {
        var baseDir = databasePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Graph",
            "graph_local.db");

        var dir = Path.GetDirectoryName(baseDir);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        DatabasePath = baseDir;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = baseDir,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        InitializeSchema();
    }

    public string DatabasePath { get; }

    private void InitializeSchema()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS Identity (
                Id INTEGER PRIMARY KEY CHECK (Id = 1),
                PeerId TEXT NOT NULL,
                DisplayName TEXT NOT NULL,
                PublicKeyBase64 TEXT NOT NULL,
                PrivateKeyPkcs8Base64 TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS Settings (
                Id INTEGER PRIMARY KEY CHECK (Id = 1),
                Json TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS Rooms (
                RoomId TEXT PRIMARY KEY,
                Name TEXT NOT NULL,
                HostAddress TEXT NOT NULL,
                HostPort INTEGER NOT NULL,
                RelayAddress TEXT,
                RelayPort INTEGER NOT NULL,
                RoomKeyBase64 TEXT NOT NULL,
                Mode INTEGER NOT NULL,
                IsHost INTEGER NOT NULL,
                CreatedAtUtc TEXT NOT NULL,
                LastActivityUtc TEXT NOT NULL,
                LastMessagePreview TEXT NOT NULL,
                UnreadCount INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS Messages (
                MessageId TEXT PRIMARY KEY,
                RoomId TEXT NOT NULL,
                SenderId TEXT NOT NULL,
                SenderName TEXT NOT NULL,
                Kind INTEGER NOT NULL,
                Text TEXT NOT NULL,
                ReplyToId TEXT,
                ReplyToPreview TEXT,
                AttachmentName TEXT,
                AttachmentSize INTEGER NOT NULL DEFAULT 0,
                AttachmentSha256 TEXT,
                AttachmentLocalPath TEXT,
                VoiceNoteDurationMs INTEGER NOT NULL DEFAULT 0,
                VoiceNoteOpusPayload BLOB,
                VoiceWaveformJson TEXT,
                TimestampUtc TEXT NOT NULL,
                IsOutgoing INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_Messages_Room_Time ON Messages(RoomId, TimestampUtc);
            """;
        cmd.ExecuteNonQuery();
    }

    public async Task<PeerIdentity> GetOrCreateIdentityAsync(string? defaultName = null)
    {
        await _gate.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();

            await using (var select = conn.CreateCommand())
            {
                select.CommandText = "SELECT PeerId, DisplayName, PublicKeyBase64, PrivateKeyPkcs8Base64 FROM Identity WHERE Id = 1";
                await using var reader = await select.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    return new PeerIdentity(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3));
                }
            }

            var created = GraphCrypto.GenerateIdentity(defaultName ?? Environment.UserName);
            await using var insert = conn.CreateCommand();
            insert.CommandText = """
                INSERT INTO Identity (Id, PeerId, DisplayName, PublicKeyBase64, PrivateKeyPkcs8Base64)
                VALUES (1, $pid, $name, $pub, $priv);
                """;
            insert.Parameters.AddWithValue("$pid", created.PeerId);
            insert.Parameters.AddWithValue("$name", created.DisplayName);
            insert.Parameters.AddWithValue("$pub", created.PublicKeyBase64);
            insert.Parameters.AddWithValue("$priv", created.PrivateKeyPkcs8Base64);
            await insert.ExecuteNonQueryAsync();
            return created;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateDisplayNameAsync(string displayName)
    {
        await _gate.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE Identity SET DisplayName = $name WHERE Id = 1";
            cmd.Parameters.AddWithValue("$name", displayName.Trim());
            await cmd.ExecuteNonQueryAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AppSettings> GetSettingsAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Json FROM Settings WHERE Id = 1";
            var json = await cmd.ExecuteScalarAsync() as string;
            if (!string.IsNullOrWhiteSpace(json))
            {
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
            return new AppSettings();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveSettingsAsync(AppSettings settings)
    {
        await _gate.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Settings (Id, Json) VALUES (1, $json)
                ON CONFLICT(Id) DO UPDATE SET Json = excluded.Json;
                """;
            cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(settings));
            await cmd.ExecuteNonQueryAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpsertRoomAsync(RoomInfo room)
    {
        await _gate.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Rooms (
                    RoomId, Name, HostAddress, HostPort, RelayAddress, RelayPort,
                    RoomKeyBase64, Mode, IsHost, CreatedAtUtc, LastActivityUtc, LastMessagePreview, UnreadCount
                ) VALUES (
                    $id, $name, $host, $port, $raddr, $rport,
                    $key, $mode, $ishost, $created, $last, $preview, $unread
                )
                ON CONFLICT(RoomId) DO UPDATE SET
                    Name = excluded.Name,
                    HostAddress = excluded.HostAddress,
                    HostPort = excluded.HostPort,
                    RelayAddress = excluded.RelayAddress,
                    RelayPort = excluded.RelayPort,
                    RoomKeyBase64 = excluded.RoomKeyBase64,
                    Mode = excluded.Mode,
                    IsHost = excluded.IsHost,
                    LastActivityUtc = excluded.LastActivityUtc,
                    LastMessagePreview = excluded.LastMessagePreview,
                    UnreadCount = excluded.UnreadCount;
                """;
            cmd.Parameters.AddWithValue("$id", room.RoomId);
            cmd.Parameters.AddWithValue("$name", room.Name);
            cmd.Parameters.AddWithValue("$host", room.HostAddress);
            cmd.Parameters.AddWithValue("$port", room.HostPort);
            cmd.Parameters.AddWithValue("$raddr", (object?)room.RelayAddress ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rport", room.RelayPort);
            cmd.Parameters.AddWithValue("$key", room.RoomKeyBase64);
            cmd.Parameters.AddWithValue("$mode", (int)room.Mode);
            cmd.Parameters.AddWithValue("$ishost", room.IsHost ? 1 : 0);
            cmd.Parameters.AddWithValue("$created", room.CreatedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$last", room.LastActivityUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$preview", room.LastMessagePreview ?? "");
            cmd.Parameters.AddWithValue("$unread", room.UnreadCount);
            await cmd.ExecuteNonQueryAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<List<RoomInfo>> GetRoomsAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var list = new List<RoomInfo>();
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT RoomId, Name, HostAddress, HostPort, RelayAddress, RelayPort,
                       RoomKeyBase64, Mode, IsHost, CreatedAtUtc, LastActivityUtc, LastMessagePreview, UnreadCount
                FROM Rooms
                ORDER BY LastActivityUtc DESC;
                """;
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                list.Add(new RoomInfo
                {
                    RoomId = reader.GetString(0),
                    Name = reader.GetString(1),
                    HostAddress = reader.GetString(2),
                    HostPort = reader.GetInt32(3),
                    RelayAddress = reader.IsDBNull(4) ? null : reader.GetString(4),
                    RelayPort = reader.GetInt32(5),
                    RoomKeyBase64 = reader.GetString(6),
                    Mode = (RoomConnectionMode)reader.GetInt32(7),
                    IsHost = reader.GetInt32(8) == 1,
                    CreatedAtUtc = DateTimeOffset.Parse(reader.GetString(9)),
                    LastActivityUtc = DateTimeOffset.Parse(reader.GetString(10)),
                    LastMessagePreview = reader.GetString(11),
                    UnreadCount = reader.GetInt32(12)
                });
            }
            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveMessageAsync(ChatMessage msg)
    {
        await _gate.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO Messages (
                    MessageId, RoomId, SenderId, SenderName, Kind, Text, ReplyToId, ReplyToPreview,
                    AttachmentName, AttachmentSize, AttachmentSha256, AttachmentLocalPath,
                    VoiceNoteDurationMs, VoiceNoteOpusPayload, VoiceWaveformJson, TimestampUtc, IsOutgoing
                ) VALUES (
                    $mid, $rid, $sid, $sname, $kind, $text, $repId, $repPrev,
                    $aname, $asize, $asha, $apath,
                    $vdur, $vblob, $vwave, $ts, $out
                );
                """;
            cmd.Parameters.AddWithValue("$mid", msg.MessageId);
            cmd.Parameters.AddWithValue("$rid", msg.RoomId);
            cmd.Parameters.AddWithValue("$sid", msg.SenderId);
            cmd.Parameters.AddWithValue("$sname", msg.SenderName);
            cmd.Parameters.AddWithValue("$kind", (int)msg.Kind);
            cmd.Parameters.AddWithValue("$text", msg.Text ?? "");
            cmd.Parameters.AddWithValue("$repId", (object?)msg.ReplyToId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$repPrev", (object?)msg.ReplyToPreview ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$aname", (object?)msg.AttachmentName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$asize", msg.AttachmentSize);
            cmd.Parameters.AddWithValue("$asha", (object?)msg.AttachmentSha256 ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$apath", (object?)msg.AttachmentLocalPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$vdur", msg.VoiceNoteDurationMs);
            cmd.Parameters.AddWithValue("$vblob", (object?)msg.VoiceNoteOpusPayload ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$vwave", msg.VoiceWaveform is null ? DBNull.Value : JsonSerializer.Serialize(msg.VoiceWaveform));
            cmd.Parameters.AddWithValue("$ts", msg.TimestampUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$out", msg.IsOutgoing ? 1 : 0);
            await cmd.ExecuteNonQueryAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<List<ChatMessage>> GetMessagesAsync(string roomId, int limit = 200)
    {
        await _gate.WaitAsync();
        try
        {
            var list = new List<ChatMessage>();
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT MessageId, RoomId, SenderId, SenderName, Kind, Text, ReplyToId, ReplyToPreview,
                       AttachmentName, AttachmentSize, AttachmentSha256, AttachmentLocalPath,
                       VoiceNoteDurationMs, VoiceNoteOpusPayload, VoiceWaveformJson, TimestampUtc, IsOutgoing
                FROM Messages
                WHERE RoomId = $rid
                ORDER BY TimestampUtc DESC
                LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$rid", roomId);
            cmd.Parameters.AddWithValue("$lim", limit);

            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                float[]? wave = null;
                if (!reader.IsDBNull(14))
                    wave = JsonSerializer.Deserialize<float[]>(reader.GetString(14));

                list.Add(new ChatMessage
                {
                    MessageId = reader.GetString(0),
                    RoomId = reader.GetString(1),
                    SenderId = reader.GetString(2),
                    SenderName = reader.GetString(3),
                    Kind = (ChatMessageKind)reader.GetInt32(4),
                    Text = reader.GetString(5),
                    ReplyToId = reader.IsDBNull(6) ? null : reader.GetString(6),
                    ReplyToPreview = reader.IsDBNull(7) ? null : reader.GetString(7),
                    AttachmentName = reader.IsDBNull(8) ? null : reader.GetString(8),
                    AttachmentSize = reader.GetInt64(9),
                    AttachmentSha256 = reader.IsDBNull(10) ? null : reader.GetString(10),
                    AttachmentLocalPath = reader.IsDBNull(11) ? null : reader.GetString(11),
                    VoiceNoteDurationMs = reader.GetInt32(12),
                    VoiceNoteOpusPayload = reader.IsDBNull(13) ? null : (byte[])reader[13],
                    VoiceWaveform = wave,
                    TimestampUtc = DateTimeOffset.Parse(reader.GetString(15)),
                    IsOutgoing = reader.GetInt32(16) == 1
                });
            }

            list.Reverse();
            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteRoomAsync(string roomId)
    {
        await _gate.WaitAsync();
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM Messages WHERE RoomId = $id; DELETE FROM Rooms WHERE RoomId = $id;";
            cmd.Parameters.AddWithValue("$id", roomId);
            await cmd.ExecuteNonQueryAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _gate.Dispose();
    }
}
