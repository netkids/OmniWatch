namespace OmniWatch.AI.Models;

public enum DetectionCategory
{
    Person = 1,
    Vehicle = 2,
    LicensePlate = 3
}

/// <summary>
/// Normalized (0..1) bounding box produced by AI inference for real-time overlay rendering.
/// </summary>
public sealed record DetectedBox(
    DetectionCategory Category,
    string Label,
    float Confidence,
    float X,
    float Y,
    float Width,
    float Height,
    string? PlateNumber = null);

/// <summary>
/// Persisted AI event stored in SQLite for fast Smart Search & one-click playback jumping.
/// </summary>
public sealed class AiDetectionEvent
{
    public long Id { get; set; }
    public string EndpointId { get; set; } = string.Empty;
    public string EndpointName { get; set; } = string.Empty;
    public int ChannelIndex { get; set; }
    public DetectionCategory Category { get; set; }
    public string Label { get; set; } = string.Empty;
    public string? PlateNumber { get; set; }
    public float Confidence { get; set; }
    public long TimestampUnix { get; set; }
    public string? ThumbnailPath { get; set; }
    public string? VideoPath { get; set; }

    public DateTime LocalTime => DateTimeOffset.FromUnixTimeSeconds(TimestampUnix).LocalDateTime;
    public string LocalTimeText => LocalTime.ToString("yyyy/MM/dd HH:mm:ss");
    public string ChannelLabel => $"CH{ChannelIndex + 1:D2}";
    public string CategoryDisplay => Category switch
    {
        DetectionCategory.Person => "👤 人員",
        DetectionCategory.Vehicle => "🚗 車輛",
        DetectionCategory.LicensePlate => "🔢 車牌",
        _ => Label
    };
    public string SummaryText => !string.IsNullOrWhiteSpace(PlateNumber)
        ? $"{CategoryDisplay} [{PlateNumber}] ({Confidence:P0})"
        : $"{CategoryDisplay} · {Label} ({Confidence:P0})";
    public bool HasLocalVideo => !string.IsNullOrWhiteSpace(VideoPath) && File.Exists(VideoPath);
    public bool HasThumbnail => !string.IsNullOrWhiteSpace(ThumbnailPath) && File.Exists(ThumbnailPath);
}

public sealed record EventSearchQuery(
    DateTime? FromLocal,
    DateTime? ToLocal,
    string? EndpointId,
    DetectionCategory? Category,
    string? PlateKeyword,
    int Limit = 300);
