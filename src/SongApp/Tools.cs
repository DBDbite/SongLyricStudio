using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace SongApp;

public static class Tools
{
    public static string AppDir => AppContext.BaseDirectory;
    public static string Ffmpeg => Path.Combine(AppDir, "tools", "ffmpeg", "ffmpeg.exe");
    public static string Ffprobe => Path.Combine(AppDir, "tools", "ffmpeg", "ffprobe.exe");
    public static string Curl => Path.Combine(AppDir, "tools", "curl", "curl.exe");
    public static string CurlCa => Path.Combine(AppDir, "tools", "curl", "curl-ca-bundle.crt");
    public static string WhisperDir => Path.Combine(AppDir, "tools", "whisper");
    public static string WhisperCli => Directory.Exists(WhisperDir)
        ? Directory.GetFiles(WhisperDir, "whisper-cli.exe", SearchOption.AllDirectories).FirstOrDefault()
          ?? Path.Combine(WhisperDir, "whisper-cli.exe")
        : Path.Combine(WhisperDir, "whisper-cli.exe");
    public static string FwDir => Path.Combine(AppDir, "tools", "fw");
    public static string FwPython => Path.Combine(FwDir, "python", "python.exe");
    public static string FwModel => Path.Combine(FwDir, "model-small");
    public static bool FwReady => File.Exists(FwPython) &&
        File.Exists(Path.Combine(FwDir, "align.py")) &&
        File.Exists(Path.Combine(FwModel, "model.bin"));
    public static string WhisperModel => Path.Combine(WhisperDir, "models", "ggml-small.bin");
    public const string WhisperModelUrl =
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small.bin";
    public static string WhisperModelBase => Path.Combine(WhisperDir, "models", "ggml-base.bin");
    public const string WhisperModelBaseUrl =
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin";
    public static string WhisperModelTiny => Path.Combine(WhisperDir, "models", "ggml-tiny.bin");
    public const string WhisperModelTinyUrl =
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-tiny.bin";

    public static string FontBold => Path.Combine(AppDir, "fonts", "NotoSerifSC-Bold.ttf");
    public static string FontRegular => Path.Combine(AppDir, "fonts", "NotoSerifSC-Regular.ttf");

    /// <summary>跑外部进程, 返回 (exitCode, stdout, stderr)。stdinData 非空时写入标准输入。</summary>
    public static (int, string, string) Run(string exe, string args, Action<string> onStderr = null,
        int timeoutMs = 0, string workingDir = null)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDir ?? "",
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

    public static string Quote(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";

    /// <summary>用自带 curl 下载/请求 URL 到文件。系统 Schannel 在本机不可用, 必须走自带 curl。</summary>
    public static bool CurlGet(string url, string outFile, Action<string> log = null,
        int timeoutSec = 60, string referer = null, string cookieJar = null)
    {
        if (!File.Exists(Curl)) { log?.Invoke("缺少自带 curl: " + Curl); return false; }
        string args = $"--cacert {Quote(CurlCa)} -sS -L -m {timeoutSec} " +
                      "-H \"User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) SongMp3Mp4/1.0\" " +
                      (referer != null ? $"-H {Quote("Referer: " + referer)} " : "") +
                      (cookieJar != null ? $"-b {Quote(cookieJar)} -c {Quote(cookieJar)} " : "") +
                      $"-o {Quote(outFile)} {Quote(url)}";
        var (rc, _, err) = Run(Curl, args);
        if (rc != 0)
        {
            log?.Invoke($"curl 失败 rc={rc}: {err.Trim()}");
            try { File.Delete(outFile); } catch { }
        }
        return rc == 0 && File.Exists(outFile) && new FileInfo(outFile).Length > 0;
    }
}

/// <summary>繁转简: 内嵌 OpenCC t2s 字符映射 + 词组修正。</summary>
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
