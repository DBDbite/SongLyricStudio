using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SongApp;

/// <summary>
/// 找原唱 MV: Apple Music 官方 MV 库优先 (歌手+歌名严格匹配),
/// 没有再搜 B站 / YouTube 候选并按官方程度排序。
/// 翻唱/歌词版/现场版降权, 同名翻唱不许顶替原唱 (歌词串版的教训)。
/// </summary>
public record MvCandidate(string Source, string Title, string Uploader,
    double DurationSec, string EmbedUrl, string PageUrl, bool Official);

public static class MvSearch
{
    static string Norm(string s) => Regex.Replace(
        T2S.Convert(s ?? "").ToLowerInvariant(), @"[\s\p{P}\p{S}]+", "");

    static string Fetch(string url, string referer = null, string cookieJar = null)
    {
        string dir = Path.Combine(AppContext.BaseDirectory, ".mvtmp");
        Directory.CreateDirectory(dir);
        string tmp = Path.Combine(dir,
            "mv-" + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            if (!Tools.CurlGet(url, tmp, m => Console.Error.WriteLine("[mv] "+m), 20, referer, cookieJar)) { Console.Error.WriteLine("[mv] fetch fail "+url); return null; }
            return File.ReadAllText(tmp);
        }
        catch { return null; }
        finally { try { File.Delete(tmp); } catch { } }
    }

    static double ParseDuration(string s)
    {
        // "4:02" / "1:02:03" / B站 "4:02"
        var parts = (s ?? "").Split(':');
        double v = 0;
        foreach (var p in parts)
            if (double.TryParse(p, out var n)) v = v * 60 + n;
            else return 0;
        return v;
    }

    static int Score(string title, string uploader, string artist, string song,
        double dur, double songDur)
    {
        string t = Norm(title), a = Norm(artist), s = Norm(song);
        int score = 0;
        if (s.Length > 0 && t.Contains(s)) score += 40;
        if (a.Length > 0 && t.Contains(a)) score += 30;
        if (a.Length > 0 && Norm(uploader).Contains(a)) score += 25;
        if (Regex.IsMatch(title, @"(?i)official|官方|原版")) score += 20;
        if (Regex.IsMatch(title, @"(?i)\bmv\b|music\s*video|音乐录影|音樂錄影")) score += 15;
        if (Regex.IsMatch(title, "(?i)翻唱|翻自|cover|歌词版|歌詞版|lyric|现场|現場|live|伴奏|karaoke|remix|混剪|teaser|预告|預告|介绍|介紹|指弹|彈唱|弹唱|吉他|unplugged|翻弹|翻彈|钢琴版|鋼琴版"))
            score -= 80;
        if (songDur > 0 && dur > 0)
        {
            double diff = Math.Abs(dur - songDur);
            if (diff <= 15) score += 15;
            else if (diff > 90) score -= 20;
        }
        return score;
    }

    public static List<MvCandidate> Search(string artist, string title,
        double songDur, Action<string> log)
    {
        var list = new List<MvCandidate>();
        string q = Uri.EscapeDataString($"{artist} {title}");

        // 1) Apple Music 官方 MV: 歌手与歌名都对上才算官方
        foreach (string country in new[] { "TW", "HK", "US" })
        {
            string json = Fetch(
                $"https://itunes.apple.com/search?term={q}&entity=musicVideo&limit=10&country={country}");
            if (json == null) continue;
            try
            {
                using var doc = JsonDocument.Parse(json);
                foreach (var r in doc.RootElement.GetProperty("results").EnumerateArray())
                {
                    string ra = r.TryGetProperty("artistName", out var x) ? x.GetString() : "";
                    string rt = r.TryGetProperty("trackName", out x) ? x.GetString() : "";
                    string url = r.TryGetProperty("trackViewUrl", out x) ? x.GetString() : "";
                    if (Norm(ra) != Norm(artist) || Norm(rt) != Norm(title)) continue;
                    string embed = url.Replace("music.apple.com", "embed.music.apple.com");
                    if (list.All(c => c.PageUrl != url))
                        list.Add(new MvCandidate("Apple Music 官方MV·需登录", $"{ra} - {rt}",
                            ra, 0, embed, url, true));
                }
            }
            catch { }
            if (list.Count > 0) break;
        }
        log?.Invoke(list.Count > 0
            ? $"找到 Apple Music 官方 MV {list.Count} 个"
            : "Apple Music 无官方 MV, 搜 B站/YouTube");

        // 2) B站 (需先取 cookie, 否则搜索接口拦)
        try
        {
            string jarDir = Path.Combine(AppContext.BaseDirectory, ".mvtmp");
            Directory.CreateDirectory(jarDir);
            string jar = Path.Combine(jarDir, "bili-" +
                Guid.NewGuid().ToString("N")[..8] + ".cookie");
            Fetch("https://www.bilibili.com/", "https://www.bilibili.com/", jar);
            string json = Fetch(
                "https://api.bilibili.com/x/web-interface/search/type?search_type=video&page=1&keyword=" +
                Uri.EscapeDataString($"{artist} {title} MV"),
                "https://www.bilibili.com/", jar);
            try { File.Delete(jar); } catch { }
            if (json != null)
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("result", out var result))
                    foreach (var r in result.EnumerateArray().Take(12))
                    {
                        string bvid = r.TryGetProperty("bvid", out var x) ? x.GetString() : "";
                        if (string.IsNullOrEmpty(bvid)) continue;
                        string t = Regex.Replace(
                            r.TryGetProperty("title", out x) ? x.GetString() ?? "" : "",
                            "<[^>]+>", "");
                        string author = r.TryGetProperty("author", out x) ? x.GetString() : "";
                        double dur = ParseDuration(
                            r.TryGetProperty("duration", out x) ? x.GetString() : "");
                        list.Add(new MvCandidate("B站", t, author, dur,
                            $"https://player.bilibili.com/player.html?bvid={bvid}&autoplay=1&high_quality=1&danmaku=0",
                            $"https://www.bilibili.com/video/{bvid}", false));
                    }
            }
        }
        catch { }

        // 2.5) 网易云官方 MV 库: 歌名歌手严格匹配, 直链 mp4 软件内播
        try
        {
            string json = Fetch(
                "https://music.163.com/api/search/get?type=1004&offset=0&limit=20&s=" +
                Uri.EscapeDataString($"{artist} {title}"));
            if (json != null)
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("result", out var result) &&
                    result.TryGetProperty("mvs", out var mvs))
                    foreach (var r in mvs.EnumerateArray())
                    {
                        string name = r.TryGetProperty("name", out var x) ? x.GetString() : "";
                        string ra = r.TryGetProperty("artistName", out x) ? x.GetString() : "";
                        if (Norm(name) != Norm(title) || Norm(ra) != Norm(artist))
                            continue;
                        long id = r.TryGetProperty("id", out x) ? x.GetInt64() : 0;
                        double dur = r.TryGetProperty("duration", out x)
                            ? x.GetInt64() / 1000.0 : 0;
                        string detail = Fetch(
                            $"https://music.163.com/api/mv/detail?id={id}&type=mp4");
                        if (detail == null) continue;
                        using var ddoc = JsonDocument.Parse(detail);
                        if (!ddoc.RootElement.TryGetProperty("data", out var data) ||
                            !data.TryGetProperty("brs", out var brs)) continue;
                        string best = null; int bestBr = -1;
                        foreach (var br in brs.EnumerateObject())
                            if (int.TryParse(br.Name, out int b) && b > bestBr)
                            { bestBr = b; best = br.Value.GetString(); }
                        if (best == null) continue;
                        list.Add(new MvCandidate("网易云官方MV", $"{ra} - {name}",
                            ra, dur, best,
                            $"https://music.163.com/#/mv?id={id}", false));
                    }
            }
        }
        catch { }

        // 3) YouTube 搜索页解析
        try
        {
            string html = Fetch(
                "https://www.youtube.com/results?search_query=" +
                Uri.EscapeDataString($"{artist} {title} MV"));
            if (html != null)
            {
                var seen = new HashSet<string>();
                foreach (Match m in Regex.Matches(html,
                    @"""videoId"":""([\w-]{11})"".{0,400}?""title"":\{""runs"":\[\{""text"":""((?:[^""\\]|\\.)*)""",
                    RegexOptions.Singleline))
                {
                    string id = m.Groups[1].Value;
                    if (!seen.Add(id)) continue;
                    string t = Regex.Unescape(m.Groups[2].Value);
                    // 时长在同一 videoRenderer 块后面不远处
                    string tail = html.Substring(m.Index,
                        Math.Min(3000, html.Length - m.Index));
                    var dm = Regex.Match(tail,
                        @"""lengthText"":\{""accessibility"":\{""accessibilityData"":\{""label"":""[^""]*""\}\},""simpleText"":""([\d:]+)""");
                    double dur = dm.Success ? ParseDuration(dm.Groups[1].Value) : 0;
                    var cm = Regex.Match(tail,
                        @"""ownerText"":\{""runs"":\[\{""text"":""((?:[^""\\]|\\.)*)""");
                    string channel = cm.Success ? Regex.Unescape(cm.Groups[1].Value) : "";
                    list.Add(new MvCandidate("YouTube", t, channel, dur,
                        $"https://www.youtube.com/embed/{id}?autoplay=1&rel=0",
                        $"https://www.youtube.com/watch?v={id}", false));
                    if (seen.Count >= 12) break;
                }
            }
        }
        catch { }

        // Apple 官方 MV 嵌入播不动 (完整版要登录, 只有 30 秒预览),
        // 能直接播的 B站/YouTube 候选排前面自动播, Apple 排后面备查。
        return list
            .OrderBy(c => c.Official)
            .ThenByDescending(c => Score(c.Title, c.Uploader, artist, title,
                c.DurationSec, songDur))
            .Take(15)
            .ToList();
    }
}
