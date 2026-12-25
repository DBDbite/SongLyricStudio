using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SongApp;

public class SongInfo
{
    public string Path;
    public double Duration;
    public string Title = "", Artist = "", Album = "";
    public string EmbeddedLyrics = "";
    public bool HasCover;
    public string AudioCodec = "";
}

public class LyricData
{
    public List<string> Lines = new();
    public List<double> Times = new();          // 每行起始秒
    public List<double[]> CharTimes;            // 每行每字起始秒 (与 CleanChars 对应), 可空
    public string Source = "";                  // 来源说明
    public List<string> Warnings = new();
}

public static class Lyrics
{
    public static string CleanChars(string s) =>
        Regex.Replace(s ?? "", @"[^0-9A-Za-z\u4e00-\u9fff]", "");

    // ---------- ffprobe ----------
    public static SongInfo Probe(string path)
    {
        var (rc, outText, err) = Tools.Run(Tools.Ffprobe,
            $"-v error -show_format -show_streams -of json {Tools.Quote(path)}");
        if (rc != 0) throw new Exception("ffprobe 失败: " + err);
        using var doc = JsonDocument.Parse(outText);
        var root = doc.RootElement;
        var info = new SongInfo { Path = path };
        var fmt = root.GetProperty("format");
        info.Duration = double.Parse(fmt.GetProperty("duration").GetString(),
            CultureInfo.InvariantCulture);
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (fmt.TryGetProperty("tags", out var ft))
            foreach (var kv in ft.EnumerateObject()) tags[kv.Name] = kv.Value.GetString() ?? "";
        foreach (var st in root.GetProperty("streams").EnumerateArray())
        {
            string type = st.GetProperty("codec_type").GetString();
            if (type == "audio" && info.AudioCodec == "")
                info.AudioCodec = st.GetProperty("codec_name").GetString();
            if (type == "video" && st.TryGetProperty("disposition", out var disp) &&
                disp.TryGetProperty("attached_pic", out var ap) && ap.GetInt32() == 1)
                info.HasCover = true;
            if (st.TryGetProperty("tags", out var stTags))
                foreach (var kv in stTags.EnumerateObject())
                    tags.TryAdd(kv.Name, kv.Value.GetString() ?? "");
        }
        info.Title = Get(tags, "title");
        info.Artist = Get(tags, "artist", "album_artist");
        info.Album = Get(tags, "album");
        info.EmbeddedLyrics = Get(tags, "lyrics", "LYRICS", "unsyncedlyrics", "USLT");
        return info;
    }

    static string Get(Dictionary<string, string> tags, params string[] keys)
    {
        foreach (var k in keys)
            if (tags.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v)) return v.Trim();
        return "";
    }

    // ---------- LRC 解析 ----------
    public static bool TryParseLrc(string text, out List<string> lines, out List<double> times)
    {
        lines = new(); times = new();
        var rx = new Regex(@"\[(\d+):(\d+(?:\.\d+)?)\](.*)");
        foreach (var raw in text.Split('\n'))
        {
            var m = rx.Match(raw.Trim());
            if (!m.Success) continue;
            string line = m.Groups[3].Value.Trim();
            if (line.Length == 0) continue;
            times.Add(int.Parse(m.Groups[1].Value) * 60 +
                      double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
            lines.Add(T2S.Convert(line));
        }
        return lines.Count >= 3;
    }

    public static List<string> PlainLines(string text) =>
        text.Split('\n').Select(l => T2S.Convert(l.Trim()))
            .Where(l => l.Length > 0).ToList();

    // 歌手/歌名规范化: 拼音/英文名/艺名 -> 中文名 (与 MatchMeta 同源)
    public static (string title, string artist) Canonicalize(
        string title, string artist, double duration, Action<string> log)
    {
        var (t, a, _, _) = MatchMeta(title, artist, duration, log);
        return (t, a);
    }

    static string NormName(string s) =>
        CleanChars(T2S.Convert(s ?? "")).ToLowerInvariant();

    // 候选是否可信: 时长差 <=5s, 且歌名或歌手规范化后能对上
    // (繁简已统一; 拼音/英文名靠歌名对上, 如 Li Zhi《鸵鸟》);
    // 两者都对不上时只认时长几乎完全一致 (<=1.5s) 的首选结果
    static bool MetaAccept(string candTitle, string candArtist,
        string title, string artist, double durDiff)
    {
        if (durDiff > 5) return false;
        string ct = NormName(candTitle), t = NormName(title);
        string ca = NormName(candArtist), a = NormName(artist);
        bool titleOk = ct.Length > 0 && t.Length > 0 &&
            (ct.Contains(t) || t.Contains(ct));
        bool artistOk = ca.Length > 0 && a.Length > 0 &&
            (ca.Contains(a) || a.Contains(ca));
        return titleOk || artistOk || durDiff <= 1.5;
    }

    static bool IsCoverVersion(string name) =>
        name.Contains("翻自") || name.Contains("翻唱") ||
        name.Contains("cover", StringComparison.OrdinalIgnoreCase);

    // 匹配元数据: 规范名 + 专辑 + 封面图 URL
    // iTunes (台湾区) 优先: 有李志这类大陆下架歌手的原版+封面,
    // 且能用拼音/英文名搜到; 网易云兜底, 但跳过翻唱版
    // (翻唱版会把歌手改成翻唱者、封面换成翻唱专辑)
    public static (string, string, string, string) MatchMeta(
        string title, string artist, double duration, Action<string> log)
    {
        var it = MatchMetaItunes(title, artist, duration, log);
        if (it != null) return it.Value;
        return MatchMetaNetEase(title, artist, duration, log);
    }

    static (string, string, string, string)? MatchMetaItunes(
        string title, string artist, double duration, Action<string> log)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "meta-it-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            string q = Uri.EscapeDataString(title + " " + artist);
            if (!Tools.CurlGet(
                $"https://itunes.apple.com/search?term={q}&entity=song&limit=10&country=TW",
                tmp, null, 15))
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(tmp));
            if (!doc.RootElement.TryGetProperty("results", out var results))
                return null;
            string bt = null, ba = null, bal = "", pic = null;
            double bs = double.MaxValue;
            foreach (var song in results.EnumerateArray())
            {
                string name = song.TryGetProperty("trackName", out var tn)
                    ? tn.GetString() ?? "" : "";
                string art = song.TryGetProperty("artistName", out var an2)
                    ? an2.GetString() ?? "" : "";
                double dur = song.TryGetProperty("trackTimeMillis", out var d)
                    ? d.GetDouble() / 1000.0 : 0;
                double diff = Math.Abs(dur - duration);
                if (!MetaAccept(name, art, title, artist, diff)) continue;
                if (diff < bs)
                {
                    bs = diff; bt = name; ba = art;
                    bal = song.TryGetProperty("collectionName", out var cn)
                        ? cn.GetString() ?? "" : "";
                    pic = song.TryGetProperty("artworkUrl100", out var aw)
                        ? aw.GetString() : null;
                    if (pic != null)
                        pic = pic.Replace("100x100bb", "1200x1200bb");
                }
            }
            if (bt != null)
            {
                log($"已匹配 (iTunes): {T2S.Convert(ba)}《{T2S.Convert(bt)}》专辑《{T2S.Convert(bal)}》");
                return (T2S.Convert(bt), T2S.Convert(ba), T2S.Convert(bal), pic);
            }
        }
        catch { }
        finally { try { File.Delete(tmp); } catch { } }
        return null;
    }

    static (string, string, string, string) MatchMetaNetEase(
        string title, string artist, double duration, Action<string> log)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "meta-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            string q = Uri.EscapeDataString(title + " " + artist);
            if (!Tools.CurlGet($"https://music.163.com/api/search/get?s={q}&type=1&offset=0&limit=10", tmp, null, 15))
                return (title, artist, "", null);
            using var doc = JsonDocument.Parse(File.ReadAllText(tmp));
            if (!doc.RootElement.TryGetProperty("result", out var r) ||
                !r.TryGetProperty("songs", out var songs)) return (title, artist, "", null);
            string bt = null, ba = null, bal = "", pic = null; double bs = double.MaxValue;
            foreach (var song in songs.EnumerateArray())
            {
                string name = song.GetProperty("name").GetString() ?? "";
                if (IsCoverVersion(name)) continue;
                string art = song.GetProperty("artists")[0].GetProperty("name").GetString() ?? "";
                double dur = song.TryGetProperty("duration", out var d) ? d.GetDouble() / 1000.0 : 0;
                double diff = Math.Abs(dur - duration);
                if (!MetaAccept(name, art, title, artist, diff)) continue;
                if (diff < bs)
                {
                    bs = diff; bt = name; ba = art;
                    var al = song.GetProperty("album");
                    bal = al.TryGetProperty("name", out var an) ? an.GetString() : "";
                    pic = al.TryGetProperty("picUrl", out var pu) ? pu.GetString() : null;
                    if (!string.IsNullOrEmpty(pic)) pic += "?param=1200y1200";
                }
            }
            if (bt != null)
            {
                log($"已匹配 (网易云): {T2S.Convert(ba)}《{T2S.Convert(bt)}》专辑《{T2S.Convert(bal)}》");
                return (T2S.Convert(bt), T2S.Convert(ba), T2S.Convert(bal), pic);
            }
        }
        catch { }
        finally { try { File.Delete(tmp); } catch { } }
        return (title, artist, "", null);
    }

    // ---------- 网易云联网搜歌词 (中文歌覆盖最全) ----------
    public static LyricData SearchNetEase(string title, string artist, double duration,
        Action<string> log)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "netease-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            log("联网搜索歌词 (网易云)…");
            string q = Uri.EscapeDataString(title + " " + artist);
            if (!Tools.CurlGet($"https://music.163.com/api/search/get?s={q}&type=1&offset=0&limit=10", tmp, log, 20))
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(tmp));
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("songs", out var songs))
            { log("网易云没搜到"); return null; }
            long bestId = 0; double bestScore = double.MaxValue; string hitName = "";
            foreach (var song in songs.EnumerateArray())
            {
                string name = song.GetProperty("name").GetString() ?? "";
                double dur = song.TryGetProperty("duration", out var d) ? d.GetDouble() / 1000.0 : 0;
                double score = Math.Abs(dur - duration) +
                    (name.Contains(title) || title.Contains(name) ? 0 : 1000);
                if (score < bestScore)
                { bestScore = score; bestId = song.GetProperty("id").GetInt64(); hitName = name; }
            }
            if (bestId == 0 || bestScore > 1000) { log("网易云没搜到匹配的歌"); return null; }
            if (!Tools.CurlGet($"https://music.163.com/api/song/lyric?id={bestId}&lv=1&kv=1&tv=-1", tmp, log, 20))
                return null;
            using var ldoc = JsonDocument.Parse(File.ReadAllText(tmp));
            string lrc = ldoc.RootElement.TryGetProperty("lrc", out var l) &&
                         l.TryGetProperty("lyric", out var ly) ? ly.GetString() : null;
            if (string.IsNullOrWhiteSpace(lrc)) { log("网易云这首没歌词"); return null; }
            if (TryParseLrc(lrc, out var lines, out var times) && lines.Count > 3)
            {
                log($"网易云命中同步歌词: 《{hitName}》{lines.Count} 行");
                return new LyricData { Lines = lines, Times = times, Source = "网易云同步歌词" };
            }
            return new LyricData { Lines = PlainLines(lrc), Source = "网易云歌词" };
        }
        catch (Exception ex) { log("网易云搜索异常: " + ex.Message); return null; }
        finally { try { File.Delete(tmp); } catch { } }
    }

    // ---------- 酷狗联网搜歌词 (KRC 逐字, 转逐行) ----------
    public static LyricData SearchKugou(string title, string artist, double duration,
        Action<string> log)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "kugou-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            log("联网搜索歌词 (酷狗)…");
            string q = Uri.EscapeDataString(title + " " + artist);
            if (!Tools.CurlGet($"http://mobilecdn.kugou.com/api/v3/search/song?format=json&keyword={q}&page=1&pagesize=10", tmp, log, 20))
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(tmp));
            string bestHash = null; double bestScore = double.MaxValue; string hitName = "";
            foreach (var song in doc.RootElement.GetProperty("data").GetProperty("info").EnumerateArray())
            {
                string name = song.GetProperty("songname").GetString() ?? "";
                double dur = song.TryGetProperty("duration", out var d) ? d.GetDouble() : 0;
                double score = Math.Abs(dur - duration) +
                    (name.Contains(title) || title.Contains(name) ? 0 : 1000);
                if (score < bestScore)
                { bestScore = score; bestHash = song.GetProperty("hash").GetString(); hitName = name; }
            }
            if (bestHash == null || bestScore > 1000) { log("酷狗没搜到匹配的歌"); return null; }
            string kw = Uri.EscapeDataString(title);
            if (!Tools.CurlGet($"http://krcs.kugou.com/search?ver=1&man=yes&client=mobi&keyword={kw}&duration={(int)(duration * 1000)}&hash={bestHash}", tmp, log, 20))
                return null;
            using var cdoc = JsonDocument.Parse(File.ReadAllText(tmp));
            var cand = cdoc.RootElement.GetProperty("candidates")[0];
            string id = cand.GetProperty("id").GetString();
            string key = cand.GetProperty("accesskey").GetString();
            if (!Tools.CurlGet($"http://lyrics.kugou.com/download?ver=1&client=pc&id={id}&accesskey={key}&fmt=krc&charset=utf8", tmp, log, 20))
                return null;
            using var kdoc = JsonDocument.Parse(File.ReadAllText(tmp));
            string content = kdoc.RootElement.GetProperty("content").GetString();
            string krc = DecodeKrc(Convert.FromBase64String(content));
            // KRC 行: [startMs,durMs]<off,dur,0>字... 转 LRC
            var lines = new List<string>(); var times = new List<double>();
            foreach (var raw in krc.Split('\n'))
            {
                var m = System.Text.RegularExpressions.Regex.Match(raw.Trim(),
                    @"^\[(\d+),\d+\](.*)$");
                if (!m.Success) continue;
                string text = System.Text.RegularExpressions.Regex.Replace(
                    m.Groups[2].Value, @"<\d+,\d+,\d+>", "").Trim();
                if (text.Length == 0) continue;
                lines.Add(T2S.Convert(text));
                times.Add(long.Parse(m.Groups[1].Value) / 1000.0);
            }
            if (lines.Count <= 3) { log("酷狗歌词为空"); return null; }
            log($"酷狗命中同步歌词: 《{hitName}》{lines.Count} 行");
            return new LyricData { Lines = lines, Times = times, Source = "酷狗同步歌词" };
        }
        catch (Exception ex) { log("酷狗搜索异常: " + ex.Message); return null; }
        finally { try { File.Delete(tmp); } catch { } }
    }

    static string DecodeKrc(byte[] data)
    {
        // KRC: 头 4 字节 "krc1", 其后每字节异或固定密钥, 再 zlib 解压
        byte[] key = { 0x40, 0x47, 0x61, 0x77, 0x5e, 0x32, 0x74, 0x47,
                       0x51, 0x36, 0x31, 0x2d, 0xce, 0xd2, 0x6e, 0x69 };
        var body = new byte[data.Length - 4];
        for (int i = 0; i < body.Length; i++)
            body[i] = (byte)(data[i + 4] ^ key[i % key.Length]);
        using var ms = new MemoryStream(body);
        using var zs = new System.IO.Compression.ZLibStream(ms,
            System.IO.Compression.CompressionMode.Decompress);
        using var sr = new StreamReader(zs, System.Text.Encoding.UTF8);
        return sr.ReadToEnd();
    }

    // ---------- LRCLIB 联网搜歌词 ----------
    public static LyricData SearchLrclib(string title, string artist, double duration,
        Action<string> log)
    {
        string q = "track_name=" + Uri.EscapeDataString(title) +
                   "&artist_name=" + Uri.EscapeDataString(artist);
        string tmp = Path.Combine(Path.GetTempPath(), "lrclib-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            log("联网搜索歌词 (LRCLIB)…");
            if (!Tools.CurlGet("https://lrclib.net/api/search?" + q, tmp, log, 30))
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(tmp));
            JsonElement best = default;
            double bestScore = double.MaxValue;
            bool found = false;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("instrumental", out var ins) && ins.GetBoolean()) continue;
                string synced = item.TryGetProperty("syncedLyrics", out var s) ? s.GetString() : null;
                string plain = item.TryGetProperty("plainLyrics", out var p) ? p.GetString() : null;
                if (string.IsNullOrWhiteSpace(synced) && string.IsNullOrWhiteSpace(plain)) continue;
                double dur = item.TryGetProperty("duration", out var d) ? d.GetDouble() : 0;
                double score = Math.Abs(dur - duration) + (string.IsNullOrWhiteSpace(synced) ? 1000 : 0);
                if (score < bestScore) { bestScore = score; best = item.Clone(); found = true; }
            }
            if (!found) { log("LRCLIB 没搜到歌词"); return null; }
            string syncedLyrics = best.TryGetProperty("syncedLyrics", out var sl) ? sl.GetString() : null;
            string plainLyrics = best.TryGetProperty("plainLyrics", out var pl) ? pl.GetString() : null;
            string hitTitle = best.TryGetProperty("trackName", out var tn) ? tn.GetString() : title;
            string hitArtist = best.TryGetProperty("artistName", out var an) ? an.GetString() : artist;
            if (!string.IsNullOrWhiteSpace(syncedLyrics) &&
                TryParseLrc(syncedLyrics, out var lines, out var times))
            {
                log($"LRCLIB 命中同步歌词: {hitArtist}《{hitTitle}》{lines.Count} 行");
                return new LyricData { Lines = lines, Times = times, Source = "LRCLIB 同步歌词" };
            }
            if (!string.IsNullOrWhiteSpace(plainLyrics))
            {
                log($"LRCLIB 命中纯文本歌词: {hitArtist}《{hitTitle}》，需要对齐");
                return new LyricData
                {
                    Lines = PlainLines(plainLyrics),
                    Source = "LRCLIB 纯文本歌词",
                };
            }
            return null;
        }
        catch (Exception ex)
        {
            log("LRCLIB 搜索异常: " + ex.Message);
            return null;
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    // ---------- Whisper 对齐 ----------
    // small 是必需的; base 只是双模型平均的辅助, 下不下来就退回单 small,
    // 不能因为 base 下载失败把整首对齐降级成均匀分布
    public static bool EnsureWhisperModel(Action<string> log, Action<double> progress) =>
        EnsureModel(Tools.WhisperModel, Tools.WhisperModelUrl, "small (约 466MB)", 400_000_000, log, progress);

    public static bool EnsureWhisperBaseModel(Action<string> log, Action<double> progress) =>
        EnsureModel(Tools.WhisperModelBase, Tools.WhisperModelBaseUrl, "base (约 142MB)", 120_000_000, log, progress);
    // tiny 是第三个投票模型, 下载失败不挡对齐 (退回双模型)
    public static bool EnsureTinyModel(Action<string> log, Action<double> progress)
    {
        // ggml-tiny.bin.bak 存在 = 用户手动停用第三个模型, 不重新下载, 退回双模型
        if (File.Exists(Tools.WhisperModelTiny + ".bak") &&
            !File.Exists(Tools.WhisperModelTiny))
        {
            log("tiny 模型已停用，双模型对齐");
            return false;
        }
        return EnsureModel(Tools.WhisperModelTiny, Tools.WhisperModelTinyUrl, "tiny (约 75MB)", 60_000_000, log, progress);
    }

    static bool EnsureModel(string path, string url, string name, long minSize,
        Action<string> log, Action<double> progress)
    {
        if (File.Exists(path) && new FileInfo(path).Length > minSize) return true;
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        log($"首次使用需要下载 Whisper {name} 模型，下载中…");
        string part = path + ".part";
        // 国内直连 HuggingFace 经常卡死: 先走 hf-mirror 镜像, 失败再直连;
        // --speed-limit/--speed-time: 30 秒低于 10KB/s 就断开换源, 不无限卡
        foreach (string src in new[]
        {
            url.Replace("huggingface.co", "hf-mirror.com"), url,
        })
        {
            try { File.Delete(part); } catch { }
            var psi = new System.Diagnostics.ProcessStartInfo(Tools.Curl,
                $"--cacert {Tools.Quote(Tools.CurlCa)} -L -# --connect-timeout 15 " +
                $"--speed-limit 10240 --speed-time 30 -o {Tools.Quote(part)} {Tools.Quote(src)}")
            {
                UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            var rx = new Regex(@"(\d+(?:\.\d+)?)%");
            string buf = "";
            var reader = p.StandardError;
            var ch = new char[256];
            int n;
            while ((n = reader.Read(ch, 0, ch.Length)) > 0)
            {
                buf += new string(ch, 0, n);
                var matches = rx.Matches(buf);
                if (matches.Count > 0)
                    progress?.Invoke(double.Parse(matches[^1].Groups[1].Value,
                        CultureInfo.InvariantCulture) / 100.0);
                if (buf.Length > 4096) buf = buf[^1024..];
            }
            p.WaitForExit();
            if (p.ExitCode == 0 && File.Exists(part) &&
                new FileInfo(part).Length > minSize)
            {
                File.Move(part, path, true);
                log("模型下载完成");
                return true;
            }
            log("这个下载源不行，换一个试试…");
        }
        log("模型下载失败");
        return false;
    }

    /// <summary>whisper.cpp 转写, 返回逐字 (字, 起始, 结束)。</summary>
    public static List<(char, double, double)> WhisperChars(string audioPath,
        Action<string> log, Action<double> progress, string modelName = "small")
    {
        if (modelName == "small" && Tools.FwReady)
            return FwChars(audioPath, log, progress);
        string tmpDir = Path.Combine(Path.GetTempPath(), "songapp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string wav = Path.Combine(tmpDir, "audio16k.wav");
            var (rc, _, err) = Tools.Run(Tools.Ffmpeg,
                $"-y -v error -i {Tools.Quote(audioPath)} -vn -ac 1 -ar 16000 {Tools.Quote(wav)}");
            if (rc != 0) throw new Exception("转 16k wav 失败: " + err);
            string outBase = Path.Combine(tmpDir, "whisper");
            int threads = Math.Clamp(Environment.ProcessorCount, 2, 16);
            log($"Whisper 对齐中 ({modelName} 模型, {threads} 线程)…");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            // whisper.cpp 在含中文的绝对路径下加载模型会崩 (0xC0000409),
            // 必须以 whisper 目录为工作目录、用相对路径启动
            // 不用 -dtw: 云端实测 DTW 字时间比 offsets 还晚约 1s
            (rc, _, err) = Tools.Run(Tools.WhisperCli,
                $"-m models\\ggml-{modelName}.bin -f {Tools.Quote(wav)} -l zh " +
                $"-t {threads} " + (modelName == "small" ? "" : "-mc 0 ") + $"-ojf -of {Tools.Quote(outBase)} -np -pp",
                line =>
                {
                    var m = Regex.Match(line, @"progress\s*=\s*(\d+)%");
                    if (m.Success) progress?.Invoke(int.Parse(m.Groups[1].Value) / 100.0);
                },
                workingDir: Tools.WhisperDir);
            if (rc != 0) throw new Exception("whisper-cli 失败: " + err);
            log($"Whisper 转写完成, 用时 {sw.Elapsed.TotalSeconds:F0}s");
            using var doc = JsonDocument.Parse(File.ReadAllText(outBase + ".json"));
            var chars = new List<(char, double, double)>();
            foreach (var seg in doc.RootElement.GetProperty("transcription").EnumerateArray())
            {
                if (!seg.TryGetProperty("tokens", out var tokens)) continue;
                foreach (var tok in tokens.EnumerateArray())
                {
                    string text = tok.GetProperty("text").GetString() ?? "";
                    if (text.StartsWith("[_")) continue;
                    var off = tok.GetProperty("offsets");
                    double from = off.GetProperty("from").GetDouble() / 1000.0;
                    double to = off.GetProperty("to").GetDouble() / 1000.0;
                    string clean = CleanChars(T2S.Convert(text.Trim()));
                    if (clean.Length == 0) continue;
                    double step = (to - from) / clean.Length;
                    for (int i = 0; i < clean.Length; i++)
                        chars.Add((clean[i], from + i * step, from + (i + 1) * step));
                }
            }
            return chars;
        }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }
    }

    /// <summary>faster-whisper 转写 (与脚本版同引擎), 返回逐字 (字, 起始, 结束)。
    /// 引擎在 tools/fw: python/python.exe + align.py + model-small/。
    /// align.py 参数: wav 模型目录 输出json; 输出 [[词, 起始秒, 结束秒], ...]。</summary>
    public static List<(char, double, double)> FwChars(string audioPath,
        Action<string> log, Action<double> progress)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "songapp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string wav = Path.Combine(tmpDir, "audio16k.wav");
            var (rc, _, err) = Tools.Run(Tools.Ffmpeg,
                $"-y -v error -i {Tools.Quote(audioPath)} -vn -ac 1 -ar 16000 {Tools.Quote(wav)}");
            if (rc != 0) throw new Exception("转 16k wav 失败: " + err);
            string outJson = Path.Combine(tmpDir, "fw-words.json");
            string alignPy = Path.Combine(Tools.FwDir, "align.py");
            log("Whisper 对齐中 (faster-whisper small, 与脚本版同引擎)…");
            progress?.Invoke(0.1);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            (rc, _, err) = Tools.Run(Tools.FwPython,
                $"{Tools.Quote(alignPy)} {Tools.Quote(wav)} " +
                $"{Tools.Quote(Tools.FwModel)} {Tools.Quote(outJson)}",
                workingDir: Tools.FwDir);
            if (rc != 0 || !File.Exists(outJson))
                throw new Exception("faster-whisper 失败: " + err.Trim());
            log($"Whisper 转写完成, 用时 {sw.Elapsed.TotalSeconds:F0}s");
            progress?.Invoke(1.0);
            using var doc = JsonDocument.Parse(File.ReadAllText(outJson));
            var chars = new List<(char, double, double)>();
            foreach (var w in doc.RootElement.EnumerateArray())
            {
                string text = w[0].GetString() ?? "";
                double from = w[1].GetDouble(), to = w[2].GetDouble();
                string clean = CleanChars(T2S.Convert(text.Trim()));
                if (clean.Length == 0) continue;
                double step = (to - from) / clean.Length;
                for (int i = 0; i < clean.Length; i++)
                    chars.Add((clean[i], from + i * step, from + (i + 1) * step));
            }
            if (chars.Count == 0) throw new Exception("faster-whisper 没识别到歌词");
            return chars;
        }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }
    }

    /// <summary>字符级 LCS 对齐歌词行到 whisper 字时间。返回 (行时间, 匹配率, 每行字时间)。</summary>
    public static (List<double>, List<double>, List<double[]>) AlignLines(
        List<string> lines, List<(char, double, double)> wchars)
    {
        var lyricChars = new List<char>();
        var owner = new List<int>();
        for (int li = 0; li < lines.Count; li++)
            foreach (char c in CleanChars(lines[li])) { lyricChars.Add(c); owner.Add(li); }
        int n = lyricChars.Count, m = wchars.Count;
        // LCS DP (short 足够: 行字数远小于 32767)
        var dp = new short[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
            for (int j = m - 1; j >= 0; j--)
                dp[i, j] = lyricChars[i] == wchars[j].Item1
                    ? (short)(dp[i + 1, j + 1] + 1)
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
        var charTime = new double?[n];
        int a = 0, b = 0;
        while (a < n && b < m)
        {
            if (lyricChars[a] == wchars[b].Item1 && dp[a, b] == dp[a + 1, b + 1] + 1)
            {
                charTime[a] = wchars[b].Item2;
                a++; b++;
            }
            else if (dp[a + 1, b] >= dp[a, b + 1]) a++;
            else b++;
        }
        var times = new List<double>();
        var ratios = new List<double>();
        var perLine = new List<double[]>();
        for (int li = 0; li < lines.Count; li++)
        {
            var idx = Enumerable.Range(0, n).Where(i => owner[i] == li).ToList();
            var got = idx.Where(i => charTime[i] != null).ToList();
            ratios.Add(idx.Count == 0 ? 0 : (double)got.Count / idx.Count);
            times.Add(got.Count > 0 ? charTime[got[0]].Value : double.NaN);
            perLine.Add(idx.Select(i => charTime[i] ?? double.NaN).ToArray());
        }
        // 缺失行插值
        var known = Enumerable.Range(0, times.Count).Where(i => !double.IsNaN(times[i])).ToList();
        for (int i = 0; i < times.Count; i++)
        {
            if (!double.IsNaN(times[i])) continue;
            int? prev = known.Where(k => k < i).Select(k => (int?)k).LastOrDefault();
            int? next = known.Where(k => k > i).Select(k => (int?)k).FirstOrDefault();
            if (prev != null && next != null)
                times[i] = times[prev.Value] +
                           (times[next.Value] - times[prev.Value]) * (i - prev.Value) / (next.Value - prev.Value);
            else if (prev != null) times[i] = times[prev.Value] + 4.0 * (i - prev.Value);
            else if (next != null) times[i] = Math.Max(0, times[next.Value] - 4.0 * (next.Value - i));
            else times[i] = 4.0 * i;
        }
        for (int i = 1; i < times.Count; i++)
            times[i] = Math.Max(times[i], times[i - 1] + 0.5);
        return (times, ratios, perLine);
    }

    /// <summary>补齐字级时间并算每行唱完时间 (与脚本版 fill_char_times 一致)。</summary>
    public static (List<double[]>, List<double>) FillCharTimes(
        List<string> lines, List<double> times, List<double[]> charTimes, double duration)
    {
        var outCt = new List<double[]>();
        var ends = new List<double>();
        for (int i = 0; i < lines.Count; i++)
        {
            string chars = CleanChars(lines[i]);
            double next = i + 1 < lines.Count ? times[i + 1] : duration;
            double gap = next - times[i];
            double estDur = Math.Min(gap, Math.Max(2.5, 0.55 * chars.Length + 1.2));
            double[] ct = (charTimes != null && charTimes[i] != null &&
                           charTimes[i].Length == chars.Length)
                ? (double[])charTimes[i].Clone()
                : Enumerable.Repeat(double.NaN, chars.Length).ToArray();
            var known = Enumerable.Range(0, ct.Length)
                .Where(j => !double.IsNaN(ct[j])).Select(j => (j, ct[j])).ToList();
            double end;
            if (known.Count > 0 && ct.Length > 0)
            {
                for (int j = 0; j < ct.Length; j++)
                {
                    if (!double.IsNaN(ct[j])) continue;
                    var prev = known.Where(k => k.j < j).Select(k => ((int, double)?)k).LastOrDefault();
                    var nxt = known.Where(k => k.j > j).Select(k => ((int, double)?)k).FirstOrDefault();
                    if (prev != null && nxt != null)
                        ct[j] = prev.Value.Item2 + (nxt.Value.Item2 - prev.Value.Item2) *
                                (j - prev.Value.Item1) / (nxt.Value.Item1 - prev.Value.Item1);
                    else if (prev != null) ct[j] = prev.Value.Item2 + 0.35 * (j - prev.Value.Item1);
                    else if (nxt != null) ct[j] = nxt.Value.Item2 - 0.35 * (nxt.Value.Item1 - j);
                }
                // 首字不早于行首: 字级时间整体后移对齐，字级数据不跑在曲前面
                if (ct[0] < times[i] - 0.05 || ct[0] - times[i] > 1.0)
                {
                    double shift = times[i] - ct[0];
                    for (int j = 0; j < ct.Length; j++) ct[j] += shift;
                }
                double lastDur = 0.4;
                var diffs = Enumerable.Range(0, ct.Length - 1)
                    .Select(j => ct[j + 1] - ct[j]).Where(d => d > 0).OrderBy(d => d).ToList();
                if (diffs.Count > 0) lastDur = diffs[diffs.Count / 2];
                end = ct[^1] + lastDur;
            }
            else
            {
                double step = estDur / Math.Max(1, chars.Length);
                for (int j = 0; j < ct.Length; j++) ct[j] = times[i] + j * step;
                end = times[i] + estDur;
            }
            end = Math.Min(Math.Max(end, times[i] + 1.0), i + 1 < lines.Count ? next : duration);
            outCt.Add(ct);
            ends.Add(end);
        }
        return (outCt, ends);
    }

    /// <summary>无对齐手段时的降级: 按行均匀分布 (明确不准)。</summary>
    public static List<double> UniformTimes(int count, double duration)
    {
        double start = Math.Min(15, duration * 0.08);
        double span = Math.Max(10, duration * 0.82 - start);
        return Enumerable.Range(0, count)
            .Select(i => start + span * i / Math.Max(1, count)).ToList();
    }
}
