using System.Diagnostics;
using System.Text;

namespace WSLCC.Core.Services;

public sealed record ElevatedResult(int ExitCode, string Output)
{
    public bool Success => ExitCode == 0;

    public static ElevatedResult Failed(string message) => new(-1, message);
}

public interface IElevatedRunner
{
    Task<ElevatedResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct = default);

    Task<ElevatedResult> RunScriptAsync(string script, CancellationToken ct = default);
}

public sealed class ElevatedRunner : IElevatedRunner
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    public Task<ElevatedResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct = default)
    {
        var quoted = new StringBuilder();
        foreach (var arg in arguments)
        {
            if (quoted.Length > 0) quoted.Append(' ');
            quoted.Append(Quote(arg));
        }
        return RunCoreAsync(fileName, quoted.ToString(), ct);
    }

    public Task<ElevatedResult> RunScriptAsync(string script, CancellationToken ct = default)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        return RunCoreAsync(
            "powershell.exe",
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            ct);
    }

    private static async Task<ElevatedResult> RunCoreAsync(string fileName, string arguments, CancellationToken ct)
    {
        var outputPath = Path.Combine(Path.GetTempPath(), $"wslcc-elevated-{Guid.NewGuid():N}.log");
        var exitPath = Path.Combine(Path.GetTempPath(), $"wslcc-elevated-{Guid.NewGuid():N}.exit");

        var inner = $"{fileName} {arguments} *> '{outputPath}'; $LASTEXITCODE | Out-File -FilePath '{exitPath}' -Encoding ascii -NoNewline";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(inner));

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Environment.SystemDirectory,
        };

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
                return ElevatedResult.Failed("未能启动提权进程。");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(DefaultTimeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return ElevatedResult.Failed($"操作超时（{DefaultTimeout.TotalMinutes:0} 分钟）。");
            }

            var output = await ReadTextAsync(outputPath).ConfigureAwait(false);
            var exitCode = await ReadExitCodeAsync(exitPath).ConfigureAwait(false);
            if (exitCode is null)
                return ElevatedResult.Failed(string.IsNullOrWhiteSpace(output)
                    ? "提权操作未返回退出码，可能被用户取消。"
                    : output);

            return new ElevatedResult(exitCode.Value, output);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return ElevatedResult.Failed("用户取消了管理员权限请求。");
        }
        catch (Exception ex)
        {
            return ElevatedResult.Failed($"提权执行失败：{ex.Message}");
        }
        finally
        {
            TryDelete(outputPath);
            TryDelete(exitPath);
        }
    }

    private static async Task<string> ReadTextAsync(string path)
    {
        try
        {
            if (!File.Exists(path)) return string.Empty;
            return await File.ReadAllTextAsync(path).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task<int?> ReadExitCodeAsync(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = (await File.ReadAllTextAsync(path).ConfigureAwait(false)).Trim();
            return int.TryParse(text, out var value) ? value : null;
        }
        catch
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }

    private static string Quote(string value)
        => value.Length > 0 && value.IndexOfAny([' ', '\t', '"']) < 0 ? value : $"'{value.Replace("'", "''")}'";
}
