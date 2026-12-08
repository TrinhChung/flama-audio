using System;
using System.Text.Json.Serialization;

namespace Flama.Audio.Core.Models;

public sealed class ReleaseManifest
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("tag")]
    public string? Tag { get; set; }

    [JsonPropertyName("platform")]
    public string? Platform { get; set; }

    [JsonPropertyName("filename")]
    public string? Filename { get; set; }

    [JsonPropertyName("download_url")]
    public string? DownloadUrl { get; set; }

    [JsonPropertyName("latest_url")]
    public string? LatestUrl { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }

    [JsonPropertyName("size_bytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("published_at")]
    public string? PublishedAt { get; set; }

    [JsonPropertyName("release_notes")]
    public string? ReleaseNotes { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppUpdateStage
{
    Idle,
    Checking,
    UpToDate,
    Downloading,
    Verifying,
    ReadyToApply,
    Error
}

public sealed record AppUpdateStatus(
    [property: JsonPropertyName("stage")] AppUpdateStage Stage,
    [property: JsonPropertyName("current_version")] string CurrentVersion,
    [property: JsonPropertyName("latest_version")] string? LatestVersion = null,
    [property: JsonPropertyName("message")] string Message = "",
    [property: JsonPropertyName("detail")] string Detail = "",
    [property: JsonPropertyName("percent")] int Percent = -1,
    [property: JsonPropertyName("staged_executable_path")] string? StagedExecutablePath = null,
    [property: JsonPropertyName("expected_sha256")] string? ExpectedSha256 = null,
    [property: JsonPropertyName("checked_at")] DateTimeOffset? CheckedAt = null
);
