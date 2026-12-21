using Microsoft.VisualBasic.ApplicationServices;

namespace KoVideo;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args.Length > 0 && File.Exists(args[0]))
            args[0] = Path.GetFullPath(args[0]);

        new PlayerApplication().Run(args);
    }

    private sealed class PlayerApplication : WindowsFormsApplicationBase
    {
        public PlayerApplication()
        {
            IsSingleInstance = true;
            StartupNextInstance += (_, e) =>
            {
                e.BringToForeground = true;
                if (e.CommandLine.FirstOrDefault() is { } file && MainForm is PlayerWindow window)
                    window.OpenArgument(file);
            };
        }

        protected override void OnCreateMainForm()
        {
            MainForm = new PlayerWindow(CommandLineArgs.FirstOrDefault())
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath)
            };
        }
    }
}
