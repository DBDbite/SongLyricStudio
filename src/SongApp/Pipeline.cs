using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace SongApp;

public class JobOptions
{
    public string Input, Artist, Title, Album, OutDir, OutDirMp3, OutDirMp4, LyricsFile;
    public bool NoWhisper;
    public int Quality = 16;      // NVENC CQ / x264 CRF, 默认最高质量
    public int Fps = 60;
    public bool ExportMp3 = true;
    public bool ExportMp4 = true;
    public double LyricScale = 1.0;
}

public static class Pipeline
{
    /// <summary>全流程。log 打日志, progress(阶段, 0..1)。返回输出文件列表。</summary>
    public static List<string> Run(JobOptions opt, Action<string> log,
        Action<string, double> progress)
    {
        var sw = Stopwatch.StartNew();
        string outMp3 = opt.OutDirMp3 ?? opt.OutDir;
        string outMp4 = opt.OutDirMp4 ?? opt.OutDir;
        Directory.CreateDirectory(outMp3);
        Directory.CreateDirectory(outMp4);
        var info = Lyrics.Probe(opt.Input);
        string artist = T2S.Convert(opt.Artist ?? info.Artist);
        string title = T2S.Convert(opt.Title ?? info.Title);
        string album = T2S.Convert(opt.Album ?? info.Album);
        if (string.IsNullOrWhiteSpace(title))
        {
            // 文件名「歌手 - 歌名（1）」拆开并清洗重名后缀
            string stem = Lyrics.CleanTitle(
                Path.GetFileNameWithoutExtension(opt.Input));
            var parts = stem.Split(" - ", 2);
            if (parts.Length == 2)
            {
                if (string.IsNullOrWhiteSpace(artist)) artist = parts[0].Trim();
                title = parts[1].Trim();
            }
            else title = stem;
        }
        title = Lyrics.CleanTitle(title);
        if (string.IsNullOrWhiteSpace(artist)) artist = "未知歌手";
        string picUrl;
        bool artistUnknown = artist == "未知歌手";
        (title, artist, var matchedAlbum, picUrl) =
            Lyrics.MatchMeta(title, artist, info.Duration, log);
        title = Lyrics.CleanTitle(title);
        // 原文件没歌手时接受多源匹配到的歌手 (已跳过翻唱版/按歌手罚分选版),
        // 歌手不许空着/未知交差; 匹配不到才保持未知并警告
        if (artistUnknown && artist != "未知歌手")
            log($"原文件无歌手信息, 已匹配歌手: {artist}");
        if (string.IsNullOrWhiteSpace(album)) album = matchedAlbum;
        if (string.IsNullOrWhiteSpace(album))
        {
            album = title;
            log("警告: 没匹配到专辑, 以歌名作专辑名");
        }
        log($"{artist}《{title}》专辑《{album}》时长 {info.Duration:F1}s 格式 {info.AudioCodec}");

        // 封面
        string cover = Path.Combine(opt.ExportMp4 ? outMp4 : outMp3, "cover.jpg");
        if (info.HasCover)
        {
            var (rc, _, err) = Tools.Run(Tools.Ffmpeg,
                $"-y -v error -i {Tools.Quote(opt.Input)} -map 0:v:0 -frames:v 1 {Tools.Quote(cover)}");
            if (rc != 0) throw new Exception("提取封面失败: " + err);
        }
        else if (!string.IsNullOrEmpty(picUrl) &&
                 Tools.CurlGet(picUrl, cover, log, 20) &&
                 File.Exists(cover) && new FileInfo(cover).Length > 5000)
        {
            log("已自动匹配封面图");
        }
        else
        {
            Lyrics.MakeFallbackCover(cover, title, artist, log);
        }

        string baseName = $"{artist} - {title}";
        var outputs = new List<string>();

        // 先取歌词对齐: MP3 要内嵌同步歌词 (USLT 里放 LRC 文本), MP4/LRC 共用同一份
        var lyric = GetAlignedLyrics(opt, info, artist, title, log, progress);
        var (charTimes, singEnds) = Lyrics.FillCharTimes(
            lyric.Lines, lyric.Times, lyric.CharTimes, info.Duration);
        var sb = new StringBuilder();
        sb.AppendLine($"[ti:{title}]").AppendLine($"[ar:{artist}]").AppendLine($"[al:{album}]");
        for (int i = 0; i < lyric.Lines.Count; i++)
        {
            double t = lyric.Times[i];
            sb.AppendLine($"[{(int)(t / 60):D2}:{t % 60:00.00}]{lyric.Lines[i]}");
        }
        string lrcText = sb.ToString();

        // MP3 320k 带封面 + 内嵌同步歌词
        if (opt.ExportMp3)
        {
        progress("生成 MP3", 0.35);
        string mp3 = Path.Combine(outMp3, baseName + ".mp3");
        {
            var (rc, _, err) = Tools.Run(Tools.Ffmpeg,
                $"-y -v error -i {Tools.Quote(opt.Input)} -i {Tools.Quote(cover)} " +
                $"-map 0:a -map 1:v -c:a libmp3lame -b:a 320k -c:v mjpeg " +
                $"-disposition:v attached_pic -metadata title={Tools.Quote(title)} " +
                $"-metadata artist={Tools.Quote(artist)} -metadata album={Tools.Quote(album)} " +
                $"-metadata lyrics={Tools.Quote(lrcText)} " +
                $"-id3v2_version 3 {Tools.Quote(mp3)}");
            if (rc != 0) throw new Exception("生成 MP3 失败: " + err);
            outputs.Add(mp3);
            log($"MP3 完成 (含内嵌同步歌词 {lyric.Lines.Count} 行): {mp3} ({new FileInfo(mp3).Length / 1e6:F1}MB)");
        }
        }
        if (!opt.ExportMp4)
        {
            progress("完成", 1);
            log($"全部完成, 总用时 {sw.Elapsed.TotalSeconds:F0}s");
            foreach (var w in lyric.Warnings) log("注意: " + w);
            return outputs;
        }

        // LRC
        string lrcPath = Path.Combine(outMp4, baseName + "-修正时间.lrc");
        File.WriteAllText(lrcPath, lrcText, new UTF8Encoding(false));
        outputs.Add(lrcPath);

        // MP4 渲染+编码 (NVENC 优先, 失败回退 libx264)
        string mp4 = Path.Combine(outMp4, baseName + "-同步歌词.mp4");
        bool ok = false;
        // Linux 无 NVENC,直接走 libx264,不先试一遍浪费时间
        foreach (bool useNvenc in System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows)
                     ? new[] { true, false } : new[] { false })
        {
            try
            {
                progress(useNvenc ? "渲染编码 (NVENC 硬件)" : "渲染编码 (CPU)", 0.4);
                RenderEncode(opt, info, cover, title, artist, album,
                    lyric.Lines, lyric.Times, charTimes, singEnds, mp4, useNvenc,
                    log, p => progress("渲染编码", 0.4 + p * 0.55));
                ok = true;
                break;
            }
            catch (Exception ex)
            {
                log($"{(useNvenc ? "NVENC" : "libx264")} 编码失败: {ex.Message}" +
                    (useNvenc ? ", 回退 CPU 编码" : ""));
                try { File.Delete(mp4); } catch { }
            }
        }
        if (!ok) throw new Exception("MP4 编码失败");
        outputs.Add(mp4);
        log($"MP4 完成: {mp4} ({new FileInfo(mp4).Length / 1e6:F1}MB)");
        progress("完成", 1.0);
        log($"全部完成, 总用时 {sw.Elapsed.TotalSeconds:F0}s");
        foreach (var w in lyric.Warnings) log("注意: " + w);
        return outputs;
    }

    /// <summary>取歌词并对齐 (转化与播放器共用)。CharTimes 已补齐字级时间。</summary>
    public static LyricData GetAlignedLyrics(JobOptions opt, SongInfo info,
        string artist, string title, Action<string> log,
        Action<string, double> progress)
    {
        // 歌词: 内嵌 → LRCLIB → 用户文件/粘贴
        progress("获取歌词", 0.1);
        LyricData lyric = null;
        if (!string.IsNullOrEmpty(opt.LyricsFile) && File.Exists(opt.LyricsFile))
        {
            string text = File.ReadAllText(opt.LyricsFile);
            if (Lyrics.TryParseLrc(text, out var l, out var t))
                lyric = new LyricData { Lines = l, Times = t, Source = "用户歌词文件 (带时间)" };
            else
                lyric = new LyricData { Lines = Lyrics.PlainLines(text), Source = "用户歌词文件" };
        }
        // 同目录现成的 .lrc (如导出的 -修正时间.lrc) 直接用, 不联网
        if (lyric == null)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(opt.Input));
            string stem = Path.GetFileNameWithoutExtension(opt.Input)
                .Replace("-同步歌词", "");
            foreach (var cand in new[]
                     {
                         Path.Combine(dir, stem + "-修正时间.lrc"),
                         Path.Combine(dir, stem + ".lrc"),
                     })
                if (File.Exists(cand) &&
                    Lyrics.TryParseLrc(File.ReadAllText(cand), out var ll, out var lt) &&
                    ll.Count > 3)
                {
                    lyric = new LyricData { Lines = ll, Times = lt, Source = "同目录歌词文件" };
                    log($"使用同目录歌词: {Path.GetFileName(cand)} {ll.Count} 行");
                    break;
                }
        }
        if (lyric == null && !string.IsNullOrWhiteSpace(info.EmbeddedLyrics))
        {
            if (Lyrics.TryParseLrc(info.EmbeddedLyrics, out var l, out var t))
                lyric = new LyricData { Lines = l, Times = t, Source = "内嵌同步歌词" };
            else
                lyric = new LyricData
                {
                    Lines = Lyrics.PlainLines(info.EmbeddedLyrics),
                    Source = "内嵌歌词",
                };
            log($"使用{lyric.Source}: {lyric.Lines.Count} 行");
        }
        if (lyric == null)
        {
            // 三源都取来逐份核对再选最好的, 不再首个过线就用:
            // 同名翻唱版歌词大半相似, 35% 门槛拦不住串版。
            // 核对 = 转写匹配率 + 同步时间与人声起句的偏移;
            // 匹配率 >=55% 才算这首歌, 偏移超 0.8s 整体平移校正。
            List<(char, double, double)> verifyChars = null;
            bool verifyFailed = false;
            LyricData best = null; double bestAvg = 0; LyricData unverified = null;
            // 文本候选: 时间轴是别的版本也保留文本, 用转写时间重新对齐,
            // 文本校对转写错字 (曾整份弃用后只剩转写错字+幻觉行)
            LyricData bestText = null; double bestTextAvg = 0;
            List<double> bestTextTimes = null; List<double[]> bestTextChars = null;
            var candidates = new List<LyricData>();
            candidates.AddRange(Lyrics.SearchNetEaseCandidates(title, artist, info.Duration, log));
            candidates.AddRange(Lyrics.SearchKugouCandidates(title, artist, info.Duration, log));
            candidates.AddRange(Lyrics.SearchLrclibCandidates(title, artist, info.Duration, log));
            candidates.AddRange(Lyrics.SearchGdCandidates(title, artist, info.Duration, log));
            foreach (var cand in candidates)
            {
                if (cand == null || cand.Lines.Count == 0) continue;
                try
                {
                    if (verifyFailed) throw new Exception("转写不可用, 跳过核对");
                    try
                    {
                        verifyChars ??= Lyrics.WhisperChars(opt.Input, log,
                            p => progress("核对歌词", 0.15 + p * 0.05), "small");
                    }
                    catch { verifyFailed = true; throw; }
                    var (aligned, ratios, _) = Lyrics.AlignLines(cand.Lines, verifyChars);
                    double avg = ratios.Count > 0 ? ratios.Average() : 0;
                    double offset = 0;
                    if (cand.Times.Count == cand.Lines.Count)
                    {
                        var diffs = new List<double>();
                        for (int i = 0; i < cand.Lines.Count; i++)
                            if (ratios[i] >= 0.8)
                                diffs.Add(cand.Times[i] - aligned[i]);
                        if (diffs.Count >= 3)
                        {
                            diffs.Sort();
                            offset = diffs[diffs.Count / 2];
                        }
                    }
                    log($"歌词核对: {cand.Source} 匹配率 {avg:P0}, 时间偏移 {offset:+0.00;-0.00}s");
                    if (avg < 0.4)
                    {
                        log("匹配率太低, 不是这首歌的歌词, 弃用");
                        continue;
                    }
                    if (avg > bestTextAvg)
                    {
                        bestTextAvg = avg; bestText = cand;
                        bestTextTimes = aligned;
                        bestTextChars = Lyrics.AlignLines(cand.Lines, verifyChars).Item3;
                    }
                    if (avg < 0.55)
                    {
                        log("匹配率偏低, 只作文本校对候选");
                        continue;
                    }
                    // 同步时间与本录音人声差几秒以上 = 翻唱/其他版本的时间轴,
                    // 平移也救不回逐行节奏, 整份弃用 (曾串版做出垃圾)
                    if (Math.Abs(offset) > 2.5)
                    {
                        log("时间偏移过大, 时间轴不用, 文本留作校对+转写对齐");
                        continue;
                    }
                    if (Math.Abs(offset) > 0.3 && cand.Times.Count == cand.Lines.Count)
                    {
                        for (int i = 0; i < cand.Times.Count; i++)
                            cand.Times[i] = Math.Max(0, cand.Times[i] - offset);
                        log($"同步时间整体偏移 {offset:+0.00;-0.00}s, 已平移校正");
                    }
                    double score = avg - Math.Abs(offset) * 0.01;
                    if (score > bestAvg) { bestAvg = score; best = cand; }
                }
                catch (Exception ex)
                {
                    // 核对跑不起来时不许盲用联网歌词 (串版就是这么漏的);
                    // 记下首个候选, 全部核对失败才在最后兜底并明确警告
                    log("歌词核对失败: " + ex.Message);
                    unverified ??= cand;
                }
            }
            lyric = best;
            if (lyric == null && bestText != null && bestTextAvg >= 0.4)
            {
                // 联网文本是对的、只是时间轴是别的版本: 文本校对 + 转写对齐时间
                log($"采用联网歌词文本校对转写: {bestText.Source} 匹配率 {bestTextAvg:P0}, 时间由转写对齐");
                lyric = new LyricData
                {
                    Lines = bestText.Lines, Times = bestTextTimes,
                    CharTimes = bestTextChars,
                    Source = bestText.Source + " (文本校对+转写对齐)",
                };
                if (bestTextAvg < 0.55)
                    lyric.Warnings.Add("歌词文本匹配率偏低, 个别行可能有误");
            }
            if (lyric == null && verifyChars != null && verifyChars.Count > 20)
            {
                // 联网候选全是翻唱/其他版本时, 用模型转写本录音的歌词兜底,
                // 词和时间都来自这首歌本身, 好过拿串版歌词凑
                log("联网歌词均非本录音版, 改用模型转写歌词");
                var lines = new List<string>(); var times = new List<double>();
                var cur = new System.Text.StringBuilder();
                double lineStart = verifyChars[0].Item2, prevEnd = verifyChars[0].Item3;
                foreach (var (ch, st, en) in verifyChars)
                {
                    double gap = st - prevEnd;
                    if (cur.Length > 0 && (gap > 1.0 || (cur.Length >= 14 && gap > 0.35)))
                    {
                        lines.Add(cur.ToString()); times.Add(lineStart);
                        cur.Clear(); lineStart = st;
                    }
                    if (cur.Length == 0) lineStart = st;
                    cur.Append(ch); prevEnd = en;
                }
                if (cur.Length > 0) { lines.Add(cur.ToString()); times.Add(lineStart); }
                // 尾奏幻觉过滤: 超长合并行、贴着结尾才出现的行删掉
                for (int i = lines.Count - 1; i >= 0; i--)
                    if (lines[i].Length > 20 || times[i] > info.Duration - 3)
                    { lines.RemoveAt(i); times.RemoveAt(i); }
                lyric = new LyricData
                {
                    Lines = lines, Times = times,
                    Source = "模型转写歌词 (联网歌词均非本录音版)",
                };
                lyric.Warnings.Add("联网歌词均非本录音版, 已用模型转写歌词, 个别字可能有误");
            }
            if (lyric == null && unverified != null)
            {
                log("警告: 歌词未能核对, 采用未核对的联网歌词, 可能串版/时间偏移");
                lyric = unverified;
            }
        }
        if (lyric == null || lyric.Lines.Count == 0)
            throw new Exception("没找到歌词: 内嵌没有、联网也没搜到。请在界面粘贴歌词后重试。");

        // 对齐
        if (lyric.Times.Count != lyric.Lines.Count)
        {
            bool aligned = false;
            if (!opt.NoWhisper && (Tools.FwReady ||
                (File.Exists(Tools.WhisperCli) &&
                 Lyrics.EnsureWhisperModel(log, p => progress("下载 Whisper 模型", 0.1 + p * 0.1)))))
            {
                try
                {
                    progress("Whisper 对齐", 0.2);
                    // 三模型确认 (与脚本版一致): small+base+tiny 行时间取中位数,
                    // 单个模型跑偏会被否决; 字级时间取 small 并按行平移。
                    // base/tiny 只是投票: 下载/转写失败就少一票, 不能连带
                    // 把已对齐好的 small 一起降级成均匀分布
                    var smallChars = Lyrics.WhisperChars(opt.Input, log,
                        p => progress("Whisper 对齐", 0.2 + p * 0.1), "small");
                    var (times, ratios, perLine) = Lyrics.AlignLines(lyric.Lines, smallChars);
                    var votes = times.Select(t => new List<double> { t }).ToList();
                    foreach (var (model, ensure) in Tools.FwReady ? Array.Empty<(string, Func<bool>)>() : new (string, Func<bool>)[]
                    {
                        ("base", () => Lyrics.EnsureWhisperBaseModel(log,
                            p => progress("下载 Whisper 模型", 0.3 + p * 0.02))),
                        ("tiny", () => Lyrics.EnsureTinyModel(log,
                            p => progress("下载 Whisper 模型", 0.3 + p * 0.02))),
                    })
                    {
                        try
                        {
                            if (!ensure()) { log($"{model} 模型不可用, 本次少一票"); continue; }
                            var wc = Lyrics.WhisperChars(opt.Input, log,
                                p => progress("Whisper 对齐", 0.32 + p * 0.03), model);
                            var (tm, vr, _) = Lyrics.AlignLines(lyric.Lines, wc);
                            // base/tiny 在长前奏上会幻听, 行时间能跑偏好几秒;
                            // 与 small 差超过 1.5 秒的票直接作废, 不拖偏中位数
                            int kept = 0;
                            for (int i = 0; i < times.Count; i++)
                                if (vr[i] >= 0.4 && Math.Abs(tm[i] - times[i]) <= 1.5)
                                { votes[i].Add(tm[i]); kept++; }
                            log($"{model} 投票: {kept}/{times.Count} 行在 1.5 秒内, 其余作废");
                        }
                        catch (Exception ex)
                        {
                            log($"{model} 模型对齐失败, 本次少一票: " + ex.Message);
                        }
                    }
                    for (int i = 0; i < times.Count; i++)
                    {
                        var v = votes[i].OrderBy(x => x).ToList();
                        double merged = v.Count == 3 ? v[1]
                            : v.Count == 2 && Math.Abs(v[0] - v[1]) <= 0.8
                                ? (v[0] + v[1]) / 2 : times[i];
                        double shift = merged - times[i];
                        if (perLine[i] != null)
                            for (int j = 0; j < perLine[i].Length; j++)
                                if (!double.IsNaN(perLine[i][j])) perLine[i][j] += shift;
                        times[i] = merged;
                    }
                    log(Tools.FwReady
                        ? "faster-whisper small 对齐 (与脚本版同引擎, 不投票)"
                        : $"多模型确认: {votes[0].Count} 个模型投票, 行时间取中位数");
                    for (int i = 1; i < times.Count; i++)
                        times[i] = Math.Max(times[i], times[i - 1] + 0.5);
                    lyric.Times = times;
                    lyric.CharTimes = perLine;
                    aligned = true;
                    var low = Enumerable.Range(0, ratios.Count)
                        .Where(i => ratios[i] < 0.4).ToList();
                    log($"对齐完成 {lyric.Lines.Count} 行" +
                        (low.Count > 0
                            ? $"; 低匹配行: {string.Join(", ", low.Select(i => $"第{i + 1}行@{times[i]:F1}s"))} (可能不准)"
                            : ""));
                }
                catch (Exception ex)
                {
                    log("Whisper 对齐失败: " + ex.Message);
                }
            }
            if (!aligned)
            {
                lyric.Times = Lyrics.UniformTimes(lyric.Lines.Count, info.Duration);
                lyric.Warnings.Add("歌词时间是均匀分布的估计值, 不准 (Whisper 不可用)");
                log("警告: 降级为均匀分布时间, 歌词同步不准");
            }
        }
        log($"歌词来源: {lyric.Source}");
        var (filled, _) = Lyrics.FillCharTimes(
            lyric.Lines, lyric.Times, lyric.CharTimes, info.Duration);
        lyric.CharTimes = filled;
        return lyric;
    }

    static void RenderEncode(JobOptions opt, SongInfo info, string cover, string title,
        string artist, string album, List<string> lines, List<double> times,
        List<double[]> charTimes, List<double> singEnds, string outMp4, bool useNvenc,
        Action<string> log, Action<double> progress)
    {
        var renderer = new Renderer(cover, title, artist, album, lines, times,
            charTimes, singEnds, info.Duration, opt.LyricScale);
        int totalFrames = (int)Math.Ceiling(info.Duration * opt.Fps);
        string vcodec = useNvenc
            ? $"-c:v h264_nvenc -preset p5 -rc vbr -cq {opt.Quality} -b:v 0"
            : $"-c:v libx264 -preset veryfast -crf {opt.Quality - 1}";
        string acodec = info.AudioCodec == "aac" ? "-c:a copy" : "-c:a aac -b:a 256k";
        string args =
            $"-y -v error -f rawvideo -pix_fmt bgra -s {Renderer.W}x{Renderer.H} " +
            $"-r {opt.Fps} -i - -i {Tools.Quote(opt.Input)} -map 0:v -map 1:a " +
            $"-t {info.Duration.ToString("F3", CultureInfo.InvariantCulture)} " +
            $"{vcodec} -pix_fmt yuv420p {acodec} -movflags +faststart {Tools.Quote(outMp4)}";
        var psi = new ProcessStartInfo(Tools.Ffmpeg, args)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi);
        var errTask = proc.StandardError.ReadToEndAsync();
        var sw = Stopwatch.StartNew();
        int rendered = 0;
        try
        {
            var stdin = proc.StandardInput.BaseStream;
            for (int k = 0; k < totalFrames; k++)
            {
                double t = (double)k / opt.Fps;
                if (renderer.RenderFrame(t)) rendered++;
                stdin.Write(renderer.FrameBuffer, 0, renderer.FrameBuffer.Length);
                if (k % 300 == 0) progress((double)k / totalFrames);
            }
            stdin.Close();
        }
        catch (IOException)
        {
            // ffmpeg 提前退出 (如 NVENC 不可用)
        }
        proc.WaitForExit();
        string err = errTask.Result;
        if (proc.ExitCode != 0 || !File.Exists(outMp4) ||
            new FileInfo(outMp4).Length < 100_000)
            throw new Exception($"ffmpeg rc={proc.ExitCode} {err.Trim()}");
        log($"渲染+编码 {totalFrames} 帧 (实际渲染 {rendered}, 静态复用 {totalFrames - rendered}) " +
            $"用时 {sw.Elapsed.TotalSeconds:F1}s, 编码器 {(useNvenc ? "h264_nvenc" : "libx264")}");
    }
}

public static class Cli
{
    public static int Run(string[] args)
    {
        try
        {
            var opt = new JobOptions();
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--artist": opt.Artist = args[++i]; break;
                    case "--title": opt.Title = args[++i]; break;
                    case "--album": opt.Album = args[++i]; break;
                    case "--out": opt.OutDir = args[++i]; break;
                    case "--out-mp3": opt.OutDirMp3 = args[++i]; break;
                    case "--out-mp4": opt.OutDirMp4 = args[++i]; break;
                    case "--lyrics": opt.LyricsFile = args[++i]; break;
                    case "--no-whisper": opt.NoWhisper = true; break;
                    case "--fps": opt.Fps = int.Parse(args[++i]); break;
                    case "--mp3-only": opt.ExportMp4 = false; break;
                    case "--mp4-only": opt.ExportMp3 = false; break;
                    default:
                        if (opt.Input == null) opt.Input = args[i];
                        break;
                }
            }
            if (opt.Input == null)
            {
                Console.WriteLine("用法: --cli <音频文件> [--artist 歌手] [--title 歌名] " +
                                  "[--album 专辑] [--out 输出目录] [--lyrics 歌词文件]");
                return 2;
            }
            opt.OutDir ??= Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(opt.Input)), "歌曲MP3-MP4输出");
            // 渲染需要 STA 线程
            int code = 0;
            var thread = new Thread(() =>
            {
                try
                {
                    var outputs = Pipeline.Run(opt,
                        msg => Console.WriteLine(msg),
                        (stage, p) => Console.WriteLine($"[{stage}] {p:P0}"));
                    Console.WriteLine("OUTPUTS:");
                    foreach (var o in outputs) Console.WriteLine(o);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("ERROR: " + ex.Message);
                    code = 1;
                }
            });
            if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
                thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            return code;
        }
        catch (Exception ex)
        {
            Console.WriteLine("ERROR: " + ex.Message);
            return 1;
        }
    }
}
