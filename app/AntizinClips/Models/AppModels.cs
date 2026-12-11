using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;

namespace AntizinClips.Models;

public sealed class AppConfig
{
    public string SiteBaseUrl { get; set; } = "https://antizin.xyz";
    public string? AuthToken { get; set; }
    public int LookbackSeconds { get; set; } = 30;
    public int Fps { get; set; } = 60;
    public int TargetHeight { get; set; } = 1080; // 0 = Native, 1080, 720
    public bool CaptureAudio { get; set; } = true;
    public uint HotkeyModifiers { get; set; } = 0; // Win32 MOD_ALT=1, MOD_CONTROL=2, MOD_SHIFT=4, MOD_WIN=8
    public uint HotkeyVirtualKey { get; set; } = 0x78; // VK_F9
    public string OutputDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        "AntizinClips"
    );
    public bool AutoStartBuffer { get; set; } = true;
    public double PlayerVolume { get; set; } = 0.8;
}

public sealed class UserProfile
{
    [JsonPropertyName("site_id")]
    public int? SiteId { get; set; }

    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("username")]
    public string Username { get; set; } = "";

    [JsonPropertyName("global_name")]
    public string? GlobalName { get; set; }

    [JsonPropertyName("avatar")]
    public string? Avatar { get; set; }

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(GlobalName) ? Username : GlobalName!;
}

public sealed class LocalClip
{
    public string LocalId { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "Clip";
    public string FilePath { get; set; } = "";
    public string? ThumbnailPath { get; set; }
    public long SizeBytes { get; set; }
    public double DurationSeconds { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public string? RemoteClipId { get; set; }
    public string? ShareUrl { get; set; }
    public bool IsPublic { get; set; }

    [JsonIgnore]
    public bool IsRemoteOnly { get; set; }

    [JsonIgnore]
    public bool CanUpload => string.IsNullOrWhiteSpace(RemoteClipId) && !IsRemoteOnly;

    [JsonIgnore]
    public string StatusLabel
    {
        get
        {
            if (IsRemoteOnly)
            {
                return IsPublic && !string.IsNullOrWhiteSpace(ShareUrl) ? "Cloud · Shared" : "Cloud";
            }
            if (IsPublic && !string.IsNullOrWhiteSpace(ShareUrl)) return "Shared";
            if (!string.IsNullOrWhiteSpace(RemoteClipId)) return "Synced";
            return "Local Only";
        }
    }

    [JsonIgnore]
    public string StatusBadgeBackground
    {
        get
        {
            if (IsPublic && !string.IsNullOrWhiteSpace(ShareUrl)) return "#CC3C48A8";
            if (IsRemoteOnly) return "#CC1D3B5E";
            if (!string.IsNullOrWhiteSpace(RemoteClipId)) return "#CC244C34";
            return "#CC18181E";
        }
    }

    [JsonIgnore]
    public string StatusBadgeForeground
    {
        get
        {
            if (IsPublic && !string.IsNullOrWhiteSpace(ShareUrl)) return "#E4E8FF";
            if (IsRemoteOnly) return "#BAE6FD";
            if (!string.IsNullOrWhiteSpace(RemoteClipId)) return "#BBF7D0";
            return "#D4D4DC";
        }
    }

    [JsonIgnore]
    public string DurationBadge
    {
        get
        {
            if (DurationSeconds <= 0) return "--:--";
            int total = Math.Max(0, (int)Math.Round(DurationSeconds));
            int mins = total / 60;
            int secs = total % 60;
            return $"{mins}:{secs:D2}";
        }
    }

    [JsonIgnore]
    public string ShareButtonLabel => IsPublic && !string.IsNullOrWhiteSpace(ShareUrl) ? "Copy Link" : "Share";

    [JsonIgnore]
    public string SizeLabel => SizeBytes < 1024 * 1024
        ? $"{SizeBytes / 1024.0:F1} KB"
        : $"{SizeBytes / (1024.0 * 1024.0):F1} MB";

    [JsonIgnore]
    public string MetaLabel => $"{SizeLabel} · {CreatedAtUtc.ToLocalTime():MMM d, h:mm tt}";
}

public sealed class MeResponse
{
    [JsonPropertyName("user")]
    public UserProfile? User { get; set; }
}

public sealed class ClipsListResponse
{
    [JsonPropertyName("clips")]
    public List<RemoteClipDto>? Clips { get; set; }
}

public sealed class UploadClipResponse
{
    [JsonPropertyName("clip")]
    public RemoteClipDto? Clip { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public sealed class ShareClipResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("is_public")]
    public int IsPublic { get; set; }

    [JsonPropertyName("share_url")]
    public string? ShareUrl { get; set; }
}

public sealed class RemoteClipDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("size_bytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("is_public")]
    public int IsPublic { get; set; }

    [JsonPropertyName("width")]
    public int? Width { get; set; }

    [JsonPropertyName("height")]
    public int? Height { get; set; }

    [JsonPropertyName("duration_seconds")]
    public double? DurationSeconds { get; set; }

    [JsonPropertyName("share_url")]
    public string? ShareUrl { get; set; }

    [JsonPropertyName("created_at")]
    public string? CreatedAt { get; set; }
}
