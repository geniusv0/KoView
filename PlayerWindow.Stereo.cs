namespace KoVideo;

internal sealed partial class PlayerWindow
{
    private enum StereoMode { Off, FullSbs, HalfSbs, Vr180, Vr360 }
    private StereoMode stereoMode;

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
    }

    private static string StereoFilter(StereoMode mode)
    {
        string graph = mode switch
        {
            StereoMode.FullSbs => "stereo3d=sbsl:arcd",
            StereoMode.HalfSbs => "stereo3d=sbs2l:arcd",
            StereoMode.Vr180 or StereoMode.Vr360 =>
                $"v360=input={(mode == StereoMode.Vr180 ? "hequirect" : "equirect")}:output=flat:" +
                "in_stereo=sbs:out_stereo=sbs:h_fov=90:v_fov=58.72:w=1280:h=720,stereo3d=sbsl:arcd,setsar=1",
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        return $"@koview3d:lavfi=[{graph}]";
    }
}
