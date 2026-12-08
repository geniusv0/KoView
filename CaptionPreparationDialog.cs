using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace KoVideo;

internal sealed class CaptionPreparationDialog : Form
{
    private static readonly Color Surface = Color.FromArgb(16, 17, 20);
    private static readonly Color Card = Color.FromArgb(26, 28, 33);
    private static readonly Color Track = Color.FromArgb(61, 64, 73);
    private static readonly Color Ink = Color.FromArgb(245, 245, 247);
    private static readonly Color Muted = Color.FromArgb(181, 185, 196);
    private static readonly Color Teal = Color.FromArgb(31, 226, 201);
    private static readonly Color Violet = Color.FromArgb(182, 151, 255);

    private readonly ModelRing whisper = new(Teal);
    private readonly ModelRing qwen = new(Violet);
    private readonly CoverageBar bar = new() { Dock = DockStyle.Fill, Margin = new Padding(4, 4, 4, 4) };
    private readonly Label coverage = StatusLabel("", ContentAlignment.MiddleRight);
    private readonly Label operation = StatusLabel("", ContentAlignment.MiddleLeft);
    private readonly Label playbackHint = StatusLabel("", ContentAlignment.MiddleLeft);

    public CaptionPreparationDialog(string whisperName, string? qwenName, Action turnOff)
    {
        Text = "KoView · 한국어 자막 준비";
        ClientSize = new Size(530, 334);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.Manual;
        MaximizeBox = false;
        BackColor = Surface;
        ForeColor = Ink;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 6, Padding = new Padding(14) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 14));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.Controls.Add(ModelCard(whisperName, whisper), 0, 0);
        layout.Controls.Add(ModelCard(qwenName ?? "Qwen", qwen), 1, 0);
        qwen.SetState(qwenName is null ? null : CaptionModelLoadState.Waiting);
        HasQwen = qwenName is not null;
        layout.Controls.Add(StatusLabel("자막 준비", ContentAlignment.MiddleLeft), 0, 1);
        layout.Controls.Add(coverage, 1, 1);
        layout.Controls.Add(bar, 0, 2);
        layout.SetColumnSpan(bar, 2);
        layout.Controls.Add(playbackHint, 0, 3);
        layout.SetColumnSpan(playbackHint, 2);
        layout.Controls.Add(operation, 0, 4);
        layout.SetColumnSpan(operation, 2);

        var stop = new Button
        {
            Text = "자막 끄기", AutoSize = true, Anchor = AnchorStyles.Right,
            FlatStyle = FlatStyle.Flat, BackColor = Card, ForeColor = Ink
        };
        stop.FlatAppearance.BorderColor = Track;
        stop.Click += (_, _) => turnOff();
        layout.Controls.Add(stop, 1, 5);
        Controls.Add(layout);
    }

    private static Label StatusLabel(string text, ContentAlignment alignment) => new()
    {
        Text = text, Dock = DockStyle.Fill, TextAlign = alignment, ForeColor = Muted, AutoEllipsis = true
    };

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        const int useImmersiveDarkMode = 20;
        int enabled = 1;
        _ = DwmSetWindowAttribute(Handle, useImmersiveDarkMode, ref enabled, sizeof(int));
    }
    private bool HasQwen { get; }
    protected override bool ShowWithoutActivation => true;

    public void ShowNear(Form player)
    {
        const int gap = 12;
        Rectangle bounds = player.Bounds;
        Rectangle work = Screen.FromRectangle(bounds).WorkingArea;
        int x = bounds.Right + gap + Width <= work.Right ? bounds.Right + gap :
            bounds.Left - gap - Width >= work.Left ? bounds.Left - gap - Width : work.Right - Width;
        int y = Math.Clamp(bounds.Top, work.Top, Math.Max(work.Top, work.Bottom - Height));
        Location = new Point(Math.Max(work.Left, x), y);
        Show();
        if (Bounds.IntersectsWith(bounds))
            SendToBack();
    }

    public void SetProgress(CaptionDiagnostics? diagnostics, int ready, int total, bool blocked, bool resumeWhenReady)
    {
        whisper.SetState(diagnostics?.WhisperLoadState ?? CaptionModelLoadState.Waiting);
        if (HasQwen)
            qwen.SetState(diagnostics?.QwenLoadState ?? CaptionModelLoadState.Waiting);
        coverage.Text = total > 0 ? $"{ready} / {total} 구간" : "—";
        bar.SetProgress(ready, total);
        playbackHint.Text = blocked
            ? (resumeWhenReady ? "자막 준비가 끝나면 자동으로 재생됩니다" : "자막을 준비하는 동안 재생이 잠겨 있습니다")
            : "";
        var progress = diagnostics?.CurrentProgress;
        operation.Text = progress is not null && !progress.Cancellation.IsCancellationRequested
            ? $"{progress.Text} · {(Environment.TickCount64 - progress.StartedAt) / 1000}초 경과"
            : blocked ? "다음 자막 구간 준비 중" : "다음 구간 대기";
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnFormClosing(e);
    }

    private static Control ModelCard(string name, ModelRing ring)
    {
        var card = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, BackColor = Card, Padding = new Padding(8) };
        card.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        card.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        card.Controls.Add(new Label { Text = name, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Ink });
        ring.Dock = DockStyle.Fill;
        ring.AccessibleName = name;
        card.Controls.Add(ring, 0, 1);
        return card;
    }

    private sealed class CoverageBar : Control
    {
        private double ratio;

        public void SetProgress(int ready, int total)
        {
            double next = total > 0 ? Math.Clamp((double)ready / total, 0, 1) : 0;
            if (ratio == next)
                return;
            ratio = next;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var track = new SolidBrush(Track);
            using var fill = new SolidBrush(Teal);
            e.Graphics.FillRectangle(track, ClientRectangle);
            e.Graphics.FillRectangle(fill, 0, 0, (int)Math.Round(Width * ratio), Height);
        }
    }

    private sealed class ModelRing : Control
    {
        private CaptionModelLoadState? state = CaptionModelLoadState.Waiting;
        private int angle;
        private readonly Color accent;

        public ModelRing(Color accent)
        {
            this.accent = accent;
            ForeColor = Ink;
            DoubleBuffered = true;
            AccessibleDescription = "0% 대기";
        }

        public void SetState(CaptionModelLoadState? value)
        {
            if (state == value && value != CaptionModelLoadState.Loading)
                return;
            state = value;
            angle = (angle + 18) % 360;
            AccessibleDescription = value switch
            {
                CaptionModelLoadState.Loading => "로딩 중",
                CaptionModelLoadState.Ready => "100% 완료",
                CaptionModelLoadState.Waiting => "0% 대기",
                _ => "사용 안 함"
            };
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int size = Math.Max(1, Math.Min(Height - 29, Width - 20));
            var ring = new Rectangle((Width - size) / 2, 6, size, size);
            using var track = new Pen(Track, 5);
            using var fill = new Pen(accent, 5) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            e.Graphics.DrawEllipse(track, ring);
            if (state == CaptionModelLoadState.Loading)
                e.Graphics.DrawArc(fill, ring, angle, 92);
            else if (state == CaptionModelLoadState.Ready)
                e.Graphics.DrawEllipse(fill, ring);

            string percent = state switch
            {
                CaptionModelLoadState.Waiting => "0%",
                CaptionModelLoadState.Ready => "100%",
                CaptionModelLoadState.Loading => "",
                _ => "—"
            };
            string label = state switch
            {
                CaptionModelLoadState.Waiting => "대기",
                CaptionModelLoadState.Ready => "모델 로딩 완료",
                CaptionModelLoadState.Loading => "로딩 중",
                _ => "사용 안 함"
            };
            using var numberFont = new Font(Font.FontFamily, 16, FontStyle.Bold);
            const TextFormatFlags center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter;
            TextRenderer.DrawText(e.Graphics, percent, numberFont, ring, ForeColor, center);
            TextRenderer.DrawText(e.Graphics, label, Font, new Rectangle(0, ring.Bottom + 5, Width, 19), Muted, center);
        }
    }
}
