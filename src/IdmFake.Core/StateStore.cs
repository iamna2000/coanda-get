using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IdmFake.Core;

/// <summary>
/// Lưu mỗi lượt tải thành một tệp JSON trong thư mục dữ liệu của app.
/// Ghi qua tệp tạm rồi đổi tên để mất điện giữa chừng không làm hỏng tệp cũ.
/// </summary>
public sealed class StateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _tasksDir;
    private readonly string _settingsPath;
    private readonly object _fileLock = new();

    public StateStore(string dataDirectory)
    {
        DataDirectory = dataDirectory;
        _tasksDir = Path.Combine(dataDirectory, "tasks");
        _settingsPath = Path.Combine(dataDirectory, "settings.json");
        Directory.CreateDirectory(_tasksDir);
    }

    public string DataDirectory { get; }

    public static string DefaultDataDirectory()
    {
        string? overridden = Environment.GetEnvironmentVariable("IDMFAKE_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overridden)) return overridden;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IdmFake");
    }

    public static string Serialize(DownloadState state) => JsonSerializer.Serialize(state, JsonOptions);

    public static DownloadState? Deserialize(string json) => JsonSerializer.Deserialize<DownloadState>(json, JsonOptions);

    public void SaveDownload(Guid id, string json) => WriteAtomic(Path.Combine(_tasksDir, id + ".json"), json);

    public void DeleteDownload(Guid id)
    {
        lock (_fileLock)
        {
            string path = Path.Combine(_tasksDir, id + ".json");
            if (File.Exists(path)) File.Delete(path);
        }
    }

    public List<DownloadState> LoadDownloads()
    {
        var result = new List<DownloadState>();
        foreach (var path in Directory.EnumerateFiles(_tasksDir, "*.json"))
        {
            try
            {
                var state = Deserialize(File.ReadAllText(path));
                if (state != null) result.Add(state);
            }
            catch (JsonException)
            {
                // Tệp hỏng (hiếm, do ghi nguyên tử) thì bỏ qua để app vẫn mở được.
            }
        }
        return result.OrderBy(s => s.AddedAt).ToList();
    }

    public ManagerSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
                return JsonSerializer.Deserialize<ManagerSettings>(File.ReadAllText(_settingsPath), JsonOptions) ?? new ManagerSettings();
        }
        catch (JsonException)
        {
        }
        return new ManagerSettings();
    }

    public void SaveSettings(ManagerSettings settings) =>
        WriteAtomic(_settingsPath, JsonSerializer.Serialize(settings, JsonOptions));

    private void WriteAtomic(string path, string content)
    {
        lock (_fileLock)
        {
            string tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs))
            {
                writer.Write(content);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
    }
}

public sealed class ManagerSettings
{
    public int MaxConcurrentDownloads { get; set; } = 3;
    public int ConnectionsPerDownload { get; set; } = 8;

    /// <summary>Giới hạn tốc độ chung, KB/s. 0 = không giới hạn.</summary>
    public long SpeedLimitKBps { get; set; }

    public string DefaultSaveDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>Tự tìm bản phát hành mới trên GitHub khi mở app và mỗi 6 giờ.</summary>
    public bool CheckForUpdates { get; set; } = true;

    public ManagerSettings Normalize()
    {
        MaxConcurrentDownloads = Math.Clamp(MaxConcurrentDownloads, 1, 20);
        ConnectionsPerDownload = Math.Clamp(ConnectionsPerDownload, 1, 32);
        SpeedLimitKBps = Math.Max(0, SpeedLimitKBps);
        return this;
    }
}
