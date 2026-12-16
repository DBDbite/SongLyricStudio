using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace SongApp;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteCrashLog(args.ExceptionObject as Exception);
        if (e.Args.Length > 0 && e.Args[0] == "--cli")
        {
            // 命令行模式: --cli <音频> [--artist 歌手] [--title 歌名] [--album 专辑]
            //             [--out 输出目录] [--lyrics 歌词文件] [--no-whisper] [--fps 帧率]
            int code = Cli.Run(e.Args.Skip(1).ToArray());
            Shutdown(code);
            return;
        }
        new MainWindow().Show();
    }

    void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrashLog(e.Exception);
        MessageBox.Show("出了点问题，已记录到软件目录的 crash.log：\n" + e.Exception.Message,
            "歌曲 MP3-MP4", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }

    static void WriteCrashLog(Exception ex)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { }
    }
}
