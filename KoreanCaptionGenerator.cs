using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KoVideo;

internal sealed record KoreanCaption(double Start, double End, string Text);

internal sealed class KoreanCaptionGenerator : IDisposable
{
    private const int CachedWindowLimit = 8;
    private const string SoundLabel = """
        (?: (?:audience\s+|crowd\s+|관객\s*)?
            (?:laughter|laughs?|laughing|chuckles?|giggles?|웃음|웃음소리|웃는\ 소리)
          | sighs? | sighing | breath(?:ing)? | inhales? | exhales? | silence | pause | music | applause | noise
          | no\ speech | no\ spoken\ words | inaudible | 말이\ 없음 | 숨소리 | 한숨 | 침묵 | 무음 | 음악 | 박수 | 잡음
          | 笑い声 | 笑い | 笑 | ため息 | 無音 | 拍手 | 音楽 | 笑声 | 叹气 | 掌声 | 音乐 )
        """;
    private static readonly Regex SoundOnly = new($$"""
        \A(?:
            [\s.,…~!?·♪♫♬]+
          | (?:ha[ .,!?]*){2,} | (?:he[ .,!?]*){2,} | [ㅋㅎ]{2,} | [哈呵]{2,} | (?:ハハ|はは)+
          | [\[(（【<*]\s*{{SoundLabel}}(?:\s*[,;/]\s*{{SoundLabel}})*\s*[\])）】>*]
        )*\z
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.IgnoreCase |
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private readonly CaptionTools tools;
    private readonly string whisperName;
    private readonly bool whisperUseCuda;
    private readonly CaptionTranslator? translator;
    private readonly Dictionary<CaptionWindow, Transcript> transcripts = new();
    private readonly record struct CaptionWindow(string Source, int Stream, double Start, double Length);
    private sealed record Transcript(KoreanCaption[] Captions, string? Language);

    public KoreanCaptionGenerator(CaptionProvider provider, bool useGpu = false,
        WhisperCaptionModel whisperModel = WhisperCaptionModel.Base, QwenCaptionModel qwenModel = QwenCaptionModel.FourB,
        CaptionDiagnostics? diagnostics = null, bool whisperUseCuda = false)
    {
        Provider = provider;
        whisperName = CaptionToolsInstaller.WhisperName(whisperModel);
        this.whisperUseCuda = whisperUseCuda;
        Diagnostics = diagnostics;
        var installer = CaptionToolsInstaller.Default;
        var installedTools = installer.GetWhisperTools(whisperModel, whisperUseCuda);
        if (installedTools is null && whisperUseCuda)
            throw new InvalidOperationException("설정에서 Whisper NVIDIA GPU (CUDA) 도구를 설치하세요.");
        tools = installedTools
            ?? (whisperModel == WhisperCaptionModel.Base
                ? new CaptionTools(FindTool("ffmpeg.exe"), FindTool("whisper-cli.exe"), ReadModelPath())
                : throw new InvalidOperationException($"설정의 ‘Whisper 음성 인식 모델’에서 {CaptionToolsInstaller.WhisperName(whisperModel)} 모델을 설치하세요."));
        if (provider == CaptionProvider.KoreanSpeech)
            return;
        translator = provider == CaptionProvider.Local
            ? new CaptionTranslator(installer.GetLocalTranslation(qwenModel, useGpu)
                ?? throw new InvalidOperationException($"설정의 ‘Qwen 로컬 번역 모델’에서 {CaptionToolsInstaller.QwenName(qwenModel)}와 필요한 장치 도구를 설치하세요."), diagnostics)
            : new CaptionTranslator(provider);
    }
    public CaptionProvider Provider { get; }
    public CaptionDiagnostics? Diagnostics { get; }
    public void Dispose() => translator?.Dispose();

    public async Task<KoreanCaption[]> GenerateAsync(string source, int stream, double start, double windowLength,
        double duration, CancellationToken cancellation)
    {
        var windowWatch = Stopwatch.StartNew();
        var target = new CaptionWindow(source, stream, start, Math.Min(windowLength, duration - start));
        var transcript = await GetTranscriptAsync(target, cancellation).ConfigureAwait(false);
        var captions = transcript.Captions;
        if (Diagnostics is { } diagnostics)
        {
            string language = transcript.Language is { Length: 2 or 3 } code && code.All(char.IsAsciiLetterLower)
                ? code : "미확인";
            diagnostics.Write(FormattableString.Invariant($"음성 인식 완료 · {start:F1}초 · 언어={language} · 대사={captions.Length}"));
        }
        if (captions.Length == 0 || transcript.Language == "ko")
            return captions;

        if (translator is null)
        {
            Diagnostics?.Write("한국어 받아쓰기 모드 · 외국어는 번역하지 않습니다.");
            return captions.Where(caption => caption.Text.Any(character =>
                character is >= '\uAC00' and <= '\uD7A3' or >= '\u1100' and <= '\u11FF' or >= '\u3130' and <= '\u318F')).ToArray();
        }

        double beforeStart = Math.Max(0, start - windowLength);
        double afterStart = start + windowLength;
        // Cached context is always available. Avoid making an already late local cue wait for more speech recognition.
        TimeSpan? ContextBudget() => Provider == CaptionProvider.Local
            ? TimeSpan.FromSeconds(windowLength) - windowWatch.Elapsed : null;
        var before = await GetContextAsync(target with { Start = beforeStart, Length = start - beforeStart }, ContextBudget(), cancellation)
            .ConfigureAwait(false);
        var after = await GetContextAsync(target with { Start = afterStart, Length = Math.Min(windowLength, duration - afterStart) },
            ContextBudget(), cancellation).ConfigureAwait(false);
        try
        {
            Diagnostics?.ShowProgress("한국어 자막 번역 중", cancellation);
            Diagnostics?.Write(FormattableString.Invariant($"번역 시작 · {start:F1}초 · 대사={captions.Length}"));
            var watch = Stopwatch.StartNew();
            var translated = await translator.TranslateAsync(captions, cancellation, transcript.Language,
                before.TakeLast(3).Select(caption => caption.Text).ToArray(),
                after.Take(3).Select(caption => caption.Text).ToArray()).ConfigureAwait(false);
            Diagnostics?.Write(FormattableString.Invariant($"번역 완료 · {start:F1}초 · {watch.Elapsed.TotalSeconds:F2}초 소요 · 자막={translated.Length}/{captions.Length}"));
            return translated;
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested)
        {
            Diagnostics?.Failure(FormattableString.Invariant($"번역 · {start:F1}초"), error);
            throw;
        }
    }

    private async Task<KoreanCaption[]> GetContextAsync(CaptionWindow window, TimeSpan? budget, CancellationToken cancellation)
    {
        if (window.Length <= 0)
            return [];

        lock (transcripts)
        {
            if (transcripts.TryGetValue(window, out var cached))
                return cached.Captions;
        }
        if (budget is { Ticks: <= 0 })
        {
            Diagnostics?.Write("실시간 우선 · 추가 맥락 인식을 생략하고 현재 구간을 번역합니다.");
            return [];
        }

        using var contextTimeout = budget.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(cancellation) : null;
        if (budget is { } remaining)
            contextTimeout!.CancelAfter(remaining);
        try
        {
            return (await GetTranscriptAsync(window, contextTimeout?.Token ?? cancellation).ConfigureAwait(false)).Captions;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && contextTimeout?.IsCancellationRequested == true)
        {
            Diagnostics?.Write("실시간 우선 · 앞뒤 맥락 인식 시간이 지나 현재 구간부터 번역합니다.");
            return [];
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or JsonException)
        {
            return [];
        }
    }

    private async Task<Transcript> GetTranscriptAsync(CaptionWindow window, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (transcripts)
        {
            if (transcripts.TryGetValue(window, out var cached))
                return cached;
        }

        var transcript = await TranscribeAsync(window, cancellation).ConfigureAwait(false);
        if (translator is not null)
        {
            lock (transcripts)
            {
                if (!transcripts.ContainsKey(window) && transcripts.Count >= CachedWindowLimit)
                {
                    var farthest = transcripts.Keys.MaxBy(key => key.Source == window.Source && key.Stream == window.Stream
                        ? Math.Abs(key.Start - window.Start) : double.PositiveInfinity);
                    transcripts.Remove(farthest);
                }
                transcripts[window] = transcript;
            }
        }
        return transcript;
    }

    private async Task<Transcript> TranscribeAsync(CaptionWindow window, CancellationToken cancellation)
    {
        var (source, stream, start, length) = window;
        var directory = Directory.CreateTempSubdirectory("KoView-captions-");
        try
        {
            string audio = Path.Combine(directory.FullName, "audio.wav");
            string output = Path.Combine(directory.FullName, "captions");
            await RunCaptionToolAsync("FFmpeg 음성 추출", tools.Ffmpeg, cancellation,
                "-nostdin", "-loglevel", "error", "-protocol_whitelist", "file",
                "-ss", start.ToString("R", CultureInfo.InvariantCulture), "-i", source, "-t",
                length.ToString("R", CultureInfo.InvariantCulture), "-map", $"0:{stream}", "-vn", "-ac", "1",
                "-ar", "16000", "-c:a", "pcm_s16le", audio).ConfigureAwait(false);

            if (new FileInfo(audio).Length < 100 || IsSilentPcm(audio))
                return new([], null);

            await RunCaptionToolAsync("Whisper 음성 인식", tools.Whisper, cancellation,
                "-m", tools.Model, "-l", "auto", "-oj", "-of", output, "-f", audio)
                .ConfigureAwait(false);
            await using var file = File.OpenRead(output + ".json");
            using var transcript = await JsonDocument.ParseAsync(file, cancellationToken: cancellation).ConfigureAwait(false);
            string? sourceLanguage = transcript.RootElement.TryGetProperty("result", out var result)
                && result.TryGetProperty("language", out var language) ? language.GetString() : null;
            var captions = ReadCaptions(transcript.RootElement, start, length);
            if (sourceLanguage == "ja" && translator is not null &&
                captions.Any(caption => caption.Text.Any(character => character is >= '\u3041' and <= '\u30FF')) &&
                !captions.Any(caption => HasJapaneseKanji(caption.Text)))
            {
                // Base Whisper can emit misspelled kana for a whole chunk. A Japanese spelling hint helps recover the words.
                string hintedOutput = output + "-japanese";
                await RunCaptionToolAsync("Whisper 일본어 재인식", tools.Whisper, cancellation, "-m", tools.Model, "-l", "ja",
                    "--prompt", "日本語の文章。漢字と句読点を適切に使います。", "-oj", "-of", hintedOutput, "-f", audio)
                    .ConfigureAwait(false);
                await using var hintedFile = File.OpenRead(hintedOutput + ".json");
                using var hinted = await JsonDocument.ParseAsync(hintedFile, cancellationToken: cancellation).ConfigureAwait(false);
                var hintedCaptions = ReadCaptions(hinted.RootElement, start, length);
                if (hintedCaptions.Any(caption => HasJapaneseKanji(caption.Text)))
                    captions = hintedCaptions;
            }
            return new(captions, sourceLanguage);
        }
        finally
        {
            try { directory.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static bool IsSoundOnly(string text) => SoundOnly.IsMatch(text);

    private async Task RunCaptionToolAsync(string stage, string tool, CancellationToken cancellation,
        params string[] arguments)
    {
        bool whisper = Path.GetFileName(tool).Equals("whisper-cli.exe", StringComparison.OrdinalIgnoreCase);
        if (Diagnostics is not { } diagnostics)
        {
            var unlogged = whisper && whisperUseCuda
                ? RunWhisperAsync(tool, cancellation, arguments, null)
                : RunAsync(tool, cancellation, arguments);
            await unlogged.ConfigureAwait(false);
            return;
        }

        var watch = Stopwatch.StartNew();
        if (whisper)
            diagnostics.WhisperLoadState = CaptionModelLoadState.Loading;
        diagnostics.ShowProgress(whisper ? $"Whisper {whisperName} 모델 로딩 중" : $"{stage} 중", cancellation);
        diagnostics.Write($"{stage} 시작");
        try
        {
            var work = whisper
                ? RunWhisperAsync(tool, cancellation, arguments, line =>
                {
                    if (line.StartsWith("main: processing ", StringComparison.Ordinal) && !cancellation.IsCancellationRequested)
                    {
                        diagnostics.WhisperLoadState = CaptionModelLoadState.Ready;
                        diagnostics.ShowProgress($"Whisper {whisperName} 로딩 100% · 음성 인식 중", cancellation);
                    }
                    var timing = Regex.Match(line, @"^whisper_print_timings:\s+load time\s*=\s*(\d+(?:\.\d+)?)\s+ms");
                    if (timing.Success)
                        diagnostics.Write($"Whisper 모델 로딩 완료 · {timing.Groups[1].Value}ms · {stage}");
                })
                : RunAsync(tool, cancellation, arguments);
            while (!work.IsCompleted)
            {
                var tick = Task.Delay(TimeSpan.FromSeconds(15), cancellation);
                if (await Task.WhenAny(work, tick).ConfigureAwait(false) == work || cancellation.IsCancellationRequested)
                    break;
                diagnostics.Write(FormattableString.Invariant($"{stage} 진행 중 · {watch.Elapsed.TotalSeconds:F0}초 경과"));
            }
            await work.ConfigureAwait(false);
            diagnostics.Write(FormattableString.Invariant($"{stage} 완료 · {watch.Elapsed.TotalSeconds:F2}초 소요 · exit=0"));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (whisper && diagnostics.WhisperLoadState == CaptionModelLoadState.Loading)
                diagnostics.WhisperLoadState = CaptionModelLoadState.Waiting;
            diagnostics.Write(FormattableString.Invariant($"{stage} 취소 · {watch.Elapsed.TotalSeconds:F2}초 경과"));
            throw;
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested)
        {
            if (whisper)
                diagnostics.WhisperLoadState = CaptionModelLoadState.Waiting;
            diagnostics.Failure(FormattableString.Invariant($"{stage} · {watch.Elapsed.TotalSeconds:F2}초 경과"), error);
            throw;
        }
    }

    private async Task RunWhisperAsync(string tool, CancellationToken cancellation, string[] arguments,
        Action<string>? onStandardError)
    {
        if (!whisperUseCuda)
        {
            await RunToolAsync(tool, cancellation, arguments, onStandardError).ConfigureAwait(false);
            return;
        }

        using var gpuCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        bool cudaActive = false;
        try
        {
            await RunToolAsync(tool, gpuCancellation.Token, arguments, line =>
            {
                onStandardError?.Invoke(line);
                if (line.StartsWith("whisper_backend_init_gpu: using CUDA", StringComparison.Ordinal))
                {
                    if (!cudaActive)
                        Diagnostics?.Write($"Whisper GPU 사용 확인 · {line[(line.IndexOf("using ", StringComparison.Ordinal) + 6)..]}");
                    cudaActive = true;
                }
                else if (line.StartsWith("whisper_backend_init_gpu: no GPU found", StringComparison.Ordinal))
                    gpuCancellation.Cancel();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && gpuCancellation.IsCancellationRequested)
        {
            throw new InvalidOperationException("Whisper에서 NVIDIA CUDA 장치를 사용할 수 없습니다. NVIDIA 드라이버 또는 CPU 설정을 확인하세요.");
        }
        if (!cudaActive)
            throw new InvalidOperationException("Whisper에서 NVIDIA CUDA 장치를 확인하지 못했습니다.");
    }

    private static bool IsSilentPcm(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        var stream = reader.BaseStream;
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("RIFF"u8))
            return false;
        stream.Position = 8;
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("WAVE"u8))
            return false;

        while (stream.Length - stream.Position >= 8)
        {
            bool isData = reader.ReadBytes(4).AsSpan().SequenceEqual("data"u8);
            long size = reader.ReadUInt32();
            if (size > stream.Length - stream.Position)
                return false;
            if (!isData)
            {
                stream.Position += size + (size & 1);
                continue;
            }

            // The FFmpeg output is signed PCM, so a digital-silence sample is all zeroes.
            Span<byte> samples = stackalloc byte[4096];
            while (size > 0)
            {
                int read = stream.Read(samples[..(int)Math.Min(size, samples.Length)]);
                if (read == 0 || samples[..read].IndexOfAnyExcept((byte)0) >= 0)
                    return false;
                size -= read;
            }
            return true;
        }
        return false;
    }

    private static bool HasJapaneseKanji(string text) =>
        text.Any(character => character is >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF');

    private static KoreanCaption[] ReadCaptions(JsonElement transcript, double start, double length) =>
        transcript.GetProperty("transcription").EnumerateArray()
            .Select(segment =>
            {
                var offsets = segment.GetProperty("offsets");
                double from = Math.Clamp(offsets.GetProperty("from").GetDouble() / 1000, 0, length);
                double to = Math.Clamp(offsets.GetProperty("to").GetDouble() / 1000, 0, length);
                return new KoreanCaption(start + from, start + to, segment.GetProperty("text").GetString()?.Trim() ?? "");
            })
            .Where(caption => caption.End > caption.Start && !IsSoundOnly(caption.Text))
            .ToArray();

    internal static Task RunAsync(string tool, CancellationToken cancellation, params string[] arguments)
        => RunToolAsync(tool, cancellation, arguments);

    private static async Task RunToolAsync(string tool, CancellationToken cancellation, string[] arguments,
        Action<string>? onStandardError = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var settings = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = onStandardError is not null,
            WorkingDirectory = Path.GetDirectoryName(tool)!
        };
        settings.Environment.Remove("OPENAI_API_KEY");
        settings.Environment.Remove("ANTHROPIC_API_KEY");
        foreach (string argument in arguments)
            settings.ArgumentList.Add(argument);

        using var process = Process.Start(settings)
            ?? throw new InvalidOperationException($"{Path.GetFileName(tool)} 실행에 실패했습니다.");
        if (onStandardError is not null)
        {
            process.ErrorDataReceived += (_, args) =>
            {
                if (args.Data is { } line)
                    onStandardError(line);
            };
            process.BeginErrorReadLine();
        }
        try
        {
            await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        if (process.ExitCode != 0)
        {
            string message = process.ExitCode == unchecked((int)0xC0000135) && Path.GetFileName(tool) == "whisper-cli.exe"
                ? "Whisper 실행에 필요한 DLL이 없습니다. Microsoft Visual C++ 재배포 가능 패키지(x64)를 확인하세요."
                : $"{Path.GetFileName(tool)} 처리에 실패했습니다 (종료 코드 {process.ExitCode}).";
            var error = new InvalidOperationException(message);
            error.Data["ExitCode"] = process.ExitCode;
            throw error;
        }
    }

    private static string ReadModelPath()
    {
        string? file = Environment.GetEnvironmentVariable("KOVIEW_WHISPER_MODEL");
        if (file is null || !Path.IsPathFullyQualified(file) || !File.Exists(file))
            throw new InvalidOperationException("설정의 ‘Whisper 음성 인식 모델’에서 Base 모델을 설치하세요.");
        return file;
    }

    private static string FindTool(string name) => FindToolPath(name)
        ?? throw new InvalidOperationException($"{name} 파일이 필요합니다. 설정의 ‘Whisper 음성 인식 모델’에서 모델을 설치하세요.");

    private static string? FindToolPath(string name)
    {
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        foreach (string folder in folders.Prepend(AppContext.BaseDirectory))
        {
            string candidate = Path.Combine(folder.Trim('"'), name);
            if (Path.IsPathFullyQualified(candidate) && File.Exists(candidate))
                return candidate;
        }
        return null;
    }
}
