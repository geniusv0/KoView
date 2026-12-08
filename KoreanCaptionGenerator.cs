using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace KoVideo;

internal sealed record KoreanCaption(double Start, double End, string Text);

internal sealed class KoreanCaptionGenerator : IDisposable
{
    private readonly CaptionTools tools;
    private readonly CaptionTranslator? translator;

    public KoreanCaptionGenerator(CaptionProvider provider, bool useGpu = false)
    {
        Provider = provider;
        tools = CaptionToolsInstaller.Default.Installed
            ?? new CaptionTools(FindTool("ffmpeg.exe"), FindTool("whisper-cli.exe"), ReadModelPath());
        if (provider == CaptionProvider.KoreanSpeech)
            return;
        translator = provider == CaptionProvider.Local
            ? new CaptionTranslator((useGpu ? CaptionToolsInstaller.Default.GpuTranslation : CaptionToolsInstaller.Default.LocalTranslation)
                ?? throw new InvalidOperationException(useGpu
                    ? "설정 메뉴의 ‘로컬 번역 장치’에서 GPU 번역 도구를 설치하세요."
                    : "설정 메뉴에서 ‘로컬 번역 설치…’를 먼저 선택하세요."))
            : new CaptionTranslator(provider);
    }
    public CaptionProvider Provider { get; }
    public void Dispose() => translator?.Dispose();

    public async Task<KoreanCaption[]> GenerateAsync(string source, int stream, double start, double length,
        CancellationToken cancellation)
    {
        KoreanCaption[] captions;
        string? sourceLanguage;
        var directory = Directory.CreateTempSubdirectory("KoView-captions-");
        try
        {
            string audio = Path.Combine(directory.FullName, "audio.wav");
            string output = Path.Combine(directory.FullName, "captions");
            await RunAsync(tools.Ffmpeg, cancellation, "-nostdin", "-loglevel", "error", "-protocol_whitelist", "file",
                "-ss", start.ToString("R", CultureInfo.InvariantCulture), "-i", source, "-t",
                length.ToString("R", CultureInfo.InvariantCulture), "-map", $"0:{stream}", "-vn", "-ac", "1",
                "-ar", "16000", "-c:a", "pcm_s16le", audio).ConfigureAwait(false);

            if (new FileInfo(audio).Length < 100)
                return [];

            await RunAsync(tools.Whisper, cancellation, "-m", tools.Model, "-l", "auto", "-oj", "-of", output, "-f", audio)
                .ConfigureAwait(false);
            await using var file = File.OpenRead(output + ".json");
            using var transcript = await JsonDocument.ParseAsync(file, cancellationToken: cancellation).ConfigureAwait(false);
            sourceLanguage = transcript.RootElement.TryGetProperty("result", out var result)
                && result.TryGetProperty("language", out var language) ? language.GetString() : null;
            captions = ReadCaptions(transcript.RootElement, start, length);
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
        }
        finally
        {
            try { directory.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        if (captions.Length == 0 || sourceLanguage == "ko")
            return captions;

        if (translator is null)
            return captions.Where(caption => caption.Text.Any(character =>
                character is >= '\uAC00' and <= '\uD7A3' or >= '\u1100' and <= '\u11FF' or >= '\u3130' and <= '\u318F')).ToArray();

        return await translator.TranslateAsync(captions, cancellation, sourceLanguage).ConfigureAwait(false);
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
            .Where(caption => caption.End > caption.Start && caption.Text.Length > 0)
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
            throw new InvalidOperationException("설정 메뉴에서 ‘자막 도구 설치…’를 선택해 Whisper 모델을 설치하세요.");
        return file;
    }

    private static string FindTool(string name) => FindToolPath(name)
        ?? throw new InvalidOperationException($"{name} 파일이 필요합니다. 설정 메뉴에서 ‘자막 도구 설치…’를 선택하세요.");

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
