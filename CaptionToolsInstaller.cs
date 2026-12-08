using System.IO.Compression;
using System.Security.Cryptography;

namespace KoVideo;

internal sealed record CaptionTools(string Ffmpeg, string Whisper, string Model);
internal enum WhisperCaptionModel { Base, Small, Medium, LargeV3Turbo, LargeV3 }
internal enum QwenCaptionModel { FourB, EightB }
internal sealed record LocalTranslationTools(string Server, string Model, bool UseGpu = false,
    QwenCaptionModel Size = QwenCaptionModel.FourB)
{
    public string ModelName => CaptionToolsInstaller.QwenName(Size);
}

internal sealed class CaptionToolsInstaller(string root)
{
    private static readonly HttpClient Client = new();
    private static readonly Package Ffmpeg = new("FFmpeg",
        "https://github.com/GyanD/codexffmpeg/releases/download/8.1.2/ffmpeg-8.1.2-essentials_build.zip",
        "db580001caa24ac104c8cb856cd113a87b0a443f7bdf47d8c12b1d740584a2ec", 120_000_000);
    private static readonly Package Whisper = new("Whisper",
        "https://github.com/ggml-org/whisper.cpp/releases/download/v1.8.3/whisper-bin-x64.zip",
        "d824b1e37599f882b396e73f1ee0bfd5d0529f700314c48311dcbd00b803321d", 8_000_000);
    private static readonly Package WhisperCuda = new("Whisper CUDA 도구",
        "https://github.com/ggml-org/whisper.cpp/releases/download/v1.8.3/whisper-cublas-12.4.0-bin-x64.zip",
        "c12a563333d3c3707be70754dc0e87c1cb58aa6333a87055bbcf9b524488dfb0", 459_854_042);
    private static readonly Package Model = new("Whisper 다국어 모델",
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/fb5ed9369c26eaf08392504d8446da431e0fffb9/ggml-base.bin",
        "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe", 160_000_000);
    private static readonly Package Small = new("Whisper Small 모델",
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/fb5ed9369c26eaf08392504d8446da431e0fffb9/ggml-small.bin",
        "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b", 487_601_967);
    private static readonly Package Medium = new("Whisper Medium 모델",
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/fb5ed9369c26eaf08392504d8446da431e0fffb9/ggml-medium.bin",
        "6c14d5adee5f86394037b4e4e8b59f1673b6cee10e3cf0b11bbdbee79c156208", 1_533_763_059);
    private static readonly Package Turbo = new("Whisper Large-v3 Turbo 모델",
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/fb5ed9369c26eaf08392504d8446da431e0fffb9/ggml-large-v3-turbo.bin",
        "1fc70f774d38eb169993ac391eea357ef47c88757ef72ee5943879b7e8e2bc69", 1_624_555_275);
    private static readonly Package Large = new("Whisper Large-v3 모델",
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/fb5ed9369c26eaf08392504d8446da431e0fffb9/ggml-large-v3.bin",
        "64d182b440b98d5203c4f9bd541544d84c605196c4f7b845dfa11fb23594d1e2", 3_095_033_483);
    private const long QwenSize = 2_497_280_256;
    private const string QwenFile = "Qwen3-4B-Q4_K_M.gguf";
    private static readonly Package Llama = new("llama.cpp",
        "https://github.com/ggml-org/llama.cpp/releases/download/b13043/llama-b13043-bin-win-cpu-x64.zip",
        "cda6bd83045242f4d1490bc7ff7bf44720db61e71175d23a67c7a86cc5d57886", 40_000_000);
    private static readonly Package Qwen = new("Qwen3-4B 모델",
        "https://huggingface.co/Qwen/Qwen3-4B-GGUF/resolve/a9a60d009fa7ff9606305047c2bf77ac25dbec49/" + QwenFile,
        "7485fe6f11af29433bc51cab58009521f205840f5b4ae3a32fa7f92e8534fdf5", QwenSize);
    private const string Qwen8File = "Qwen3-8B-Q4_K_M.gguf";
    private static readonly Package Qwen8 = new("Qwen3-8B 모델",
        "https://huggingface.co/Qwen/Qwen3-8B-GGUF/resolve/7c41481f57cb95916b40956ab2f0b139b296d974/" + Qwen8File,
        "d98cdcbd03e17ce47681435b5150e34c1417f50b5c0019dd560e4882c5745785", 5_027_783_488);
    private static readonly Package Vulkan = new("GPU 번역 도구",
        "https://github.com/ggml-org/llama.cpp/releases/download/b13043/llama-b13043-bin-win-vulkan-x64.zip",
        "d5a066fc096a97da4e26a37050bdcdaa18404f596dc59d147a771db0be13fc87", 50_000_000);

    public static CaptionToolsInstaller Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KoView", "CaptionTools"));

    private string InstalledDirectory => Path.Combine(root, "ffmpeg-8.1.2-whisper-1.8.3-base");
    public CaptionTools? Installed => ReadTools(InstalledDirectory);
    private string WhisperCudaDirectory => Path.Combine(root, "whisper-1.8.3-cuda-12.4");
    private string WhisperDirectory(WhisperCaptionModel model) => Path.Combine(root, $"whisper-{model.ToString().ToLowerInvariant()}");
    private string LegacyQwenDirectory => Path.Combine(root, "llama-b13043-qwen3-4b");
    private string CpuTranslationDirectory => Path.Combine(root, "llama-b13043-cpu");
    private string GpuTranslationDirectory => Path.Combine(root, "llama-b13043-vulkan");
    public static string QwenName(QwenCaptionModel model) => model == QwenCaptionModel.EightB ? "Qwen3-8B" : "Qwen3-4B";
    public static string WhisperName(WhisperCaptionModel model) => model switch
    {
        WhisperCaptionModel.LargeV3Turbo => "Large-v3 Turbo",
        WhisperCaptionModel.LargeV3 => "Large-v3",
        _ => model.ToString()
    };

    private static Package WhisperPackage(WhisperCaptionModel model) => model switch
    {
        WhisperCaptionModel.Small => Small,
        WhisperCaptionModel.Medium => Medium,
        WhisperCaptionModel.LargeV3Turbo => Turbo,
        WhisperCaptionModel.LargeV3 => Large,
        _ => throw new ArgumentOutOfRangeException(nameof(model))
    };

    public CaptionTools? GetWhisperTools(WhisperCaptionModel model, bool useCuda = false)
    {
        var tools = Installed;
        if (tools is null)
            return null;
        if (useCuda)
        {
            if (ReadCudaWhisper(WhisperCudaDirectory) is not { } whisper)
                return null;
            tools = tools with { Whisper = whisper };
        }
        if (model == WhisperCaptionModel.Base)
            return tools;
        var package = WhisperPackage(model);
        return ReadModel(Path.Combine(WhisperDirectory(model), package.Filename), package.MaximumBytes) is { } file
            ? tools with { Model = file } : null;
    }

    public LocalTranslationTools? GetLocalTranslation(QwenCaptionModel model, bool useGpu) =>
        GetQwenModel(model) is { } file && GetServer(useGpu) is { } server
            ? new(server, file, useGpu, model) : null;

    private string QwenDirectory(QwenCaptionModel model) => Path.Combine(root, QwenName(model).ToLowerInvariant());

    private string? GetQwenModel(QwenCaptionModel model) =>
        model == QwenCaptionModel.EightB
            ? ReadModel(Path.Combine(QwenDirectory(model), Qwen8File), Qwen8.MaximumBytes)
            : ReadModel(Path.Combine(LegacyQwenDirectory, QwenFile), QwenSize)
                ?? ReadModel(Path.Combine(QwenDirectory(model), QwenFile), QwenSize);

    private static string? ReadModel(string path, long size) =>
        new FileInfo(path) is { Exists: true } info && info.Length == size ? path : null;

    private string? GetServer(bool useGpu) => useGpu
        ? ReadServer(GpuTranslationDirectory, true)
        : ReadServer(LegacyQwenDirectory, false) ?? ReadServer(CpuTranslationDirectory, false);

    public async Task InstallAsync(IProgress<(string Step, int? Percent)> progress, CancellationToken cancellation,
        WhisperCaptionModel model = WhisperCaptionModel.Base, bool useCuda = false)
    {
        await InstallBundleAsync(InstalledDirectory, () => Installed is not null,
            (stage, payload) => PrepareCaptionToolsAsync(stage, payload, progress, cancellation), cancellation).ConfigureAwait(false);
        if (model != WhisperCaptionModel.Base)
        {
            var package = WhisperPackage(model);
            await InstallModelAsync(WhisperDirectory(model), package.Filename, package,
                () => GetWhisperTools(model) is not null, progress, cancellation)
                .ConfigureAwait(false);
        }
        if (useCuda)
        {
            await InstallBundleAsync(WhisperCudaDirectory, () => ReadCudaWhisper(WhisperCudaDirectory) is not null,
                async (stage, payload) =>
                {
                    string archive = Path.Combine(stage, "whisper-cuda.zip");
                    await DownloadAsync(WhisperCuda, archive, progress, cancellation).ConfigureAwait(false);
                    progress.Report(("Whisper CUDA 압축 푸는 중…", null));
                    ZipFile.ExtractToDirectory(archive, payload);
                    string whisper = ReadCudaWhisper(payload)
                        ?? throw new IOException("Whisper CUDA 실행 파일 또는 런타임을 찾을 수 없습니다.");
                    await KoreanCaptionGenerator.RunAsync(whisper, cancellation, "--help").ConfigureAwait(false);
                }, cancellation).ConfigureAwait(false);
        }
    }

    public async Task InstallLocalTranslationAsync(IProgress<(string Step, int? Percent)> progress, CancellationToken cancellation,
        QwenCaptionModel model, bool useGpu, WhisperCaptionModel whisperModel, bool whisperUseCuda = false)
    {
        await InstallAsync(progress, cancellation, whisperModel, whisperUseCuda).ConfigureAwait(false);
        await InstallBundleAsync(useGpu ? GpuTranslationDirectory : CpuTranslationDirectory,
            () => GetServer(useGpu) is not null, async (stage, payload) =>
        {
            Directory.CreateDirectory(stage);
            string archive = Path.Combine(stage, "llama.zip");
            await DownloadAsync(useGpu ? Vulkan : Llama, archive, progress, cancellation).ConfigureAwait(false);
            progress.Report(("llama.cpp 압축 푸는 중…", null));
            ZipFile.ExtractToDirectory(archive, payload);
            string server = ReadServer(payload, useGpu) ?? throw new IOException("로컬 번역 도구의 실행 파일을 찾을 수 없습니다.");
            string[] check = useGpu ? ["--list-devices", "--device", "Vulkan0"] : ["--version"];
            await KoreanCaptionGenerator.RunAsync(server, cancellation, check)
                .ConfigureAwait(false);
        }, cancellation).ConfigureAwait(false);
        bool large = model == QwenCaptionModel.EightB;
        await InstallModelAsync(QwenDirectory(model), large ? Qwen8File : QwenFile, large ? Qwen8 : Qwen,
            () => GetQwenModel(model) is not null, progress, cancellation).ConfigureAwait(false);
    }

    private Task InstallModelAsync(string directory, string filename, Package package, Func<bool> installed,
        IProgress<(string Step, int? Percent)> progress, CancellationToken cancellation) =>
        InstallBundleAsync(directory, installed, (_, payload) =>
        {
            Directory.CreateDirectory(payload);
            return DownloadAsync(package, Path.Combine(payload, filename), progress, cancellation);
        }, cancellation);

    private static string? ReadServer(string directory, bool useGpu)
    {
        string server = Path.Combine(directory, "llama-server.exe");
        return File.Exists(server) && File.Exists(Path.Combine(directory, "llama-server-impl.dll"))
            && (!useGpu || File.Exists(Path.Combine(directory, "ggml-vulkan.dll"))) ? server : null;
    }

    private async Task InstallBundleAsync(string destination, Func<bool> installed,
        Func<string, string, Task> prepare, CancellationToken cancellation)
    {
        Directory.CreateDirectory(root);
        using var installLock = new FileStream(Path.Combine(root, "install.lock"), FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None);
        if (installed())
            return;

        string stage = Path.Combine(root, "install-" + Guid.NewGuid().ToString("N"));
        string payload = Path.Combine(stage, "payload");
        string previous = Path.Combine(stage, "previous");
        try
        {
            await prepare(stage, payload).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (Directory.Exists(destination))
                Directory.Move(destination, previous);
            try { Directory.Move(payload, destination); }
            catch
            {
                if (Directory.Exists(previous))
                    Directory.Move(previous, destination);
                throw;
            }
        }
        finally
        {
            if (!Directory.Exists(previous) || Directory.Exists(destination))
                DeleteStage(stage);
        }
    }

    private static async Task PrepareCaptionToolsAsync(string stage, string payload,
        IProgress<(string Step, int? Percent)> progress, CancellationToken cancellation)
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

    private static string? ReadCudaWhisper(string directory)
    {
        string release = Path.Combine(directory, "Release");
        string executable = Path.Combine(release, "whisper-cli.exe");
        return File.Exists(executable)
            && new[] { "whisper.dll", "ggml.dll", "ggml-base.dll", "ggml-cpu.dll", "ggml-cuda.dll",
                "cudart64_12.dll", "cublas64_12.dll", "cublasLt64_12.dll" }
                .All(name => File.Exists(Path.Combine(release, name))) ? executable : null;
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

    private sealed record Package(string Name, string Url, string Sha256, long MaximumBytes)
    {
        public string Filename => Path.GetFileName(new Uri(Url).AbsolutePath);
    }
}
