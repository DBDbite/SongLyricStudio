using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using System.Text.Json;

namespace SongApp;

public partial class MainWindow : Window
{
    private void TitleBar_Drag(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal : WindowState.Maximized;
        else if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
            DragMove();
    }

    private void Min_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void Max_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    string _input;
    string _lastOutDir;
    bool _busy;

    static string SettingsPath => Path.Combine(AppContext.BaseDirectory, "settings.json");

    public MainWindow()
    {
        InitializeComponent();
        // 输出地址固定: 默认软件目录下 输出\MP3、输出\MP4, 改过就记住, 拖歌不改变
        OutMp3Box.Text = Path.Combine(AppContext.BaseDirectory, "输出", "MP3");
        OutMp4Box.Text = Path.Combine(AppContext.BaseDirectory, "输出", "MP4");
        try
        {
            if (File.Exists(SettingsPath))
            {
                var cfg = JsonSerializer.Deserialize<Dictionary<string, string>>(
                    File.ReadAllText(SettingsPath));
                if (cfg != null)
                {
                    // 换电脑后旧路径不存在就回退到软件目录下的默认输出, 不沿用别人的路径
                    if (cfg.TryGetValue("outMp3", out var m3) && !string.IsNullOrWhiteSpace(m3) &&
                        Directory.Exists(Path.GetDirectoryName(m3)))
                        OutMp3Box.Text = m3;
                    if (cfg.TryGetValue("outMp4", out var m4) && !string.IsNullOrWhiteSpace(m4) &&
                        Directory.Exists(Path.GetDirectoryName(m4)))
                        OutMp4Box.Text = m4;
                }
            }
        }
        catch { }
        OutMp3Box.LostFocus += (_, _) => SaveSettings();
        OutMp4Box.LostFocus += (_, _) => SaveSettings();
        Log(Tools.FwReady
            ? "对齐引擎就绪：faster-whisper small"
            : "警告：faster-whisper 未就绪，纯文本歌词将用均匀分布时间（不准）");
        Log("把音频拖进来，或点「选择音频」开始。");
    }

    void OnLyricsDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }
    void OnLyricsDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            try
            {
                // 拖入 .txt/.lrc 歌词文件直接读入 (自动识别编码)
                LyricsBox.Text = File.ReadAllText(files[0],
                    new System.Text.UTF8Encoding(false, false));
                Log($"已载入歌词文件: {Path.GetFileName(files[0])}");
            }
            catch (Exception ex) { Log("歌词文件读取失败: " + ex.Message); }
        }
        e.Handled = true;
    }

    void OnPickLyrics(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "歌词文件|*.lrc;*.txt|所有文件|*.*",
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                LyricsBox.Text = File.ReadAllText(dlg.FileName,
                    new System.Text.UTF8Encoding(false, false));
                Log($"已载入歌词文件: {Path.GetFileName(dlg.FileName)}");
            }
            catch (Exception ex) { Log("歌词文件读取失败: " + ex.Message); }
        }
    }
    void OnClearLyrics(object sender, RoutedEventArgs e) => LyricsBox.Text = "";

    PlayerPage _playerPage;
    void OnShowConvert(object sender, RoutedEventArgs e)
    {
        ConvertPage.Visibility = Visibility.Visible;
        PlayerHost.Visibility = Visibility.Collapsed;
        ConvertTabBtn.Style = (Style)FindResource("PrimaryButton");
        PlayerTabBtn.Style = (Style)FindResource("GhostButton");
    }
    void OnShowPlayer(object sender, RoutedEventArgs e)
    {
        if (_playerPage == null)
        {
            _playerPage = new PlayerPage();
            PlayerHost.Content = _playerPage;
        }
        // 每次切过来都按当前输出地址重新同步 (刚导出的歌马上能看到)
        _playerPage.RefreshOutputFolders(OutMp3Box.Text.Trim(), OutMp4Box.Text.Trim());
        ConvertPage.Visibility = Visibility.Collapsed;
        PlayerHost.Visibility = Visibility.Visible;
        PlayerTabBtn.Style = (Style)FindResource("PrimaryButton");
        ConvertTabBtn.Style = (Style)FindResource("GhostButton");
    }

    void SaveSettings()
    {
        try
        {
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(
                new Dictionary<string, string>
                {
                    ["outMp3"] = OutMp3Box.Text.Trim(),
                    ["outMp4"] = OutMp4Box.Text.Trim(),
                }));
        }
        catch { }
    }

    // ---------- 拖拽反馈 ----------
    void OnDragOver(object sender, DragEventArgs e)
    {
        bool ok = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        if (ok)
        {
            DropZone.BorderBrush = (Brush)FindResource("AccentBrush");
            DropZone.Background = new SolidColorBrush(Color.FromRgb(0x38, 0x24, 0x20));
            DropHint.Text = "松手放入这首歌";
        }
        e.Handled = true;
    }

    void OnDragLeave(object sender, DragEventArgs e) => ResetDropZone();

    void ResetDropZone()
    {
        DropZone.BorderBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0x3A, 0x30));
        DropZone.Background = new SolidColorBrush(Color.FromRgb(0x21, 0x1B, 0x17));
        DropHint.Text = _input == null ? "把音频文件拖到这里" : "换一首歌？拖到这里";
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        ResetDropZone();
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            if (PlayerHost.Visibility == Visibility.Visible && _playerPage != null)
                _playerPage.LoadQueue(files.ToList());
            else SetInput(files[0]);
        }
    }

    void OnPick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "音频文件|*.m4a;*.mp3;*.flac;*.wav;*.ogg;*.aac;*.wma;*.opus;*.aiff;*.aif;*.mp4;*.mkv;*.webm|所有文件|*.*",
        };
        if (dlg.ShowDialog() == true) SetInput(dlg.FileName);
    }

    void OnPickOutMp3(object sender, RoutedEventArgs e)
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog();
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) { OutMp3Box.Text = dlg.SelectedPath; SaveSettings(); }
    }

    void OnPickOutMp4(object sender, RoutedEventArgs e)
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog();
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) { OutMp4Box.Text = dlg.SelectedPath; SaveSettings(); }
    }

    void OnOpenOut(object sender, RoutedEventArgs e)
    {
        if (_lastOutDir != null && Directory.Exists(_lastOutDir))
            Process.Start("explorer.exe", $"\"{_lastOutDir}\"");
    }

    // ---------- 导出选项 ----------
    static readonly int[] QualityValues = { 16, 20, 24, 28 };
    static readonly int[] FpsValues = { 60, 30, 24 };
    static readonly double[] LyricScaleValues = { 0.9, 1.0, 1.1, 1.2 };

    // ---------- 选文件 ----------
    void SetInput(string path)
    {
        _input = path;
        DropHint.Text = Path.GetFileName(path);
        FileLabel.Text = "识别中…";
        ResetDropZone();
        try
        {
            var info = Lyrics.Probe(path);
            if (!string.IsNullOrWhiteSpace(info.Title)) TitleBox.Text = T2S.Convert(info.Title);
            if (!string.IsNullOrWhiteSpace(info.Artist)) ArtistBox.Text = T2S.Convert(info.Artist);
            if (!string.IsNullOrWhiteSpace(info.Album)) AlbumBox.Text = T2S.Convert(info.Album);
            FileLabel.Text =
                $"{info.Duration / 60:F0}:{info.Duration % 60:00} · {info.AudioCodec}" +
                (info.HasCover ? " · 有封面" : " · 无封面（自动匹配）");
            LyricsStatus.Text = string.IsNullOrWhiteSpace(info.EmbeddedLyrics)
                ? "无内嵌歌词 · 将联网搜索"
                : "有内嵌歌词";
            Log($"已读取: 时长 {info.Duration:F0}s, 内嵌歌词 {(string.IsNullOrWhiteSpace(info.EmbeddedLyrics) ? "无" : "有")}, 封面 {(info.HasCover ? "有" : "无")}");
            if (info.HasCover) LoadCoverPreview(path);
            else { CoverPreview.Visibility = Visibility.Collapsed; CoverPlaceholder.Visibility = Visibility.Visible; }
        }
        catch (Exception ex)
        {
            FileLabel.Text = "识别失败：" + ex.Message;
            Log("读取元数据失败: " + ex.Message);
        }

    }

    void LoadCoverPreview(string audioPath)
    {
        try
        {
            string tmp = Path.Combine(Path.GetTempPath(), "songapp-cover.jpg");
            var (rc, _, _) = Tools.Run(Tools.Ffmpeg,
                $"-y -v error -i {Tools.Quote(audioPath)} -map 0:v:0 -frames:v 1 {Tools.Quote(tmp)}");
            if (rc != 0 || !File.Exists(tmp)) return;
            var img = new BitmapImage();
            img.BeginInit();
            img.UriSource = new Uri(tmp);
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.DecodePixelWidth = 184;
            img.EndInit();
            img.Freeze();
            CoverPreview.Source = img;
            CoverPreview.Visibility = Visibility.Visible;
            CoverPlaceholder.Visibility = Visibility.Collapsed;
        }
        catch { /* 预览失败不影响生成 */ }
    }

    void Log(string msg)
    {
        Dispatcher.Invoke(() =>
        {
            LogBox.AppendText(msg + "\n");
            LogBox.ScrollToEnd();
        });
    }

    void SetProgress(string stage, double p)
    {
        Dispatcher.Invoke(() =>
        {
            // 平滑动画过渡到新进度
            var anim = new DoubleAnimation(p, TimeSpan.FromMilliseconds(350))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            };
            Bar.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, anim);
            StageLabel.Text = $"{stage} {p:P0}";
        });
    }

    void OnExportMp3(object sender, RoutedEventArgs e) => OnGo(true, false);
    void OnExportMp4(object sender, RoutedEventArgs e) => OnGo(false, true);

    async void OnGo(bool exportMp3, bool exportMp4)
    {
        if (_busy) return;
        if (_input == null) { MessageBox.Show("先选一个音频文件"); return; }
        _busy = true;
        SaveSettings();
        Mp3Btn.IsEnabled = Mp4Btn.IsEnabled = false;
        OpenOutBtn.Visibility = Visibility.Collapsed;
        StageLabel.Text = "准备中…";
        string lyricsFile = null;
        if (!string.IsNullOrWhiteSpace(LyricsBox.Text))
        {
            lyricsFile = Path.Combine(Path.GetTempPath(),
                "songapp-lyrics-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(lyricsFile, LyricsBox.Text);
        }
        var opt = new JobOptions
        {
            Input = _input,
            Title = string.IsNullOrWhiteSpace(TitleBox.Text) ? null : TitleBox.Text.Trim(),
            Artist = string.IsNullOrWhiteSpace(ArtistBox.Text) ? null : ArtistBox.Text.Trim(),
            Album = string.IsNullOrWhiteSpace(AlbumBox.Text) ? null : AlbumBox.Text.Trim(),
            OutDirMp3 = string.IsNullOrWhiteSpace(OutMp3Box.Text) ? null : OutMp3Box.Text.Trim(),
            OutDirMp4 = string.IsNullOrWhiteSpace(OutMp4Box.Text) ? null : OutMp4Box.Text.Trim(),
            OutDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_input)), "歌曲MP3-MP4输出"),
            LyricsFile = lyricsFile,
            Quality = QualityValues[Math.Max(0, QualityCombo.SelectedIndex)],
            Fps = FpsValues[Math.Max(0, FpsCombo.SelectedIndex)],
            LyricScale = LyricScaleValues[Math.Max(0, LyricSizeCombo.SelectedIndex)],
            ExportMp3 = exportMp3,
            ExportMp4 = exportMp4,
        };
        _lastOutDir = exportMp4 ? opt.OutDirMp4 : opt.OutDirMp3;
        try
        {
            var outputs = await Task.Run(() =>
            {
                List<string> result = null;
                Exception error = null;
                var thread = new Thread(() =>
                {
                    try { result = Pipeline.Run(opt, Log, SetProgress); }
                    catch (Exception ex) { error = ex; }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                thread.Join();
                if (error != null) throw error;
                return result;
            });
            Log("完成，输出文件:");
            foreach (var o in outputs) Log("  " + o);
            StageLabel.Text = "✓ 生成完成";
            OpenOutBtn.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            Log("失败: " + ex.Message);
            StageLabel.Text = "✗ 生成失败，看日志";
            MessageBox.Show(ex.Message, "生成失败");
        }
        finally
        {
            _busy = false;
            Mp3Btn.IsEnabled = Mp4Btn.IsEnabled = true;
            if (lyricsFile != null) try { File.Delete(lyricsFile); } catch { }
        }
    }
}
