namespace KoVideo;

internal sealed partial class PlayerWindow
{
    private const int CaptionWindowSeconds = KoreanCaptionSrt.WindowSeconds;
    private const int DefaultCaptionLookaheadSeconds = 15;
    private const int CaptionBufferWaitSeconds = 15;
    private KoreanCaptionGenerator? koreanCaptions;
    private KoreanCaptionSrt? savedKoreanCaptions;
    private bool koreanCaptionsDisabled;
    private bool captionSaveFailed;
    private bool HasKoreanCaptions => koreanCaptions is not null || savedKoreanCaptions?.HasCaptions == true;
    private readonly Dictionary<int, KoreanCaption[]> captionWindows = new();
    private readonly HashSet<int> verifiedCaptionWindows = new();
    private readonly Dictionary<int, long> failedCaptionWindows = new();
    private Task<KoreanCaption[]>? captionTask;
    private CancellationTokenSource? captionCancellation;
    private int pendingCaptionWindow;
    private int captionAudioStream = -1;
    private Mpv? captionOutput;
    private string? displayedCaption;
    private readonly HashSet<CaptionProvider> approvedCaptionProviders = new();
    private int localCaptionFailures;
    private long localCaptionRetryAt;
    private int? lastCaptionWindow;
    private bool captionSeekPending;
    private bool captionBufferRequested;
    private Mpv? captionBufferPlayer;
    private long captionBufferDeadline;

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
            DisableKoreanCaptions();
            return;
        }

        if (!CanGenerateKoreanCaptions || player is not { } current)
            return;

        string? source = path;
        if (provider is CaptionProvider.OpenAI or CaptionProvider.Claude && !approvedCaptionProviders.Contains(provider))
        {
            var answer = MessageBox.Show(this,
                $"Whisper로 인식한 자막과 앞뒤 대사를 {provider} API로 보내 한국어로 번역합니다. API 사용량에 따라 요금이 발생할 수 있습니다.\n\n실시간 자막을 켤까요?",
                "실시간 한국어 자막", MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes)
                return;
            approvedCaptionProviders.Add(provider);
        }
        if (path != source || player != current || !CanGenerateKoreanCaptions)
            return;
        var generator = CreateCaptionGenerator(provider);
        try { StopKoreanCaptions(); }
        catch
        {
            generator.Dispose();
            throw;
        }
        koreanCaptions = generator;
        koreanCaptionsDisabled = false;
        captionBufferRequested = provider == CaptionProvider.Local;
        ShowPlaybackMessage(current, "한국어 자막 생성 중…", "3000");
    }

    private void DisableKoreanCaptions()
    {
        koreanCaptionsDisabled = true;
        StopKoreanCaptions();
    }

    private KoreanCaptionGenerator CreateCaptionGenerator(CaptionProvider provider) =>
        new(provider, session.LocalTranslationUseGpu, session.WhisperModel, session.QwenModel);

    private void StopKoreanCaptions()
    {
        var generator = koreanCaptions;
        koreanCaptions = null;
        savedKoreanCaptions = null;
        captionSaveFailed = false;
        captionAudioStream = -1;
        captionBufferRequested = false;
        try
        {
            FinishCaptionBuffer();
            ResetCaptionWindows();
        }
        finally { generator?.Dispose(); }
    }

    private void ResetCaptionWindows()
    {
        CancelCaptionWork();
        captionWindows.Clear();
        verifiedCaptionWindows.Clear();
        failedCaptionWindows.Clear();
        localCaptionFailures = 0;
        localCaptionRetryAt = 0;
        lastCaptionWindow = null;
        captionSeekPending = false;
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

    private bool FinishCaptionBuffer()
    {
        var buffered = captionBufferPlayer;
        captionBufferPlayer = null;
        captionBufferDeadline = 0;
        if (buffered is null || buffered != player || !buffered.Flag("pause"))
            return false;
        buffered.Set("pause", "no");
        return true;
    }

    private void UpdateCaptionBuffer(Mpv current, int first, int last, long now)
    {
        if (!captionBufferRequested && captionBufferPlayer is null)
            return;

        bool ready = true;
        for (int index = first; index <= last; index++)
        {
            if (captionWindows.ContainsKey(index) || savedKoreanCaptions?.Read(index).Length > 0 ||
                savedKoreanCaptions?.IsEdited(index) == true)
                continue;
            ready = false;
            break;
        }

        if (captionBufferRequested)
        {
            captionBufferRequested = false;
            if (!ready && koreanCaptions?.Provider == CaptionProvider.Local && !current.Flag("pause"))
            {
                current.Set("pause", "yes");
                captionBufferPlayer = current;
                captionBufferDeadline = now + CaptionBufferWaitSeconds * 1000L;
                ShowPlaybackMessage(current, $"한국어 자막 미리 준비 중 · 최대 {CaptionBufferWaitSeconds}초 · Space로 바로 재생", "4500");
            }
        }
        if (captionBufferPlayer is not null &&
            (ready || koreanCaptions is null || !current.Flag("pause")))
            FinishCaptionBuffer();
    }

    private void UpdateKoreanCaptions(Mpv current, double position, double duration)
    {
        if (!loaded || koreanCaptionsDisabled)
            return;
        if (koreanCaptions is null && savedKoreanCaptions is null &&
            (path is null || !Path.IsPathFullyQualified(path) || IsPhoto(path) || !current.Flag("seekable")))
            return;
        if (!ReferenceEquals(captionOutput, current))
        {
            captionOutput = current;
            displayedCaption = null;
        }
        long now = Environment.TickCount64;
        if (captionBufferPlayer is not null && now >= captionBufferDeadline)
            FinishCaptionBuffer();

        if (current.Flag("idle-active"))
        {
            FinishCaptionBuffer();
            CancelCaptionWork();
            DisplayKoreanCaption(current, null);
            return;
        }

        if (current.Flag("seeking"))
        {
            captionSeekPending = true;
            DisplayKoreanCaption(current, null);
            return;
        }

        int stream = GetCaptionAudioStream(current);
        if (stream != captionAudioStream)
        {
            ResetCaptionWindows();
            captionOutput = current;
            captionAudioStream = stream;
            savedKoreanCaptions = null;
            captionSaveFailed = false;
            if (stream >= 0 && path is { } media && File.Exists(media))
            {
                try
                {
                    savedKoreanCaptions = KoreanCaptionSrt.Open(media, stream);
                    savedKoreanCaptions.MigrateLegacy();
                    if (koreanCaptions is not null && !savedKoreanCaptions.CanSave)
                        ShowPlaybackMessage(current, "같은 이름의 SRT가 있어 기존 파일을 보존합니다.", "4500");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    captionSaveFailed = true;
                    if (koreanCaptions is not null)
                        ShowPlaybackMessage(current, "영상 폴더의 한국어 SRT 자막을 열거나 저장할 수 없습니다.", "4500");
                }
                if (koreanCaptions is null && savedKoreanCaptions is { HasCaptions: true, Provider: { } provider } &&
                    provider is CaptionProvider.Local or CaptionProvider.KoreanSpeech)
                {
                    try
                    {
                        koreanCaptions = CreateCaptionGenerator(provider);
                        captionBufferRequested = provider == CaptionProvider.Local;
                    }
                    catch (InvalidOperationException error) { ShowPlaybackMessage(current, error.Message, "4500"); }
                }
            }
        }
        if (savedKoreanCaptions is { IsManaged: true } sidecar &&
            current.Get("current-tracks/sub/external-filename") is { } selectedSubtitle &&
            sidecar.MatchesSubtitleFile(selectedSubtitle))
            current.Set("sid", "no");

        if (stream < 0 || duration <= 0 || !HasKoreanCaptions)
            return;

        double start = Math.Clamp(position, 0, duration);
        int lastMediaWindow = (int)Math.Ceiling(duration / CaptionWindowSeconds) - 1;
        int window = Math.Min((int)(start / CaptionWindowSeconds), lastMediaWindow);
        double lookaheadEnd = Math.Min(duration, start + session.CaptionLookaheadSeconds);
        int lastWindow = Math.Max(window, (int)Math.Ceiling(lookaheadEnd / CaptionWindowSeconds) - 1);
        bool ended = current.Flag("eof-reached");
        bool moved = captionSeekPending || (lastCaptionWindow is int last && Math.Abs((long)window - last) > 1);
        lastCaptionWindow = window;
        captionSeekPending = false;
        foreach (int old in captionWindows.Keys.Where(index => index < window - 1 || index > lastWindow).ToArray())
            captionWindows.Remove(old);
        foreach (int old in failedCaptionWindows.Keys.Where(index => index < window - 1 || index > lastWindow).ToArray())
            failedCaptionWindows.Remove(old);

        // Normal playback may outrun a slow model. Let the pending cue finish so it can still be saved.
        if (!ended && captionTask is { IsCompleted: false } &&
            (pendingCaptionWindow > lastWindow || (moved && pendingCaptionWindow < window - 1)))
            CancelCaptionWork();

        if (captionTask is { IsCompleted: true } completed)
        {
            try
            {
                var generated = completed.GetAwaiter().GetResult();
                captionWindows[pendingCaptionWindow] = generated;
                failedCaptionWindows.Remove(pendingCaptionWindow);
                localCaptionFailures = 0;
                localCaptionRetryAt = 0;
                if (savedKoreanCaptions is { } saved && !captionSaveFailed && koreanCaptions is { } active)
                {
                    try
                    {
                        saved.Save(pendingCaptionWindow, generated, active.Provider);
                        if (saved.Read(pendingCaptionWindow).Length > 0)
                            verifiedCaptionWindows.Add(pendingCaptionWindow);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        captionSaveFailed = true;
                        ShowPlaybackMessage(current, "영상 폴더에 한국어 SRT 자막을 저장할 수 없습니다.", "4500");
                    }
                }
            }
            catch (Exception error) when (koreanCaptions?.Provider == CaptionProvider.Local &&
                error is InvalidOperationException or IOException or OperationCanceledException
                    or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
            {
                localCaptionFailures = Math.Min(localCaptionFailures + 1, 5);
                int seconds = Math.Min(1 << localCaptionFailures, 30);
                localCaptionRetryAt = Environment.TickCount64 + seconds * 1000L;
                // Give the next playable window a chance if this one keeps failing.
                failedCaptionWindows[pendingCaptionWindow] = localCaptionRetryAt + (localCaptionFailures > 1 ? 8000 : 0);
                string detail = error is InvalidOperationException ? error.Message : "로컬 자막 생성이 중단됐습니다.";
                ShowPlaybackMessage(current, $"{detail}\n{seconds}초 뒤 자동으로 다시 시도합니다.", "4500");
            }
            catch (Exception error)
            {
                CancelCaptionWork();
                koreanCaptions?.Dispose();
                koreanCaptions = null;
                ShowPlaybackMessage(current, error is InvalidOperationException ? error.Message :
                    "한국어 자막 생성에 실패했습니다. 자막 메뉴에서 다시 켤 수 있습니다.", "4500");
            }
            CancelCaptionWork();
        }

        if (ended)
        {
            FinishCaptionBuffer();
            DisplayKoreanCaption(current, null);
            return;
        }

        if (captionBufferRequested || captionBufferPlayer is not null)
        {
            double bufferEnd = Math.Min(duration, start + DefaultCaptionLookaheadSeconds);
            int bufferLast = Math.Max(window, (int)Math.Ceiling(bufferEnd / CaptionWindowSeconds) - 1);
            UpdateCaptionBuffer(current, window, bufferLast, now);
        }

        var captions = captionWindows.GetValueOrDefault(window) ?? savedKoreanCaptions?.Read(window);
        string? text = captions?.LastOrDefault(caption => position >= caption.Start && position < caption.End)?.Text;
        if (text is null && window > 0)
        {
            var previous = captionWindows.GetValueOrDefault(window - 1) ?? savedKoreanCaptions?.Read(window - 1);
            text = previous?.LastOrDefault(caption => position >= caption.Start && position < caption.End)?.Text;
        }
        DisplayKoreanCaption(current, text);

        if (captionTask is not null || koreanCaptions is not { } generator || path is not { } source ||
            now < localCaptionRetryAt)
            return;

        int? next = null;
        for (int index = window; index <= lastWindow; index++)
        {
            if (captionWindows.ContainsKey(index) || verifiedCaptionWindows.Contains(index) ||
                savedKoreanCaptions?.IsEdited(index) == true || now < failedCaptionWindows.GetValueOrDefault(index))
                continue;

            next ??= index;
            if (savedKoreanCaptions?.Read(index).Length is null or 0)
            {
                next = index;
                break;
            }
        }
        if (next is int scheduled)
            StartCaptionWindow(generator, source, stream, scheduled, duration);
    }

    private void StartCaptionWindow(KoreanCaptionGenerator generator, string source, int stream, int index, double duration)
    {
        pendingCaptionWindow = index;
        int timeout = generator.Provider == CaptionProvider.Local
            ? (session.QwenModel == QwenCaptionModel.EightB ? 210 : 155) : 40;
        if (session.WhisperModel != WhisperCaptionModel.Base)
            timeout += session.WhisperModel == WhisperCaptionModel.Small ? 15 : 45;
        var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
        captionCancellation = cancellation;
        var token = cancellation.Token;
        double start = index * (double)CaptionWindowSeconds;
        var previous = savedKoreanCaptions?.Read(index) ?? [];
        captionTask = Task.Run(async () =>
        {
            var generated = await generator.GenerateAsync(source, stream, start, CaptionWindowSeconds, duration, token);
            if (previous.Length == 0)
                return generated;
            if (generated.Length == 0 || KoreanCaptionSrt.SameText(previous, generated))
                return previous;

            // Confirm a changed translation before replacing a saved cue.
            var confirmation = await generator.GenerateAsync(source, stream, start, CaptionWindowSeconds, duration, token);
            return KoreanCaptionSrt.SameText(generated, confirmation) ? generated : previous;
        });
        // The UI may abandon a request after seeking or switching files.
        _ = captionTask.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
    }

    private void DisplayKoreanCaption(Mpv current, string? text)
    {
        if (text is not null && KoreanCaptionGenerator.IsSoundOnly(text))
            text = null;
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
