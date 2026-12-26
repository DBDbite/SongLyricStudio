using System.IO;
using Avalonia;
using SongApp;

namespace SongAppLinux;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length > 0)
        {
            switch (args[0])
            {
                case "--selftest":
                    return SelfTest(args.Length > 1 ? args[1] : null);
                case "--help":
                case "-h":
                    Console.WriteLine(HelpText);
                    return 0;
                case "--version":
                    Console.WriteLine("song-lyric-studio 1.1.11 (Linux)");
                    return 0;
                case "--find-mv":
                    return FindMv(args.Skip(1).ToArray());
                case "--cli":
                    return RunCli(args.Skip(1).ToArray());
                default:
                    if (!args[0].StartsWith("-") || args[0].StartsWith("--"))
                        return RunCli(args);
                    Console.Error.WriteLine("未知参数:" + args[0] + "\n" + HelpText);
                    return 2;
            }
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    public const string HelpText = """
        song-lyric-studio 1.1.11 — 歌曲 MP3 / 同步歌词 MP4(Linux 版,给 Muse 自己跑)

        用法:
          song-lyric-studio                       打开图形界面
          song-lyric-studio <音频文件> [选项]      无头转化(同 --cli)
          song-lyric-studio --selftest [目录]      自检:生成测试音频跑通 MP3+MP4

        选项:
          --artist <歌手>     歌手(默认读文件标签并自动匹配规范名)
          --title <歌名>      歌名
          --album <专辑>      专辑
          --out <目录>        输出目录(MP3/MP4 同目录)
          --out-mp3 <目录>    MP3 输出目录
          --out-mp4 <目录>    MP4 输出目录
          --lyrics <文件>     歌词文件(带时间的 .lrc 直接用;纯文本走对齐)
          --fps <帧率>        MP4 帧率(默认 60)
          --quality <数值>    画质 CRF(默认 16 最高,越大文件越小)
          --mp3-only          只导出 MP3
          --mp4-only          只导出同步歌词 MP4
          --no-whisper        不用 faster-whisper 对齐(时间均匀分布,不准)
          --find-mv <歌手> <歌名>  找原唱 MV 候选 (Apple 官方优先, B站/YouTube)
        """;

    static int FindMv(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("用法: --find-mv <歌手> <歌名>");
            return 2;
        }
        var list = MvSearch.Search(args[0], args[1], 0, m => Console.WriteLine(m));
        foreach (var c in list)
            Console.WriteLine($"[{c.Source}] {c.Title} | {c.Uploader} | " +
                $"{(c.DurationSec > 0 ? $"{(int)c.DurationSec / 60}:{(int)c.DurationSec % 60:D2}" : "-")} | {c.PageUrl}");
        Console.WriteLine($"共 {list.Count} 个候选");
        return list.Count > 0 ? 0 : 1;
    }

    static int RunCli(string[] args)
    {
        var opt = new JobOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : "";
            switch (args[i])
            {
                case "--artist": opt.Artist = Next(); break;
                case "--title": opt.Title = Next(); break;
                case "--album": opt.Album = Next(); break;
                case "--out": opt.OutDir = Next(); break;
                case "--out-mp3": opt.OutDirMp3 = Next(); break;
                case "--out-mp4": opt.OutDirMp4 = Next(); break;
                case "--lyrics": opt.LyricsFile = Next(); break;
                case "--no-whisper": opt.NoWhisper = true; break;
                case "--fps": opt.Fps = int.Parse(Next()); break;
                case "--quality": opt.Quality = int.Parse(Next()); break;
                case "--mp3-only": opt.ExportMp4 = false; break;
                case "--mp4-only": opt.ExportMp3 = false; break;
                default:
                    if (opt.Input == null) opt.Input = args[i];
                    break;
            }
        }
        if (opt.Input == null || !File.Exists(opt.Input))
        {
            Console.Error.WriteLine("输入文件不存在:" + (opt.Input ?? "(未指定)") + "\n" + HelpText);
            return 2;
        }
        opt.OutDir ??= Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(opt.Input)), "歌曲MP3-MP4输出");
        try
        {
            var outputs = Pipeline.Run(opt,
                msg => Console.WriteLine(msg),
                (stage, p) => Console.WriteLine($"[{stage}] {p:P0}"));
            Console.WriteLine("OUTPUTS:");
            foreach (var o in outputs) Console.WriteLine(o);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ERROR: " + ex.Message);
            return 1;
        }
    }

    /// <summary>自检:合成 8 秒测试音频+带时间歌词,跑通 MP3+MP4 并校验。</summary>
    static int SelfTest(string dirArg)
    {
        string dir = dirArg ?? Path.Combine(Path.GetTempPath(),
            "song-lyric-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        var lines = new List<string>();
        void Log(string s) { Console.WriteLine(s); lines.Add(s); }
        try
        {
            Directory.CreateDirectory(dir);
            string wav = Path.Combine(dir, "selftest-song.wav");
            // 三个音高段落模拟主歌,带元数据;歌词带时间,不走联网/对齐
            var (rc, _, err) = Tools.Run(Tools.Ffmpeg,
                "-y -v error " +
                "-f lavfi -i \"sine=frequency=440:duration=3\" " +
                "-f lavfi -i \"sine=frequency=554:duration=3\" " +
                "-f lavfi -i \"sine=frequency=659:duration=2\" " +
                "-filter_complex \"[0][1][2]concat=n=3:v=0:a=1[a]\" -map \"[a]\" " +
                "-metadata title=自检之歌 -metadata artist=自检歌手 -metadata album=自检专辑 " +
                Tools.Quote(wav));
            if (rc != 0) throw new Exception("生成测试音频失败: " + err.Trim());
            string lrc = Path.Combine(dir, "selftest.lrc");
            File.WriteAllText(lrc,
                "[00:00.50]第一行歌词在这里\n[00:03.00]第二行歌词跟上来\n[00:06.00]第三行唱到最后\n");
            string outDir = Path.Combine(dir, "out");
            var opt = new JobOptions
            {
                Input = wav,
                Artist = "自检歌手",
                Title = "自检之歌",
                Album = "自检专辑",
                OutDir = outDir,
                LyricsFile = lrc,
                Fps = 30,
                NoWhisper = true,
            };
            Log($"selftest 目录: {dir}");
            Log($"ffmpeg: {Tools.Ffmpeg}");
            Log($"faster-whisper 就绪: {Tools.FwReady} (python={Tools.FwPython}, " +
                $"align={Path.Combine(Tools.FwDir, "align.py")}, model={Tools.FwModel})");
            var outputs = Pipeline.Run(opt, Log,
                (stage, p) => Log($"[{stage}] {p:P0}"));
            string mp3 = outputs.FirstOrDefault(o => o.EndsWith(".mp3"));
            string mp4 = outputs.FirstOrDefault(o => o.EndsWith(".mp4"));
            if (mp3 == null || !File.Exists(mp3) || new FileInfo(mp3).Length < 10_000)
                throw new Exception("MP3 校验失败: " + (mp3 ?? "无输出"));
            if (mp4 == null || !File.Exists(mp4) || new FileInfo(mp4).Length < 100_000)
                throw new Exception("MP4 校验失败: " + (mp4 ?? "无输出"));
            double dMp3 = Lyrics.Probe(mp3).Duration;
            double dMp4 = Lyrics.Probe(mp4).Duration;
            Log($"MP3 {new FileInfo(mp3).Length / 1024}KB 时长 {dMp3:F1}s");
            Log($"MP4 {new FileInfo(mp4).Length / 1024}KB 时长 {dMp4:F1}s");
            if (Math.Abs(dMp3 - 8) > 1 || Math.Abs(dMp4 - 8) > 1)
                throw new Exception($"时长不对: MP3 {dMp3:F1}s MP4 {dMp4:F1}s,应约 8s");
            // 抽一帧确认画面不是纯黑
            string frame = Path.Combine(dir, "frame.png");
            Tools.Run(Tools.Ffmpeg,
                $"-y -v error -ss 4 -i {Tools.Quote(mp4)} -frames:v 1 {Tools.Quote(frame)}");
            if (!File.Exists(frame) || new FileInfo(frame).Length < 5_000)
                throw new Exception("MP4 抽帧校验失败");
            Log("SELFTEST ALL OK");
            File.WriteAllLines(Path.Combine(dir, "selftest.log"), lines);
            return 0;
        }
        catch (Exception ex)
        {
            Log("SELFTEST FAILED: " + ex.Message);
            try { File.WriteAllLines(Path.Combine(dir, "selftest.log"), lines); } catch { }
            return 1;
        }
    }
}
