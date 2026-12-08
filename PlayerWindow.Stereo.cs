namespace KoVideo;

internal sealed partial class PlayerWindow
{
    private enum StereoMode { Off, FullSbs, HalfSbs, Vr180, Vr360 }
    private StereoMode stereoMode;
    private double vrYaw, vrPitch;
    private Point? vrDragPoint;
    private long nextVrDragUpdate;
    private bool IsVrView => stereoMode is StereoMode.Vr180 or StereoMode.Vr360;

    private void AddStereoMenu(ContextMenuStrip menu)
    {
        var stereo = new ToolStripMenuItem("모니터 3D (적청 안경)")
        {
            Enabled = loaded && !IsPhoto(path) && player?.Number("video-params/w") > 0
        };
        foreach (var (mode, label) in new[]
        {
            (StereoMode.Off, "끄기"),
            (StereoMode.FullSbs, "SBS LR 전체 폭"),
            (StereoMode.HalfSbs, "SBS LR 반폭"),
            (StereoMode.Vr180, "VR180 SBS LR (등거리 원통형)"),
            (StereoMode.Vr360, "VR360 SBS LR (등거리 원통형)")
        })
            AddAction(stereo, label, () => SetStereoMode(mode)).Checked = stereoMode == mode;
        if (IsVrView)
            AddAction(stereo, "정면으로 재설정", () => SetVrView(0, 0));
        menu.Items.Add(stereo);
    }

    private void SetStereoMode(StereoMode mode)
    {
        if (player is not { } current || stereoMode == mode)
            return;
        if (mode == StereoMode.Off)
        {
            current.Command("vf", "remove", "@koview3d");
            current.Set("hwdec", "auto-safe");
        }
        else
        {
            if (stereoMode == StereoMode.Off)
                current.Set("hwdec", "auto-copy");
            try { current.Command("vf", "add", StereoFilter(mode)); }
            catch
            {
                if (stereoMode == StereoMode.Off)
                    current.Set("hwdec", "auto-safe");
                throw;
            }
        }
        stereoMode = mode;
        vrDragPoint = null;
        vrYaw = vrPitch = 0;
    }

    private void BeginVrDrag()
    {
        if (!IsVrView || !loaded || desktop is not null || resizingWindow ||
            settingsMenu?.Visible == true || !video.IsHandleCreated)
            return;
        Point point = Cursor.Position;
        nint target = WindowFromPoint(point);
        if (target == video.Handle || IsChild(video.Handle, target))
        {
            vrDragPoint = point;
            nextVrDragUpdate = 0;
        }
    }

    private void UpdateVrDrag(Point cursorPosition)
    {
        if (vrDragPoint is not Point previous)
            return;
        bool draggingView = (Control.MouseButtons & MouseButtons.Left) != 0;
        if (!draggingView)
            vrDragPoint = null;
        long now = Environment.TickCount64;
        if (cursorPosition == previous || (draggingView && now < nextVrDragUpdate))
            return;

        double yaw = vrYaw - (cursorPosition.X - previous.X) * 90.0 / Math.Max(1, video.ClientSize.Width);
        double pitch = vrPitch - (cursorPosition.Y - previous.Y) * 58.72 / Math.Max(1, video.ClientSize.Height);
        if (draggingView)
            vrDragPoint = cursorPosition;
        nextVrDragUpdate = now + 70;
        SetVrView(yaw, pitch);
    }

    private void SetVrView(double yaw, double pitch)
    {
        if (!IsVrView || player is not { } current)
            return;
        yaw = stereoMode == StereoMode.Vr180 ? Math.Clamp(yaw, -45, 45) : Math.IEEERemainder(yaw, 360);
        double pitchLimit = stereoMode == StereoMode.Vr180 ? 60 : 90;
        pitch = Math.Clamp(pitch, -pitchLimit, pitchLimit);
        if (yaw == vrYaw && pitch == vrPitch)
            return;
        current.Command("vf", "add", StereoFilter(stereoMode, yaw, pitch));
        vrYaw = yaw;
        vrPitch = pitch;
    }

    private static string StereoFilter(StereoMode mode, double yaw = 0, double pitch = 0)
    {
        string graph = mode switch
        {
            StereoMode.FullSbs => "stereo3d=sbsl:arcd",
            StereoMode.HalfSbs => "stereo3d=sbs2l:arcd",
            StereoMode.Vr180 or StereoMode.Vr360 =>
                $"v360=input={(mode == StereoMode.Vr180 ? "hequirect" : "equirect")}:output=flat:" +
                "in_stereo=sbs:out_stereo=sbs:h_fov=90:v_fov=58.72:w=1280:h=720:" +
                $"yaw={MpvNumber(yaw)}:pitch={MpvNumber(pitch)},stereo3d=sbsl:arcd,setsar=1",
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        return $"@koview3d:lavfi=[{graph}]";
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point point);
}
