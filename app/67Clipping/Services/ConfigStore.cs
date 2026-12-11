using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SixSevenClipping.Models;

namespace SixSevenClipping.Services;

public static class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    public static string AppDataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "67Clipping"
    );

    private static string LegacyAppDataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AntizinClips"
    );

    public static string CacheDir { get; } = Path.Combine(AppDataDir, "cache");
    public static string ThumbsDir { get; } = Path.Combine(AppDataDir, "thumbs");

    private static string ConfigPath => Path.Combine(AppDataDir, "config.json");
    private static string ClipsPath => Path.Combine(AppDataDir, "clips.json");

    private static void MigrateLegacyDataIfNeeded()
    {
        if (!Directory.Exists(LegacyAppDataDir)) return;
        Directory.CreateDirectory(AppDataDir);

        string legacyConfig = Path.Combine(LegacyAppDataDir, "config.json");
        if (!File.Exists(ConfigPath) && File.Exists(legacyConfig))
        {
            File.Copy(legacyConfig, ConfigPath, overwrite: false);
        }

        string legacyClips = Path.Combine(LegacyAppDataDir, "clips.json");
        if (!File.Exists(ClipsPath) && File.Exists(legacyClips))
        {
            File.Copy(legacyClips, ClipsPath, overwrite: false);
        }
    }

    public static AppConfig LoadConfig()
    {
        MigrateLegacyDataIfNeeded();
        Directory.CreateDirectory(AppDataDir);
        if (!File.Exists(ConfigPath))
        {
            var cfg = new AppConfig();
            SaveConfig(cfg);
            return cfg;
        }

        try
        {
            var json = File.ReadAllText(ConfigPath);
            var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
            if (string.IsNullOrWhiteSpace(cfg.OutputDirectory))
            {
                cfg.OutputDirectory = new AppConfig().OutputDirectory;
            }
            return cfg;
        }
        catch
        {
            return new AppConfig();
        }
    }

    public static void SaveConfig(AppConfig config)
    {
        Directory.CreateDirectory(AppDataDir);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(ConfigPath, json);
    }

    public static List<LocalClip> LoadClips()
    {
        Directory.CreateDirectory(AppDataDir);
        if (!File.Exists(ClipsPath))
        {
            return new List<LocalClip>();
        }

        try
        {
            var json = File.ReadAllText(ClipsPath);
            var list = JsonSerializer.Deserialize<List<LocalClip>>(json, JsonOptions) ?? new List<LocalClip>();
            return list
                .Where(c => !string.IsNullOrWhiteSpace(c.FilePath) && File.Exists(c.FilePath))
                .OrderByDescending(c => c.CreatedAtUtc)
                .ToList();
        }
        catch
        {
            return new List<LocalClip>();
        }
    }

    public static void SaveClips(IEnumerable<LocalClip> clips)
    {
        Directory.CreateDirectory(AppDataDir);
        var localOnly = clips.Where(c => !c.IsRemoteOnly).ToList();
        var json = JsonSerializer.Serialize(localOnly, JsonOptions);
        File.WriteAllText(ClipsPath, json);
    }
}
