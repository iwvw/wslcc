namespace WSLCC.Core.Services;

public static class WslcPathDiagnostics
{
    public static IReadOnlyList<string> DetectUntrustedReparsePoints(params string?[] paths)
    {
        var result = new List<string>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            try
            {
                var full = Environment.ExpandEnvironmentVariables(path);
                if (Directory.Exists(full))
                {
                    var info = new DirectoryInfo(full);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        result.Add(full);
                }
                else if (File.Exists(full))
                {
                    var info = new FileInfo(full);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        result.Add(full);
                }
            }
            catch
            {
            }
        }
        return result;
    }

    public static string SettingsDirectory
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "wslc");
}

/// <summary>
/// wslc 数据目录可能出现在两处：默认的 %LOCALAPPDATA%\wslc，以及自定义
/// storagePath 下的 &lt;storagePath&gt;\wslc。重解析点检测需要同时覆盖。
/// </summary>
public static class WslcStorageLocations
{
    public static IReadOnlyList<string> Resolve()
    {
        var result = new List<string>();
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim()));
                if (!result.Contains(full, StringComparer.OrdinalIgnoreCase)) result.Add(full);
            }
            catch
            {
            }
        }

        Add(WslcPathDiagnostics.SettingsDirectory);

        try
        {
            var stored = WslcHost.Default.SettingsFile.Read().StoragePath;
            if (!string.IsNullOrWhiteSpace(stored)
                && !string.Equals(stored.Trim(), WslcSettingsFileService.DefaultSentinel, StringComparison.OrdinalIgnoreCase))
            {
                Add(Path.Combine(Environment.ExpandEnvironmentVariables(stored.Trim()), "wslc"));
            }
        }
        catch
        {
        }

        return result;
    }

    public static IReadOnlyList<string> DetectReparsePoints()
        => WslcPathDiagnostics.DetectUntrustedReparsePoints(Resolve().ToArray());
}
