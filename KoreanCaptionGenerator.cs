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
    private readonly CaptionTranslator? translator;
    private readonly Dictionary<CaptionWindow, Transcript> transcripts = new();
    private readonly record struct CaptionWindow(string Source, int Stream, double Start, double Length);
    private sealed record Transcript(KoreanCaption[] Captions, string? Language);

    public KoreanCaptionGenerator(CaptionProvider provider, bool useGpu = false,
        WhisperCaptionModel whisperModel = WhisperCaptionModel.Base, QwenCaptionModel qwenModel = QwenCaptionModel.FourB)
    {
        Provider = provider;
        var installer = CaptionToolsInstaller.Default;
        tools = installer.GetWhisperTools(whisperModel)
            ?? (whisperModel == WhisperCaptionModel.Base
                ? new CaptionTools(FindTool("ffmpeg.exe"), FindTool("whisper-cli.exe"), ReadModelPath())
                : throw new InvalidOperationException($"설정의 ‘Whisper 음성 인식 모델’에서 {CaptionToolsInstaller.WhisperName(whisperModel)} 모델을 설치하세요."));
        if (provider == CaptionProvider.KoreanSpeech)
            return;
        translator = provider == CaptionProvider.Local
            ? new CaptionTranslator(installer.GetLocalTranslation(qwenModel, useGpu)
                ?? throw new InvalidOperationException($"설정의 ‘Qwen 로컬 번역 모델’에서 {CaptionToolsInstaller.QwenName(qwenModel)}와 필요한 장치 도구를 설치하세요."))
            : new CaptionTranslator(provider);
    }
    public CaptionProvider Provider { get; }
    public void Dispose() => translator?.Dispose();

    public async Task<KoreanCaption[]> GenerateAsync(string source, int stream, double start, double windowLength,
        double duration, CancellationToken cancellation)
    {
        var target = new CaptionWindow(source, stream, start, Math.Min(windowLength, duration - start));
        var transcript = await GetTranscriptAsync(target, cancellation).ConfigureAwait(false);
        var captions = transcript.Captions;
        if (captions.Length == 0 || transcript.Language == "ko")
            return captions;

        if (translator is null)
            return captions.Where(caption => caption.Text.Any(character =>
                character is >= '\uAC00' and <= '\uD7A3' or >= '\u1100' and <= '\u11FF' or >= '\u3130' and <= '\u318F')).ToArray();

        double beforeStart = Math.Max(0, start - windowLength);
        double afterStart = start + windowLength;
        var before = await GetContextAsync(target with { Start = beforeStart, Length = start - beforeStart }, cancellation)
            .ConfigureAwait(false);
        var after = await GetContextAsync(target with { Start = afterStart, Length = Math.Min(windowLength, duration - afterStart) },
            cancellation).ConfigureAwait(false);
        return await translator.TranslateAsync(captions, cancellation, transcript.Language,
            before.TakeLast(3).Select(caption => caption.Text).ToArray(),
            after.Take(3).Select(caption => caption.Text).ToArray()).ConfigureAwait(false);
    }

    private async Task<KoreanCaption[]> GetContextAsync(CaptionWindow window, CancellationToken cancellation)
    {
        if (window.Length <= 0)
            return [];
        try
        {
            return (await GetTranscriptAsync(window, cancellation).ConfigureAwait(false)).Captions;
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
            await RunAsync(tools.Ffmpeg, cancellation, "-nostdin", "-loglevel", "error", "-protocol_whitelist", "file",
                "-ss", start.ToString("R", CultureInfo.InvariantCulture), "-i", source, "-t",
                length.ToString("R", CultureInfo.InvariantCulture), "-map", $"0:{stream}", "-vn", "-ac", "1",
                "-ar", "16000", "-c:a", "pcm_s16le", audio).ConfigureAwait(false);

            if (new FileInfo(audio).Length < 100 || IsSilentPcm(audio))
                return new([], null);

            await RunAsync(tools.Whisper, cancellation, "-m", tools.Model, "-l", "auto", "-oj", "-of", output, "-f", audio)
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
                await RunAsync(tools.Whisper, cancellation, "-m", tools.Model, "-l", "ja",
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

    internal static async Task RunAsync(string tool, CancellationToken cancellation, params string[] arguments)
    {
        cancellation.ThrowIfCancellationRequested();
        var settings = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(tool)!
        };
        settings.Environment.Remove("OPENAI_API_KEY");
        settings.Environment.Remove("ANTHROPIC_API_KEY");
        foreach (string argument in arguments)
            settings.ArgumentList.Add(argument);

        using var process = Process.Start(settings)
            ?? throw new InvalidOperationException($"{Path.GetFileName(tool)} 실행에 실패했습니다.");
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
        if (process.ExitCode == unchecked((int)0xC0000135) && Path.GetFileName(tool) == "whisper-cli.exe")
            throw new InvalidOperationException("Whisper 실행에 필요한 DLL이 없습니다. Microsoft Visual C++ 재배포 가능 패키지(x64)를 확인하세요.");
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(tool)} 처리에 실패했습니다 (종료 코드 {process.ExitCode}).");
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
