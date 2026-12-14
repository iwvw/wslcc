namespace WSLCC.Core.Services;

public sealed record WslcSessionStorage(string SessionName, string VhdxPath, long SizeBytes, DateTimeOffset LastWrite);

public sealed record WslcDataInventory(
    string StorageRoot,
    IReadOnlyList<WslcSessionStorage> Sessions,
    long TotalBytes,
    IReadOnlyList<string> Orphans)
{
    public string TotalText => FormatBytes(TotalBytes);

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var index = 0;
        while (value >= 1024 && index < units.Length - 1)
        {
            value /= 1024;
            index++;
        }
        return $"{value:0.##} {units[index]}";
    }
}

public sealed record DataOperationResult(bool Success, string Message, IReadOnlyList<string> Details);

public interface IWslcDataManagementService
{
    Task<WslcDataInventory> InspectAsync(CancellationToken ct = default);

    Task<DataOperationResult> MigrateAsync(string newRoot, IProgress<string>? progress = null, CancellationToken ct = default);

    Task<DataOperationResult> BackupAsync(string targetDirectory, IProgress<string>? progress = null, CancellationToken ct = default);

    Task<DataOperationResult> RestoreAsync(string backupDirectory, IProgress<string>? progress = null, CancellationToken ct = default);

    Task<DataOperationResult> CleanOrphansAsync(IProgress<string>? progress = null, CancellationToken ct = default);
}

public sealed class WslcDataManagementService : IWslcDataManagementService
{
    private const string Sentinel = WslcSettingsFileService.DefaultSentinel;

    private readonly IWslcSettingsFileService _settingsFile;

    public WslcDataManagementService(IWslcSettingsFileService settingsFile) => _settingsFile = settingsFile;

    /// <summary>
    /// 官方语义：storagePath 是会话存储的**基目录**，VHDX 实际位于
    /// &lt;storagePath&gt;\wslc\sessions\&lt;session&gt;\storage.vhdx。
    /// 未配置或配置为 default 时基目录为 %LOCALAPPDATA%。
    /// </summary>
    public string ResolveStorageRoot()
    {
        try
        {
            var stored = _settingsFile.Read().StoragePath;
            if (!string.IsNullOrWhiteSpace(stored)
                && !string.Equals(stored.Trim(), Sentinel, StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFullPath(Environment.ExpandEnvironmentVariables(stored.Trim()));
            }
        }
        catch
        {
        }

        return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    }

    public Task<WslcDataInventory> InspectAsync(CancellationToken ct = default)
        => Task.Run(() =>
        {
            var root = ResolveStorageRoot();
            var sessions = new List<WslcSessionStorage>();
            var orphans = new List<string>();

            var sessionsDir = Path.Combine(root, "wslc", "sessions");
            if (Directory.Exists(sessionsDir))
            {
                foreach (var dir in Directory.EnumerateDirectories(sessionsDir))
                {
                    ct.ThrowIfCancellationRequested();
                    var vhdx = Path.Combine(dir, "storage.vhdx");
                    if (!File.Exists(vhdx))
                    {
                        orphans.Add(Path.GetFileName(dir));
                        continue;
                    }

                    try
                    {
                        var info = new FileInfo(vhdx);
                        sessions.Add(new WslcSessionStorage(
                            Path.GetFileName(dir), vhdx, info.Length, info.LastWriteTimeUtc));
                    }
                    catch
                    {
                        orphans.Add(Path.GetFileName(dir));
                    }
                }
            }

            var total = sessions.Sum(s => s.SizeBytes);
            return new WslcDataInventory(root, sessions, total, orphans);
        }, ct);

    public async Task<DataOperationResult> MigrateAsync(
        string newRoot, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newRoot))
            return new DataOperationResult(false, "目标路径为空。", []);

        var oldRoot = ResolveStorageRoot();
        var target = Path.GetFullPath(Environment.ExpandEnvironmentVariables(newRoot.Trim()));

        if (string.Equals(Path.GetFullPath(oldRoot), target, StringComparison.OrdinalIgnoreCase))
            return new DataOperationResult(false, "目标路径与当前路径相同。", []);

        if (IsReparsePoint(target))
            return new DataOperationResult(false,
                "目标路径是重解析点（junction/符号链接），新版 wslc 的安全策略会拒绝遍历，请选择真实目录。", []);

        var sourceSessions = Path.Combine(oldRoot, "wslc", "sessions");
        var targetSessions = Path.Combine(target, "wslc", "sessions");

        if (!Directory.Exists(sourceSessions))
            return new DataOperationResult(false, $"当前存储路径下没有会话数据：{sourceSessions}", []);

        var details = new List<string>();
        try
        {
            Directory.CreateDirectory(targetSessions);
            foreach (var dir in Directory.EnumerateDirectories(sourceSessions))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(dir);
                var vhdx = Path.Combine(dir, "storage.vhdx");
                if (!File.Exists(vhdx))
                {
                    details.Add($"跳过 {name}（无 storage.vhdx）");
                    continue;
                }

                var destination = Path.Combine(targetSessions, name);
                Directory.CreateDirectory(destination);
                var targetVhdx = Path.Combine(destination, "storage.vhdx");

                progress?.Report($"复制会话 {name}（{WslcDataInventory.FormatBytes(new FileInfo(vhdx).Length)}）...");
                await CopyFileAsync(vhdx, targetVhdx, ct).ConfigureAwait(false);

                var sourceSize = new FileInfo(vhdx).Length;
                var targetSize = new FileInfo(targetVhdx).Length;
                if (sourceSize != targetSize)
                    return new DataOperationResult(false,
                        $"会话 {name} 复制后大小不一致（{sourceSize} != {targetSize}），已中止，原数据未改动。", details);

                details.Add($"已复制 {name}（{WslcDataInventory.FormatBytes(targetSize)}）");
            }

            progress?.Report("正在更新 settings.yaml 的 storagePath...");
            var current = _settingsFile.Read();
            _settingsFile.Write(new WslcSessionFileSettings(
                current.CpuCount, current.MemorySize, current.MaxStorageSize, target,
                current.DefaultBindingAddress, current.HostLoopback, current.IdleTimeout, current.CredentialStore));

            details.Add($"已将 storagePath 更新为 {target}");
            details.Add("原数据仍保留在原位置，确认新会话可正常启动后可手动删除。");
            return new DataOperationResult(true, "会话数据迁移完成。", details);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new DataOperationResult(false, $"迁移失败：{ex.Message}", details);
        }
    }

    public async Task<DataOperationResult> BackupAsync(
        string targetDirectory, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
            return new DataOperationResult(false, "备份目录为空。", []);

        var inventory = await InspectAsync(ct).ConfigureAwait(false);
        if (inventory.Sessions.Count == 0)
            return new DataOperationResult(false, $"没有可备份的会话数据（{inventory.StorageRoot}）。", []);

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var backupRoot = Path.Combine(Path.GetFullPath(targetDirectory.Trim()), $"wslc-backup-{stamp}");
        var details = new List<string>();

        try
        {
            Directory.CreateDirectory(backupRoot);

            foreach (var session in inventory.Sessions)
            {
                ct.ThrowIfCancellationRequested();
                var destination = Path.Combine(backupRoot, session.SessionName);
                Directory.CreateDirectory(destination);
                var target = Path.Combine(destination, "storage.vhdx");

                progress?.Report($"备份 {session.SessionName}（{WslcDataInventory.FormatBytes(session.SizeBytes)}）...");
                await CopyFileAsync(session.VhdxPath, target, ct).ConfigureAwait(false);

                if (new FileInfo(target).Length != session.SizeBytes)
                    return new DataOperationResult(false,
                        $"备份 {session.SessionName} 大小校验失败，备份可能不完整。", details);

                details.Add($"已备份 {session.SessionName}");
            }

            var settingsPath = _settingsFile.FilePath;
            if (File.Exists(settingsPath))
            {
                var settingsCopy = Path.Combine(backupRoot, "settings.yaml");
                File.Copy(settingsPath, settingsCopy, overwrite: true);
                details.Add("已备份 settings.yaml");
            }

            details.Add($"备份目录：{backupRoot}");
            return new DataOperationResult(true, "备份完成。", details);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new DataOperationResult(false, $"备份失败：{ex.Message}", details);
        }
    }

    public async Task<DataOperationResult> RestoreAsync(
        string backupDirectory, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory) || !Directory.Exists(backupDirectory))
            return new DataOperationResult(false, "备份目录不存在。", []);

        var targetSessions = Path.Combine(ResolveStorageRoot(), "wslc", "sessions");
        var details = new List<string>();

        try
        {
            Directory.CreateDirectory(targetSessions);
            foreach (var dir in Directory.EnumerateDirectories(backupDirectory))
            {
                ct.ThrowIfCancellationRequested();
                var vhdx = Path.Combine(dir, "storage.vhdx");
                if (!File.Exists(vhdx)) continue;

                var name = Path.GetFileName(dir);
                var destination = Path.Combine(targetSessions, name);
                Directory.CreateDirectory(destination);
                var target = Path.Combine(destination, "storage.vhdx");

                progress?.Report($"恢复会话 {name}...");
                await CopyFileAsync(vhdx, target, ct).ConfigureAwait(false);
                details.Add($"已恢复 {name}");
            }

            var settingsCopy = Path.Combine(backupDirectory, "settings.yaml");
            if (File.Exists(settingsCopy))
            {
                File.Copy(settingsCopy, _settingsFile.FilePath, overwrite: true);
                details.Add("已恢复 settings.yaml");
            }

            if (details.Count == 0)
                return new DataOperationResult(false, "备份目录中没有可恢复的会话。", []);

            return new DataOperationResult(true, "恢复完成。", details);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new DataOperationResult(false, $"恢复失败：{ex.Message}", details);
        }
    }

    public async Task<DataOperationResult> CleanOrphansAsync(
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var inventory = await InspectAsync(ct).ConfigureAwait(false);
        if (inventory.Orphans.Count == 0)
            return new DataOperationResult(true, "没有发现孤儿会话目录。", []);

        var sessionsDir = Path.Combine(inventory.StorageRoot, "wslc", "sessions");
        var details = new List<string>();
        foreach (var name in inventory.Orphans)
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.Combine(sessionsDir, name);
            try
            {
                progress?.Report($"清理孤儿目录 {name}...");
                if (IsReparsePoint(path))
                {
                    Directory.Delete(path, recursive: false);
                }
                else
                {
                    Directory.Delete(path, recursive: true);
                }
                details.Add($"已删除 {name}");
            }
            catch (Exception ex)
            {
                details.Add($"删除 {name} 失败：{ex.Message}");
            }
        }

        return new DataOperationResult(details.Any(d => d.StartsWith("已删除", StringComparison.Ordinal)),
            $"清理完成，共处理 {details.Count} 项。", details);
    }

    private static async Task CopyFileAsync(string source, string target, CancellationToken ct)
    {
        const int bufferSize = 1024 * 1024;
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, useAsync: true);
        await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, useAsync: true);

        var buffer = new byte[bufferSize];
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            if (Directory.Exists(path))
                return new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint);
            if (File.Exists(path))
                return new FileInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
        }
        return false;
    }
}
