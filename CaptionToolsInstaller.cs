using System.IO.Compression;
using System.Security.Cryptography;

namespace KoVideo;

internal sealed record CaptionTools(string Ffmpeg, string Whisper, string Model);

internal sealed class CaptionToolsInstaller(string root)
{
    private static readonly HttpClient Client = new();
    private static readonly Package Ffmpeg = new("FFmpeg",
        "https://github.com/GyanD/codexffmpeg/releases/download/8.1.2/ffmpeg-8.1.2-essentials_build.zip",
        "db580001caa24ac104c8cb856cd113a87b0a443f7bdf47d8c12b1d740584a2ec", 120_000_000);
    private static readonly Package Whisper = new("Whisper",
        "https://github.com/ggml-org/whisper.cpp/releases/download/v1.8.3/whisper-bin-x64.zip",
        "d824b1e37599f882b396e73f1ee0bfd5d0529f700314c48311dcbd00b803321d", 8_000_000);
    private static readonly Package Model = new("Whisper 다국어 모델",
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/fb5ed9369c26eaf08392504d8446da431e0fffb9/ggml-base.bin",
        "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe", 160_000_000);

    public static CaptionToolsInstaller Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KoView", "CaptionTools"));

    private string InstalledDirectory => Path.Combine(root, "ffmpeg-8.1.2-whisper-1.8.3-base");
    public CaptionTools? Installed => ReadTools(InstalledDirectory);

    public async Task InstallAsync(IProgress<(string Step, int? Percent)> progress, CancellationToken cancellation)
    {
        Directory.CreateDirectory(root);
        using var installLock = new FileStream(Path.Combine(root, "install.lock"), FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None);
        if (Installed is not null)
            return;

        string stage = Path.Combine(root, "install-" + Guid.NewGuid().ToString("N"));
        string payload = Path.Combine(stage, "payload");
        string previous = Path.Combine(stage, "previous");
        try
        {
            var ffmpegDirectory = Directory.CreateDirectory(Path.Combine(payload, "ffmpeg"));
            string ffmpegZip = Path.Combine(stage, "ffmpeg.zip");
            await DownloadAsync(Ffmpeg, ffmpegZip, progress, cancellation).ConfigureAwait(false);
            using (var archive = ZipFile.OpenRead(ffmpegZip))
            {
                progress.Report(("FFmpeg 압축 푸는 중…", null));
                var executable = archive.Entries.Single(entry => entry.FullName.EndsWith("/bin/ffmpeg.exe", StringComparison.Ordinal));
                executable.ExtractToFile(Path.Combine(ffmpegDirectory.FullName, executable.Name));
                archive.Entries.FirstOrDefault(entry => entry.Name == "LICENSE")
                    ?.ExtractToFile(Path.Combine(ffmpegDirectory.FullName, "LICENSE"));
            }

            string whisperZip = Path.Combine(stage, "whisper.zip");
            await DownloadAsync(Whisper, whisperZip, progress, cancellation).ConfigureAwait(false);
            progress.Report(("Whisper 압축 푸는 중…", null));
            ZipFile.ExtractToDirectory(whisperZip, Path.Combine(payload, "whisper"));
            await DownloadAsync(Model, Path.Combine(payload, "ggml-base.bin"), progress, cancellation).ConfigureAwait(false);
            var tools = ReadTools(payload)
                ?? throw new IOException("자막 도구 패키지에서 실행에 필요한 파일을 찾을 수 없습니다.");
            progress.Report(("자막 도구 실행 확인 중…", null));
            await KoreanCaptionGenerator.RunAsync(tools.Ffmpeg, cancellation, "-version").ConfigureAwait(false);
            await KoreanCaptionGenerator.RunAsync(tools.Whisper, cancellation, "--help").ConfigureAwait(false);

            cancellation.ThrowIfCancellationRequested();
            if (Directory.Exists(InstalledDirectory))
                Directory.Move(InstalledDirectory, previous);
            try { Directory.Move(payload, InstalledDirectory); }
            catch
            {
                if (Directory.Exists(previous))
                    Directory.Move(previous, InstalledDirectory);
                throw;
            }
        }
        finally
        {
            if (!Directory.Exists(previous) || Directory.Exists(InstalledDirectory))
                DeleteStage(stage);
        }
    }

    private static CaptionTools? ReadTools(string directory)
    {
        string ffmpeg = Path.Combine(directory, "ffmpeg", "ffmpeg.exe");
        string whisper = Path.Combine(directory, "whisper", "Release", "whisper-cli.exe");
        string model = Path.Combine(directory, "ggml-base.bin");
        string whisperDirectory = Path.GetDirectoryName(whisper)!;
        return new FileInfo(ffmpeg) is { Exists: true, Length: 101_897_728 }
            && new FileInfo(model) is { Exists: true, Length: 147_951_465 }
            && File.Exists(whisper)
            && new[] { "whisper.dll", "ggml.dll", "ggml-base.dll", "ggml-cpu.dll" }
                .All(name => File.Exists(Path.Combine(whisperDirectory, name)))
            ? new(ffmpeg, whisper, model) : null;
    }

    private static async Task DownloadAsync(Package package, string path, IProgress<(string, int?)> progress,
        CancellationToken cancellation)
    {
        progress.Report(($"{package.Name} 다운로드 중…", null));
        using var response = await Client.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, cancellation)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        long? size = response.Content.Headers.ContentLength;
        if (size > package.MaximumBytes)
            throw new IOException($"{package.Name} 다운로드 크기가 올바르지 않습니다.");

        await using var source = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            128 * 1024, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long written = 0;
        int lastPercent = -1;
        while (true)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            int read = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            if (read == 0)
                break;
            written += read;
            if (written > package.MaximumBytes)
                throw new IOException($"{package.Name} 다운로드 크기가 올바르지 않습니다.");
            hash.AppendData(buffer.AsSpan(0, read));
            await target.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
            int percent = size is > 0 ? (int)Math.Min(99, written * 100 / size.Value) : -1;
            if (percent != lastPercent)
                progress.Report(($"{package.Name} 다운로드 중…", lastPercent = percent));
        }
        if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"{package.Name} 파일의 SHA-256이 일치하지 않습니다.");
    }

    private static void DeleteStage(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed record Package(string Name, string Url, string Sha256, long MaximumBytes);
}
