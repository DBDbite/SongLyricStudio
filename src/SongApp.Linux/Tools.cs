using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace SongApp;

/// <summary>
/// Linux 平台垫片:与 Windows 版 Tools 同一 API,供共享的 Lyrics.cs/Pipeline.cs 使用。
/// ffmpeg/ffprobe/curl 用系统版;faster-whisper 用 whisper-venv 的 python +
/// fw-bundle 的 align.py + model-small(同引擎同模型,不降级)。
/// 路径可用环境变量覆盖:SONG_FFMPEG/SONG_FFPROBE/SONG_CURL/SONG_FW_DIR/
/// SONG_FW_PYTHON/SONG_FW_MODEL/SONG_FONT_BOLD/SONG_FONT_REGULAR。
/// </summary>
public static class Tools
{
    public static string AppDir => AppContext.BaseDirectory;
    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    static string Env(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? null : v;
    }

    static string FindExe(string name, string envName)
    {
        var e = Env(envName);
        if (e != null) return e;
        foreach (var cand in new[]
                 {
                     Path.Combine(AppDir, "tools", "ffmpeg", name),
                     Path.Combine(AppDir, name),
                     "/usr/bin/" + name,
                     "/usr/local/bin/" + name,
                 })
            if (File.Exists(cand)) return cand;
        return name; // 交给 PATH 解析
    }

    public static string Ffmpeg => FindExe("ffmpeg", "SONG_FFMPEG");
    public static string Ffprobe => FindExe("ffprobe", "SONG_FFPROBE");
    public static string Curl => FindExe("curl", "SONG_CURL");
    // 系统 curl 用系统 CA 包;EnsureModel 里以 --cacert 传入
    public static string CurlCa => File.Exists("/etc/ssl/certs/ca-certificates.crt")
        ? "/etc/ssl/certs/ca-certificates.crt" : "/etc/pki/tls/certs/ca-bundle.crt";

    // whisper.cpp 在 Linux 版不使用(对齐走 faster-whisper),保留路径占位
    public static string WhisperDir => Path.Combine(AppDir, "tools", "whisper");
    public static string WhisperCli => Path.Combine(WhisperDir, "whisper-cli");
    public static string WhisperModel => Path.Combine(WhisperDir, "models", "ggml-small.bin");
    public const string WhisperModelUrl =
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small.bin";
    public static string WhisperModelBase => Path.Combine(WhisperDir, "models", "ggml-base.bin");
    public const string WhisperModelBaseUrl =
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin";
    public static string WhisperModelTiny => Path.Combine(WhisperDir, "models", "ggml-tiny.bin");
    public const string WhisperModelTinyUrl =
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-tiny.bin";

    // faster-whisper:含 align.py 的目录。自动探测顺序:环境变量 → 程序目录
    // tools/fw → ~/workspace/fw-bundle(Muse 云端机器的固定位置)
    public static string FwDir
    {
        get
        {
            var e = Env("SONG_FW_DIR");
            if (e != null) return e;
            foreach (var cand in new[]
                     {
                         Path.Combine(AppDir, "tools", "fw"),
                         Path.Combine(Home, "workspace", "fw-bundle"),
                         Path.Combine(AppDir, "..", "..", "..", "fw-bundle"),
                     })
                if (File.Exists(Path.Combine(cand, "align.py")))
                    return Path.GetFullPath(cand);
            return Path.Combine(Home, "workspace", "fw-bundle");
        }
    }

    public static string FwPython
    {
        get
        {
            var e = Env("SONG_FW_PYTHON");
            if (e != null) return e;
            foreach (var cand in new[]
                     {
                         Path.Combine(FwDir, "python", "bin", "python"),
                         Path.Combine(Home, "workspace", "whisper-venv", "bin", "python"),
                         Path.Combine(Home, ".venv", "bin", "python"),
                     })
                if (File.Exists(cand)) return cand;
            return "python3";
        }
    }

    public static string FwModel
    {
        get
        {
            var e = Env("SONG_FW_MODEL");
            if (e != null) return e;
            foreach (var cand in new[]
                     {
                         Path.Combine(FwDir, "model-small"),
                         Path.Combine(Home, "workspace", "fw-bundle", "model-small"),
                     })
                if (File.Exists(Path.Combine(cand, "model.bin"))) return cand;
            return Path.Combine(FwDir, "model-small");
        }
    }

    public static bool FwReady =>
        File.Exists(Path.Combine(FwDir, "align.py")) &&
        File.Exists(Path.Combine(FwModel, "model.bin")) &&
        (File.Exists(FwPython) || FwPython == "python3");

    static string FindFont(string file, string envName)
    {
        var e = Env(envName);
        if (e != null) return e;
        foreach (var cand in new[]
                 {
                     Path.Combine(AppDir, "fonts", file),
                     Path.Combine(Home, "workspace", "song-mp3-mp4-app",
                         "assets", "fonts", file),
                     "/usr/share/fonts/truetype/noto/" + file,
                 })
            if (File.Exists(cand)) return cand;
        return Path.Combine(AppDir, "fonts", file);
    }

    public static string FontBold => FindFont("NotoSerifSC-Bold.ttf", "SONG_FONT_BOLD");
    public static string FontRegular => FindFont("NotoSerifSC-Regular.ttf", "SONG_FONT_REGULAR");

    /// <summary>跑外部进程,返回 (exitCode, stdout, stderr)。</summary>
    public static (int, string, string) Run(string exe, string args,
        Action<string> onStderr = null, int timeoutMs = 0, string workingDir = null)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = string.IsNullOrEmpty(workingDir)
                ? Environment.CurrentDirectory : workingDir,
        };
        using var p = Process.Start(psi);
        var err = new StringBuilder();
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            err.AppendLine(e.Data);
            onStderr?.Invoke(e.Data);
        };
        p.BeginErrorReadLine();
        string outText = p.StandardOutput.ReadToEnd();
        if (timeoutMs > 0)
        {
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } }
        }
        else p.WaitForExit();
        return (p.ExitCode, outText, err.ToString());
    }

    public static string Quote(string s) =>
        "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>用系统 curl 下载/请求 URL 到文件(系统 CA,不需要自带包)。</summary>
    public static bool CurlGet(string url, string outFile, Action<string> log = null,
        int timeoutSec = 60, string referer = null, string cookieJar = null)
    {
        string ca = File.Exists(CurlCa) ? $"--cacert {Quote(CurlCa)} " : "";
        string args = $"{ca}-sS -L -m {timeoutSec} " +
                      "-H \"User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) SongMp3Mp4/1.0\" " +
                      (referer != null ? $"-H {Quote("Referer: " + referer)} " : "") +
                      (cookieJar != null ? $"-b {Quote(cookieJar)} -c {Quote(cookieJar)} " : "") +
                      $"-o {Quote(outFile)} {Quote(url)}";
        try
        {
            var (rc, _, err) = Run(Curl, args);
            if (rc != 0)
            {
                log?.Invoke($"curl 失败 rc={rc}: {err.Trim()}");
                try { File.Delete(outFile); } catch { }
            }
            return rc == 0 && File.Exists(outFile) && new FileInfo(outFile).Length > 0;
        }
        catch (Exception ex)
        {
            log?.Invoke("curl 启动失败: " + ex.Message);
            return false;
        }
    }
}

/// <summary>繁转简:内嵌 OpenCC t2s 字符映射 + 词组修正(与 Windows 版一致)。</summary>
public static class T2S
{
    static Dictionary<char, char> _chars;
    static List<(string, string)> _phrases;

    static void Load()
    {
        if (_chars != null) return;
        _chars = new();
        _phrases = new();
        using var stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("SongApp.t2s.json");
        if (stream == null) return;
        using var doc = JsonDocument.Parse(stream);
        foreach (var kv in doc.RootElement.GetProperty("chars").EnumerateObject())
            if (kv.Name.Length == 1 && kv.Value.GetString()?.Length == 1)
                _chars[kv.Name[0]] = kv.Value.GetString()[0];
        if (doc.RootElement.TryGetProperty("phrases", out var ph))
            foreach (var kv in ph.EnumerateObject())
                _phrases.Add((kv.Name, kv.Value.GetString()));
        _phrases.Sort((a, b) => b.Item1.Length.CompareTo(a.Item1.Length));
    }

    public static string Convert(string text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        Load();
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
            sb.Append(_chars.TryGetValue(c, out var s) ? s : c);
        string r = sb.ToString();
        foreach (var (from, to) in _phrases)
            r = r.Replace(from, to);
        return r;
    }
}
