using System.Text;
using Microsoft.Data.Sqlite;
using OmniWatch.AI.Models;

namespace OmniWatch.AI.Storage;

/// <summary>
/// Embedded SQLite event index for fast Person / Vehicle / License Plate Smart Search and CSV reporting.
/// Stored at %APPDATA%\OmniWatch\events.db.
/// </summary>
public sealed class EventDatabase
{
    private readonly string _connectionString;
    private readonly Lock _dbLock = new();

    public string DatabasePath { get; }

    public EventDatabase(string? customDirectory = null)
    {
        var envDataDir = Environment.GetEnvironmentVariable("OMNIWATCH_DATA_DIR");
        var dir = customDirectory
            ?? (!string.IsNullOrWhiteSpace(envDataDir) ? envDataDir.Trim() : null)
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "OmniWatch");
        Directory.CreateDirectory(dir);
        DatabasePath = Path.Combine(dir, "events.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        InitializeSchema();
    }

    private void InitializeSchema()
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS detection_events (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    endpoint_id TEXT NOT NULL,
                    endpoint_name TEXT NOT NULL,
                    channel_index INTEGER NOT NULL,
                    category INTEGER NOT NULL,
                    label TEXT NOT NULL,
                    plate_number TEXT,
                    confidence REAL NOT NULL,
                    timestamp_unix INTEGER NOT NULL,
                    thumbnail_path TEXT,
                    video_path TEXT
                );
                CREATE INDEX IF NOT EXISTS idx_events_time ON detection_events(timestamp_unix DESC);
                CREATE INDEX IF NOT EXISTS idx_events_cat_time ON detection_events(category, timestamp_unix DESC);
                CREATE INDEX IF NOT EXISTS idx_events_plate ON detection_events(plate_number);
                CREATE INDEX IF NOT EXISTS idx_events_ep ON detection_events(endpoint_id, timestamp_unix DESC);
                """;
            cmd.ExecuteNonQuery();
        }
    }

    public long InsertEvent(AiDetectionEvent ev)
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO detection_events
                    (endpoint_id, endpoint_name, channel_index, category, label, plate_number, confidence, timestamp_unix, thumbnail_path, video_path)
                VALUES
                    ($epId, $epName, $ch, $cat, $label, $plate, $conf, $ts, $thumb, $video);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$epId", ev.EndpointId);
            cmd.Parameters.AddWithValue("$epName", ev.EndpointName);
            cmd.Parameters.AddWithValue("$ch", ev.ChannelIndex);
            cmd.Parameters.AddWithValue("$cat", (int)ev.Category);
            cmd.Parameters.AddWithValue("$label", ev.Label);
            cmd.Parameters.AddWithValue("$plate", (object?)ev.PlateNumber ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$conf", ev.Confidence);
            cmd.Parameters.AddWithValue("$ts", ev.TimestampUnix);
            cmd.Parameters.AddWithValue("$thumb", (object?)ev.ThumbnailPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$video", (object?)ev.VideoPath ?? DBNull.Value);

            var id = (long)(cmd.ExecuteScalar() ?? 0L);
            ev.Id = id;
            return id;
        }
    }

    /// <summary>
    /// Upgrades an existing recent plate event in-place when a cleaner/longer OCR read arrives for the same vehicle.
    /// </summary>
    public void UpgradeEventDetails(long eventId, string? plateNumber, float confidence, string? thumbnailPath)
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE detection_events
                SET plate_number = $plate,
                    confidence = $conf,
                    thumbnail_path = COALESCE($thumb, thumbnail_path)
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$plate", (object?)plateNumber ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$conf", confidence);
            cmd.Parameters.AddWithValue("$thumb", (object?)thumbnailPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$id", eventId);
            cmd.ExecuteNonQuery();
        }
    }

    public void AttachVideoPathToRecentEvents(string endpointId, int channelIndex, long startUnix, long endUnix, string videoPath)
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE detection_events
                SET video_path = $video
                WHERE endpoint_id = $epId
                  AND channel_index = $ch
                  AND timestamp_unix BETWEEN $fromTs AND $toTs
                  AND (video_path IS NULL OR video_path = '');
                """;
            cmd.Parameters.AddWithValue("$video", videoPath);
            cmd.Parameters.AddWithValue("$epId", endpointId);
            cmd.Parameters.AddWithValue("$ch", channelIndex);
            cmd.Parameters.AddWithValue("$fromTs", startUnix - 15);
            cmd.Parameters.AddWithValue("$toTs", endUnix + 5);
            cmd.ExecuteNonQuery();
        }
    }

    public List<AiDetectionEvent> Search(EventSearchQuery query)
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();

            var sb = new StringBuilder("""
                SELECT id, endpoint_id, endpoint_name, channel_index, category, label, plate_number, confidence, timestamp_unix, thumbnail_path, video_path
                FROM detection_events
                WHERE 1=1
                """);

            if (query.FromLocal.HasValue)
            {
                var fromUnix = new DateTimeOffset(query.FromLocal.Value).ToUnixTimeSeconds();
                sb.Append(" AND timestamp_unix >= $fromTs");
                cmd.Parameters.AddWithValue("$fromTs", fromUnix);
            }
            if (query.ToLocal.HasValue)
            {
                var toUnix = new DateTimeOffset(query.ToLocal.Value).ToUnixTimeSeconds();
                sb.Append(" AND timestamp_unix <= $toTs");
                cmd.Parameters.AddWithValue("$toTs", toUnix);
            }
            if (!string.IsNullOrWhiteSpace(query.EndpointId))
            {
                sb.Append(" AND endpoint_id = $epId");
                cmd.Parameters.AddWithValue("$epId", query.EndpointId);
            }
            if (query.Category.HasValue)
            {
                sb.Append(" AND category = $cat");
                cmd.Parameters.AddWithValue("$cat", (int)query.Category.Value);
            }
            if (!string.IsNullOrWhiteSpace(query.PlateKeyword))
            {
                var norm = query.PlateKeyword.Trim().ToUpperInvariant().Replace("-", "");
                sb.Append(" AND REPLACE(UPPER(COALESCE(plate_number, '')), '-', '') LIKE $plate");
                cmd.Parameters.AddWithValue("$plate", $"%{norm}%");
            }

            sb.Append(" ORDER BY timestamp_unix DESC, id DESC LIMIT $limit;");
            cmd.Parameters.AddWithValue("$limit", Math.Clamp(query.Limit, 1, 2000));
            cmd.CommandText = sb.ToString();

            var list = new List<AiDetectionEvent>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new AiDetectionEvent
                {
                    Id = reader.GetInt64(0),
                    EndpointId = reader.GetString(1),
                    EndpointName = reader.GetString(2),
                    ChannelIndex = reader.GetInt32(3),
                    Category = (DetectionCategory)reader.GetInt32(4),
                    Label = reader.GetString(5),
                    PlateNumber = reader.IsDBNull(6) ? null : reader.GetString(6),
                    Confidence = reader.GetFloat(7),
                    TimestampUnix = reader.GetInt64(8),
                    ThumbnailPath = reader.IsDBNull(9) ? null : reader.GetString(9),
                    VideoPath = reader.IsDBNull(10) ? null : reader.GetString(10)
                });
            }

            return list;
        }
    }

    public int DeleteAll()
    {
        lock (_dbLock)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM detection_events;";
            return cmd.ExecuteNonQuery();
        }
    }

    public static void ExportToCsv(IEnumerable<AiDetectionEvent> events, string outputPath)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var sb = new StringBuilder();
        sb.AppendLine("時間,站點,通道,類型,標籤,車牌號碼,信心度,縮圖路徑,錄影檔案");
        foreach (var e in events)
        {
            sb.AppendLine(string.Join(",",
                Csv(e.LocalTimeText),
                Csv(e.EndpointName),
                Csv(e.ChannelLabel),
                Csv(e.CategoryDisplay),
                Csv(e.Label),
                Csv(e.PlateNumber ?? ""),
                Csv($"{e.Confidence:P1}"),
                Csv(e.ThumbnailPath ?? ""),
                Csv(e.VideoPath ?? "")));
        }

        // Write UTF-8 with BOM so Excel displays Traditional Chinese cleanly
        File.WriteAllText(outputPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private static string Csv(string value) =>
        $"\"{value.Replace("\"", "\"\"")}\"";
}
