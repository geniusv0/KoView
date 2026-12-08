namespace KoVideo;

internal sealed partial class PlayerWindow
{
    private const int CaptionWindowSeconds = 8;
    private KoreanCaptionGenerator? koreanCaptions;
    private readonly Dictionary<int, KoreanCaption[]> captionWindows = new();
    private Task<KoreanCaption[]>? captionTask;
    private CancellationTokenSource? captionCancellation;
    private int pendingCaptionWindow;
    private int captionAudioStream = -1;
    private Mpv? captionOutput;
    private string? displayedCaption;
    private readonly HashSet<CaptionProvider> approvedCaptionProviders = new();

    private bool CanGenerateKoreanCaptions =>
        loaded && path is not null && Path.IsPathFullyQualified(path) && !IsPhoto(path)
        && File.Exists(path) && player is { } current && current.Flag("seekable")
        && current.Number("duration") > 0 && GetCaptionAudioStream(current) >= 0;

    private static int GetCaptionAudioStream(Mpv current) =>
        !current.Flag("current-tracks/audio/external")
        && int.TryParse(current.Get("current-tracks/audio/ff-index"), out int stream) ? stream : -1;

    private void ToggleKoreanCaptions(CaptionProvider provider)
    {
        if (koreanCaptions?.Provider == provider)
        {
            StopKoreanCaptions();
            return;
        }

        if (!CanGenerateKoreanCaptions || player is not { } current)
            return;

        string? source = path;
        if (provider is CaptionProvider.OpenAI or CaptionProvider.Claude && !approvedCaptionProviders.Contains(provider))
        {
            var answer = MessageBox.Show(this,
                $"Whisper로 인식한 외국어 자막을 {provider} API로 보내 한국어로 번역합니다. API 사용량에 따라 요금이 발생할 수 있습니다.\n\n실시간 자막을 켤까요?",
                "실시간 한국어 자막", MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes)
                return;
            approvedCaptionProviders.Add(provider);
        }
        if (path != source || player != current || !CanGenerateKoreanCaptions)
            return;
        var generator = new KoreanCaptionGenerator(provider, session.LocalTranslationUseGpu);
        try { StopKoreanCaptions(); }
        catch
        {
            generator.Dispose();
            throw;
        }
        koreanCaptions = generator;
        current.Command("show-text", "한국어 자막 생성 중…", "3000");
    }

    private void StopKoreanCaptions()
    {
        var generator = koreanCaptions;
        koreanCaptions = null;
        captionAudioStream = -1;
        try { ResetCaptionWindows(); }
        finally { generator?.Dispose(); }
    }

    private void ResetCaptionWindows()
    {
        CancelCaptionWork();
        captionWindows.Clear();
        if (displayedCaption is not null && ReferenceEquals(captionOutput, player))
            player?.Command("osd-overlay", "1", "none", "");
        displayedCaption = null;
        captionOutput = null;
    }

    private void CancelCaptionWork()
    {
        captionTask = null;
        if (captionCancellation is { } cancellation)
        {
            captionCancellation = null;
            cancellation.Cancel();
            cancellation.Dispose();
        }
    }

    private void UpdateKoreanCaptions(Mpv current, double position, double duration)
    {
        if (!loaded)
            return;
        if (!ReferenceEquals(captionOutput, current))
        {
            captionOutput = current;
            displayedCaption = null;
        }

        if (current.Flag("eof-reached") || current.Flag("idle-active"))
        {
            CancelCaptionWork();
            DisplayKoreanCaption(current, null);
            return;
        }

        if (current.Flag("seeking"))
        {
            DisplayKoreanCaption(current, null);
            return;
        }

        int stream = GetCaptionAudioStream(current);
        if (stream != captionAudioStream)
        {
            ResetCaptionWindows();
            captionOutput = current;
            captionAudioStream = stream;
        }
        if (stream < 0 || duration <= 0)
            return;

        int window = (int)(Math.Max(0, position) / CaptionWindowSeconds);
        int lastWindow = Math.Min(window + 2, (int)Math.Ceiling(duration / CaptionWindowSeconds) - 1);
        foreach (int old in captionWindows.Keys.Where(index => index < window - 1 || index > window + 2).ToArray())
            captionWindows.Remove(old);

        if (captionTask is not null && (pendingCaptionWindow < window - 1 || pendingCaptionWindow > lastWindow))
            CancelCaptionWork();

        if (captionTask is { IsCompleted: true } completed)
        {
            try
            {
                captionWindows[pendingCaptionWindow] = completed.GetAwaiter().GetResult();
            }
            catch (Exception error)
            {
                StopKoreanCaptions();
                current.Command("show-text", error is InvalidOperationException ? error.Message :
                    "한국어 자막 생성에 실패했습니다. 자막 메뉴에서 다시 켤 수 있습니다.", "4500");
                return;
            }
            CancelCaptionWork();
        }

        string? text = captionWindows.TryGetValue(window, out var captions)
            ? captions.LastOrDefault(caption => position >= caption.Start && position < caption.End)?.Text
            : null;
        DisplayKoreanCaption(current, text);

        if (captionTask is not null || koreanCaptions is not { } generator || path is not { } source)
            return;

        for (int index = window; index <= lastWindow; index++)
        {
            if (captionWindows.ContainsKey(index))
                continue;

            pendingCaptionWindow = index;
            var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            captionCancellation = cancellation;
            var token = cancellation.Token;
            double start = index * (double)CaptionWindowSeconds;
            captionTask = Task.Run(() => generator.GenerateAsync(source, stream, start,
                Math.Min(CaptionWindowSeconds, duration - start), token));
            // The UI may abandon a request after seeking or switching files.
            _ = captionTask.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            break;
        }
    }

    private void DisplayKoreanCaption(Mpv current, string? text)
    {
        if (text == displayedCaption)
            return;

        if (text is null)
            current.Command("osd-overlay", "1", "none", "");
        else
        {
            // Prevent translated content from being interpreted as ASS drawing or formatting.
            string literal = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .Replace('\\', '＼').Replace('{', '｛').Replace('}', '｝').Replace("\0", "");
            string y = current.Get("sid") is null or "no" ? "680" : "620";
            current.Command("osd-overlay", "1", "ass-events", $$"""{\an2\pos(640,{{y}})\fnMalgun Gothic\fs34\bord3\shad1}{{literal}}""",
                "1280", "720");
        }
        displayedCaption = text;
    }
}
