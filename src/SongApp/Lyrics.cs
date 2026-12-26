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

    /// <summary>清洗歌名: 去重名下载后缀「（1）/(1)/[2]」、副本、-同步歌词等,
    /// 歌名不许带这类玩意进界面/文件名/搜索词。</summary>
    public static string CleanTitle(string s)
    {
        s = (s ?? "").Trim().Replace("-同步歌词", "").Trim();
        for (int i = 0; i < 3; i++)
        {
            string t = Regex.Replace(s,
                @"[\s_\-]*(?:[（(\[【]\s*\d+\s*[）)\]】]|副本|copy|Copy)$", "").Trim();
            if (t == s) break;
            s = t;
        }
        return s;
    }

    // 歌词制作信息行 (编曲/吉他/作词…/♪/《歌名》) 不是歌词, 混进来会
    // 拉偏对齐与偏移计算, 解析时直接滤掉
    static bool IsCreditLine(string line)
    {
        string t = Regex.Replace(line ?? "", @"\s", "");
        if (t.Length == 0 || t == "♪" || t == "♫") return true;
        if (Regex.IsMatch(t, @"^《.+》$")) return true;
        return Regex.IsMatch(t,
            @"^(作词|作曲|编曲|制作|制作人|混音|母带|录音|吉他|贝斯|鼓|键盘|和声|演唱|原唱|翻唱|词|曲|MIDI|OP|SP)[:：]");
    }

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
            if (line.Length == 0 || IsCreditLine(line)) continue;
            times.Add(int.Parse(m.Groups[1].Value) * 60 +
                      double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
            lines.Add(T2S.Convert(line));
        }
        return lines.Count >= 3;
    }

    public static List<string> PlainLines(string text) =>
        text.Split('\n').Select(l => T2S.Convert(l.Trim()))
            .Where(l => l.Length > 0 && !IsCreditLine(l)).ToList();

    // 歌手/歌名规范化: 拼音/英文名/艺名 -> 中文名 (与 MatchMeta 同源)
    public static (string title, string artist) Canonicalize(
        string title, string artist, double duration, Action<string> log)
    {
        var (t, a, _, _) = MatchMeta(title, artist, duration, log);
        return (t, a);
    }

    static string NormName(string s) =>
        CleanChars(T2S.Convert(s ?? "")).ToLowerInvariant();

    // 候选是否可信: 时长差 <=5s 且歌名对上; 已知歌手时歌手也必须对上,
    // 同名翻唱版时长再接近也不许顶替原唱 (曾把李志顶成翻唱者,
    // 歌词/时间全串版)。歌手是拼音/英文名时靠歌名+时长<=2s 规范化。
    static bool MetaAccept(string candTitle, string candArtist,
        string title, string artist, double durDiff)
    {
        if (durDiff > 5) return false;
        string ct = NormName(candTitle), t = NormName(title);
        string ca = NormName(candArtist), a = NormName(artist);
        bool titleOk = ct.Length > 0 && t.Length > 0 &&
            (ct.Contains(t) || t.Contains(ct));
        if (!titleOk) return false;
        bool artistKnown = a.Length > 0 && artist != "未知歌手";
        if (!artistKnown) return true;
        bool artistOk = ca.Length > 0 &&
            (ca.Contains(a) || a.Contains(ca));
        if (artistOk) return true;
        bool latinArtist = artist.All(c => c < 128);
        return latinArtist && durDiff <= 2;
    }

    // 已知歌手时, 歌手对不上的候选重罚 (歌词搜索排序用)
    static double ArtistPenalty(string candArtist, string artist)
    {
        string ca = NormName(candArtist), a = NormName(artist);
        if (a.Length == 0 || artist == "未知歌手") return 0;
        if (ca.Length > 0 && (ca.Contains(a) || a.Contains(ca))) return 0;
        if (artist.All(c => c < 128)) return 50;
        return 500;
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
        title = CleanTitle(title);
        var it = MatchMetaItunes(title, artist, duration, log);
        if (it != null && !string.IsNullOrEmpty(it.Value.Item4)) return it.Value;
        // LRCLIB 有下架歌手的原版条目 (歌手/专辑), iTunes 专辑封面补图,
        // 网易云最后兜底; 歌手/专辑/封面三样尽量凑齐, 不许空着交差
        var lr = MatchMetaLrclib(title, artist, duration, log);
        var gd = (lr == null || string.IsNullOrWhiteSpace(lr.Value.Item3))
            ? MatchMetaGd(title, artist, duration, log) : null;
        var ne = MatchMetaNetEase(title, artist, duration, log);
        string bt = title, ba = artist, bal = "", pic = null;
        foreach (var cand in new[] { it, lr, gd, ne })
        {
            if (cand == null) continue;
            var c = cand.Value;
            if (ba == "未知歌手" || string.IsNullOrWhiteSpace(ba))
                if (!string.IsNullOrWhiteSpace(c.Item2) && c.Item2 != "未知歌手") ba = c.Item2;
            if (string.IsNullOrWhiteSpace(bal)) bal = c.Item3 ?? "";
            if (string.IsNullOrEmpty(pic)) pic = c.Item4;
            if (!string.IsNullOrWhiteSpace(c.Item1)) bt = CleanTitle(c.Item1);
        }
        if (string.IsNullOrEmpty(pic))
            pic = MatchItunesAlbumCover(bt, ba, bal, log);
        return (bt, ba, bal, pic);
    }

    // LRCLIB 元数据: 歌手/专辑 (无封面)。同名多版本按歌手罚分+时长差选。
    static (string, string, string, string)? MatchMetaLrclib(
        string title, string artist, double duration, Action<string> log)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "meta-lr-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            string q = "track_name=" + Uri.EscapeDataString(title) +
                (artist != "未知歌手" && !string.IsNullOrWhiteSpace(artist)
                    ? "&artist_name=" + Uri.EscapeDataString(artist) : "");
            if (!Tools.CurlGet("https://lrclib.net/api/search?" + q, tmp, null, 20))
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(tmp));
            string ba = null, bal = ""; double bs = double.MaxValue;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                string name = item.TryGetProperty("trackName", out var tn) ? tn.GetString() ?? "" : "";
                string art = item.TryGetProperty("artistName", out var an) ? an.GetString() ?? "" : "";
                double dur = item.TryGetProperty("duration", out var d) ? d.GetDouble() : 0;
                double diff = Math.Abs(dur - duration);
                if (!MetaAccept(name, art, title, artist, diff)) continue;
                string alb = item.TryGetProperty("albumName", out var al) ? al.GetString() ?? "" : "";
                // 专辑同名优先, 精选/现场版专辑靠后
                double score = diff + ArtistPenalty(art, artist) +
                    (NormName(alb) == NormName(title) ? 0 : 2) +
                    (alb.Contains("Selection") || alb.Contains("现场") ||
                     alb.Contains("Live") ? 3 : 0);
                if (score < bs) { bs = score; ba = art; bal = alb; }
            }
            if (ba != null)
            {
                log($"已匹配 (LRCLIB): {T2S.Convert(ba)}《{title}》专辑《{T2S.Convert(bal)}》");
                return (title, T2S.Convert(ba), T2S.Convert(bal), null);
            }
        }
        catch { }
        finally { try { File.Delete(tmp); } catch { } }
        return null;
    }

    // iTunes 专辑封面: 歌名本身搜不到单曲时 (如李志《这个世界会好吗》
    // 专辑在架但同名曲不在搜索结果), 按歌手+专辑名/歌名找专辑图
    static string MatchItunesAlbumCover(string title, string artist, string album,
        Action<string> log)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "meta-alb-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            foreach (string term in new[] { artist + " " + album, artist + " " + title })
            {
                if (string.IsNullOrWhiteSpace(term) || term.Contains("未知歌手")) continue;
                string q = Uri.EscapeDataString(term.Trim());
                if (!Tools.CurlGet(
                    $"https://itunes.apple.com/search?term={q}&entity=song&limit=25&country=TW",
                    tmp, null, 15)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(tmp));
                if (!doc.RootElement.TryGetProperty("results", out var results)) continue;
                foreach (var alb in results.EnumerateArray())
                {
                    string art = alb.TryGetProperty("artistName", out var an) ? an.GetString() ?? "" : "";
                    string col = alb.TryGetProperty("collectionName", out var cn) ? cn.GetString() ?? "" : "";
                    string ca = NormName(art), a = NormName(artist);
                    if (a.Length == 0 || !(ca.Contains(a) || a.Contains(ca))) continue;
                    string cc = NormName(col);
                    bool colOk = cc.Contains(NormName(title)) || NormName(title).Contains(cc) ||
                        (!string.IsNullOrWhiteSpace(album) &&
                         (cc.Contains(NormName(album)) || NormName(album).Contains(cc)));
                    if (!colOk) continue;
                    string pic = alb.TryGetProperty("artworkUrl100", out var aw) ? aw.GetString() : null;
                    if (pic != null)
                    {
                        log($"已匹配专辑封面 (iTunes): {T2S.Convert(art)}《{T2S.Convert(col)}》");
                        return pic.Replace("100x100bb", "1200x1200bb");
                    }
                }
            }
        }
        catch { }
        finally { try { File.Delete(tmp); } catch { } }
        return null;
    }

    /// <summary>兜底封面: 深色底+歌名歌手大字, 封面永远不许空/纯色无字。</summary>
    public static void MakeFallbackCover(string cover, string title, string artist,
        Action<string> log)
    {
        string Esc(string t) => (t ?? "").Replace("\\", "").Replace("'", "")
            .Replace(":", " ").Replace("%", "");
        string font = File.Exists(Tools.FontBold) ? Tools.FontBold : "";
        string draw = font.Length > 0
            ? $",drawtext=fontfile='{font.Replace("\\", "/").Replace(":", "\\:")}':" +
              $"text='{Esc(title)}':fontsize=110:fontcolor=white:" +
              "x=(w-text_w)/2:y=(h-text_h)/2-90," +
              $"drawtext=fontfile='{font.Replace("\\", "/").Replace(":", "\\:")}':" +
              $"text='{Esc(artist)}':fontsize=64:fontcolor=0xcccccc:" +
              "x=(w-text_w)/2:y=(h-text_h)/2+60"
            : "";
        Tools.Run(Tools.Ffmpeg,
            $"-y -v error -f lavfi -i color=c=0x23232e:s=1200x1200 " +
            $"-vf \"format=yuv420p{draw}\" -frames:v 1 {Tools.Quote(cover)}");
        log("警告: 没匹配到封面, 已生成带歌名歌手的兜底封面");
    }

    static (string, string, string, string)? MatchMetaItunes(
        string title, string artist, double duration, Action<string> log)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "meta-it-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            string q = Uri.EscapeDataString(title + (artist == "未知歌手" ? "" : " " + artist));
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
            string q = Uri.EscapeDataString(title + (artist == "未知歌手" ? "" : " " + artist));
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
    // 每源返回多首候选 (不同歌手), 由调用方逐份与音频核对选版:
    // 只取时长最接近的一首会被同名翻唱版顶替原唱。
    public static List<LyricData> SearchNetEaseCandidates(string title, string artist,
        double duration, Action<string> log)
    {
        var results = new List<LyricData>();
        string tmp = Path.Combine(Path.GetTempPath(), "netease-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            log("联网搜索歌词 (网易云)…");
            string q = Uri.EscapeDataString(title + (artist == "未知歌手" ? "" : " " + artist));
            if (!Tools.CurlGet($"https://music.163.com/api/search/get?s={q}&type=1&offset=0&limit=20", tmp, log, 20))
                return results;
            using var doc = JsonDocument.Parse(File.ReadAllText(tmp));
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("songs", out var songs))
            { log("网易云没搜到"); return results; }
            var ranked = new List<(double score, long id, string name, string art)>();
            foreach (var song in songs.EnumerateArray())
            {
                string name = song.GetProperty("name").GetString() ?? "";
                string art = song.TryGetProperty("artists", out var ars) &&
                    ars.GetArrayLength() > 0
                    ? ars[0].GetProperty("name").GetString() ?? "" : "";
                double dur = song.TryGetProperty("duration", out var d) ? d.GetDouble() / 1000.0 : 0;
                double score = Math.Abs(dur - duration) + ArtistPenalty(art, artist) +
                    (name.Contains(title) || title.Contains(name) ? 0 : 1000);
                if (score < 1000)
                    ranked.Add((score, song.GetProperty("id").GetInt64(), name, art));
            }
            var seen = new HashSet<string>();
            foreach (var c in ranked.OrderBy(r => r.score))
            {
                if (results.Count >= 5) break;
                if (!seen.Add(c.art + "|" + c.name)) continue;
                if (!Tools.CurlGet($"https://music.163.com/api/song/lyric?id={c.id}&lv=1&kv=1&tv=-1", tmp, log, 20))
                    continue;
                using var ldoc = JsonDocument.Parse(File.ReadAllText(tmp));
                string lrc = ldoc.RootElement.TryGetProperty("lrc", out var l) &&
                             l.TryGetProperty("lyric", out var ly) ? ly.GetString() : null;
                if (string.IsNullOrWhiteSpace(lrc)) continue;
                string src = $"网易云同步歌词 ({c.art}《{c.name}》)";
                if (TryParseLrc(lrc, out var lines, out var times) && lines.Count > 3)
                    results.Add(new LyricData { Lines = lines, Times = times, Source = src });
                else
                    results.Add(new LyricData { Lines = PlainLines(lrc), Source = src });
            }
            log($"网易云候选歌词 {results.Count} 份");
            return results;
        }
        catch (Exception ex) { log("网易云搜索异常: " + ex.Message); return results; }
        finally { try { File.Delete(tmp); } catch { } }
    }

    // ---------- 酷狗联网搜歌词 (KRC 逐字, 转逐行) ----------
    public static List<LyricData> SearchKugouCandidates(string title, string artist,
        double duration, Action<string> log)
    {
        var results = new List<LyricData>();
        string tmp = Path.Combine(Path.GetTempPath(), "kugou-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            log("联网搜索歌词 (酷狗)…");
            string q = Uri.EscapeDataString(title + (artist == "未知歌手" ? "" : " " + artist));
            if (!Tools.CurlGet($"http://mobilecdn.kugou.com/api/v3/search/song?format=json&keyword={q}&page=1&pagesize=20", tmp, log, 20))
                return results;
            using var doc = JsonDocument.Parse(File.ReadAllText(tmp));
            var ranked = new List<(double score, string hash, string name, string art)>();
            foreach (var song in doc.RootElement.GetProperty("data").GetProperty("info").EnumerateArray())
            {
                string name = song.GetProperty("songname").GetString() ?? "";
                string art = song.TryGetProperty("singername", out var sn)
                    ? sn.GetString() ?? "" : "";
                double dur = song.TryGetProperty("duration", out var d) ? d.GetDouble() : 0;
                double score = Math.Abs(dur - duration) + ArtistPenalty(art, artist) +
                    (name.Contains(title) || title.Contains(name) ? 0 : 1000);
                if (score < 1000)
                    ranked.Add((score, song.GetProperty("hash").GetString(), name, art));
            }
            var seen = new HashSet<string>();
            foreach (var c in ranked.OrderBy(r => r.score))
            {
                if (results.Count >= 5) break;
                if (!seen.Add(c.art + "|" + c.name)) continue;
                string kw = Uri.EscapeDataString(title);
                if (!Tools.CurlGet($"http://krcs.kugou.com/search?ver=1&man=yes&client=mobi&keyword={kw}&duration={(int)(duration * 1000)}&hash={c.hash}", tmp, log, 20))
                    continue;
                using var cdoc = JsonDocument.Parse(File.ReadAllText(tmp));
                var cands = cdoc.RootElement.GetProperty("candidates");
                if (cands.GetArrayLength() == 0) continue;
                var cand = cands[0];
                string id = cand.GetProperty("id").GetString();
                string key = cand.GetProperty("accesskey").GetString();
                if (!Tools.CurlGet($"http://lyrics.kugou.com/download?ver=1&client=pc&id={id}&accesskey={key}&fmt=krc&charset=utf8", tmp, log, 20))
                    continue;
                using var kdoc = JsonDocument.Parse(File.ReadAllText(tmp));
                string content = kdoc.RootElement.GetProperty("content").GetString();
                string krc = DecodeKrc(Convert.FromBase64String(content));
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
                if (lines.Count <= 3) continue;
                results.Add(new LyricData
                {
                    Lines = lines, Times = times,
                    Source = $"酷狗同步歌词 ({c.art}《{c.name}》)",
                });
            }
            log($"酷狗候选歌词 {results.Count} 份");
            return results;
        }
        catch (Exception ex) { log("酷狗搜索异常: " + ex.Message); return results; }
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
        using var ms = new MemoryStream(body, 2, body.Length - 2);
        using var zs = new System.IO.Compression.DeflateStream(ms,
            System.IO.Compression.CompressionMode.Decompress);
        using var sr = new StreamReader(zs, System.Text.Encoding.UTF8);
        return sr.ReadToEnd();
    }

    // ---------- LRCLIB 联网搜歌词 ----------
    // 多候选逐份核对 (同名多版本/现场版), 不只取时长最接近的一份
    public static List<LyricData> SearchLrclibCandidates(string title, string artist,
        double duration, Action<string> log)
    {
        var results = new List<LyricData>();
        string q = "track_name=" + Uri.EscapeDataString(title) +
            (artist != "未知歌手" && !string.IsNullOrWhiteSpace(artist)
                ? "&artist_name=" + Uri.EscapeDataString(artist) : "");
        string tmp = Path.Combine(Path.GetTempPath(), "lrclib-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            log("联网搜索歌词 (LRCLIB)…");
            if (!Tools.CurlGet("https://lrclib.net/api/search?" + q, tmp, log, 30))
                return results;
            using var doc = JsonDocument.Parse(File.ReadAllText(tmp));
            var ranked = new List<(double score, JsonElement item)>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("instrumental", out var ins) && ins.GetBoolean()) continue;
                string synced = item.TryGetProperty("syncedLyrics", out var sy) ? sy.GetString() : null;
                string plain = item.TryGetProperty("plainLyrics", out var pl) ? pl.GetString() : null;
                if (string.IsNullOrWhiteSpace(synced) && string.IsNullOrWhiteSpace(plain)) continue;
                string art = item.TryGetProperty("artistName", out var an) ? an.GetString() ?? "" : "";
                double dur = item.TryGetProperty("duration", out var d) ? d.GetDouble() : 0;
                double score = Math.Abs(dur - duration) + ArtistPenalty(art, artist) +
                    (string.IsNullOrWhiteSpace(synced) ? 100 : 0);
                ranked.Add((score, item.Clone()));
            }
            var seen = new HashSet<string>();
            foreach (var (_, item) in ranked.OrderBy(r => r.score))
            {
                if (results.Count >= 5) break;
                string art = item.TryGetProperty("artistName", out var an) ? an.GetString() ?? "" : "";
                string alb = item.TryGetProperty("albumName", out var al) ? al.GetString() ?? "" : "";
                if (!seen.Add(art + "|" + alb)) continue;
                string synced = item.TryGetProperty("syncedLyrics", out var sy) ? sy.GetString() : null;
                string plain = item.TryGetProperty("plainLyrics", out var pl) ? pl.GetString() : null;
                string src = $"LRCLIB 同步歌词 ({art}《{title}》专辑《{alb}》)";
                if (!string.IsNullOrWhiteSpace(synced) &&
                    TryParseLrc(synced, out var lines, out var times) && lines.Count > 3)
                    results.Add(new LyricData { Lines = lines, Times = times, Source = src });
                else if (!string.IsNullOrWhiteSpace(plain) &&
                         TryParseLrc(plain, out var pl2, out var pt2) && pl2.Count > 3)
                    results.Add(new LyricData { Lines = pl2, Times = pt2, Source = src });
                else if (!string.IsNullOrWhiteSpace(plain))
                    results.Add(new LyricData { Lines = PlainLines(plain), Source = src });
            }
            log($"LRCLIB 候选歌词 {results.Count} 份");
            return results;
        }
        catch (Exception ex) { log("LRCLIB 搜索异常: " + ex.Message); return results; }
        finally { try { File.Delete(tmp); } catch { } }
    }


    // ---------- GD音乐台聚合 API (多源: 国内+joox等海外) ----------
    // 第三方接口可能限流/失效/地区限制: 短超时逐源试, 失败静默回落
    // 其他源, 不单点依赖。云端实测多为 503/400, 主人电脑网络可能可用。
    static readonly string[] GdSources = { "netease", "tencent", "joox", "kuwo" };

    static List<(string id, string name, string art, string album, string picId, string lyricId, string source)>
        GdSearch(string title, string artist, Action<string> log)
    {
        var hits = new List<(string, string, string, string, string, string, string)>();
        string tmp = Path.Combine(Path.GetTempPath(), "gd-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            string name = title + (artist == "未知歌手" ? "" : " " + artist);
            foreach (string src in GdSources)
            {
                string url = "https://music-api.gdstudio.xyz/api.php?types=search&source=" +
                    src + "&name=" + Uri.EscapeDataString(name) + "&count=10&pages=1";
                if (!Tools.CurlGet(url, tmp, null, 8)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(tmp));
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
                    foreach (var song in doc.RootElement.EnumerateArray())
                    {
                        string nm = song.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                        string art = "";
                        if (song.TryGetProperty("artist", out var ars))
                            art = ars.ValueKind == JsonValueKind.Array && ars.GetArrayLength() > 0
                                ? ars[0].GetString() ?? "" : ars.GetString() ?? "";
                        string alb = song.TryGetProperty("album", out var al) ? al.GetString() ?? "" : "";
                        string id = song.TryGetProperty("id", out var i2) ? i2.ToString() : "";
                        string picId = song.TryGetProperty("pic_id", out var pi) ? pi.ToString() : "";
                        string lyricId = song.TryGetProperty("lyric_id", out var li) ? li.ToString() : id;
                        if (nm.Length > 0)
                            hits.Add((id, nm, art, alb, picId, lyricId, src));
                    }
                }
                catch { }
            }
            if (hits.Count > 0) log($"GD音乐台搜索命中 {hits.Count} 条");
        }
        finally { try { File.Delete(tmp); } catch { } }
        return hits;
    }

    public static List<LyricData> SearchGdCandidates(string title, string artist,
        double duration, Action<string> log)
    {
        var results = new List<LyricData>();
        string tmp = Path.Combine(Path.GetTempPath(), "gdly-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            log("联网搜索歌词 (GD音乐台多源)…");
            var hits = GdSearch(title, artist, log)
                .Where(h => NormName(h.name).Contains(NormName(title)) ||
                            NormName(title).Contains(NormName(h.name)))
                .OrderBy(h => ArtistPenalty(h.art, artist) +
                              (IsCoverVersion(h.name) ? 100 : 0))
                .Take(4);
            foreach (var h in hits)
            {
                string url = "https://music-api.gdstudio.xyz/api.php?types=lyric&source=" +
                    h.source + "&id=" + Uri.EscapeDataString(h.lyricId);
                if (!Tools.CurlGet(url, tmp, null, 8)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(tmp));
                    string lrc = doc.RootElement.TryGetProperty("lyric", out var ly)
                        ? ly.GetString() : null;
                    if (string.IsNullOrWhiteSpace(lrc)) continue;
                    string src = $"GD音乐台/{h.source} 同步歌词 ({h.art}《{h.name}》)";
                    if (TryParseLrc(lrc, out var lines, out var times) && lines.Count > 3)
                        results.Add(new LyricData { Lines = lines, Times = times, Source = src });
                    else
                        results.Add(new LyricData { Lines = PlainLines(lrc), Source = src });
                }
                catch { }
            }
            log($"GD音乐台候选歌词 {results.Count} 份");
        }
        catch (Exception ex) { log("GD音乐台搜索异常: " + ex.Message); }
        finally { try { File.Delete(tmp); } catch { } }
        return results;
    }

    // GD 元数据: 歌手/专辑/封面 (pic 接口返回 url)
    static (string, string, string, string)? MatchMetaGd(
        string title, string artist, double duration, Action<string> log)
    {
        var hits = GdSearch(title, artist, log)
            .Where(h => !IsCoverVersion(h.name) &&
                        (NormName(h.name).Contains(NormName(title)) ||
                         NormName(title).Contains(NormName(h.name))))
            .OrderBy(h => ArtistPenalty(h.art, artist)).ToList();
        if (hits.Count == 0) return null;
        var h = hits[0];
        if (artist != "未知歌手" && ArtistPenalty(h.art, artist) >= 500) return null;
        string pic = null;
        string tmp = Path.Combine(Path.GetTempPath(), "gdpic-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            string url = "https://music-api.gdstudio.xyz/api.php?types=pic&source=" +
                h.source + "&id=" + Uri.EscapeDataString(h.picId) + "&size=1200";
            if (Tools.CurlGet(url, tmp, null, 8))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(tmp));
                if (doc.RootElement.TryGetProperty("url", out var u))
                    pic = u.GetString();
            }
        }
        catch { }
        finally { try { File.Delete(tmp); } catch { } }
        log($"已匹配 (GD音乐台/{h.source}): {T2S.Convert(h.art)}《{title}》专辑《{T2S.Convert(h.album)}》");
        return (title, T2S.Convert(h.art), T2S.Convert(h.album), pic);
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
                if (File.Exists(path)) File.Delete(path);
                File.Move(part, path);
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
            int threads = M.Clamp(Environment.ProcessorCount, 2, 16);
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
