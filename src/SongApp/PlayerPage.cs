using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace SongApp;

/// <summary>
/// 播放页: 拖入 mp3/mp4 等歌曲文件, 自动生成可定位歌词。
/// 画面与 MP4 制作完全一致: 复用 Renderer (1080x1920 版式、封面模糊背景、
/// 整行高亮、0.55s 过渡), 60fps 刷新。点歌词行跳到那句。
/// 对齐结果缓存到软件目录单独的「歌词缓存」文件夹 (与输出 MP3/MP4 分开),
/// 同一首歌秒开。同步完成前不播放, 就绪后自动开始。
/// </summary>
public class PlayerPage : UserControl
{
    readonly MediaPlayer _player = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    readonly Image _screen = new() { Stretch = Stretch.Uniform };
    readonly WriteableBitmap _bmp = new(Renderer.W, Renderer.H, 96, 96,
        PixelFormats.Bgra32, null);
    readonly Button _playBtn = new() { Content = "▶ 播放", Padding = new Thickness(18, 7, 18, 7) };
    readonly Slider _seek = new() { Minimum = 0, Maximum = 1 };
    readonly TextBlock _timeLabel = new() { Text = "0:00 / 0:00", VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _status = new() { Text = "把 mp3 / mp4 等歌曲文件拖进来，自动生成可定位歌词", TextWrapping = TextWrapping.Wrap };
    readonly ListBox _playlist = new() { Height = 110 };
    readonly TextBlock _placeholder = new()
    {
        Text = "♪\n\n把歌曲拖进来\n自动生成可定位歌词，点歌词行跳转",
        TextAlignment = TextAlignment.Center,
        FontSize = 16, LineHeight = 26,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    Renderer _renderer;
    LyricData _lyric;
    List<string> _queue = new();
    int _queueIndex = -1;
    string _currentFile;
    bool _seeking, _playing, _queueFromScan = true;
    // 同步门闩: _ready=false 时播放/拖动/点歌词都不能让歌曲先响;
    // _playGen 让快速切歌时旧任务的状态/结果/报错不再覆盖新歌
    bool _ready;
    int _playGen;

    public PlayerPage()
    {
        _playBtn.Style = (Style)FindResource("PrimaryButton");
        _status.Foreground = (Brush)FindResource("TextBrush");
        _status.FontSize = 14;
        _status.Margin = new Thickness(2, 0, 0, 8);
        _timeLabel.Foreground = (Brush)FindResource("TextBrush");
        _timeLabel.FontSize = 13;
        _placeholder.Foreground = (Brush)FindResource("MutedBrush");
        _playlist.Background = (Brush)FindResource("PanelBrush");
        _playlist.Foreground = (Brush)FindResource("TextBrush");
        _playlist.BorderBrush = (Brush)FindResource("BorderBrush");
        _playlist.BorderThickness = new Thickness(1);
        _playlist.Padding = new Thickness(8, 6, 8, 6);
        _playlist.FontSize = 14;
        // 选中项圆角
        var itemTemplate = new System.Windows.Controls.ControlTemplate(typeof(ListBoxItem));
        var border = new System.Windows.FrameworkElementFactory(typeof(Border), "bd");
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(12));
        border.SetValue(Border.PaddingProperty, new Thickness(11, 8, 11, 8));
        border.SetValue(Border.MarginProperty, new Thickness(2, 1, 2, 1));
        var presenter = new System.Windows.FrameworkElementFactory(typeof(ContentPresenter));
        border.AppendChild(presenter);
        itemTemplate.VisualTree = border;
        var selTrigger = new System.Windows.Trigger
        { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selTrigger.Setters.Add(new System.Windows.Setter(Border.BackgroundProperty,
            (Brush)FindResource("AccentGradient"), "bd"));
        itemTemplate.Triggers.Add(selTrigger);
        var selText = new System.Windows.Trigger
        { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selText.Setters.Add(new System.Windows.Setter(
            ListBoxItem.ForegroundProperty, Brushes.White));
        itemTemplate.Triggers.Add(selText);
        _playlist.ItemContainerStyle = new Style(typeof(ListBoxItem))
        {
            Setters =
            {
                new Setter(ListBoxItem.TemplateProperty, itemTemplate),
                new Setter(ListBoxItem.ForegroundProperty, (Brush)FindResource("TextBrush")),
            },
        };
        _playlist.Margin = new Thickness(0, 8, 0, 0);
        _screen.Source = _bmp;
        _screen.MouseLeftButtonDown += OnScreenClick;
        _playBtn.Click += (_, _) => TogglePlay();
        var openBtn = new Button { Content = "打开歌曲", Padding = new Thickness(16, 7, 16, 7), Style = (Style)FindResource("GhostButton"), Margin = new Thickness(0, 0, 8, 0) };
        openBtn.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog
            {
                Multiselect = true,
                Filter = "歌曲文件|*.mp3;*.m4a;*.flac;*.wav;*.ogg;*.aac;*.wma;*.opus;*.aiff;*.mp4;*.mkv;*.webm|所有文件|*.*",
            };
            if (dlg.ShowDialog() == true) LoadQueue(dlg.FileNames.ToList());
        };
        var prevBtn = new Button { Content = "⏮", Padding = new Thickness(12, 7, 12, 7), Style = (Style)FindResource("GhostButton"), Margin = new Thickness(0, 0, 8, 0) };
        prevBtn.Click += (_, _) => PlayAt(_queueIndex - 1);
        var nextBtn = new Button { Content = "⏭", Padding = new Thickness(12, 7, 12, 7), Style = (Style)FindResource("GhostButton"), Margin = new Thickness(8, 0, 0, 0) };
        nextBtn.Click += (_, _) => PlayAt(_queueIndex + 1);
        _seek.PreviewMouseDown += (_, _) => _seeking = true;
        _seek.PreviewMouseUp += (_, _) =>
        {
            _seeking = false;
            if (_player.NaturalDuration.HasTimeSpan)
                _player.Position = TimeSpan.FromSeconds(
                    _seek.Value * _player.NaturalDuration.TimeSpan.TotalSeconds);
        };
        _playlist.MouseDoubleClick += (_, _) =>
        {
            if (_playlist.SelectedIndex >= 0) PlayAt(_playlist.SelectedIndex);
        };
        _player.MediaEnded += (_, _) => PlayAt(_queueIndex + 1);
        _timer.Tick += OnTick;

        var controls = new DockPanel { Margin = new Thickness(0, 8, 0, 4) };
        var btns = new StackPanel { Orientation = Orientation.Horizontal };
        btns.Children.Add(openBtn); btns.Children.Add(prevBtn);
        btns.Children.Add(_playBtn); btns.Children.Add(nextBtn);
        DockPanel.SetDock(btns, Dock.Left);
        DockPanel.SetDock(_timeLabel, Dock.Right);
        controls.Children.Add(btns);
        controls.Children.Add(_timeLabel);
        controls.Children.Add(_seek);

        var root = new DockPanel { Margin = new Thickness(0, 16, 0, 0) };
        DockPanel.SetDock(_status, Dock.Top);
        DockPanel.SetDock(controls, Dock.Bottom);
        var playlistBorder = new Border
        {
            CornerRadius = new CornerRadius(18),
            ClipToBounds = true,
            Background = (Brush)FindResource("PanelBrush"),
            BorderBrush = (Brush)FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 12, 0, 0),
            Child = _playlist,
        };
        _playlist.Background = Brushes.Transparent;
        _playlist.BorderThickness = new Thickness(0);
        _playlist.Margin = new Thickness(0);
        DockPanel.SetDock(playlistBorder, Dock.Bottom);
        root.Children.Add(_status);
        root.Children.Add(controls);
        root.Children.Add(playlistBorder);
        var screenGrid = new Grid();
        screenGrid.Children.Add(_screen);
        screenGrid.Children.Add(_placeholder);
        root.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(18),
            ClipToBounds = true,
            Background = (Brush)FindResource("PanelBrush"),
            BorderBrush = (Brush)FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            Child = screenGrid,
        });
        Content = root;
        ScanOutputFolders();
        AllowDrop = true;
        Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                LoadQueue(files.ToList());
        };
    }

    // 自动同步输出文件夹: MP3/MP4 同名只取一个 (优先 MP3)。
    // 只收歌曲文件 (输出目录里还有 -修正时间.lrc, 不能当歌);
    // 每次切到播放页都重新同步, 用转化页当前填的输出地址 (改过也认);
    // 用户自己拖进来的队列不被同步覆盖。
    static readonly HashSet<string> SongExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".m4a", ".flac", ".wav", ".ogg", ".aac", ".wma", ".opus", ".aiff", ".mp4", ".mkv", ".webm" };

    void ScanOutputFolders() => RefreshOutputFolders(
        Path.Combine(AppContext.BaseDirectory, "输出", "MP3"),
        Path.Combine(AppContext.BaseDirectory, "输出", "MP4"));

    public void RefreshOutputFolders(string mp3Dir, string mp4Dir)
    {
        if (!_queueFromScan) return;
        try
        {
            var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in new[] { mp3Dir, mp4Dir })
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                foreach (var f in Directory.GetFiles(dir).OrderBy(x => x))
                {
                    if (!SongExts.Contains(Path.GetExtension(f))) continue;
                    string key = Path.GetFileNameWithoutExtension(f)
                        .Replace("-同步歌词", "").Trim();
                    if (!seen.ContainsKey(key)) seen[key] = f;
                }
            }
            _queue = seen.Values.ToList();
            _queueFromScan = true;
            _playlist.Items.Clear();
            foreach (var f in _queue) _playlist.Items.Add(Path.GetFileName(f));
            // 正在播的那首还在列表里就把下标对回去, 上一首/下一首不错位
            _queueIndex = _currentFile == null ? -1 : _queue.IndexOf(_currentFile);
            if (_queueIndex >= 0) _playlist.SelectedIndex = _queueIndex;
            if (_currentFile == null)
                _status.Text = _queue.Count > 0
                    ? $"已同步输出文件夹 {_queue.Count} 首，双击播放，或把歌曲拖进来"
                    : "把 mp3 / mp4 等歌曲文件拖进来，自动生成可定位歌词";
        }
        catch { }
    }

    public void LoadQueue(List<string> files)
    {
        _queueFromScan = false;
        _queue = files;
        _playlist.Items.Clear();
        foreach (var f in files) _playlist.Items.Add(Path.GetFileName(f));
        PlayAt(0);
    }

    void PlayAt(int index)
    {
        if (index < 0 || index >= _queue.Count)
        {
            _playGen++; _ready = false; _playing = false;
            _player.Stop(); _playBtn.Content = "▶ 播放";
            _playBtn.IsEnabled = false; _seek.IsEnabled = false;
            return;
        }
        _queueIndex = index;
        _playlist.SelectedIndex = index;
        _currentFile = _queue[index];
        int gen = ++_playGen;
        // 同步完成前不播放: 先停旧歌、清旧歌词画面、锁播放键和进度条,
        // 否则点播放键或点上一首的歌词行都能让新歌在同步前先响
        _ready = false;
        _lyric = null;
        _renderer = null;
        _player.Stop();
        _player.Open(new Uri(Path.GetFullPath(_currentFile), UriKind.Absolute));
        _player.Pause();
        _playing = false;
        _playBtn.Content = "▶ 播放";
        _playBtn.IsEnabled = false;
        _seek.IsEnabled = false;
        _seek.Value = 0;
        _timer.Start();
        _placeholder.Text = "♪\n\n正在同步歌词…\n同步完成后自动播放";
        _placeholder.Visibility = Visibility.Visible;
        _status.Text = $"正在生成歌词: {Path.GetFileName(_currentFile)} …";
        string file = _currentFile;
        Task.Run(() =>
        {
            try
            {
                var (lyric, cover, title, artist, album, duration) = AlignWithCache(file,
                    msg => Dispatcher.Invoke(() =>
                    { if (gen == _playGen) _status.Text = msg; }));
                Dispatcher.Invoke(() =>
                {
                    if (gen != _playGen || file != _currentFile) return;
                    var (_, singEnds) = Lyrics.FillCharTimes(
                        lyric.Lines, lyric.Times, lyric.CharTimes, duration);
                    _lyric = lyric;
                    _renderer = new Renderer(cover, title, artist, album,
                        lyric.Lines, lyric.Times, lyric.CharTimes, singEnds, duration);
                    _status.Text = $"{artist}《{title}》歌词就绪，点歌词行可定位";
                    _placeholder.Visibility = Visibility.Collapsed;
                    _ready = true;
                    _playBtn.IsEnabled = true;
                    _seek.IsEnabled = true;
                    _player.Position = TimeSpan.Zero;
                    _player.Play();
                    _playing = true;
                    _playBtn.Content = "⏸ 暂停";
                });
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    if (gen != _playGen) return;
                    // 同步失败不能把歌锁死: 放开播放键手动听 (无歌词画面)
                    _ready = true;
                    _playBtn.IsEnabled = true;
                    _seek.IsEnabled = true;
                    _placeholder.Text = "♪\n\n歌词生成失败\n可点播放手动听";
                    _status.Text = "歌词生成失败: " + ex.Message;
                });
            }
        });
    }

    void TogglePlay()
    {
        if (_currentFile == null || !_ready) return;
        if (_playing) { _player.Pause(); _playing = false; _playBtn.Content = "▶ 播放"; }
        else { _player.Play(); _playing = true; _playBtn.Content = "⏸ 暂停"; _timer.Start(); }
    }

    void OnTick(object sender, EventArgs e)
    {
        double t = _player.Position.TotalSeconds;
        double dur = _player.NaturalDuration.HasTimeSpan
            ? _player.NaturalDuration.TimeSpan.TotalSeconds : 0;
        if (!_seeking && dur > 0) _seek.Value = t / dur;
        _timeLabel.Text = $"{Fmt(t)} / {Fmt(dur)}";
        if (_renderer != null && _renderer.RenderFrame(t))
        {
            _bmp.Lock();
            System.Runtime.InteropServices.Marshal.Copy(
                _renderer.FrameBuffer, 0, _bmp.BackBuffer, Renderer.W * Renderer.H * 4);
            _bmp.AddDirtyRect(new Int32Rect(0, 0, Renderer.W, Renderer.H));
            _bmp.Unlock();
        }
    }

    static string Fmt(double s) => $"{(int)(s / 60)}:{(int)(s % 60):D2}";

    /// <summary>点歌词行定位: 画面 y 坐标映射到行号, 跳到该行起始时间。</summary>
    void OnScreenClick(object sender, MouseButtonEventArgs e)
    {
        if (_lyric == null || _screen.ActualHeight <= 0) return;
        var pos = e.GetPosition(_screen);
        // Image Uniform 缩放: 先换算到 1080x1920 画布坐标
        double scale = Math.Min(_screen.ActualWidth / Renderer.W,
                                _screen.ActualHeight / Renderer.H);
        double offY = (_screen.ActualHeight - Renderer.H * scale) / 2;
        double canvasY = (pos.Y - offY) / scale;
        double t = _player.Position.TotalSeconds;
        int cur = _lyric.Times.BinarySearch(t);
        cur = cur >= 0 ? cur : Math.Max(0, ~cur - 1);
        // 当前行中心 y=1130, 行距 98 (与 Renderer 一致)
        int line = cur + (int)Math.Round((canvasY - 1130) / 98.0);
        line = Math.Clamp(line, 0, _lyric.Times.Count - 1);
        _player.Position = TimeSpan.FromSeconds(Math.Max(0, _lyric.Times[line] - 0.05));
        if (!_playing) TogglePlay();
    }

    // ---------- 对齐 + 缓存 ----------
    // 对齐逻辑/参数一变就升这个版本, 否则旧缓存 (如 -mc 0 全模型时偏快的
    // 时间) 会一直命中, 换新版 exe 也看不到新对齐结果
    const string AlignVersion = "align-v5-itunes-meta";
    record CacheEntry(List<string> Lines, List<double> Times,
        List<double[]> CharTimes, string Cover, string Title,
        string Artist, string Album, double Duration);

    static string CacheDir => Path.Combine(AppContext.BaseDirectory, "歌词缓存");

    static (LyricData, string, string, string, string, double) AlignWithCache(
        string file, Action<string> status)
    {
        var fi = new FileInfo(file);
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{AlignVersion}|{Path.GetFullPath(file)}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}")))[..16];
        Directory.CreateDirectory(CacheDir);
        string cachePath = Path.Combine(CacheDir, key + ".json");
        if (File.Exists(cachePath))
        {
            try
            {
                var c = JsonSerializer.Deserialize<CacheEntry>(File.ReadAllText(cachePath));
                // 封面只认缓存文件夹里的同名文件: 软件文件夹搬家/换电脑后
                // 旧缓存里存的绝对路径会失效, 不能因此整首重新对齐
                string cachedCover = c == null ? null
                    : Path.Combine(CacheDir, Path.GetFileName(c.Cover ?? ""));
                if (c != null && c.Lines?.Count > 0 && c.Times?.Count == c.Lines.Count
                    && File.Exists(cachedCover))
                    return (new LyricData { Lines = c.Lines, Times = c.Times,
                        CharTimes = c.CharTimes, Source = "缓存" },
                        cachedCover, c.Title, c.Artist, c.Album, c.Duration);
            }
            catch { }
        }
        var info = Lyrics.Probe(file);
        string artist = T2S.Convert(info.Artist);
        string title = T2S.Convert(info.Title);
        string album = T2S.Convert(info.Album);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
        {
            // 文件名 "歌手 - 歌名-同步歌词" 拆开
            string stem = Path.GetFileNameWithoutExtension(file).Replace("-同步歌词", "");
            var parts = stem.Split(" - ", 2);
            if (parts.Length == 2)
            {
                if (string.IsNullOrWhiteSpace(artist)) artist = parts[0].Trim();
                if (string.IsNullOrWhiteSpace(title)) title = parts[1].Trim();
            }
            else if (string.IsNullOrWhiteSpace(title)) title = stem;
        }
        if (string.IsNullOrWhiteSpace(artist)) artist = "未知歌手";
        // 名字规范化 (拼音/英文 -> 中文) + 封面/专辑自动匹配
        var (ct, ca, calbum, picUrl) = Lyrics.MatchMeta(title, artist, info.Duration, status);
        title = ct; artist = ca;
        if (string.IsNullOrWhiteSpace(album)) album = calbum;
        string cover = Path.Combine(CacheDir, key + "-cover.jpg");
        // 同目录/输出文件夹现成的 cover.jpg 优先
        if (!info.HasCover)
            foreach (var cand in new[]
                     {
                         Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file)), "cover.jpg"),
                         Path.Combine(AppContext.BaseDirectory, "输出", "MP4", "cover.jpg"),
                         Path.Combine(AppContext.BaseDirectory, "输出", "MP3", "cover.jpg"),
                     })
                if (File.Exists(cand) && new FileInfo(cand).Length > 1000)
                { File.Copy(cand, cover, true); break; }
        if (info.HasCover)
            Tools.Run(Tools.Ffmpeg,
                $"-y -v error -i {Tools.Quote(file)} -map 0:v:0 -frames:v 1 {Tools.Quote(cover)}");
        if (!File.Exists(cover) && !string.IsNullOrEmpty(picUrl))
            Tools.CurlGet(picUrl, cover, null, 20);
        if (!File.Exists(cover) || new FileInfo(cover).Length == 0)
            Tools.Run(Tools.Ffmpeg,
                $"-y -v error -f lavfi -i color=c=0x1e1e24:s=1200x1200 -frames:v 1 {Tools.Quote(cover)}");
        // 同目录 lrc 头 [ar:][al:] 补歌手专辑 (李志这类全网下架的靠这个)
        try
        {
            string stem2 = Path.GetFileNameWithoutExtension(file).Replace("-同步歌词", "");
            string lrcFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file)),
                stem2 + "-修正时间.lrc");
            if (File.Exists(lrcFile))
                foreach (var line in File.ReadLines(lrcFile).Take(10))
                {
                    if (line.StartsWith("[ar:") && !artist.Any(c => c > 127))
                        artist = T2S.Convert(line[4..].TrimEnd(']'));
                    if (line.StartsWith("[al:") && string.IsNullOrWhiteSpace(album))
                        album = T2S.Convert(line[4..].TrimEnd(']'));
                }
        }
        catch { }
        var lyric = Pipeline.GetAlignedLyrics(
            new JobOptions { Input = file }, info, artist, title,
            status, (stage, p) => status($"{stage} {p * 100:F0}%"));
        try
        {
            // 原子写 + 封面只存文件名, 软件搬家后缓存照样命中
            string tmp = cachePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new CacheEntry(
                lyric.Lines, lyric.Times, lyric.CharTimes, Path.GetFileName(cover),
                title, artist, album, info.Duration)));
            File.Move(tmp, cachePath, true);
        }
        catch { }
        return (lyric, cover, title, artist, album, info.Duration);
    }
}
