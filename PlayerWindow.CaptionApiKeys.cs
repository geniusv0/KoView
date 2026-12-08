namespace KoVideo;

internal sealed partial class PlayerWindow
{
    private void ShowCaptionApiKeySettings()
    {
        var store = CaptionApiKeyStore.Default;
        var existing = store.Read();
        using var dialog = new Form
        {
            Text = "자막 API 키 설정",
            ClientSize = new Size(470, 234),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            AutoScaleMode = AutoScaleMode.Dpi
        };
        var hint = new Label
        {
            Text = "사용할 서비스의 API 키를 입력하세요. 빈 칸은 기존 설정을 유지합니다.",
            AutoSize = true,
            Location = new Point(16, 16)
        };
        dialog.Controls.Add(hint);
        var openAi = AddApiKeyFields(dialog, "OpenAI", existing.OpenAI is not null, 48);
        var claude = AddApiKeyFields(dialog, "Claude", existing.Claude is not null, 113);

        var save = new Button { Text = "저장", Bounds = new Rectangle(286, 191, 80, 28) };
        var cancel = new Button { Text = "취소", Bounds = new Rectangle(374, 191, 80, 28), DialogResult = DialogResult.Cancel };
        dialog.Controls.AddRange([save, cancel]);
        dialog.AcceptButton = save;
        dialog.CancelButton = cancel;
        save.Click += (_, _) =>
        {
            try
            {
                var current = store.Read();
                var updated = new CaptionApiKeys(
                    ReadApiKeyField(openAi, current.OpenAI, "OpenAI"),
                    ReadApiKeyField(claude, current.Claude, "Claude"));
                if (updated != current)
                {
                    store.Save(updated);
                    if (koreanCaptions is { Provider: CaptionProvider.OpenAI or CaptionProvider.Claude } running &&
                        existing.Get(running.Provider) != updated.Get(running.Provider))
                    {
                        StopKoreanCaptions();
                        if (player is { } currentPlayer)
                            ShowPlaybackMessage(currentPlayer, "API 키를 저장했습니다. 실시간 자막을 다시 켜세요.", "3500");
                    }
                }
                dialog.DialogResult = DialogResult.OK;
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(dialog, error.Message, dialog.Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        dialog.ShowDialog(this);
    }

    private static (TextBox Input, CheckBox Remove) AddApiKeyFields(Form dialog, string provider, bool stored, int top)
    {
        var label = new Label { Text = $"{provider} ({(stored ? "저장됨" : "저장된 키 없음")})", AutoSize = true, Location = new Point(16, top) };
        var input = new TextBox
        {
            Bounds = new Rectangle(16, top + 24, 300, 26),
            UseSystemPasswordChar = true,
            MaxLength = 2048,
            AccessibleName = $"{provider} API 키"
        };
        var remove = new CheckBox
        {
            Text = "저장된 키 삭제",
            AccessibleName = $"{provider} 저장된 키 삭제",
            AutoSize = true,
            Location = new Point(328, top + 25),
            Enabled = stored
        };
        remove.CheckedChanged += (_, _) => input.Enabled = !remove.Checked;
        dialog.Controls.AddRange([label, input, remove]);
        return (input, remove);
    }

    private static string? ReadApiKeyField((TextBox Input, CheckBox Remove) field, string? current, string provider)
    {
        if (field.Remove.Checked)
            return null;
        string value = field.Input.Text.Trim();
        if (value.Length == 0)
            return current;
        if (value.Any(character => character is < '!' or > '~'))
            throw new InvalidOperationException($"{provider} API 키에 공백이나 사용할 수 없는 문자가 있습니다.");
        return value;
    }
}
