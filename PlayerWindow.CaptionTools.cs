namespace KoVideo;

internal sealed partial class PlayerWindow
{
    private void AddCaptionModelMenus(ContextMenuStrip menu)
    {
        var installer = CaptionToolsInstaller.Default;
        var whisper = new ToolStripMenuItem("Whisper 음성 인식 모델");
        foreach (var model in Enum.GetValues<WhisperCaptionModel>())
        {
            string label = CaptionToolsInstaller.WhisperName(model);
            string action = installer.GetWhisperTools(model, session.WhisperUseCuda) is null ? $" 설치… ({WhisperDownloadSize(model)})" : "";
            AddAction(whisper, $"{label}{action}", () => BeginInvoke(() => Try(() => SetWhisperModel(model))))
                .Checked = session.WhisperModel == model;
        }
        menu.Items.Add(whisper);

        var whisperDevice = new ToolStripMenuItem("Whisper 음성 인식 장치");
        AddAction(whisperDevice, "CPU", () => BeginInvoke(() => Try(() => SetWhisperDevice(false))))
            .Checked = !session.WhisperUseCuda;
        AddAction(whisperDevice, "NVIDIA GPU (CUDA)", () => BeginInvoke(() => Try(() => SetWhisperDevice(true))))
            .Checked = session.WhisperUseCuda;
        menu.Items.Add(whisperDevice);

        var qwen = new ToolStripMenuItem("Qwen 로컬 번역 모델");
        foreach (var model in new[] { QwenCaptionModel.FourB, QwenCaptionModel.EightB })
        {
            string label = CaptionToolsInstaller.QwenName(model);
            string action = installer.GetLocalTranslation(model, session.LocalTranslationUseGpu) is null
                ? $" 설치… ({QwenDownloadSize(model)})" : "";
            AddAction(qwen, $"{label}{action}", () => BeginInvoke(() => Try(() => SetQwenModel(model))))
                .Checked = session.QwenModel == model;
        }
        menu.Items.Add(qwen);

        var lookahead = new ToolStripMenuItem("자막 미리 준비");
        foreach (int seconds in new[] { DefaultCaptionLookaheadSeconds, 30, 60 })
        {
            AddAction(lookahead, $"{seconds}초", () =>
            {
                session.CaptionLookaheadSeconds = seconds;
                SaveSession();
            }).Checked = session.CaptionLookaheadSeconds == seconds;
        }
        menu.Items.Add(lookahead);
        menu.Items.Add("자막 처리 상태…", null, (_, _) => ShowCaptionPreparationDialog(bringForward: true))
            .Enabled = koreanCaptions is not null;
        menu.Items.Add("현재 영상 자막 진단 로그 열기…", null, (_, _) =>
            BeginInvoke(() => Try(OpenCaptionDiagnosticLog))).Enabled =
            path is { } source && Path.IsPathFullyQualified(source) && !IsPhoto(source);
    }

    private void OpenCaptionDiagnosticLog()
    {
        if (path is not { } source || !Path.IsPathFullyQualified(source))
            return;
        var diagnostics = koreanCaptions?.Diagnostics ?? new CaptionDiagnostics(source);
        string? file = diagnostics.Write($"진단 로그 열기 · {CaptionDiagnosticSettings()}" +
            $" · 활성 모드={koreanCaptions?.Provider.ToString() ?? "꺼짐"} · 자막 생성 가능={CanGenerateKoreanCaptions}" +
            $" · 오디오 트랙={(player is { } current ? GetCaptionAudioStream(current) : -1)}");
        if (file is null)
            throw new IOException("자막 진단 로그를 저장할 수 없습니다.");

        var editor = new System.Diagnostics.ProcessStartInfo("notepad.exe") { UseShellExecute = false };
        editor.ArgumentList.Add(file);
        System.Diagnostics.Process.Start(editor)?.Dispose();
    }

    private void SetWhisperModel(WhisperCaptionModel model)
    {
        var installer = CaptionToolsInstaller.Default;
        string label = CaptionToolsInstaller.WhisperName(model);
        if (installer.GetWhisperTools(model, session.WhisperUseCuda) is null &&
            !ShowCaptionToolsInstaller($"Whisper {label} 설치",
                $"Whisper {label} 모델 파일은 약 {WhisperDownloadSize(model)}입니다.",
                (progress, token) => installer.InstallAsync(progress, token, model, session.WhisperUseCuda)))
            return;
        if (session.WhisperModel == model)
            return;
        session.WhisperModel = model;
        SaveSession();
        RestartCaptionProvider(koreanCaptions?.Provider);
    }

    private void SetWhisperDevice(bool useCuda)
    {
        if (session.WhisperUseCuda == useCuda)
            return;
        var installer = CaptionToolsInstaller.Default;
        var model = session.WhisperModel;
        if (useCuda && installer.GetWhisperTools(model, useCuda: true) is null &&
            !ShowCaptionToolsInstaller("Whisper CUDA 도구 설치", "NVIDIA GPU 음성 인식 도구를 준비합니다. 약 460 MB를 다운로드합니다.",
                (progress, token) => installer.InstallAsync(progress, token, model, useCuda: true)))
            return;

        session.WhisperUseCuda = useCuda;
        SaveSession();
        RestartCaptionProvider(koreanCaptions?.Provider);
    }

    private void SetQwenModel(QwenCaptionModel model)
    {
        if (!EnsureLocalTranslation(model, session.LocalTranslationUseGpu) || session.QwenModel == model)
            return;
        session.QwenModel = model;
        SaveSession();
        if (koreanCaptions?.Provider == CaptionProvider.Local)
            RestartCaptionProvider(CaptionProvider.Local);
    }

    private void AddLocalTranslationDeviceMenu(ContextMenuStrip menu)
    {
        var devices = new ToolStripMenuItem("로컬 번역 장치");
        AddAction(devices, "CPU", () => BeginInvoke(() => Try(() => SetLocalTranslationDevice(false))))
            .Checked = !session.LocalTranslationUseGpu;
        AddAction(devices, "GPU (Vulkan)", () => BeginInvoke(() => Try(() => SetLocalTranslationDevice(true))))
            .Checked = session.LocalTranslationUseGpu;
        menu.Items.Add(devices);
    }

    private void SetLocalTranslationDevice(bool useGpu)
    {
        if ((useGpu || koreanCaptions?.Provider == CaptionProvider.Local) &&
            !EnsureLocalTranslation(session.QwenModel, useGpu))
            return;
        if (session.LocalTranslationUseGpu == useGpu)
            return;
        bool restart = koreanCaptions?.Provider == CaptionProvider.Local;
        session.LocalTranslationUseGpu = useGpu;
        SaveSession();
        if (restart)
            RestartCaptionProvider(CaptionProvider.Local);
    }

    private void RestartCaptionProvider(CaptionProvider? provider)
    {
        if (provider is not { } active)
            return;
        bool resume = resumeAfterCaptionBuffer;
        StopKoreanCaptions();
        ToggleKoreanCaptions(active, resumeWhenPrepared: resume);
    }

    private bool EnsureLocalTranslation(QwenCaptionModel model, bool useGpu)
    {
        var installer = CaptionToolsInstaller.Default;
        var whisper = session.WhisperModel;
        if (installer.GetLocalTranslation(model, useGpu) is not null && installer.GetWhisperTools(whisper, session.WhisperUseCuda) is not null)
            return true;
        string name = CaptionToolsInstaller.QwenName(model);
        return ShowCaptionToolsInstaller($"{name} 설치",
            $"{name}와 필요한 번역 도구를 준비합니다. 모델 파일은 약 {QwenDownloadSize(model)}입니다.",
            (progress, token) => installer.InstallLocalTranslationAsync(progress, token, model, useGpu, whisper, session.WhisperUseCuda));
    }

    private static string WhisperDownloadSize(WhisperCaptionModel model) => model switch
    {
        WhisperCaptionModel.Small => "488 MB",
        WhisperCaptionModel.Medium => "1.53 GB",
        WhisperCaptionModel.LargeV3Turbo => "1.62 GB",
        WhisperCaptionModel.LargeV3 => "3.10 GB",
        _ => "148 MB"
    };

    private static string QwenDownloadSize(QwenCaptionModel model) =>
        model == QwenCaptionModel.EightB ? "5.03 GB" : "2.50 GB";

    private bool ShowCaptionToolsInstaller(string title, string description,
        Func<IProgress<(string Step, int? Percent)>, CancellationToken, Task> install)
    {
        using var dialog = new Form
        {
            Text = title,
            ClientSize = new Size(450, 139),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            AutoScaleMode = AutoScaleMode.Dpi
        };
        using var cancellation = new CancellationTokenSource();
        var status = new Label
        {
            Text = description,
            Bounds = new Rectangle(16, 16, 418, 29)
        };
        var bar = new ProgressBar { Bounds = new Rectangle(16, 53, 418, 18), Style = ProgressBarStyle.Marquee };
        var cancel = new Button { Text = "취소", Bounds = new Rectangle(354, 94, 80, 28) };
        dialog.Controls.AddRange([status, bar, cancel]);
        dialog.CancelButton = cancel;
        cancel.DialogResult = DialogResult.None;
        bool finished = false;
        void CancelInstall()
        {
            cancel.Enabled = false;
            status.Text = "설치를 취소하는 중…";
            cancellation.Cancel();
        }
        cancel.Click += (_, _) => CancelInstall();
        dialog.FormClosing += (_, args) =>
        {
            if (finished)
                return;
            args.Cancel = true;
            CancelInstall();
        };
        string? result = null;
        bool succeeded = false;
        dialog.Shown += async (_, _) =>
        {
            var progress = new Progress<(string Step, int? Percent)>(update =>
            {
                if (finished || cancellation.IsCancellationRequested)
                    return;
                status.Text = update.Percent is int percent ? $"{update.Step} {percent}%" : update.Step;
                bar.Style = update.Percent.HasValue ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
                if (update.Percent is int value)
                    bar.Value = value;
            });
            try
            {
                await Task.Run(() => install(progress, cancellation.Token));
                result = "설치를 완료했습니다.";
                succeeded = true;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (OperationCanceledException)
            {
                result = "자막 도구 다운로드 시간이 초과되었습니다. 다시 시도해 주세요.";
            }
            catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException
                or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                result = $"자막 도구를 설치할 수 없습니다. {error.Message}";
            }
            finally
            {
                finished = true;
                dialog.Close();
            }
        };
        dialog.ShowDialog(this);
        if (result is not null)
            MessageBox.Show(this, result, title);
        return succeeded;
    }
}
