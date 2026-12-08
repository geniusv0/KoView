namespace KoVideo;

internal sealed partial class PlayerWindow
{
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
        if (useGpu && CaptionToolsInstaller.Default.GpuTranslation is null &&
            !ShowCaptionToolsInstaller(localTranslation: true, useGpu: true))
            return;
        if (session.LocalTranslationUseGpu == useGpu)
            return;
        bool restart = koreanCaptions?.Provider == CaptionProvider.Local;
        if (restart)
            StopKoreanCaptions();
        session.LocalTranslationUseGpu = useGpu;
        SaveSession();
        if (restart)
            ToggleKoreanCaptions(CaptionProvider.Local);
    }

    private bool ShowCaptionToolsInstaller(bool localTranslation = false, bool useGpu = false)
    {
        var installer = CaptionToolsInstaller.Default;
        string title = useGpu ? "GPU 번역 도구 설치" : localTranslation ? "로컬 번역 설치" : "자막 도구 설치";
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
            Text = useGpu
                ? $"Vulkan 번역 도구를 다운로드합니다 (약 {(installer.LocalTranslation is not null ? "37 MB" : installer.Installed is not null ? "2.6 GB" : "2.8 GB")})."
                : localTranslation
                ? $"Qwen3-4B와 로컬 번역 도구를 설치합니다 (약 {(installer.Installed is null ? "2.8" : "2.5")} GB)."
                : "FFmpeg, Whisper, 다국어 모델을 다운로드합니다 (약 260 MB).",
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
                await Task.Run(() => useGpu ? installer.InstallGpuTranslationAsync(progress, cancellation.Token) : localTranslation
                    ? installer.InstallLocalTranslationAsync(progress, cancellation.Token)
                    : installer.InstallAsync(progress, cancellation.Token));
                result = localTranslation
                    ? "설치했습니다. 자막 → 실시간 한국어 자막 → 로컬 번역 (Qwen3-4B)을 선택하세요."
                    : "자막 도구를 설치했습니다. 동영상을 열고 실시간 한국어 자막을 켤 수 있습니다.";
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
