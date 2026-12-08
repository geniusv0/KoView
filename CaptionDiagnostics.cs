using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace KoVideo;

internal enum CaptionModelLoadState { Waiting, Loading, Ready }

internal sealed class CaptionDiagnostics(string source)
{
    private const long MaxLogBytes = 512 * 1024;
    private static readonly object Gate = new();
    private readonly string primary = Path.ChangeExtension(source, ".ko-caption.log");
    private readonly string sourceKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.ToUpperInvariant())))[..16];
    private string? path;
    private Progress? progress;
    public volatile CaptionModelLoadState WhisperLoadState;
    public volatile CaptionModelLoadState QwenLoadState;

    internal sealed record Progress(string Text, long StartedAt, CancellationToken Cancellation);

    public Progress? CurrentProgress => Volatile.Read(ref progress);

    public void ShowProgress(string text, CancellationToken cancellation)
    {
        if (!cancellation.IsCancellationRequested)
            Volatile.Write(ref progress, new Progress(text, Environment.TickCount64, cancellation));
    }

    public void ClearProgress() => Volatile.Write(ref progress, null);

    public string? Write(string message)
    {
        string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {message}";
        lock (Gate)
        {
            if (TryAppend(path ?? primary, line))
                return path ??= primary;

            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "KoView", "CaptionLogs");
            string fallback = Path.Combine(folder, $"{sourceKey}.ko-caption.log");
            return path = TryAppend(fallback, line) ? fallback : null;
        }
    }

    public void Failure(string stage, Exception error)
    {
        var causes = new List<string>();
        for (Exception? cause = error; cause is not null && causes.Count < 4; cause = cause.InnerException)
        {
            string extra = cause switch
            {
                Win32Exception native => $", Win32={native.NativeErrorCode}",
                HttpRequestException http when http.StatusCode is { } status => $", HTTP={(int)status}",
                _ => ""
            };
            if (cause.Data["ExitCode"] is int exit)
                extra += $", exit={exit}";
            causes.Add($"{cause.GetType().Name} (0x{cause.HResult:X8}{extra})");
        }
        Write($"오류 · {stage} · {string.Join(" → ", causes)}");
    }

    public static string? SelectQwenDiagnostic(string line)
    {
        line = line.Trim();
        if (line.Length == 0 || line.Contains("prompt", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("authorization", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("api-key", StringComparison.OrdinalIgnoreCase))
            return null;

        bool backend = line.StartsWith("ggml_vulkan:", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("ggml_backend_vk", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("ggml_cuda", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(line, @"^Vulkan\d+:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        bool resource = Regex.IsMatch(line,
            @"out of (?:device )?memory|OutOfDeviceMemory|VK_ERROR_[A-Z_]+|failed to allocate|allocation failed|offload(?:ed|ing).*layers",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!backend && !resource)
            return null;

        line = Regex.Replace(line, @"(?:[A-Za-z]:[\\/]|\\\\)[^\r\n""']+", "[경로]");
        line = Regex.Replace(line, @"\b[0-9a-fA-F]{48}\b", "[인증 정보]");
        return line.Length > 360 ? line[..360] : line;
    }

    private static bool TryAppend(string filename, string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filename)!);
            var file = new FileInfo(filename);
            if (file.Exists && file.Length >= MaxLogBytes)
                File.Move(filename, filename + ".previous", overwrite: true);
            File.AppendAllText(filename, line + Environment.NewLine, Encoding.UTF8);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
